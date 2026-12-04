namespace TheBha.Application.Payments;

/// <summary>
/// The port between online payment and one payment provider (BHA-CHECKOUT-001-PR14, S2 §3.1). An interface only: there is no adapter, no fake, no registration and no network call in this slice, and the provider is still an open
/// Owner decision (D9). Every method maps to a capability the design needs of whatever provider is chosen, so a provider that lacks one cannot be adopted silently:
/// hosted payment page and merchant reference (C1, C3), signed server-to-server notification (C4), server-side lookup (C5, and C8 for money found late). Refunds (C6) are left out until D8 and the slice that executes them.
/// Nothing here may be called while a database lock is held (S2 §4.5).
/// </summary>
public interface IPaymentGateway
{
    /// <summary>The provider's stable name, as stored in <c>Provider</c>.</summary>
    string Provider { get; }

    /// <summary>Opens a hosted payment session for one attempt. The merchant reference is the attempt's own <see cref="CreatePaymentSession.ProviderReference"/>, so asking again for the same attempt must not collect twice.</summary>
    Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken);

    /// <summary>
    /// Authenticates a notification from its raw body and headers (a provider may sign in a header or inside the body, so the adapter, not the caller, decides) and reads the ids out of it.
    /// A notification is only a prompt to look: what to believe comes from <see cref="QueryByReferenceAsync"/>.
    /// </summary>
    GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope);

    /// <summary>What the provider itself says about one merchant reference now. The source of truth for amount, currency, merchant and state; a notification never is.</summary>
    Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken);
}

/// <summary>What is needed to open a session. The amount is whole đồng that the server decided; no card or guest-chosen number reaches here.</summary>
public sealed record CreatePaymentSession(Guid AttemptId, string ProviderReference, long AmountVnd, DateTimeOffset ExpiresAtUtc);

/// <summary>The provider's answer: its own id of the session and the page to send the guest to.</summary>
public sealed record PaymentSessionCreated(string ProviderSessionRef, string CheckoutUrl);

/// <summary>An HTTP notification as received: the exact bytes (a signature is over them) and the header values by name.</summary>
public sealed record GatewayNotificationEnvelope(ReadOnlyMemory<byte> RawBody, IReadOnlyDictionary<string, string> Headers);

/// <summary>The outcome of authenticating a notification. When <see cref="SignatureValid"/> is false the other members are null and must not be trusted.</summary>
public sealed record GatewayNotification(bool SignatureValid, string? ProviderEventId, string? ProviderReference, string? ProviderTransactionId);

public enum GatewayChargeState
{
    Pending,
    Paid,
    Failed,
    Cancelled
}

/// <summary>One collected (or attempted) amount as the provider reports it.</summary>
public sealed record GatewayCharge(string ProviderTransactionId, GatewayChargeState State, long AmountVnd, string CurrencyCode, string MerchantId);

/// <summary>
/// The provider's view of a merchant reference. <see cref="Charges"/> lists the transactions when the provider can; a provider that can only report a total gives <see cref="PaidTotalVnd"/> alone,
/// which is evidence that more was collected than is known but names no transaction (S2 §4.6 item 7).
/// </summary>
public sealed record GatewayReferenceStatus(string ProviderReference, IReadOnlyList<GatewayCharge> Charges, long? PaidTotalVnd);
