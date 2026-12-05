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
    ICurrentCustomer currentCustomer) : ControllerBase
{
    [HttpPost]
    [AllowAnonymous]
    [EnableCors(PaymentAttemptRoutes.CreateCorsPolicy)]
    [EnableRateLimiting(PaymentAttemptRateLimitOptions.PolicyName)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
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
            cancellationToken);
        // PR15C1 reaches only these outcomes (the gate store creates nothing); any other one fails closed as "no provider" rather than inventing an answer.
        return result.Status switch
        {
            PaymentAttemptCreationStatus.Invalid => Invalid(result.Error),
            PaymentAttemptCreationStatus.Unauthorized => SessionProblem(),
            PaymentAttemptCreationStatus.CredentialInvalid => Problem(
                statusCode: StatusCodes.Status401Unauthorized, title: "Invalid payment attempt credential", detail: result.Error),
            PaymentAttemptCreationStatus.PropertyNotAllowed => Problem(
                statusCode: StatusCodes.Status409Conflict, title: "Online payment unavailable", detail: result.Error),
            PaymentAttemptCreationStatus.NotAccepting => Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable, title: "Booking closed", detail: result.Error),
            _ => Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable, title: "Payment provider unavailable", detail: "No payment provider is available.")
        };
    }

    [HttpGet("{attemptId}")]
    [AllowAnonymous]
    [EnableCors(PaymentAttemptRoutes.ReadCorsPolicy)]
    [ProducesResponseType(typeof(PaymentAttemptDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PaymentAttemptDto>> Get(string attemptId, CancellationToken cancellationToken)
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

        var result = await read.GetAsync(id, token, cancellationToken);
        return result.Status == PaymentAttemptReadStatus.Found ? Ok(ToDto(result.Attempt!)) : NotFoundProblem();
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

    private static PaymentAttemptDto ToDto(PaymentAttemptView view) =>
        new(view.AttemptId, view.Status.ToString(), view.CurrencyCode, Money(view.TotalAmount), Money(view.PayableAmount), view.ExpiresAtUtc, null);
}
