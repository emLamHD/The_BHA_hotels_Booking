using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR10A: records one check-in under the SAME transition lock the cancellation and the Direct arrival update take (<c>ForHoldTransition</c> for a Hold-sourced Reservation,
/// <c>ForReservationTransition</c> for a Direct one), so a check-in and a cancellation of one Reservation can never both change it. It writes only the two check-in columns: no unit, night, assignment,
/// segment, inventory or folio is read or written, which is why no other lock is taken and nothing is released. The Staff id and server time on the row are the audit record.
/// </summary>
internal sealed class ReservationCheckInStore(TheBhaDbContext dbContext, TimeProvider timeProvider) : IReservationCheckInStore
{
    public async Task<ReservationCheckInState?> ReadAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken)
    {
        var row = await dbContext.Reservations
            .AsNoTracking()
            .Where(item => item.Id == reservationId && item.PropertyId == propertyId)
            .Select(item => new { item.Source, item.Status, item.CheckIn, item.CheckOut, item.CheckedInAtUtc })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null
            ? null
            : new ReservationCheckInState(
                reservationId, row.Source, row.Status, row.CheckIn, row.CheckOut, await VersionAsync(propertyId, reservationId, cancellationToken), row.CheckedInAtUtc);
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

        var reservation = await dbContext.Reservations
            .Where(item => item.Id == reservationId && item.PropertyId == propertyId)
            .SingleOrDefaultAsync(cancellationToken);
        if (reservation is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCheckInResult.NotFound();
        }

        var version = await VersionAsync(propertyId, reservationId, cancellationToken);
        if (reservation.Status == ReservationStatus.Cancelled)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCheckInResult.Conflict("The Reservation is cancelled and cannot be checked in.");
        }

        // Before the version test: a retry after a lost response carries a version the first call has since moved.
        if (reservation.CheckedInAtUtc is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCheckInResult.Replay(State(reservation, version));
        }

        if (version != expectedVersion)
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
        switch (ReservationCheckInRules.Evaluate(reservation.CheckIn, reservation.CheckOut, property.CheckInTime, property.CheckOutTime, localNow))
        {
            case CheckInWindow.TooEarly:
                await transaction.RollbackAsync(cancellationToken);
                return ReservationCheckInResult.Conflict("Check-in is not open yet: it opens at the Property's standard check-in time on the check-in date.");
            case CheckInWindow.Past:
                await transaction.RollbackAsync(cancellationToken);
                return ReservationCheckInResult.Conflict("Check-in is closed: the Property's check-out time of the check-out date has passed.");
        }

        reservation.RecordCheckIn(staffId, now);
        await dbContext.SaveChangesAsync(cancellationToken);
        var written = await VersionAsync(propertyId, reservationId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ReservationCheckInResult.Done(State(reservation, written));
    }

    private static ReservationCheckInState State(Reservation reservation, uint version) =>
        new(reservation.Id, reservation.Source, reservation.Status, reservation.CheckIn, reservation.CheckOut, version, reservation.CheckedInAtUtc);

    // xmin is not mapped on Reservation (no schema or model change): read it as a plain value, in the caller's transaction when there is one.
    private async Task<uint> VersionAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken) =>
        (uint)await dbContext.Database
            .SqlQuery<long>($"""SELECT xmin::text::bigint AS "Value" FROM "Reservations" WHERE "Id" = {reservationId} AND "PropertyId" = {propertyId}""")
            .SingleAsync(cancellationToken);
}
