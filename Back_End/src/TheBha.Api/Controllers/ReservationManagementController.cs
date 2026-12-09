using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TheBha.Api.Bookings;
using TheBha.Application.Bookings;
using TheBha.Application.Customers;

namespace TheBha.Api.Controllers;

/// <summary>
/// BHA-CHECKOUT-001-PR06: guest reservation management. The exchange turns a single-use link secret into a 24-hour session cookie scoped to one reservation; the private read and the estimated-arrival update accept
/// that session OR the signed-in customer who exactly owns the reservation. Every response of this resource is <c>Cache-Control: no-store</c> (set by a middleware that also covers refusals made before an action runs).
/// </summary>
[ApiController]
[Route("api/v1/reservations/{reservationId:guid}/manage")]
public sealed class ReservationManagementController(
    IReservationManagementExchange exchange,
    IReservationManagement management,
    ICurrentCustomer currentCustomer,
    ReservationManagementCookie cookie,
    TimeProvider timeProvider) : ControllerBase
{
    [HttpPost("exchange")]
    [AllowAnonymous]
    [EnableRateLimiting(ReservationManagementRateLimitOptions.PolicyName)]
    [ProducesResponseType(typeof(ReservationManagementSessionApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ReservationManagementSessionApiResponse>> Exchange(
        Guid reservationId,
        ExchangeReservationManagementLinkApiRequest request,
        CancellationToken cancellationToken)
    {
        var result = await exchange.ExchangeAsync(reservationId, request.Token, cancellationToken);
        if (result.Status != ReservationManagementExchangeStatus.Exchanged)
        {
            // One answer for a malformed, unknown, expired, used or foreign link: nothing says which, or whether the reservation exists.
            return Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Invalid reservation management link",
                detail: "The link is invalid, expired or has already been used.");
        }

        var expiresAt = result.ExpiresAtUtc!.Value;
        Response.Cookies.Append(
            ReservationManagementCookie.Name,
            result.SessionSecret!,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = cookie.SameSite,
                Path = Request.PathBase + ReservationManagementCookie.PathFor(Request.Path),
                Expires = expiresAt,
                MaxAge = expiresAt - timeProvider.GetUtcNow(),
                IsEssential = true
            });
        return Ok(new ReservationManagementSessionApiResponse(reservationId, expiresAt));
    }

    [HttpGet]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ReservationManagementDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReservationManagementDto>> Get(Guid reservationId, CancellationToken cancellationToken)
    {
        if (InvalidCustomerSession())
        {
            return InvalidSession();
        }

        return Map(await management.GetAsync(reservationId, Request.Cookies[ReservationManagementCookie.Name], cancellationToken));
    }

    [HttpPost("estimated-arrival")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ReservationManagementDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ReservationManagementDto>> UpdateEstimatedArrival(
        Guid reservationId,
        UpdateEstimatedArrivalApiRequest request,
        CancellationToken cancellationToken)
    {
        if (InvalidCustomerSession())
        {
            return InvalidSession();
        }

        return Map(await management.UpdateEstimatedArrivalAsync(
            reservationId, Request.Cookies[ReservationManagementCookie.Name], request.ArrivalDate, request.ArrivalTime, cancellationToken));
    }

    /// <summary>
    /// PR12A: cancels the reservation for its guest or owner. No body and no other credential is read: only the management cookie (guest) or the signed-in account (owner). <c>204</c> both when this request cancelled it
    /// and when it was already cancelled (a replay). Same antiforgery and <c>no-store</c> as the rest of the resource, refusals included.
    /// </summary>
    [HttpPost("cancel")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Cancel(Guid reservationId, CancellationToken cancellationToken)
    {
        if (InvalidCustomerSession())
        {
            return InvalidSession();
        }

        var result = await management.CancelAsync(reservationId, Request.Cookies[ReservationManagementCookie.Name], cancellationToken);
        return result.Status switch
        {
            ReservationManagementStatus.Cancelled => NoContent(),
            ReservationManagementStatus.Unauthorized => Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Invalid reservation management session",
                detail: result.Error),
            ReservationManagementStatus.NotFound => Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Reservation not found",
                detail: result.Error),
            ReservationManagementStatus.OnlineSelfCancelUnavailable => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Online self-cancel unavailable",
                detail: result.Error),
            _ => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Reservation cannot be cancelled",
                detail: result.Error)
        };
    }

    /// <summary>
    /// PR12C: receives an early-check-in or after-hours-arrival request, stored Pending (received, not approved). Access, gate and order are those of the cancel; the body is <see cref="ArrivalRequestApiRequest"/> and nothing
    /// else is read. <c>201</c> for a new request, <c>200</c> for a replay of the same kind and time (the stored request, unchanged). Same antiforgery and <c>no-store</c> as the rest of the resource, refusals included.
    /// </summary>
    [HttpPost("arrival-requests")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ArrivalRequestDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ArrivalRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ArrivalRequestDto>> RequestArrival(Guid reservationId, ArrivalRequestApiRequest request, CancellationToken cancellationToken)
    {
        if (InvalidCustomerSession())
        {
            return InvalidSession();
        }

        var result = await management.RequestArrivalAsync(
            reservationId, Request.Cookies[ReservationManagementCookie.Name], request.Kind, request.ArrivalDate, request.ArrivalTime, cancellationToken);
        return result.Outcome switch
        {
            ArrivalRequestOutcome.Created => StatusCode(StatusCodes.Status201Created, result.Request),
            ArrivalRequestOutcome.Replayed => Ok(result.Request),
            ArrivalRequestOutcome.Unauthorized => Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Invalid reservation management session",
                detail: result.Error),
            ArrivalRequestOutcome.NotFound => Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Reservation not found",
                detail: result.Error),
            ArrivalRequestOutcome.Invalid => Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid arrival request",
                detail: result.Error),
            ArrivalRequestOutcome.Exists => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Arrival request already exists",
                detail: result.Error),
            ArrivalRequestOutcome.Unavailable => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Arrival requests unavailable",
                detail: result.Error),
            _ => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Arrival request not allowed",
                detail: result.Error)
        };
    }

    /// <summary>
    /// PR12G: reads the guest's own after-hours arrival request (stored by PR12C, decided by PR12E). Read-only; access, gate and principal are the intake's (the signed-in owner acts alone, or a live management session of
    /// this reservation; 401 for a guest without one, 404 for an account that does not own it, a booking outside <c>Booking:ReservationManagement:ArrivalRequests:PropertyIds</c> or an inactive Property). Only the
    /// cookies are read: no link secret, booking token, query or body. The approved no-show deadline is the one stored at the decision. No antiforgery token (a GET), and <c>no-store</c> like the rest of the resource.
    /// </summary>
    [HttpGet("arrival-requests/after-hours")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(AfterHoursRequestStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AfterHoursRequestStateDto>> GetAfterHoursRequest(Guid reservationId, CancellationToken cancellationToken)
    {
        if (InvalidCustomerSession())
        {
            return InvalidSession();
        }

        var result = await management.GetAfterHoursRequestAsync(reservationId, Request.Cookies[ReservationManagementCookie.Name], cancellationToken);
        return result.Status switch
        {
            ReservationManagementStatus.Found => Ok(result.State),
            ReservationManagementStatus.Unauthorized => Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Invalid reservation management session",
                detail: result.Error),
            _ => Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Reservation not found",
                detail: result.Error)
        };
    }

    // A session cookie that does not validate is refused, never quietly treated as a guest (the same rule as the other private reservation routes).
    private bool InvalidCustomerSession() => Request.Cookies.ContainsKey(".TheBha.Customer") && !currentCustomer.IsAuthenticated;

    private ActionResult InvalidSession() => Problem(
        statusCode: StatusCodes.Status401Unauthorized,
        title: "Invalid customer session",
        detail: "The supplied customer session is invalid.");

    private ActionResult<ReservationManagementDto> Map(ReservationManagementResult result) => result.Status switch
    {
        ReservationManagementStatus.Found or ReservationManagementStatus.Updated => Ok(result.Reservation),
        ReservationManagementStatus.Unauthorized => Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: "Invalid reservation management session",
            detail: result.Error),
        ReservationManagementStatus.NotFound => Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Reservation not found",
            detail: result.Error),
        ReservationManagementStatus.Conflict => Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Reservation arrival cannot be changed",
            detail: result.Error),
        _ => Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "Invalid estimated arrival",
            detail: result.Error)
    };
}
