using Microsoft.AspNetCore.Mvc;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;

namespace TheBha.Api.Controllers;

/// <summary>
/// BHA-CHECKOUT-001-PR13A: a Manager reads the folio balance of one Reservation (receivable, collected, balance due) as the ledger derives it. Needs <see cref="StaffPermission.ReservationFolioRead"/> at the route's
/// Property, checked on the server on every request: a membership of another Property, FrontDesk and a global right are never enough. Order: the route does not exist in LocalGate mode (404); no Staff session (401);
/// no permission here (403); then <c>Booking:Folio:PropertyIds</c>, an active Property and a Direct VND Reservation of this Property (404, one alike). Every answer has <c>Cache-Control: no-store</c>. Read only: it writes
/// nothing, takes no lock and sends no hint, and it grants no right to record money. Whether a booking is checked in, cancelled or a no-show is not read as paid, waived or refunded: only the ledger counts.
/// </summary>
[ApiController]
[Route("api/admin/v1/properties/{propertyId:guid}/reservations/{reservationId:guid}/folio/balance")]
public sealed class AdminReservationFolioController(IStaffFolioBalanceQuery query, FolioPilot pilot) : ControllerBase
{
    [HttpGet]
    [StaffCalendarPermission(StaffPermission.ReservationFolioRead, typeof(WebsiteClosedInLocalGateFilter))]
    [ProducesResponseType(typeof(StaffFolioBalanceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<StaffFolioBalanceDto>> Get(Guid propertyId, Guid reservationId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!pilot.Allows(propertyId))
        {
            return NotFound();
        }

        var result = await query.GetAsync(propertyId, reservationId, cancellationToken);
        return result.Balance is { } balance ? Ok(balance) : NotFound();
    }
}
