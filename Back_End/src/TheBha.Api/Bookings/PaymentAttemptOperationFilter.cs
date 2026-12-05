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
            ? "Validate a payment-attempt request and apply the online-payment gates (no attempt can be created yet)"
            : "Read one payment attempt (its owner only)";
        operation.Description = create
            ? "NOT YET ABLE TO CREATE AN ATTEMPT: this route validates the request and applies the gates, and then always refuses; it never holds stock, writes a row, calls a payment provider or replays. " +
              "The body is the booking request plus option Full (the whole total) or Deposit30 (30% of it, rounded up); expectedTotalAmount and expectedPayableAmount are the price the guest confirmed, whole đồng written as digit strings " +
              "(no sign, separator or leading zero; never a JSON number). Owner: a valid customer session owns the request and X-Payment-Attempt-Token must then be absent (400); a rejected session cookie is 401, never a guest. Without a session the guest " +
              "sends a client-generated token (32 random bytes, base64url without padding) with the Idempotency-Key (one lower-case UUID). Each header is sent once: a repeat is 400. " +
              "Gates, in this order: Booking:AcceptingNewReservations off is 503 booking.closed; a Property outside Booking:OnlinePayment:PropertyIds (default: none) is 409 payment.online-unavailable; a request that passes both is 503 " +
              "payment.provider-unavailable because no payment session can be created. The antiforgery cookie and request token come from GET /api/v1/auth/csrf. Requests are rate limited per client address (429 payment.rate-limited, before " +
              "anything else). Every answer is Cache-Control: no-store."
            : "Reads an attempt for the customer session that owns it, or for the guest whose X-Payment-Attempt-Token created it (within 24 hours). Nothing about the attempt is revealed to anyone else: a missing id, a wrong or missing " +
              "credential, another owner and an expired guest window are the same 404 payment.attempt-not-found. Read only: it never creates, extends or expires anything. checkoutUrl is null: no payment session exists yet. Every answer is Cache-Control: no-store.";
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
            Describe(operation, "400", "validation.* (field rules, option, amounts, headers sent twice, token with a session), validation.body-invalid (unreadable body or unknown member).");
            Describe(operation, "401", "auth.session-invalid or payment.credential-invalid (no session and no usable token).");
            Describe(operation, "409", "payment.online-unavailable: the Property is not in Booking:OnlinePayment:PropertyIds.");
            Describe(operation, "429", "payment.rate-limited: too many requests from this address; nothing was done.");
            Describe(operation, "503", "booking.closed (new reservations are off) or payment.provider-unavailable (no payment session can be created yet); nothing was held.");
        }
        else
        {
            Describe(operation, "200", "The attempt. checkoutUrl is null until a payment session exists.");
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
