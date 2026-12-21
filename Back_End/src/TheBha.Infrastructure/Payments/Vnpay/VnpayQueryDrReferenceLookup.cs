using System.Text;

namespace TheBha.Infrastructure.Payments.Vnpay;

public enum VnpayQueryDrReferenceLookupKind
{
    /// <summary>An authentic answer for OUR merchant, reference and amount reports one collected payment; <see cref="VnpayQueryDrReferenceLookupResult.Payment"/> holds its facts.</summary>
    PaymentReported,

    /// <summary>An authentic answer reports no collection AT THIS QUERY. An observation, never a final state, and the only success without a payment.</summary>
    NoCollectionReported,

    /// <summary>Nothing may be concluded. <see cref="VnpayQueryDrReferenceLookupResult.Stage"/> and the typed cause beside it say why.</summary>
    Unresolved,
}

/// <summary>Where an unresolved lookup stopped. Each value names its typed cause(s) on the result, and none of them is "not collected".</summary>
public enum VnpayQueryDrReferenceLookupStage
{
    /// <summary>Stopped before HTTP (no attempt, merchant not bound, no configuration or QueryDR use, no stored date): 0 POST. Cause: <see cref="VnpayQueryDrReferenceLookupResult.LookupRefusal"/>.</summary>
    LookupRefused,

    /// <summary>The request could not be signed from the stored data: 0 POST. Cause: <see cref="VnpayQueryDrReferenceLookupResult.CallOutcome"/>.</summary>
    InputInvalid,

    /// <summary>One POST brought no usable body (connection, time limit, redirect, HTTP status, size, encoding). Cause: <see cref="VnpayQueryDrReferenceLookupResult.CallOutcome"/>.</summary>
    TransportFailed,

    /// <summary>A body arrived and the verifier refused it (signature, field, merchant, reference, amount ...). Causes: <see cref="VnpayQueryDrReferenceLookupResult.CallOutcome"/> and <see cref="VnpayQueryDrReferenceLookupResult.Rejection"/>.</summary>
    ResponseRejected,

    /// <summary>An authentic answer was mapped and the mapper concluded nothing. Cause: <see cref="VnpayQueryDrReferenceLookupResult.UnresolvedReason"/>.</summary>
    MapperUnresolved,
}

/// <summary>The facts of one reported payment, every one taken from the verified transaction that was mapped. There is no currency, no PayDate and no paid-at: no authentic field carries them in a form this slice may use.</summary>
public sealed record VnpayQueryDrReportedPayment(string ProviderReference, string MerchantId, long AmountVnd, string ProviderTransactionId)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// What one lookup came to, and only that: the facts of a reported payment, or the typed cause of a non-conclusion. It carries no verified transaction, no raw response, no <c>PayDate</c> and no exception, so nothing reachable from it can hold what this slice may not use.
/// Built only by the factories: <see cref="Payment"/> is set for <see cref="VnpayQueryDrReferenceLookupKind.PaymentReported"/> only; <see cref="Stage"/> and the cause(s) for <see cref="VnpayQueryDrReferenceLookupKind.Unresolved"/> only. It is not a payment state and not a gateway answer.
/// </summary>
public sealed record VnpayQueryDrReferenceLookupResult
{
    private VnpayQueryDrReferenceLookupResult(VnpayQueryDrReferenceLookupKind kind, VnpayQueryDrReportedPayment? payment = null, VnpayQueryDrReferenceLookupStage? stage = null, VnpayQueryDrLookupOutcome? lookupRefusal = null,
        VnpayQueryDrCallOutcome? callOutcome = null, VnpayQueryDrRejection? rejection = null, VnpayQueryDrUnresolvedReason? unresolvedReason = null)
    {
        Kind = kind;
        Payment = payment;
        Stage = stage;
        LookupRefusal = lookupRefusal;
        CallOutcome = callOutcome;
        Rejection = rejection;
        UnresolvedReason = unresolvedReason;
    }

    public VnpayQueryDrReferenceLookupKind Kind { get; }

    public VnpayQueryDrReportedPayment? Payment { get; }

    public VnpayQueryDrReferenceLookupStage? Stage { get; }

    public VnpayQueryDrLookupOutcome? LookupRefusal { get; }

    public VnpayQueryDrCallOutcome? CallOutcome { get; }

    public VnpayQueryDrRejection? Rejection { get; }

    public VnpayQueryDrUnresolvedReason? UnresolvedReason { get; }

    internal static VnpayQueryDrReferenceLookupResult Reported(VnpayQueryDrReportedPayment payment) => new(VnpayQueryDrReferenceLookupKind.PaymentReported, payment);

    internal static VnpayQueryDrReferenceLookupResult NoCollection() => new(VnpayQueryDrReferenceLookupKind.NoCollectionReported);

    internal static VnpayQueryDrReferenceLookupResult Refused(VnpayQueryDrLookupOutcome refusal) => new(VnpayQueryDrReferenceLookupKind.Unresolved, stage: VnpayQueryDrReferenceLookupStage.LookupRefused, lookupRefusal: refusal);

