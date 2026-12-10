using Microsoft.EntityFrameworkCore;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR10C: a Staff member cancels a booking for the guest. Same entry as the public cancellation, the check-in, the Direct arrival update and the no-show: the transition lock of the Reservation
/// (<c>ForHoldTransition</c> for a Hold-sourced one, <c>ForReservationTransition</c> for a Direct one), then the row is locked in the one read that returns its state and <c>xmin</c>. Then, in the cancellation's order
/// (<see cref="ReservationCommitmentRelease"/>): unit locks, scope and inventory locks, and ONLY THEN the server clock is read, so a request that waited behind a lock is judged at the time it can write, not at the time
/// it arrived. One write of the units, the assignments, the Reservation row (with the actor and the internal reason), the segment audits and the Calendar activity; a failure anywhere rolls all of it back; the hint
/// goes out only after COMMIT.
/// </summary>
internal sealed class ReservationStaffCancellationStore(
    TheBhaDbContext dbContext,
    TimeProvider timeProvider,
    IAdminActivityRecorder recorder,
    IAdminActivityHint hint) : IReservationStaffCancellationStore
{
    private const string Locked =
        """
        SELECT "Status", "CheckedInAtUtc", "NoShowAtUtc", "CancelledByStaffId", "CancelledAtUtc", xmin::text::bigint AS "Version"
        FROM "Reservations" WHERE "Id" = {0} AND "PropertyId" = {1} FOR NO KEY UPDATE
        """;

    public async Task<ReservationStaffCancellationResult> CancelAsync(Guid propertyId, Guid reservationId, Guid staffId, uint expectedVersion, string reason, CancellationToken cancellationToken)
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
            return ReservationStaffCancellationResult.NotFound();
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
            return ReservationStaffCancellationResult.NotFound();
        }

        // Before every other test: a retry after a lost response carries a version the first call has since moved.
        if (row.CancelledByStaffId is not null && row.CancelledAtUtc is { } at)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationStaffCancellationResult.Replay(new ReservationStaffCancellationOutcome(reservationId, at, (uint)row.Version));
        }

        var conflict = row.NoShowAtUtc is not null ? "The Reservation was already ended as a no-show."
            : row.Status == nameof(ReservationStatus.Cancelled) ? "The Reservation is already cancelled."
            : row.CheckedInAtUtc is not null ? "The guest has already checked in."
            : (uint)row.Version != expectedVersion ? "The Reservation changed since it was read; read it again and retry."
            : null;
        if (conflict is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationStaffCancellationResult.Conflict(conflict);
        }

        var reservation = await dbContext.Reservations
            .Include(item => item.Units)
            .ThenInclude(unit => unit.Nights)
            .SingleAsync(item => item.Id == reservationId && item.PropertyId == propertyId, cancellationToken);
        var segments = await ReservationCommitmentRelease.LockAndLoadAssignmentsAsync(dbContext, reservation, cancellationToken);

        // After every lock and every read that can wait: the window is judged at this one instant, read with no I/O between it and the domain decision.
        var timeZoneId = await dbContext.Properties.AsNoTracking().Where(item => item.Id == propertyId).Select(item => item.TimeZone).SingleAsync(cancellationToken);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        var propertyLocalDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime);

        // D12 (PR16I): read inside this transaction under the transition lock; no attempt or charge lock (the order is the cancellation's own). It only decides the mark, never the transition.
        var onlinePaid = await OnlinePaidReservation.IsAsync(dbContext, propertyId, reservationId, cancellationToken);

        // The units the board shows: only a Committed unit leaves it with this cancellation.
        var removedUnits = reservation.Units.Where(unit => unit.CommitmentStatus == CommitmentStatus.Committed).OrderBy(unit => unit.Id).ToList();
        try
        {
            reservation.CancelByStaff(staffId, reason, now, propertyLocalDate);
        }
        catch (DomainException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationStaffCancellationResult.Conflict($"The Reservation cannot be cancelled: {exception.Message}");
        }

        if (onlinePaid)
        {
            reservation.RequireOnlinePaymentReview(); // the same instant as the cancellation, saved by the same SaveChanges and committed with it
        }

        ReservationCommitmentRelease.CancelAssignments(dbContext, reservation, segments, $"staff:{staffId:D}", "Staff cancellation", now);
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

        return ReservationStaffCancellationResult.Done(new ReservationStaffCancellationOutcome(reservationId, now, version));
    }

    private sealed class StateRow
    {
        public string Status { get; set; } = string.Empty;
        public DateTimeOffset? CheckedInAtUtc { get; set; }
        public DateTimeOffset? NoShowAtUtc { get; set; }
        public Guid? CancelledByStaffId { get; set; }
        public DateTimeOffset? CancelledAtUtc { get; set; }
        public long Version { get; set; }
    }
}
