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

/// <summary>
/// BHA-CHECKOUT-001-PR15C2: what a provider adapter must add before the attempt route can hand out a payment link. Nothing registers one at runtime (no adapter exists, and the provider is still an open Owner decision); only a test host registers a fake.
/// The adapter commits that <see cref="IPaymentGateway.CreateSessionAsync"/> is idempotent for one <see cref="CreatePaymentSession.ProviderReference"/> and the same parameters, also when two requests arrive at once or an answer was lost:
/// it returns the one session it already made and never opens or collects a second. A failure it cannot call final (timeout, temporary error, unknown outcome) is <see cref="PaymentGatewayUnavailableException"/>.
/// </summary>
public interface IPaymentCheckoutGateway : IPaymentGateway
{
    /// <summary>The one HTTPS origin (scheme, host, effective port; no user information, path, query or fragment) every checkout link of this provider lives on. Fixed by the adapter, never taken from a request.</summary>
    string CheckoutOrigin { get; }

    /// <summary>The checkout link of one session. Pure: no I/O, no clock, the same answer for the same reference. Not used by a gateway that <see cref="StoresCheckoutUrl"/>.</summary>
    string BuildCheckoutUrl(string providerSessionRef);

    /// <summary>
    /// BHA-CHECKOUT-001-PR17A4: how this provider's link is issued, declared by the adapter and never inferred from stored data or from the provider's name. False (the default, and every adapter written before this) means the link is rebuilt from the stored session
    /// reference by <see cref="BuildCheckoutUrl"/> and must equal the link the gateway returned. True means the link is signed, cannot be rebuilt, and is stored whole: <see cref="PaymentSessionCreated.TransactionDate"/> must come with it, both are kept as received and the
    /// stored copy is what a guest is sent to. <see cref="BuildCheckoutUrl"/> is never called for such a gateway.
    /// </summary>
    bool StoresCheckoutUrl => false;

    /// <summary>
    /// BHA-CHECKOUT-001-PR17A8B: this provider issues a link only for the merchant bound to the attempt. True means an attempt with no bound merchant gets no link at all (issued or stored), the merchant is passed in <see cref="CreatePaymentSession.ProviderMerchant"/> and the
    /// answer must say which one it used. False (the default) keeps every earlier provider as it was.
    /// </summary>
    bool BindsMerchant => false;
}

/// <summary>The gateway could not (yet) say whether a session exists: a timeout, a temporary error or an outcome the adapter cannot judge. The attempt and its hold stay as they are and the caller may ask again with the same key.</summary>
public sealed class PaymentGatewayUnavailableException : Exception
{
    public PaymentGatewayUnavailableException()
        : base("The payment gateway could not open a session.")
    {
    }

    public PaymentGatewayUnavailableException(Exception inner)
        : base("The payment gateway could not open a session.", inner)
    {
    }
}

/// <summary>
/// What is needed to open a session. The amount is whole đồng that the server decided; no card or guest-chosen number reaches here. <paramref name="ClientAddress"/> (PR17A5) is the connection address the edge saw after the forwarded-headers middleware, for a provider
/// that signs it into its link: null when there is none, never a default and never part of the request's fingerprint. <see cref="object.ToString"/> prints no member, so a logged request shows neither the address nor the reference.
/// </summary>
public sealed record CreatePaymentSession(Guid AttemptId, string ProviderReference, long AmountVnd, DateTimeOffset ExpiresAtUtc, System.Net.IPAddress? ClientAddress = null, string? ProviderMerchant = null)
{
    private bool PrintMembers(System.Text.StringBuilder builder) => false;
}

/// <summary>
/// The provider's answer: its own id of the session and the page to send the guest to. <paramref name="TransactionDate"/> (PR17A4) is the date text the stored link was signed with, 14 digits (yyyyMMddHHmmss), exactly as the adapter signed it: required of a gateway that
/// <see cref="IPaymentCheckoutGateway.StoresCheckoutUrl"/> and null for any other.
/// </summary>
public sealed record PaymentSessionCreated(string ProviderSessionRef, string CheckoutUrl, string? TransactionDate = null, string? ProviderMerchant = null);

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

/// <summary>
/// One collected (or attempted) amount as the provider reports it. <see cref="ProviderPaidAtUtc"/> (BHA-CHECKOUT-001-PR16G) is the moment the provider's own server-to-server lookup says it collected a Paid transaction: null when the provider does not say. It is
/// never the time of a notification, of the lookup or of a retry, and an adapter must not fill it with any of them. Any offset is accepted; it is normalised to UTC before it is compared or stored.
/// </summary>
public sealed record GatewayCharge(string ProviderTransactionId, GatewayChargeState State, long AmountVnd, string CurrencyCode, string MerchantId, DateTimeOffset? ProviderPaidAtUtc = null);

/// <summary>
/// The provider's view of a merchant reference. <see cref="Charges"/> lists the transactions when the provider can; a provider that can only report a total gives <see cref="PaidTotalVnd"/> alone,
/// which is evidence that more was collected than is known but names no transaction (S2 §4.6 item 7).
/// </summary>
public sealed record GatewayReferenceStatus(string ProviderReference, IReadOnlyList<GatewayCharge> Charges, long? PaidTotalVnd);
