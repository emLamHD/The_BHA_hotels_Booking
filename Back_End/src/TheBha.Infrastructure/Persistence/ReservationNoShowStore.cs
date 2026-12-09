using Microsoft.EntityFrameworkCore;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR10B: confirms one no-show. Same entry as the cancellation, the check-in and the Direct arrival update: the transition lock of the Reservation (<c>ForHoldTransition</c> for a Hold-sourced one,
/// <c>ForReservationTransition</c> for a Direct one), then the row is locked in the one read that returns its state and <c>xmin</c>; every decision is made from that read and the server clock read after the lock.
/// Then, in the cancellation's order (<see cref="ReservationCommitmentRelease"/>): unit locks, scope and inventory locks, and one write of the units, the assignments, the Reservation row, the segment audits and the
/// Calendar activity. A failure anywhere rolls all of it back; the hint goes out only after COMMIT.
/// </summary>
internal sealed class ReservationNoShowStore(
    TheBhaDbContext dbContext,
    TimeProvider timeProvider,
    IAdminActivityRecorder recorder,
    IAdminActivityHint hint) : IReservationNoShowStore
{
    private const string Locked =
        """
        SELECT "Status", "CheckedInAtUtc", "NoShowAtUtc", "NoShowDeadlineUtc", "ArrivalDeadlineExtendedUntilUtc", "CheckIn", xmin::text::bigint AS "Version"
        FROM "Reservations" WHERE "Id" = {0} AND "PropertyId" = {1} FOR NO KEY UPDATE
        """;

    public async Task<ReservationNoShowResult> NoShowAsync(Guid propertyId, Guid reservationId, Guid staffId, uint expectedVersion, string reason, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Only to choose the lock; every decision is re-made under it. Scoped by Property, so another Property's Reservation is "not found" and nobody waits on it.
        var origin = await dbContext.Reservations
            .AsNoTracking()
            .Where(item => item.Id == reservationId && item.PropertyId == propertyId)
            .Select(item => new { item.Source, item.SourceHoldId })
            .SingleOrDefaultAsync(cancellationToken);
        if (origin is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationNoShowResult.NotFound();
        }

        await AdvisoryLockCoordinator.AcquireKeyAsync(
            dbContext,
            origin switch
            {
                { Source: ReservationSource.Hold, SourceHoldId: { } holdId } => BookingAdvisoryLockKeys.ForHoldTransition(holdId),
                { Source: ReservationSource.Direct, SourceHoldId: null } => BookingAdvisoryLockKeys.ForReservationTransition(reservationId),
                _ => throw new InvalidOperationException("The Reservation source and its hold id disagree.")
            },
            cancellationToken);

        var row = await dbContext.Database.SqlQueryRaw<StateRow>(Locked, reservationId, propertyId).SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationNoShowResult.NotFound();
        }

        // Before every other test: a retry after a lost response carries a version the first call has since moved, and the deadline may have moved too (an extension approved afterwards).
        if (row.NoShowAtUtc is { } at && row.NoShowDeadlineUtc is { } used)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationNoShowResult.Replay(new ReservationNoShowOutcome(reservationId, at, used, (uint)row.Version));
        }

        var conflict = row.Status == nameof(ReservationStatus.Cancelled) ? "The Reservation is already cancelled."
            : row.CheckedInAtUtc is not null ? "The guest has already checked in."
            : (uint)row.Version != expectedVersion ? "The Reservation changed since it was read; read it again and retry."
            : null;
        if (conflict is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationNoShowResult.Conflict(conflict);
        }

        var timeZoneId = await dbContext.Properties.AsNoTracking().Where(item => item.Id == propertyId).Select(item => item.TimeZone).SingleAsync(cancellationToken);
        var now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        var deadline = ReservationNoShowRules.DeadlineUtc(row.CheckIn, TimeZoneInfo.FindSystemTimeZoneById(timeZoneId), row.ArrivalDeadlineExtendedUntilUtc);
        if (!ReservationNoShowRules.IsDue(now, deadline))
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationNoShowResult.Conflict("A no-show cannot be confirmed before its deadline.");
        }

        var reservation = await dbContext.Reservations
            .Include(item => item.Units)
            .ThenInclude(unit => unit.Nights)
            .SingleAsync(item => item.Id == reservationId && item.PropertyId == propertyId, cancellationToken);
        var segments = await ReservationCommitmentRelease.LockAndLoadAssignmentsAsync(dbContext, reservation, cancellationToken);

        // D12 (PR16I): read inside this transaction under the transition lock; no attempt or charge lock (the order is the no-show's own). It only decides the mark, never the transition.
        var onlinePaid = await OnlinePaidReservation.IsAsync(dbContext, propertyId, reservationId, cancellationToken);

        // The units the board shows: only a Committed unit leaves it with this no-show.
        var removedUnits = reservation.Units.Where(unit => unit.CommitmentStatus == CommitmentStatus.Committed).OrderBy(unit => unit.Id).ToList();
        try
        {
            reservation.RecordNoShow(staffId, reason, now, deadline);
        }
        catch (DomainException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationNoShowResult.Conflict($"The Reservation cannot be marked as a no-show: {exception.Message}");
        }

        if (onlinePaid)
        {
            reservation.RequireOnlinePaymentReview(); // the same instant as the no-show, saved by the same SaveChanges and committed with it
        }

        ReservationCommitmentRelease.CancelAssignments(dbContext, reservation, segments, $"staff:{staffId:D}", "No-show", now);
        await dbContext.SaveChangesAsync(cancellationToken);
        var version = (uint)await dbContext.Database
            .SqlQuery<long>($"""SELECT xmin::text::bigint AS "Value" FROM "Reservations" WHERE "Id" = {reservationId} AND "PropertyId" = {propertyId}""")
            .SingleAsync(cancellationToken);
        foreach (var unit in removedUnits)
        {
            // Dates only: never the guest, the confirmation number or the reason.
            var nights = unit.Nights.Select(night => night.StayDate).ToList();
            await CalendarActivity.RecordStaffAsync(
                recorder, propertyId, staffId, "Cancelled", CalendarEntityKinds.ReservationUnit, unit.Id,
                nights.Count == 0 ? "Reservation" : CalendarActivity.Title("Reservation", nights.Min(), nights.Max().AddDays(1)),
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        if (removedUnits.Count > 0)
        {
            await CalendarActivity.HintAsync(hint, propertyId);
        }

        return ReservationNoShowResult.Done(new ReservationNoShowOutcome(reservationId, now, deadline, version));
    }

    private sealed class StateRow
    {
        public string Status { get; set; } = string.Empty;
        public DateTimeOffset? CheckedInAtUtc { get; set; }
        public DateTimeOffset? NoShowAtUtc { get; set; }
        public DateTimeOffset? NoShowDeadlineUtc { get; set; }
        public DateTimeOffset? ArrivalDeadlineExtendedUntilUtc { get; set; }
        public DateOnly CheckIn { get; set; }
        public long Version { get; set; }
    }
}
