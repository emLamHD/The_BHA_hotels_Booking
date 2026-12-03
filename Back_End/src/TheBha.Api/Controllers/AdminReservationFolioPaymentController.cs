using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;

namespace TheBha.Api.Controllers;

/// <summary>The body: exactly <c>amount</c>, a string of decimal digits for a positive whole number of đồng that fits a 64-bit integer. An unknown member, a JSON number or any other shape is a 400, so no actor, time, currency, kind, reason or reference can be sent.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class StaffCashPaymentApiRequest
{
    [Required]
    [RegularExpression("^[1-9][0-9]*$")]
    public string? Amount { get; init; }
}

/// <summary>
/// BHA-CHECKOUT-001-PR13B: for the cash-payment route only, the two gates (<c>Booking:Folio:PropertyIds</c> and <c>Booking:Folio:CashPaymentPropertyIds</c>) and the reservation scope (active Property, a Direct VND Reservation of
/// this Property), as a resource filter so they answer 404 before the header and the body are read: a closed route or scope never answers 400. It runs after the Staff permission filter (order 10 against its 0), so a caller
/// without the right still gets 403, not 404.
/// </summary>
public sealed class FolioCashPaymentGateFilter(FolioPilot readGate, FolioCashPaymentPilot writeGate, IStaffCashPaymentStore store) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParse(context.RouteData.Values["propertyId"]?.ToString(), out var propertyId) ||
            !Guid.TryParse(context.RouteData.Values["reservationId"]?.ToString(), out var reservationId) ||
            !readGate.Allows(propertyId) || !writeGate.Allows(propertyId) ||
            !await store.InScopeAsync(propertyId, reservationId, context.HttpContext.RequestAborted))
        {
            context.Result = new NotFoundResult();
            return;
        }

        await next();
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR13B.C1: for the cash-payment action only, replaces every 400 validation body (the automatic one the model binder produces before the action runs, and the action's own) with one fixed public message,
/// so no parser, binder or CLR text (type names, JSON paths, positions) and none of the caller's input reaches the response. It rewrites the body only: the status, the headers and the OpenAPI type stay as they were.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class CashPaymentValidationProblemAttribute : ResultFilterAttribute
{
    public override void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult { Value: ValidationProblemDetails } result)
        {
            var fixedErrors = new ModelStateDictionary();
            fixedErrors.AddModelError("request", AdminReservationFolioPaymentController.InvalidRequestMessage);
            result.Value = context.HttpContext.RequestServices.GetRequiredService<ProblemDetailsFactory>()
                .CreateValidationProblemDetails(context.HttpContext, fixedErrors, StatusCodes.Status400BadRequest);
        }
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR13B: a Manager records cash that was received at the desk as one Payment of a Direct VND reservation's folio. Needs <see cref="StaffPermission.ReservationFolioPaymentRecord"/> at the route's Property
/// (Manager only; the read permission, FrontDesk and a global right are not enough), on the Staff write boundary (HTTPS, Staff cookie, one approved <c>Origin</c>, JSON). Order of answers: LocalGate 404 → 401 → 403 → 404
/// (a Property outside either gate, an inactive one, or a reservation that is missing, of another Property, Hold-sourced or not VND: all alike, decided by <see cref="FolioCashPaymentGateFilter"/>) → 400 (header or body) →
/// 409 (decided under the locks, after a replay is looked for). Every answer, errors included, is <c>Cache-Control: no-store</c>. The actor is the verified Staff session and the time is the server's.
/// </summary>
[ApiController]
[IgnoreAntiforgeryToken]
[Route("api/admin/v1/properties/{propertyId:guid}/reservations/{reservationId:guid}/folio/cash-payments")]
public sealed class AdminReservationFolioPaymentController(IStaffCashPaymentStore store) : ControllerBase
{
    private const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>The one public text of every 400 of this route: it says what to send and never what the parser or the binder saw.</summary>
    public const string InvalidRequestMessage = "Send exactly one Idempotency-Key header with a canonical UUID and a JSON body {\"amount\":\"<whole dong as decimal digits>\"} with no other member.";

    /// <remarks>
    /// <c>201</c> for a new Payment, <c>200</c> when the same Idempotency-Key, Staff member and amount had already been recorded (the original receipt; nothing written). A client that does not know whether its request
    /// arrived sends the SAME request with the SAME key again. <c>409</c>: the key was used for another amount or Staff member, the booking is cancelled or ended as a no-show, the folio has no recorded charge, nothing is due,
    /// or the amount is more than the balance due.
    /// </remarks>
    [HttpPost]
    [StaffCalendarPermission(StaffPermission.ReservationFolioPaymentRecord, typeof(WebsiteClosedInLocalGateFilter))]
    [ServiceFilter(typeof(FolioCashPaymentGateFilter), Order = 10)]
    [CashPaymentValidationProblem]
    [ProducesResponseType(typeof(StaffCashPaymentReceiptDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(StaffCashPaymentReceiptDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<StaffCashPaymentReceiptDto>> Record(
        Guid propertyId,
        Guid reservationId,
        // Declared so OpenAPI publishes the header as required; the value is judged below from Request.Headers (exactly one, a canonical non-empty UUID).
        [FromHeader(Name = IdempotencyHeader), Required] string? idempotencyKey,
        [FromBody] StaffCashPaymentApiRequest? body,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var headers = Request.Headers[IdempotencyHeader];
        if (headers.Count != 1 || !Guid.TryParseExact(headers[0], "D", out var key) || key == Guid.Empty)
        {
            ModelState.AddModelError(IdempotencyHeader, "Idempotency-Key must be exactly one canonical, non-empty UUID.");
            return ValidationProblem(ModelState);
        }

        if (!TryReadAmount(body?.Amount, out var amount))
        {
            ModelState.AddModelError(nameof(body.Amount), "amount must be a string of decimal digits for a positive whole number of dong that fits a 64-bit integer.");
            return ValidationProblem(ModelState);
        }

        var staff = StaffCalendarWriteContext.For(HttpContext, propertyId)
            ?? throw new InvalidOperationException("A cash payment ran without its Staff authorization filter.");
        var result = await store.RecordAsync(propertyId, reservationId, staff.StaffId, key, amount, cancellationToken);
        return result.Status switch
        {
            StaffCashPaymentStatus.Recorded => StatusCode(StatusCodes.Status201Created, result.Receipt),
            StaffCashPaymentStatus.Replayed => Ok(result.Receipt),
            StaffCashPaymentStatus.NotFound => NotFound(),
            _ => Problem(statusCode: StatusCodes.Status409Conflict, title: "Cash payment conflict", detail: result.Error)
        };
    }

    /// <summary>Strict and canonical: ASCII digits only, no sign, fraction, padding or leading zero, so "0" and "007" are refused too.</summary>
    private static bool TryReadAmount(string? text, out long amount)
    {
        amount = 0;
        return text is { Length: > 0 and <= 19 } && text[0] is >= '1' and <= '9' && text.All(char.IsAsciiDigit) &&
               long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out amount);
    }
}
