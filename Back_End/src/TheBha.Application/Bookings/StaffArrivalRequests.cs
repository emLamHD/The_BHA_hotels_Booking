using TheBha.Domain.Bookings;

namespace TheBha.Application.Bookings;

/// <summary>
/// One received early-check-in / after-hours-arrival request, as the PR12C intake stored it. <c>arrivalDate</c> and <c>arrivalTime</c> (<c>HH:mm</c>) are the Property's wall clock in <c>timeZoneId</c>, copied at write time;
/// <c>arrivalAtUtc</c> is the instant they meant, decided once. No guest name, contact, token, confirmation number or payment data.
/// </summary>
public sealed record StaffArrivalRequestItemDto(
    Guid RequestId,
    Guid ReservationId,
    ArrivalRequestKind Kind,
    ArrivalRequestStatus Status,
    DateOnly ArrivalDate,
    string ArrivalTime,
    string TimeZoneId,
    DateTimeOffset ArrivalAtUtc,
    DateTimeOffset SubmittedAtUtc);

/// <summary>The sort key of the last item of a page, sent back as <c>afterArrivalAtUtc</c> + <c>afterRequestId</c> to read the next one.</summary>
public sealed record StaffArrivalRequestCursorDto(DateTimeOffset AfterArrivalAtUtc, Guid AfterRequestId);

/// <summary><c>nextCursor</c> is <c>null</c> (present, not omitted) on the last page.</summary>
public sealed record StaffArrivalRequestsDto(Guid PropertyId, IReadOnlyList<StaffArrivalRequestItemDto> Items, StaffArrivalRequestCursorDto? NextCursor);

/// <summary>BHA-CHECKOUT-001-PR12D: the read-only queue of a Property's still-relevant arrival requests.</summary>
public interface IStaffArrivalRequestQuery
{
    /// <summary>One read of the Property's active flag, made by the caller before it validates the paging parameters. <c>false</c> when the Property does not exist or is inactive.</summary>
    Task<bool> IsActivePropertyAsync(Guid propertyId, CancellationToken cancellationToken);

    /// <summary>One page. <paramref name="limit"/> is already validated (1–100) and the Property already proven active by <see cref="IsActivePropertyAsync"/>.</summary>
    Task<StaffArrivalRequestsDto> GetAsync(Guid propertyId, int limit, StaffArrivalRequestCursorDto? after, CancellationToken cancellationToken);
}
