using System.Text.Json.Serialization;

namespace TheBha.Api.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR15C1: the body of <c>POST /api/v1/payment-attempts</c>. The two amounts are the price the guest confirmed, written as whole-đồng digit strings (never a JSON number, so no rounding can happen in transit); the
/// server reproduces both and never charges a number it was only told. A member this type does not define is refused, so nothing in the body can carry a credential or a provider field.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreatePaymentAttemptApiRequest(
    Guid PropertyId,
    Guid RoomTypeId,
    Guid RatePlanId,
    DateOnly CheckIn,
    DateOnly CheckOut,
    int Adults,
    int Children,
    int Rooms,
    string? FullName,
    string? Email,
    string? Phone,
    string? Option,
    string? ExpectedTotalAmount,
    string? ExpectedPayableAmount);

/// <summary>What the guest sees of an attempt: no Hold id, provider, provider reference, token or hash. Money is a string of whole đồng. <c>checkoutUrl</c> is the payment page only while the attempt is AwaitingPayment and unexpired, otherwise null.</summary>
public sealed record PaymentAttemptDto(
    Guid AttemptId,
    string Status,
    string CurrencyCode,
    string TotalAmount,
    string PayableAmount,
    DateTimeOffset ExpiresAtUtc,
    string? CheckoutUrl);

/// <summary>The body of the GET alone: <see cref="PaymentAttemptDto"/> plus the server's instant for this read, the one that judged <c>checkoutUrl</c>'s expiry, so a browser never needs its own clock for that. The POST body stays <see cref="PaymentAttemptDto"/>.</summary>
public sealed record PaymentAttemptReadDto(
    Guid AttemptId,
    string Status,
    string CurrencyCode,
    string TotalAmount,
    string PayableAmount,
    DateTimeOffset ExpiresAtUtc,
    string? CheckoutUrl,
    DateTimeOffset ServerTimeUtc);

/// <summary>The limit on <c>POST /api/v1/payment-attempts</c>, per client address the trusted-proxy settings resolve. Bound from <c>Booking:OnlinePayment:RateLimiting</c>; the GET is not limited.</summary>
public sealed class PaymentAttemptRateLimitOptions
{
    public const string SectionName = "Booking:OnlinePayment:RateLimiting";
    public const string PolicyName = "payment-attempt-create";
    public int PermitLimit { get; init; } = 10;
    public int WindowSeconds { get; init; } = 60;
}

/// <summary>The path, CORS policy and headers of the two attempt routes, in one place for the middleware, the policy and the contract.</summary>
public static class PaymentAttemptRoutes
{
    public const string PathPrefix = "/api/v1/payment-attempts";
    public const string CreateCorsPolicy = "payment-attempt-create";
    public const string ReadCorsPolicy = "payment-attempt-read";
    public const string TokenHeader = "X-Payment-Attempt-Token";
    public const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>
    /// The one method a browser may ask for on each path: POST on the create path, GET on the read path (<c>/{id}</c>, one segment). Anything else on these paths gets no CORS grant: without this the shared Customer policy, which
    /// allows any requested method, would answer a preflight for a method or path pairing the routes do not have (a browser would then believe the call is permitted).
    /// </summary>
    public static bool AllowsPreflight(PathString path, string? requestedMethod)
    {
        if (!path.StartsWithSegments(PathPrefix, StringComparison.OrdinalIgnoreCase, out var rest))
        {
            return true;
        }

        var tail = rest.Value ?? string.Empty;
        var expected = tail.Length == 0 ? HttpMethods.Post : tail.Length > 1 && tail.IndexOf('/', 1) < 0 ? HttpMethods.Get : null;
        return expected is not null && string.Equals(expected, requestedMethod, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Marks the attempt routes, so a body the framework could not read is answered without the framework's CLR type text.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class PaymentAttemptRouteAttribute : Attribute;
