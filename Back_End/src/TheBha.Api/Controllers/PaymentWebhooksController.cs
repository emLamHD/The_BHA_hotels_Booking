using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.Api.Controllers;

/// <summary>
/// BHA-CHECKOUT-001 webhook intake, S2 §4.6 item 1: <c>POST /api/v1/payments/webhooks/{provider}</c> hands the exact request bytes and the headers to the one registered <see cref="IPaymentGateway"/> of that provider, which authenticates them
/// BEFORE anything is written, and keeps one inbox row through <see cref="PaymentNotificationIntake"/> (unique <c>(Provider, ProviderEventId)</c>). A <c>200</c> is only ever sent once the row is committed or has been read back as committed.
/// <list type="bullet">
/// <item>A provider is on only while exactly one gateway with that name (ordinal) is registered: no gateway is registered at runtime, so every real host answers 404 here, before the body is read and before the database is touched.</item>
/// <item>The body is read with a hard cap (<see cref="MaxBodyBytes"/>): <c>413</c> over it, with or without a <c>Content-Length</c>; an empty body or a header name sent twice is <c>400</c>.</item>
/// <item>An unauthentic notification, or an authenticated one without a storable event id or reference, is one and the same sanitized <c>400</c>; nothing is written.</item>
/// <item>A new event and every replay (same bytes or not, same reference or not) are one and the same empty <c>200</c>: the sender is never told which, and the original row is never changed. A database failure or an unknown commit result is the sanitized <c>500</c>, so the sender retries and its retry is authenticated and de-duplicated again.</item>
/// </list>
/// Server to server: no session, no antiforgery token, no CORS. Not rate limited by address (the provider's address is shared); the limit by signature is still open (S2 §4.6, not in this slice). The body, the headers and the signature are never logged or answered.
/// </summary>
[ApiController]
[Route("api/v1/payments/webhooks")]
public sealed class PaymentWebhooksController(IEnumerable<IPaymentGateway> gateways, IPaymentProviderEventStore store, TimeProvider clock) : ControllerBase
{
    /// <summary>The most bytes of a notification that are read (64 KiB). One more is read to know that the body is over.</summary>
    public const int MaxBodyBytes = 65_536;

    [HttpPost("{provider}")]
    [AllowAnonymous]
    [IgnoreAntiforgeryToken]
    [DisableCors]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    public async Task<IActionResult> Receive(string provider, CancellationToken cancellationToken)
    {
        // Set as the response starts, so it also covers an answer of the exception handler.
        Response.OnStarting(() =>
        {
            Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });

        // One answer for "no such provider", "two gateways claim it" and "not a storable name": nothing is read or opened before it.
        if (provider.Length > PaymentFieldLimits.Provider ||
            gateways.Where(candidate => string.Equals(candidate.Provider, provider, StringComparison.Ordinal)).Take(2).ToList() is not [var gateway])
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "Payment provider not found", detail: "The payment provider was not found.");
        }

        // A value is one string per name (envelope), so a name sent twice is refused rather than one value being chosen, joined or dropped. A single value that holds a comma is passed as it is.
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in Request.Headers)
        {
            if (values.Count > 1)
            {
                return Invalid("Every header must be sent once.");
            }

            headers[name] = values.ToString();
        }

        if (Request.ContentLength > MaxBodyBytes)
        {
            return TooLarge();
        }

        // At most cap + 1 bytes are read, whatever the headers claim, so a body without a Content-Length cannot grow past the cap.
        var buffer = new byte[MaxBodyBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await Request.Body.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        if (length > MaxBodyBytes)
        {
            return TooLarge();
        }

        if (length == 0)
        {
            return Invalid("The request body must not be empty.");
        }

        var status = await new PaymentNotificationIntake(gateway, store, clock).ReceiveAsync(buffer.AsMemory(0, length), headers, cancellationToken);
        return status == PaymentNotificationIntakeStatus.Rejected
            ? Problem(statusCode: StatusCodes.Status400BadRequest, title: "Payment notification rejected", detail: "The notification was not accepted.")
            : Ok();
    }

    private ObjectResult Invalid(string detail) => Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid payment notification request", detail: detail);

    private ObjectResult TooLarge() => Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Payment notification too large", detail: "The request body is too large.");
}
