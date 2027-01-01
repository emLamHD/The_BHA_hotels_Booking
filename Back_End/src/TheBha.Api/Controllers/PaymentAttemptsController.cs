using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TheBha.Api.Bookings;
using TheBha.Application.Customers;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.Api.Controllers;

/// <summary>BHA-CHECKOUT-001-PR15C: the two public routes of an online-payment attempt. See <see cref="PaymentAttemptOperationFilter"/> for the published contract.</summary>
[ApiController]
[PaymentAttemptRoute]
[Route("api/v1/payment-attempts")]
public sealed class PaymentAttemptsController(
    IPaymentAttemptCreation creation,
    IPaymentAttemptRead read,
    ICurrentCustomer currentCustomer,
    ILogger<PaymentAttemptsController> logger) : ControllerBase
{
    [HttpPost]
    [AllowAnonymous]
    [EnableCors(PaymentAttemptRoutes.CreateCorsPolicy)]
    [EnableRateLimiting(PaymentAttemptRateLimitOptions.PolicyName)]
    [ProducesResponseType(typeof(PaymentAttemptDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(PaymentAttemptDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ObjectResult> Create(CreatePaymentAttemptApiRequest request, CancellationToken cancellationToken)
    {
        // A session cookie that does not validate is refused, never quietly treated as a guest.
        if (InvalidSession())
        {
            return SessionProblem();
        }

        // [FromHeader] would silently take the first of several values, so both credentials are read raw and a repeat is refused.
        if (!TryHeader(PaymentAttemptRoutes.IdempotencyHeader, out var key))
        {
            return Invalid($"{PaymentAttemptRoutes.IdempotencyHeader} must be sent exactly once.");
        }

        if (!TryHeader(PaymentAttemptRoutes.TokenHeader, out var token))
        {
            return Invalid($"{PaymentAttemptRoutes.TokenHeader} must be sent exactly once.");
        }

        // Exact names only: Enum.TryParse would also take "1" and "Full, Deposit30".
        PaymentOption option;
        switch (request.Option)
        {
            case nameof(PaymentOption.Full): option = PaymentOption.Full; break;
            case nameof(PaymentOption.Deposit30): option = PaymentOption.Deposit30; break;
            default: return Invalid("option must be Full or Deposit30.");
        }

        if (!TryAmount(request.ExpectedTotalAmount, out var total) || !TryAmount(request.ExpectedPayableAmount, out var payable))
        {
            return Invalid("expected amounts must be whole đồng written as digits, without a sign, separator or leading zero.");
        }

        var result = await creation.CreateAsync(
            key,
            token,
            new PaymentAttemptRequest(
                request.PropertyId, request.RoomTypeId, request.RatePlanId, request.CheckIn, request.CheckOut, request.Adults, request.Children, request.Rooms,
                request.FullName, request.Email, request.Phone, option, total, payable),
            cancellationToken,
            // The socket address as the forwarded-headers middleware left it (it only rewrites it for a configured proxy); no header, query or body is read for it.
            HttpContext.Connection.RemoteIpAddress);
        if (!currentCustomer.IsAuthenticated && result.Status is PaymentAttemptCreationStatus.Created or PaymentAttemptCreationStatus.Replayed)
        {
            await PaymentAttemptGuestReadCookie.IssueAsync(HttpContext, result.Attempt!);
        }

        // Every status has one answer, chosen from the status (and, for a conflict, from the reason the store reported as a value) with a fixed public detail: nothing is classified from a message.
        switch (result.Status)
        {
            case PaymentAttemptCreationStatus.Created:
                // A relative path: the Host header is the client's and is never echoed into a Location.
                return new CreatedResult($"{PaymentAttemptRoutes.PathPrefix}/{result.Attempt!.AttemptId:D}", ToDto(result.Attempt, result.CheckoutUrl));
            case PaymentAttemptCreationStatus.Replayed:
                return Ok(ToDto(result.Attempt!, result.CheckoutUrl));
            case PaymentAttemptCreationStatus.PriceChanged:
                {
                    // The price the server just computed, so the guest can confirm it again; nothing else about the quote.
                    var problem = ProblemDetailsFactory.CreateProblemDetails(
                        HttpContext, StatusCodes.Status409Conflict, "Payment price changed", detail: "The price changed since it was shown. Confirm the new price and try again.");
                    problem.Extensions["totalAmount"] = Money(result.Amounts!.Value.TotalAmount);
                    problem.Extensions["payableAmount"] = Money(result.Amounts.Value.PayableAmount);
                    problem.Extensions["currencyCode"] = result.Quote!.CurrencyCode;
                    return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
                }

            case PaymentAttemptCreationStatus.SessionUnavailable:
                logger.LogWarning("A payment session could not be opened; the attempt is kept so the same request can be sent again.");
                return Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable, title: "Payment session unavailable",
                    detail: "The payment session is not available right now. Send the same request again with the same Idempotency-Key, body and credential.");
            default:
                return Refusal(result);
        }
    }

    private ObjectResult Refusal(PaymentAttemptCreationResult result) => result.Status switch
    {
        PaymentAttemptCreationStatus.Invalid => Invalid(result.Error),
        PaymentAttemptCreationStatus.Unauthorized => SessionProblem(),
        PaymentAttemptCreationStatus.CredentialInvalid => Problem(
            statusCode: StatusCodes.Status401Unauthorized, title: "Invalid payment attempt credential", detail: result.Error),
        PaymentAttemptCreationStatus.NotFound => Problem(
            statusCode: StatusCodes.Status404NotFound, title: "Booking selection not found", detail: "The selected property, room type or rate plan was not found."),
        PaymentAttemptCreationStatus.AttemptNotFound => NotFoundProblem(),
        PaymentAttemptCreationStatus.Conflict => result.ConflictReason switch
        {
            PaymentAttemptConflictReason.RoomsUnavailable => Conflict("Payment rooms unavailable", "The selected rooms are no longer available for the complete stay."),
            PaymentAttemptConflictReason.PricingUnavailable => Conflict("Payment pricing unavailable", "Current pricing is unavailable for one or more stay dates."),
            PaymentAttemptConflictReason.PricingOutOfRange => Conflict("Payment pricing out of range", "Current pricing exceeds the supported amount range."),
            _ => Conflict("Payment offer not bookable", "The current offer cannot be held.")
        },
        PaymentAttemptCreationStatus.IdempotencyConflict => Conflict("Payment idempotency conflict", "The Idempotency-Key was already used for a different payment request."),
        PaymentAttemptCreationStatus.AmountUnsupported => Conflict("Payment amount unsupported", "The current price cannot be charged online."),
        PaymentAttemptCreationStatus.AttemptExpired => Conflict("Payment attempt expired", "The payment attempt has expired."),
        PaymentAttemptCreationStatus.PropertyNotAllowed => Problem(
            statusCode: StatusCodes.Status409Conflict, title: "Online payment unavailable", detail: result.Error),
        PaymentAttemptCreationStatus.NotAccepting => Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable, title: "Booking closed", detail: result.Error),
        PaymentAttemptCreationStatus.ProviderUnavailable => Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable, title: "Payment provider unavailable", detail: "No payment provider is available."),
        PaymentAttemptCreationStatus.QuotaExceeded => Problem(
            statusCode: StatusCodes.Status429TooManyRequests, title: "Payment quota exceeded", detail: "Too many payment attempts are holding rooms for this e-mail address."),
        // A status this route has no answer for is a defect: it surfaces as the sanitized 500, never as an invented answer.
        _ => throw new InvalidOperationException($"No answer is defined for {result.Status}.")
    };

    private ObjectResult Conflict(string title, string detail) => Problem(statusCode: StatusCodes.Status409Conflict, title: title, detail: detail);

    [HttpGet("{attemptId}")]
    [AllowAnonymous]
    [EnableCors(PaymentAttemptRoutes.ReadCorsPolicy)]
    [ProducesResponseType(typeof(PaymentAttemptReadDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PaymentAttemptReadDto>> Get(string attemptId, CancellationToken cancellationToken)
    {
        if (InvalidSession())
        {
            return SessionProblem();
        }

        if (!TryHeader(PaymentAttemptRoutes.TokenHeader, out var token))
        {
            return Invalid($"{PaymentAttemptRoutes.TokenHeader} must be sent exactly once.");
        }

        // An id that is not a GUID is the same answer as one that does not exist, so the id space cannot be probed by shape.
        if (!Guid.TryParseExact(attemptId, "D", out var id))
        {
            return NotFoundProblem();
        }

        // The read cookie counts only for a guest who sent no token header at all: a wrong or empty one never falls back to it.
        var bound = !currentCustomer.IsAuthenticated && Request.Headers[PaymentAttemptRoutes.TokenHeader].Count == 0
            ? PaymentAttemptGuestReadCookie.ReadFor(HttpContext, attemptId)
            : null;
        var result = await (bound ?? read).GetAsync(id, token, cancellationToken);
        return result.Status == PaymentAttemptReadStatus.Found ? Ok(ToReadDto(result)) : NotFoundProblem();
    }

    private bool InvalidSession() => Request.Cookies.ContainsKey(".TheBha.Customer") && !currentCustomer.IsAuthenticated;

    private ObjectResult SessionProblem() => Problem(
        statusCode: StatusCodes.Status401Unauthorized, title: "Invalid customer session", detail: "The supplied customer session is invalid.");

    private ObjectResult NotFoundProblem() => Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Payment attempt not found", detail: "The payment attempt was not found.");

    private ObjectResult Invalid(string? detail) => Problem(
        statusCode: StatusCodes.Status400BadRequest, title: "Invalid payment attempt request", detail: detail);

    private bool TryHeader(string name, out string? value)
    {
        var values = Request.Headers[name];
        value = values.Count == 1 ? values[0] : null;
        return values.Count <= 1 && value?.Contains(',') != true;
    }

    private static bool TryAmount(string? text, out long amount)
    {
        amount = 0;
        return text is { Length: > 0 and <= 16 } && text[0] != '0' && text.All(char.IsAsciiDigit) &&
               long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out amount);
    }

    private static string Money(long amount) => amount.ToString(CultureInfo.InvariantCulture);

    private static PaymentAttemptDto ToDto(PaymentAttemptView view, string? checkoutUrl) =>
        new(view.AttemptId, view.Status.ToString(), view.CurrencyCode, Money(view.TotalAmount), Money(view.PayableAmount), view.ExpiresAtUtc, checkoutUrl);

    private static PaymentAttemptReadDto ToReadDto(PaymentAttemptReadResult result)
    {
        var dto = ToDto(result.Attempt!, result.CheckoutUrl);
        return new(dto.AttemptId, dto.Status, dto.CurrencyCode, dto.TotalAmount, dto.PayableAmount, dto.ExpiresAtUtc, dto.CheckoutUrl, result.ServerTimeUtc!.Value);
    }
}
