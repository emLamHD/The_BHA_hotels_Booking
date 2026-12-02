using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;

namespace TheBha.Api.Controllers;

/// <summary>
/// BHA-CHECKOUT-001-PR12D: the Staff queue of guest arrival requests (early check-in, after-hours arrival) that were received (<c>Pending</c> = received, not approved) and whose requested instant has not yet come. Needs
/// <see cref="StaffPermission.ReservationArrivalsRead"/> at the route's Property, checked before the query string is read (401 without a Staff session, 403 without the permission or with a membership of another
/// Property); the route does not exist in LocalGate mode, nor for a Property outside <c>Booking:ReservationManagement:ArrivalRequests:PropertyIds</c> (404), nor for an inactive Property (404, also before the query string is validated). Read only: no approval, decline, deadline or check-in change here.
/// The query string is parsed here, after the gate and the active-Property check, so a malformed cursor never answers 400 for a closed route.
/// </summary>
[ApiController]
[Route("api/admin/v1/properties/{propertyId:guid}/arrival-requests")]
public sealed class AdminReservationArrivalRequestsController(IStaffArrivalRequestQuery query, ArrivalRequestPilot pilot) : ControllerBase
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;
    // An offset is mandatory: "K" would also accept none and then read the string in the server's own zone, so Z and ±hh:mm are spelled out. AssumeUniversal only gives the literal Z its meaning.
    private static readonly string[] CursorTimeFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];

    [HttpGet]
    [StaffCalendarPermission(StaffPermission.ReservationArrivalsRead, typeof(WebsiteClosedInLocalGateFilter))]
    [ProducesResponseType(typeof(StaffArrivalRequestsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<StaffArrivalRequestsDto>> Get(
        Guid propertyId,
        // Declared only so OpenAPI publishes them: they are strings so binding can never fail (an early 400 before the gate), and TryReadPaging re-reads Request.Query to see empty and repeated values.
        [FromQuery] string? limit,
        [FromQuery] string? afterArrivalAtUtc,
        [FromQuery] string? afterRequestId,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!pilot.Allows(propertyId))
        {
            return NotFound();
        }

        // Before the paging is validated: a Property that is not active is a 404 whatever the query string says. This is the route's one read of the active flag; GetAsync does not repeat it.
        if (!await query.IsActivePropertyAsync(propertyId, cancellationToken))
        {
            return NotFound();
        }

        if (!TryReadPaging(out var pageSize, out var after))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid arrival request list",
                detail: $"limit must be a whole number from 1 to {MaxLimit}, and afterArrivalAtUtc and afterRequestId must be sent together, as a UTC instant and a GUID.");
        }

        return Ok(await query.GetAsync(propertyId, pageSize, after, cancellationToken));
    }

    /// <summary>Strict: one value each, no padding or other formats; the pair is both or neither. Unknown parameters are ignored.</summary>
    private bool TryReadPaging(out int limit, out StaffArrivalRequestCursorDto? after)
    {
        limit = DefaultLimit;
        after = null;
        var values = Request.Query;
        if (values.TryGetValue("limit", out var rawLimit) &&
            !(rawLimit.Count == 1 && int.TryParse(rawLimit[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit) && limit is >= 1 and <= MaxLimit))
        {
            return false;
        }

        var hasAt = values.TryGetValue("afterArrivalAtUtc", out var rawAt);
        var hasId = values.TryGetValue("afterRequestId", out var rawId);
        if (hasAt != hasId)
        {
            return false;
        }

        if (!hasAt)
        {
            return true;
        }

        if (rawAt.Count != 1 || rawId.Count != 1 ||
            !DateTimeOffset.TryParseExact(rawAt[0], CursorTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) || at.Offset != TimeSpan.Zero ||
            !Guid.TryParseExact(rawId[0], "D", out var id))
        {
            return false;
        }

        after = new StaffArrivalRequestCursorDto(at, id);
        return true;
    }
}
