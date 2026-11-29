using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;

namespace TheBha.Api.Controllers;

/// <summary>BHA-CHECKOUT-001-PR10B: the no-show command. <c>expectedVersion</c> is the <c>version</c> of the last read of this Reservation; <c>reason</c> is the Staff member's own words. It carries no actor, no time and no deadline.</summary>
public sealed class NoShowReservationRequest
{
    [JsonRequired]
    [Required]
    public uint ExpectedVersion { get; init; }

    /// <summary>Why the booking is ended. Required, trimmed, at most <see cref="BookingFieldLimits.NoShowReason"/> characters. Internal audit data: no guest-facing contract returns it.</summary>
    [JsonRequired]
    [Required]
    public string Reason { get; init; } = string.Empty;
}

/// <summary>What a no-show answers. <c>outcome</c> is always <c>NoShow</c>: the operational outcome, while the commercial status of the booking is <c>Cancelled</c>. <c>replayed</c> is true when it was already a no-show: nothing was written and the time and deadline are the original ones.</summary>
public sealed record AdminReservationNoShowResponse(Guid ReservationId, string Outcome, DateTimeOffset NoShowAtUtc, DateTimeOffset DeadlineUtc, uint Version, bool Replayed);

/// <summary>
/// BHA-CHECKOUT-001-PR10B: Staff confirm that a guest did not arrive, after checking and contacting them. Needs <see cref="StaffPermission.ReservationNoShow"/> (Manager) at the route's Property, checked on the server on every
/// request; the route does not exist in LocalGate mode, nor for a Property the Owner has not listed in <c>Booking:NoShow:PropertyIds</c> (404, as if there were no such route). The Reservation is always looked up by Property AND id.
/// </summary>
[ApiController]
[IgnoreAntiforgeryToken]
[Route("api/admin/v1/properties/{propertyId:guid}/reservations/{reservationId:guid}")]
public sealed class AdminReservationNoShowController(IReservationNoShowStore store, NoShowPilot pilot) : ControllerBase
{
    /// <remarks>
    /// <c>200</c> both when this request recorded the no-show and when it was already recorded (<c>replayed</c>): a retry never writes twice, whatever <c>expectedVersion</c> it carries. <c>400</c>: a missing or mistyped
    /// <c>expectedVersion</c>, a blank or too long <c>reason</c>. <c>409</c>: the deadline (22:00 of the check-in date on the Property's clock, or a later approved one) has not been reached, the guest has checked in, the
    /// Reservation was cancelled by another path, or <c>expectedVersion</c> is stale. <c>404</c>: no such Reservation in this Property, or the Property is outside the pilot.
    /// </remarks>
    [HttpPost("no-show")]
    [StaffCalendarPermission(StaffPermission.ReservationNoShow, typeof(WebsiteClosedInLocalGateFilter))]
    [ProducesResponseType(typeof(AdminReservationNoShowResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AdminReservationNoShowResponse>> NoShow(
        Guid propertyId,
        Guid reservationId,
        [FromBody] NoShowReservationRequest request,
        CancellationToken cancellationToken)
    {
        if (!pilot.Allows(propertyId))
        {
            return NotFound();
        }

        var reason = request.Reason.Trim();
        if (reason.Length == 0 || reason.Length > BookingFieldLimits.NoShowReason)
        {
            ModelState.AddModelError(nameof(request.Reason), $"reason is required and cannot exceed {BookingFieldLimits.NoShowReason} characters.");
            return ValidationProblem(ModelState);
        }

        var staff = StaffCalendarWriteContext.For(HttpContext, propertyId)
            ?? throw new InvalidOperationException("A no-show action ran without its Staff authorization filter.");

        var result = await store.NoShowAsync(propertyId, reservationId, staff.StaffId, request.ExpectedVersion, reason, cancellationToken);
        return result.Status switch
        {
            ReservationNoShowStatus.NoShow or ReservationNoShowStatus.Replayed => Ok(new AdminReservationNoShowResponse(
                reservationId, "NoShow", result.Outcome!.NoShowAtUtc, result.Outcome.DeadlineUtc, result.Outcome.Version, result.Status == ReservationNoShowStatus.Replayed)),
            ReservationNoShowStatus.NotFound => Problem(statusCode: StatusCodes.Status404NotFound, title: "Reservation not found", detail: result.Error),
            _ => Problem(statusCode: StatusCodes.Status409Conflict, title: "No-show conflict", detail: result.Error)
        };
    }
}
