using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR11B: the Arrivals list. Read only and unlocked: two round trips (the Property's zone, then one query), no per-reservation query, nothing written, no hint. One server instant per read gives the
/// Property's local date; the rows are the Property's Confirmed, not-yet-checked-in Reservations (Hold-sourced and Direct alike) whose check-in is that date or the day before. The estimate is joined on Property AND
/// Reservation, and no Unit is joined, so a multi-room booking is one row. The deadline is always recomputed from the check-in date and the approved extension: the stored historical one is never read.
/// </summary>
internal sealed class ReservationArrivalsQuery(TheBhaDbContext dbContext, TimeProvider timeProvider, NoShowPilot noShowPilot) : IReservationArrivalsQuery
{
    public async Task<ReservationArrivalsDto?> GetAsync(Guid propertyId, CancellationToken cancellationToken)
    {
        var timeZoneId = await dbContext.Properties
            .AsNoTracking()
            .Where(property => property.Id == propertyId && property.IsActive)
            .Select(property => property.TimeZone)
            .SingleOrDefaultAsync(cancellationToken);
        if (timeZoneId is null)
        {
            return null;
        }

        var nowUtc = timeProvider.GetUtcNow();
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, timeZone).DateTime);
        var yesterday = localDate.AddDays(-1);

        var rows = await (
            from reservation in dbContext.Reservations.AsNoTracking()
            where reservation.PropertyId == propertyId
                && reservation.Status == ReservationStatus.Confirmed
                && reservation.CheckedInAtUtc == null
                && (reservation.CheckIn == localDate || reservation.CheckIn == yesterday)
            join estimate in dbContext.ReservationArrivalEstimates.AsNoTracking()
                on new { reservation.PropertyId, ReservationId = reservation.Id } equals new { estimate.PropertyId, estimate.ReservationId } into estimates
            from estimate in estimates.DefaultIfEmpty()
            orderby reservation.CheckIn, reservation.Id
            select new
            {
                reservation.Id,
                reservation.ConfirmationNumber,
                reservation.FullName,
                reservation.CheckIn,
                reservation.CheckOut,
                reservation.ArrivalDeadlineExtendedUntilUtc,
                Estimate = estimate == null ? null : new { estimate.ArrivalDate, estimate.ArrivalTime, estimate.TimeZoneId }
            }).ToListAsync(cancellationToken);

        var noShowOn = noShowPilot.Allows(propertyId);
        var items = rows.Select(row =>
        {
            DateTimeOffset? deadline = noShowOn ? ReservationNoShowRules.DeadlineUtc(row.CheckIn, timeZone, row.ArrivalDeadlineExtendedUntilUtc) : null;
            return new ReservationArrivalItemDto(
                row.Id,
                row.ConfirmationNumber,
                row.FullName,
                row.CheckIn,
                row.CheckOut,
                row.Estimate is null ? null : new ArrivalEstimateDto(row.Estimate.ArrivalDate, row.Estimate.ArrivalTime.ToString("HH:mm", CultureInfo.InvariantCulture), row.Estimate.TimeZoneId),
                deadline,
                deadline is { } due ? ReservationNoShowRules.IsDue(nowUtc, due) : null);
        }).ToList();

        return new ReservationArrivalsDto(propertyId, localDate, timeZoneId, items);
    }
}
