using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR12D: the Staff queue of Pending arrival requests. Read only and unlocked: two round trips (the Property's active flag, read by the caller before it validates the paging, then one page), nothing written, no hint. One server instant per read; a request is
/// listed only while its stored <c>ArrivalAtUtc</c> is strictly after it and its Reservation (same Property) is a Direct, Confirmed, not-checked-in booking. Keyset order (ArrivalAtUtc, Id), cut at PostgreSQL with limit + 1.
/// The stored date, time, zone and instant are returned as written; the Property's current zone is never read.
/// shortcut: no index on (PropertyId, ArrivalAtUtc), so PostgreSQL sorts the Property's Pending rows per page; add one in its own migration if the table ever grows large.
/// </summary>
internal sealed class StaffArrivalRequestQuery(TheBhaDbContext dbContext, TimeProvider timeProvider) : IStaffArrivalRequestQuery
{
    public Task<bool> IsActivePropertyAsync(Guid propertyId, CancellationToken cancellationToken) =>
        dbContext.Properties.AsNoTracking().AnyAsync(property => property.Id == propertyId && property.IsActive, cancellationToken);

    public async Task<StaffArrivalRequestsDto> GetAsync(Guid propertyId, int limit, StaffArrivalRequestCursorDto? after, CancellationToken cancellationToken)
    {
        var nowUtc = timeProvider.GetUtcNow();
        var requests = dbContext.ReservationArrivalRequests.AsNoTracking()
            .Where(request => request.PropertyId == propertyId
                && request.Status == ArrivalRequestState.Pending
                && request.ArrivalAtUtc > nowUtc
                && dbContext.Reservations.Any(reservation => reservation.PropertyId == request.PropertyId
                    && reservation.Id == request.ReservationId
                    && reservation.Source == ReservationSource.Direct
                    && reservation.Status == ReservationStatus.Confirmed
                    && reservation.CheckedInAtUtc == null));
        if (after is { } cursor)
        {
            requests = requests.Where(request => request.ArrivalAtUtc > cursor.AfterArrivalAtUtc
                || (request.ArrivalAtUtc == cursor.AfterArrivalAtUtc && request.Id.CompareTo(cursor.AfterRequestId) > 0));
        }

        var rows = await requests
            .OrderBy(request => request.ArrivalAtUtc).ThenBy(request => request.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var page = rows.Take(limit).Select(row => new StaffArrivalRequestItemDto(
            row.Id,
            row.ReservationId,
            row.Kind,
            ArrivalRequestStatus.Pending, // the query lists Pending rows only
            row.ArrivalDate,
            row.ArrivalTime.ToString("HH:mm", CultureInfo.InvariantCulture),
            row.TimeZoneId,
            row.ArrivalAtUtc,
            row.SubmittedAtUtc)).ToList();
        var next = rows.Count > limit ? new StaffArrivalRequestCursorDto(page[^1].ArrivalAtUtc, page[^1].RequestId) : null;
        return new StaffArrivalRequestsDto(propertyId, page, next);
    }
}
