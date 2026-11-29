using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;

namespace TheBha.Api.Controllers;

/// <summary>BHA-CHECKOUT-001-PR10C: the Staff cancellation command. <c>expectedVersion</c> is the <c>version</c> of the last read of this Reservation; <c>reason</c> is the Staff member's own words. It carries no actor and no time.</summary>
public sealed class CancelReservationByStaffRequest
{
    [JsonRequired]
    [Required]
    public uint ExpectedVersion { get; init; }

    /// <summary>Why the booking is cancelled. Required, trimmed, at most <see cref="BookingFieldLimits.CancellationReason"/> characters. Internal audit data: no guest-facing contract returns it.</summary>
    [JsonRequired]
    [Required]
    public string Reason { get; init; } = string.Empty;
}

/// <summary>What a Staff cancellation answers. <c>replayed</c> is true when it was already recorded: nothing was written and the time is the original one.</summary>
public sealed record AdminReservationCancelResponse(Guid ReservationId, string Outcome, DateTimeOffset CancelledAtUtc, uint Version, bool Replayed);

/// <summary>
/// BHA-CHECKOUT-001-PR10C: Staff cancel a booking for the guest, under the same window as the guest's own cancellation (the booking's stored cutoff, else the check-in date; no override). Needs
/// <see cref="StaffPermission.ReservationCancel"/> (Manager) at the route's Property, checked on the server on every request; the route does not exist in LocalGate mode, nor for a Property the Owner has not listed in
/// <c>Booking:Cancellation:PropertyIds</c> (404). The Reservation is always looked up by Property AND id.
/// </summary>
[ApiController]
[IgnoreAntiforgeryToken]
[Route("api/admin/v1/properties/{propertyId:guid}/reservations/{reservationId:guid}")]
public sealed class AdminReservationCancelController(IReservationStaffCancellationStore store, CancellationPilot pilot) : ControllerBase
{
    /// <remarks>
    /// <c>200</c> both when this request cancelled it and when a Staff cancellation was already recorded (<c>replayed</c>): a retry never writes twice, whatever <c>expectedVersion</c> it carries. <c>400</c>: a missing or
    /// mistyped <c>expectedVersion</c>, a blank or too long <c>reason</c>. <c>409</c>: the cutoff has passed, the guest has checked in, the booking was ended as a no-show or cancelled by another path, or
    /// <c>expectedVersion</c> is stale. <c>404</c>: no such Reservation in this Property, or the Property is outside the pilot.
    /// </remarks>
    [HttpPost("cancel")]
    [StaffCalendarPermission(StaffPermission.ReservationCancel, typeof(WebsiteClosedInLocalGateFilter))]
    [ProducesResponseType(typeof(AdminReservationCancelResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AdminReservationCancelResponse>> Cancel(
        Guid propertyId,
        Guid reservationId,
        [FromBody] CancelReservationByStaffRequest request,
        CancellationToken cancellationToken)
    {
        if (!pilot.Allows(propertyId))
        {
            return NotFound();
        }

        var reason = request.Reason.Trim();
        if (reason.Length == 0 || reason.Length > BookingFieldLimits.CancellationReason)
        {
            ModelState.AddModelError(nameof(request.Reason), $"reason is required and cannot exceed {BookingFieldLimits.CancellationReason} characters.");
            return ValidationProblem(ModelState);
        }

        var staff = StaffCalendarWriteContext.For(HttpContext, propertyId)
            ?? throw new InvalidOperationException("A Staff cancellation ran without its Staff authorization filter.");

        var result = await store.CancelAsync(propertyId, reservationId, staff.StaffId, request.ExpectedVersion, reason, cancellationToken);
        return result.Status switch
        {
            ReservationStaffCancellationStatus.Cancelled or ReservationStaffCancellationStatus.Replayed => Ok(new AdminReservationCancelResponse(
                reservationId, "Cancelled", result.Outcome!.CancelledAtUtc, result.Outcome.Version, result.Status == ReservationStaffCancellationStatus.Replayed)),
            ReservationStaffCancellationStatus.NotFound => Problem(statusCode: StatusCodes.Status404NotFound, title: "Reservation not found", detail: result.Error),
            _ => Problem(statusCode: StatusCodes.Status409Conflict, title: "Cancellation conflict", detail: result.Error)
        };
    }
}
