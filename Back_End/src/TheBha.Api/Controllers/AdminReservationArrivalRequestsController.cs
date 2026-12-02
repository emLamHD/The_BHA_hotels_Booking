using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;

namespace TheBha.Api.Controllers;

/// <summary>
/// BHA-CHECKOUT-001-PR12D: the Staff queue of guest arrival requests (early check-in, after-hours arrival) that were received (<c>Pending</c> = received, not approved) and whose requested instant has not yet come. Needs
/// <see cref="StaffPermission.ReservationArrivalsRead"/> at the route's Property, checked before the query string is read (401 without a Staff session, 403 without the permission or with a membership of another
/// Property); the route does not exist in LocalGate mode, nor for a Property outside <c>Booking:ReservationManagement:ArrivalRequests:PropertyIds</c> (404), nor for an inactive Property (404, also before the query string is validated). Read only: no approval, decline, deadline or check-in change here.
/// The query string is parsed here, after the gate and the active-Property check, so a malformed cursor never answers 400 for a closed route.
/// <para>
/// BHA-CHECKOUT-001-PR12E adds <c>POST {requestId}/decision</c>: a Manager (<see cref="StaffPermission.ReservationArrivalRequestDecide"/>) approves or declines a Pending <c>AfterHoursArrival</c> request of a Direct booking. Order of answers:
/// 401 (no Staff session) → 403 (no permission here, FrontDesk included) → 404 (LocalGate, a Property outside the gate or inactive; decided by <see cref="ArrivalRequestDecisionGateFilter"/> before the body is bound) → 400 (body) →
/// 404 (no such request in this Property, an EarlyCheckIn request, a Hold-sourced booking: all alike, nothing disclosed) → 409 (a business conflict, only after the scope is proven). The body is <c>{"decision":"Approve"|"Decline"}</c>
/// and nothing else: the actor is the verified Staff session, the time and the no-show deadline are the server's.
/// </para>
/// </summary>
[ApiController]
[Route("api/admin/v1/properties/{propertyId:guid}/arrival-requests")]
public sealed class AdminReservationArrivalRequestsController(IStaffArrivalRequestQuery query, ArrivalRequestPilot pilot, IStaffArrivalRequestDecisionStore decisions) : ControllerBase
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

    /// <remarks>
    /// <c>200</c> both when this call recorded the decision and when the request was already decided the same way (<c>replayed</c>: nothing written, the original time and deadline). <c>409</c>: decided the other way, the requested
    /// time has come, the booking was cancelled, ended as a no-show or checked in, or the stay and the Property's zone no longer give a safe deadline. Approving moves the booking's no-show deadline to the requested time when that is
    /// later than the one that applies; it never shortens it. Declining changes nothing but the request.
    /// </remarks>
    [HttpPost("{requestId:guid}/decision")]
    [IgnoreAntiforgeryToken]
    [StaffCalendarPermission(StaffPermission.ReservationArrivalRequestDecide, typeof(WebsiteClosedInLocalGateFilter))]
    [ServiceFilter(typeof(ArrivalRequestDecisionGateFilter), Order = 10)]
    [ProducesResponseType(typeof(StaffArrivalRequestDecisionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<StaffArrivalRequestDecisionDto>> Decide(Guid propertyId, Guid requestId, [FromBody] ArrivalRequestDecisionApiRequest? body, CancellationToken cancellationToken)
    {
        if (!ArrivalRequestDecisions.TryParse(body?.Decision, out var decision))
        {
            ModelState.AddModelError(nameof(body.Decision), "decision must be Approve or Decline.");
            return ValidationProblem(ModelState);
        }

        var staff = StaffCalendarWriteContext.For(HttpContext, propertyId)
            ?? throw new InvalidOperationException("An arrival request decision ran without its Staff authorization filter.");
        var result = await decisions.DecideAsync(propertyId, requestId, staff.StaffId, decision, cancellationToken);
        return result.Status switch
        {
            StaffArrivalRequestDecisionStatus.Decided or StaffArrivalRequestDecisionStatus.Replayed => Ok(result.Decision),
            StaffArrivalRequestDecisionStatus.NotFound => NotFound(),
            _ => Problem(statusCode: StatusCodes.Status409Conflict, title: "Arrival request decision conflict", detail: result.Error)
        };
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

/// <summary>The decision body: exactly <c>decision</c>, <c>Approve</c> or <c>Decline</c> (ordinal). An unknown member is a 400, so no actor, deadline, time, fee or reason can be sent.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArrivalRequestDecisionApiRequest(string? Decision);

/// <summary>
/// BHA-CHECKOUT-001-PR12E: for the decision route only, the gate (<c>Booking:ReservationManagement:ArrivalRequests:PropertyIds</c>) and the Property's active flag, as a resource filter so they answer 404 before model binding, the way
/// the read route does: a closed route never answers 400 for a malformed body. It runs after the Staff permission filter (order 10 against its 0), so a caller without the right still gets 403, not 404.
/// </summary>
public sealed class ArrivalRequestDecisionGateFilter(ArrivalRequestPilot pilot, IStaffArrivalRequestQuery query) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParse(context.RouteData.Values["propertyId"]?.ToString(), out var propertyId) || !pilot.Allows(propertyId) ||
            !await query.IsActivePropertyAsync(propertyId, context.HttpContext.RequestAborted))
        {
            context.Result = new NotFoundResult();
            return;
        }

        await next();
    }
}
