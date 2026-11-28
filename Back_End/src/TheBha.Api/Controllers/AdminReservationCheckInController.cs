using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;

namespace TheBha.Api.Controllers;

/// <summary>BHA-CHECKOUT-001-PR10A: the check-in command. <c>expectedVersion</c> is the <c>version</c> of the last read of this Reservation. It carries no actor, no time and no room: the actor is the Staff session, the time is the server's.</summary>
public sealed class CheckInReservationRequest
{
    [JsonRequired]
    [Required]
    public uint ExpectedVersion { get; init; }
}

/// <summary>The operational state of one Reservation: enough to decide a check-in and to send its <c>expectedVersion</c>. No guest data.</summary>
public sealed record AdminReservationCheckInStateResponse(
    Guid ReservationId,
    string Source,
    string Status,
    DateOnly CheckIn,
    DateOnly CheckOut,
    uint Version,
    DateTimeOffset? CheckedInAtUtc);

/// <summary>What a check-in answers. <c>replayed</c> is true when the Reservation was already checked in: nothing was written and <c>checkedInAtUtc</c> is the original time. <c>version</c> is the one to use next.</summary>
public sealed record AdminReservationCheckInResponse(Guid ReservationId, uint Version, DateTimeOffset CheckedInAtUtc, bool Replayed);

/// <summary>
/// BHA-CHECKOUT-001-PR10A: Staff record that a guest arrived. Both actions need <see cref="StaffPermission.ReservationCheckIn"/> at the route's Property, checked on the server on every request, and the route does not
/// exist in LocalGate mode (a check-in needs a real Staff actor). The Reservation is always looked up by Property AND id, so another Property's Reservation is a 404.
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

    /// <remarks>
    /// <c>200</c> both when this request recorded the check-in and when it was already recorded (<c>replayed</c>): a retry never writes twice, whatever <c>expectedVersion</c> it carries. <c>409</c>: the Reservation is
    /// cancelled, <c>expectedVersion</c> is stale, or the Property-local time is before the standard check-in time of the check-in date or at/after the check-out time of the check-out date. <c>404</c>: no such Reservation in this Property.
    /// </remarks>
    [HttpPost("check-in")]
    [StaffCalendarPermission(StaffPermission.ReservationCheckIn, typeof(WebsiteClosedInLocalGateFilter))]
    [ProducesResponseType(typeof(AdminReservationCheckInResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AdminReservationCheckInResponse>> CheckIn(
        Guid propertyId,
        Guid reservationId,
        [FromBody] CheckInReservationRequest request,
        CancellationToken cancellationToken)
    {
        var staff = StaffCalendarWriteContext.For(HttpContext, propertyId)
            ?? throw new InvalidOperationException("A check-in action ran without its Staff authorization filter.");

        var result = await store.CheckInAsync(propertyId, reservationId, staff.StaffId, request.ExpectedVersion, cancellationToken);
        return result.Status switch
        {
            ReservationCheckInStatus.CheckedIn or ReservationCheckInStatus.Replayed => Ok(new AdminReservationCheckInResponse(
                reservationId, result.State!.Version, result.State.CheckedInAtUtc!.Value, result.Status == ReservationCheckInStatus.Replayed)),
            ReservationCheckInStatus.NotFound => Problem(statusCode: StatusCodes.Status404NotFound, title: "Reservation not found", detail: result.Error),
            _ => Problem(statusCode: StatusCodes.Status409Conflict, title: "Check-in conflict", detail: result.Error)
        };
    }
}
