namespace TheBha.Application.Payments;

/// <summary>
/// BHA-CHECKOUT-001-PR15C1: the store behind <c>POST /api/v1/payment-attempts</c> until the session step exists (PR15C2). <see cref="PaymentAttemptCreation"/> still validates the request, the key and the owner exactly as the core does; then
/// this decides only whether a new attempt could be taken, and never takes one: no lock, no transaction, no Hold, no row, no gateway, no replay. A request that passes the gates is refused as 503 because nothing can create a payment session yet.
/// </summary>
public sealed class PaymentAttemptIntakeGate(OnlinePaymentPolicy policy) : IPaymentAttemptStore
{
    public Task<PaymentAttemptCreationResult> CreateAsync(PreparedPaymentAttempt request, CancellationToken cancellationToken) =>
        Task.FromResult(
            !policy.AcceptingNewReservations
                ? PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.NotAccepting, "New reservations are not being accepted right now.")
                : !policy.AllowedPropertyIds.Contains(request.Request.PropertyId)
                    ? PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.PropertyNotAllowed, "Online payment is not available for this property.")
                    : PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.ProviderUnavailable, "No payment provider is available."));

    public Task<PaymentAttemptReadResult> ReadAsync(Guid attemptId, Guid? customerAccountId, string? guestAccessTokenHash, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The intake gate creates nothing and reads nothing.");
}
