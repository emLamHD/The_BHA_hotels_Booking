using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;
using TheBha.Api.Controllers;

namespace TheBha.Api.Bookings;

/// <summary>BHA-CHECKOUT-001-PR15C: the published contract of <c>POST</c> and <c>GET /api/v1/payment-attempts</c>, with the headers (read raw, so declared here) and every refusal.</summary>
public sealed class PaymentAttemptOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.MethodInfo.DeclaringType != typeof(PaymentAttemptsController))
        {
            return;
        }

        var create = context.MethodInfo.Name == nameof(PaymentAttemptsController.Create);
        operation.Summary = create
            ? "Create a payment attempt and its payment session, or recover the one this key already made"
            : "Read one payment attempt (its owner only)";
        operation.Description = create
            ? "Holds the rooms for 15 minutes and opens a hosted payment session for them. The body is the booking request plus option Full (the whole total) or Deposit30 (30% of it, rounded up); expectedTotalAmount and " +
              "expectedPayableAmount are the price the guest confirmed, whole đồng written as digit strings (no sign, separator or leading zero; never a JSON number), and the server never charges a number it was only told. " +
              "Owner: a valid customer session owns the request and X-Payment-Attempt-Token must then be absent (400); a rejected session cookie is 401, never a guest. Without a session the guest sends a client-generated token " +
              "(32 random bytes, base64url without padding) with the Idempotency-Key (one lower-case UUID). Each header is sent once: a repeat is 400. The antiforgery cookie and request token come from GET /api/v1/auth/csrf. " +
              "Requests are rate limited per client address (429 payment.rate-limited, before anything else). " +
              "201 (Location: the relative path of the attempt) only when this request created the attempt and its payment session is usable; checkoutUrl is then the page to send the guest to. " +
              "Sending the same Idempotency-Key, body and credential again is a replay answered 200 with the same attempt and link, whether the first answer was lost or was a 503, and also after new attempts have been closed; " +
              "a different body under the same key is 409 payment.idempotency-conflict. A replay of an attempt that is Confirmed, NeedsReview, Cancelled or Failed is 200 with checkoutUrl null. " +
              "A new attempt passes, in this order: Booking:AcceptingNewReservations off is 503 booking.closed; a Property outside Booking:OnlinePayment:PropertyIds (default: none) is 409 payment.online-unavailable; no payment provider " +
              "is 503 payment.provider-unavailable (nothing is held or written). If the payment session cannot be opened or shown (a gateway timeout or temporary error, a link the server refuses) the attempt and its hold are kept and the answer is " +
              "503 payment.session-unavailable: send the same key, body and credential again; no time to retry is promised. An attempt at or after its expiry is 409 payment.attempt-expired and is never reopened or extended. Every answer is Cache-Control: no-store."
            : "Reads an attempt for the customer session that owns it, or for the guest whose X-Payment-Attempt-Token created it (within 24 hours). Nothing about the attempt is revealed to anyone else: a missing id, a wrong or missing " +
              "credential, another owner and an expired guest window are the same 404 payment.attempt-not-found. Read only: it never creates, extends or expires anything and never calls the payment provider. checkoutUrl is the payment " +
              "page only while the attempt is AwaitingPayment and has not expired; otherwise it is null (the status shown is the stored one). Every answer is Cache-Control: no-store.";
        operation.Parameters ??= [];
        foreach (var parameter in operation.Parameters.Where(parameter => parameter.In == ParameterLocation.Path && parameter.Name == "attemptId"))
        {
            parameter.Schema = new OpenApiSchema { Type = "string", Format = "uuid" };
        }

        if (create)
        {
            AddHeader(operation, PaymentAttemptRoutes.IdempotencyHeader, true, "One lower-case UUID. The raw value is never persisted.");
            AddHeader(operation, "X-CSRF-TOKEN", true, "Request token returned by GET /api/v1/auth/csrf.");
        }

        AddHeader(operation, PaymentAttemptRoutes.TokenHeader, false,
            "Guest ownership only (required without a customer session, refused with one): a client-generated token of 32 random bytes, base64url without padding, kept with the attempt. Only its hash is stored; it is never returned.");
        operation.Security =
        [
            new OpenApiSecurityRequirement(),
            new OpenApiSecurityRequirement
            {
                [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "CustomerCookie" } }] = []
            }
        ];

        if (create)
        {
            Describe(operation, "200", "Replay: the attempt this key already made (same attempt, same checkoutUrl while it can be paid, null once it is Confirmed, NeedsReview, Cancelled or Failed).");
            Describe(operation, "201", "The attempt this request created and its usable payment session. Location is the relative path of the attempt.");
            if (operation.Responses.TryGetValue("201", out var created))
            {
                created.Headers["Location"] = new OpenApiHeader
                {
                    Description = "The relative path of the attempt, /api/v1/payment-attempts/{attemptId}; never built from the Host header.",
                    Schema = new OpenApiSchema { Type = "string" }
                };
            }

            Describe(operation, "400", "validation.* (field rules, option, amounts, headers sent twice, token with a session), validation.body-invalid (unreadable body or unknown member).");
            Describe(operation, "401", "auth.session-invalid or payment.credential-invalid (no session and no usable token).");
            Describe(operation, "404", "booking.selection-not-found (property, room type or rate plan not found or inactive) or payment.attempt-not-found (a guest replay after the 24-hour window).");
            Describe(operation, "409", "payment.online-unavailable, payment.attempt-expired, payment.idempotency-conflict, payment.price-changed (also totalAmount, payableAmount as digit strings and currencyCode: the price to confirm), " +
                                       "payment.rooms-unavailable, payment.pricing-unavailable, payment.pricing-out-of-range, payment.amount-unsupported, payment.offer-not-bookable.");
            Describe(operation, "429", "payment.rate-limited (too many requests from this address; nothing was done) or payment.quota-exceeded (too many attempts holding rooms for this e-mail address).");
            Describe(operation, "503", "booking.closed, payment.provider-unavailable (nothing was held) or payment.session-unavailable (the attempt is kept: send the same key, body and credential again).");
        }
        else
        {
            Describe(operation, "200", "The attempt. checkoutUrl is the payment page only while it is AwaitingPayment and unexpired; otherwise null.");
            Describe(operation, "400", "validation.attempt-token-invalid: the token header was sent twice.");
            Describe(operation, "401", "auth.session-invalid: the session cookie is not valid.");
            Describe(operation, "404", "payment.attempt-not-found: unknown, not yours, wrong or missing credential, or the guest window has passed.");
        }
    }

    private static void AddHeader(OpenApiOperation operation, string name, bool required, string description)
    {
        var header = operation.Parameters.SingleOrDefault(parameter => parameter.In == ParameterLocation.Header && string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase));
        if (header is null)
        {
            header = new OpenApiParameter { Name = name, In = ParameterLocation.Header, Schema = new OpenApiSchema { Type = "string" } };
            operation.Parameters.Add(header);
        }

        header.Required = required;
        header.Description = description;
    }

    private static void Describe(OpenApiOperation operation, string status, string description)
    {
        if (operation.Responses.TryGetValue(status, out var response))
        {
            response.Description = description;
        }
    }
}