    internal static VnpayQueryDrReferenceLookupResult Failed(VnpayQueryDrReferenceLookupStage stage, VnpayQueryDrCallOutcome call, VnpayQueryDrRejection? rejection = null) =>
        new(VnpayQueryDrReferenceLookupKind.Unresolved, stage: stage, callOutcome: call, rejection: rejection);

    internal static VnpayQueryDrReferenceLookupResult Unmapped(VnpayQueryDrUnresolvedReason reason) => new(VnpayQueryDrReferenceLookupKind.Unresolved, stage: VnpayQueryDrReferenceLookupStage.MapperUnresolved, unresolvedReason: reason);

    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-ROADMAP-PR15-01A: one lookup-only question about one provider reference. It makes the two per-invocation inputs the way <see cref="VnpayInboxQueryDrInvoker"/> does (a cancelled token stops BEFORE the id and the clock; then a new 32-hex QueryDR request id and ONE read of the clock),
/// calls <see cref="VnpayQueryDrBoundMerchantLookup"/> once with the caller's token, and maps an authentic answer with <see cref="VnpayQueryDrOutcomeMapper"/>. The lookup reads the attempt once, before HTTP, and the transport compares the answer with that attempt's merchant, reference and amount, so the facts of a reported payment
/// come from that one verified transaction and nothing is read again or filled from the request.
/// <para>
/// Only a verified answer is mapped, and the verified transaction, the lookup result and the raw response stay in here: the result carries the four facts or a typed cause. A refusal before HTTP, an invalid input, a transport failure, a rejected answer and a mapper-unresolved are <see cref="VnpayQueryDrReferenceLookupKind.Unresolved"/>, never an empty success. Caller cancellation is raised as it is, not turned into a timeout, and nothing is retried.
/// It writes nothing, makes no <c>GatewayCharge</c> or <c>GatewayReferenceStatus</c>, is not an <c>IPaymentGateway</c>, registers nowhere and has no caller: a test builds it. It is not the C7 observer: it reads no inbox row and does not change that provenance check.
/// </para>
/// </summary>
public sealed class VnpayQueryDrReferenceLookup
{
    private readonly VnpayQueryDrBoundMerchantLookup _lookup;
    private readonly TimeProvider _time;

    public VnpayQueryDrReferenceLookup(VnpayQueryDrBoundMerchantLookup lookup, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(time);
        _lookup = lookup;
        _time = time;
    }

    public async Task<VnpayQueryDrReferenceLookupResult> QueryAsync(string providerReference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providerReference);
        cancellationToken.ThrowIfCancellationRequested(); // before the clock and the id: a cancelled caller costs neither
        var requestId = Guid.NewGuid().ToString("N");
        var queriedAt = _time.GetUtcNow();
        var lookup = await _lookup.QueryAsync(providerReference, requestId, queriedAt, cancellationToken).ConfigureAwait(false);
        if (lookup.Outcome != VnpayQueryDrLookupOutcome.Called || lookup.Call is not { } call)
        {
            return VnpayQueryDrReferenceLookupResult.Refused(lookup.Outcome);
        }

        switch (call.Outcome)
        {
            case VnpayQueryDrCallOutcome.Verified when call.Transaction is { } transaction:
                var outcome = VnpayQueryDrOutcomeMapper.Map(transaction);
                return outcome switch
                {
                    { Kind: VnpayQueryDrOutcomeKind.PaymentReported, ProviderTransactionId: { } number, AmountVnd: { } amount } =>
                        VnpayQueryDrReferenceLookupResult.Reported(new VnpayQueryDrReportedPayment(transaction.ProviderReference, transaction.TmnCode, amount, number)),
                    { Kind: VnpayQueryDrOutcomeKind.NoCollectionReported } => VnpayQueryDrReferenceLookupResult.NoCollection(),
                    { Kind: VnpayQueryDrOutcomeKind.Unresolved, Reason: { } reason } => VnpayQueryDrReferenceLookupResult.Unmapped(reason),
                    _ => throw new InvalidOperationException("VNPAY QueryDR reference lookup: the mapper ended in a way this lookup does not know."), // never turned into a payment meaning
                };
            case VnpayQueryDrCallOutcome.InvalidInput:
                return VnpayQueryDrReferenceLookupResult.Failed(VnpayQueryDrReferenceLookupStage.InputInvalid, call.Outcome);
            case VnpayQueryDrCallOutcome.ResponseRejected when call.Rejection is { } rejection:
                return VnpayQueryDrReferenceLookupResult.Failed(VnpayQueryDrReferenceLookupStage.ResponseRejected, call.Outcome, rejection);
            case VnpayQueryDrCallOutcome.TransportFailure or VnpayQueryDrCallOutcome.Timeout or VnpayQueryDrCallOutcome.Redirected or VnpayQueryDrCallOutcome.HttpStatusNotSuccessful
                or VnpayQueryDrCallOutcome.ResponseTooLarge or VnpayQueryDrCallOutcome.ResponseNotUtf8:
                return VnpayQueryDrReferenceLookupResult.Failed(VnpayQueryDrReferenceLookupStage.TransportFailed, call.Outcome);
            default:
                throw new InvalidOperationException("VNPAY QueryDR reference lookup: the transport ended in a way this lookup does not know.");
        }
    }
}
