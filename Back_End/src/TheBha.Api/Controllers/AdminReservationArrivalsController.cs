using Microsoft.AspNetCore.Mvc;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;

namespace TheBha.Api.Controllers;

/// <summary>
/// BHA-CHECKOUT-001-PR11B: the Arrivals list for the front desk: the Property's confirmed bookings that are due today or were due yesterday on the Property's clock and have not checked in. Needs
/// <see cref="StaffPermission.ReservationArrivalsRead"/> at the route's Property, checked on the server on every request (401 without a Staff session, 403 without the permission or with a membership of another
/// Property); the route does not exist in LocalGate mode, nor for a Property the Owner has not listed in <c>Booking:Arrivals:PropertyIds</c> (404). Read only: it writes nothing, answers no personal contact data and
/// <c>isNoShowDue</c> is a signal for Staff review, never an action.
/// </summary>
[ApiController]
[Route("api/admin/v1/properties/{propertyId:guid}/arrivals")]
public sealed class AdminReservationArrivalsController(IReservationArrivalsQuery query, ArrivalsPilot pilot) : ControllerBase
{
    [HttpGet]
    [StaffCalendarPermission(StaffPermission.ReservationArrivalsRead, typeof(WebsiteClosedInLocalGateFilter))]
    [ProducesResponseType(typeof(ReservationArrivalsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReservationArrivalsDto>> Get(Guid propertyId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!pilot.Allows(propertyId))
        {
            return NotFound();
        }

        var arrivals = await query.GetAsync(propertyId, cancellationToken);
        return arrivals is null ? NotFound() : Ok(arrivals);
    }
}
