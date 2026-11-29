using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR10A: reads and records the check-in of one Reservation. <c>xmin</c> is not mapped on Reservation (no model change, and no concurrency token on the cancellation path), so the row is read with one
/// raw statement scoped by Property AND id: the payload and the version it carries come from the same snapshot, which a separate version read could not promise.
/// The check-in runs under the SAME transition lock the cancellation and the Direct arrival update take (<c>ForHoldTransition</c> for a Hold-sourced Reservation, <c>ForReservationTransition</c> for a Direct one), so a
/// check-in and a cancellation of one Reservation can never both change it; it also locks the row (<c>FOR NO KEY UPDATE</c>) in that same read, so a writer outside the transition lock can neither slip between the version
/// test and the write nor be overwritten. It writes only the two check-in columns: no unit, night, assignment, segment, inventory or folio is read or written, which is why no other lock is taken and nothing is released.
/// </summary>
internal sealed class ReservationCheckInStore(TheBhaDbContext dbContext, TimeProvider timeProvider) : IReservationCheckInStore
{
    private const string SelectState =
        """SELECT "Source", "Status", "CheckIn", "CheckOut", xmin::text::bigint AS "Version", "CheckedInAtUtc" FROM "Reservations" WHERE "Id" = {0} AND "PropertyId" = {1}""";

    public async Task<ReservationCheckInState?> ReadAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken)
    {
        var row = await StateAsync(propertyId, reservationId, lockRow: false, cancellationToken);
        return row is null ? null : State(reservationId, row);
    }

    public async Task<ReservationCheckInResult> CheckInAsync(Guid propertyId, Guid reservationId, Guid staffId, uint expectedVersion, CancellationToken cancellationToken)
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
            return ReservationCheckInResult.NotFound();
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

        var row = await StateAsync(propertyId, reservationId, lockRow: true, cancellationToken);
        if (row is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCheckInResult.NotFound();
        }

        if (Enum.Parse<ReservationStatus>(row.Status) == ReservationStatus.Cancelled)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCheckInResult.Conflict("The Reservation is cancelled and cannot be checked in.");
        }

        // Before the version test: a retry after a lost response carries a version the first call has since moved.
        if (row.CheckedInAtUtc is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCheckInResult.Replay(State(reservationId, row));
        }

        if ((uint)row.Version != expectedVersion)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCheckInResult.Conflict("The Reservation changed since it was read; read it again and retry.");
        }

        var property = await dbContext.Properties
            .AsNoTracking()
            .Where(item => item.Id == propertyId)
            .Select(item => new { item.TimeZone, item.CheckInTime, item.CheckOutTime })
            .SingleAsync(cancellationToken);
        var now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        var localNow = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(property.TimeZone)).DateTime;
        switch (ReservationCheckInRules.Evaluate(row.CheckIn, row.CheckOut, property.CheckInTime, property.CheckOutTime, localNow))
        {
            case CheckInWindow.TooEarly:
                await transaction.RollbackAsync(cancellationToken);
                return ReservationCheckInResult.Conflict("Check-in is not open yet: it opens at the Property's standard check-in time on the check-in date.");
            case CheckInWindow.Past:
                await transaction.RollbackAsync(cancellationToken);
                return ReservationCheckInResult.Conflict("Check-in is closed: the Property's check-out time of the check-out date has passed.");
        }

        var reservation = await dbContext.Reservations.SingleAsync(item => item.Id == reservationId && item.PropertyId == propertyId, cancellationToken);
        try
        {
            reservation.RecordCheckIn(staffId, now);
        }
        catch (DomainException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCheckInResult.Conflict($"The Reservation cannot be checked in: {exception.Message}");
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        var written = await StateAsync(propertyId, reservationId, lockRow: false, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ReservationCheckInResult.Done(State(reservationId, written!));
    }

    private Task<StateRow?> StateAsync(Guid propertyId, Guid reservationId, bool lockRow, CancellationToken cancellationToken) =>
        dbContext.Database
            .SqlQueryRaw<StateRow>(lockRow ? SelectState + " FOR NO KEY UPDATE" : SelectState, reservationId, propertyId)
            .SingleOrDefaultAsync(cancellationToken);

    private static ReservationCheckInState State(Guid reservationId, StateRow row) =>
        new(reservationId, Enum.Parse<ReservationSource>(row.Source), Enum.Parse<ReservationStatus>(row.Status), row.CheckIn, row.CheckOut, (uint)row.Version, row.CheckedInAtUtc);

    private sealed class StateRow
    {
        public string Source { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateOnly CheckIn { get; set; }
        public DateOnly CheckOut { get; set; }
        public long Version { get; set; }
        public DateTimeOffset? CheckedInAtUtc { get; set; }
    }
}
