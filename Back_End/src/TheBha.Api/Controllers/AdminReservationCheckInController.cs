using Microsoft.AspNetCore.Mvc;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;

namespace TheBha.Api.Controllers;

/// <summary>The operational state of one Reservation: its status and dates, the <c>version</c> a later check-in will be sent against, and when it was checked in. No guest data and no audit actor.</summary>
public sealed record AdminReservationCheckInStateResponse(
    Guid ReservationId,
    string Source,
    string Status,
    DateOnly CheckIn,
    DateOnly CheckOut,
    uint Version,
    DateTimeOffset? CheckedInAtUtc);

/// <summary>
/// BHA-CHECKOUT-001-PR10A.1: Staff read the check-in state of a Reservation. The action needs <see cref="StaffPermission.ReservationCheckIn"/> at the route's Property, checked on the server on every request,
/// and the route does not exist in LocalGate mode (the write that follows needs a real Staff actor). The Reservation is always looked up by Property AND id, so another Property's Reservation is a 404.
/// Only <c>GET</c> exists: the check-in command is PR10A.2.
/// </summary>
[ApiController]
[IgnoreAntiforgeryToken]
[Route("api/admin/v1/properties/{propertyId:guid}/reservations/{reservationId:guid}")]
public sealed class AdminReservationCheckInController(IReservationCheckInStore store) : ControllerBase
{
    [HttpGet("check-in")]
    [StaffCalendarPermission(StaffPermission.ReservationCheckIn, typeof(WebsiteClosedInLocalGateFilter))]
    [ProducesResponseType(typeof(AdminReservationCheckInStateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AdminReservationCheckInStateResponse>> Read(Guid propertyId, Guid reservationId, CancellationToken cancellationToken)
    {
        var state = await store.ReadAsync(propertyId, reservationId, cancellationToken);
        return state is null
            ? NotFound()
            : new AdminReservationCheckInStateResponse(
                state.ReservationId, state.Source.ToString(), state.Status.ToString(), state.CheckIn, state.CheckOut, state.Version, state.CheckedInAtUtc);
    }
}
