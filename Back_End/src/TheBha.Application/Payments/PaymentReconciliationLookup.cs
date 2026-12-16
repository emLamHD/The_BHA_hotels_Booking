using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

public enum PaymentReconciliationLookupOutcome
{
    /// <summary>The attempt is gone. The provider was not asked.</summary>
    AttemptMissing,

    /// <summary>The attempt now carries another provider or reference than the candidate did. The provider was not asked.</summary>
    IdentityChanged,

    /// <summary>The stored status is no longer Initiated, AwaitingPayment, Expired, Cancelled or Failed (money may have settled it meanwhile). The provider was not asked.</summary>
    StatusNotCandidate,

    /// <summary>The clock now is before the attempt's expiry. The provider was not asked.</summary>
    NotYetExpired,

    /// <summary>The clock now is at or after <c>ExpiresAtUtc</c> + 168 h. The provider was not asked.</summary>
    WindowEnded,

    /// <summary>No single gateway answers to the provider's name. Nothing was asked and nothing written.</summary>
    NoGateway,

    /// <summary>A timeout, a temporary error or an outcome the adapter cannot judge. Nothing was written.</summary>
    Unavailable,

    /// <summary>The gateway failed in another way or gave no answer. Nothing was written.</summary>
    Failed,

    /// <summary>The provider answered once and the answer went through the money path (<see cref="PaymentReconciliationLookupResult.Processing"/>).</summary>
    Processed
}

/// <summary>What became of one candidate. <see cref="Processing"/> is set only for <see cref="PaymentReconciliationLookupOutcome.Processed"/>.</summary>
public sealed record PaymentReconciliationLookupResult(PaymentReconciliationLookupOutcome Outcome, PaymentChargeProcessingResult? Processing = null);

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation, second part (S2 §4.6 item 3 iii, ADR 0012 D5.3): one candidate of <see cref="IPaymentReconciliationCandidateReader"/> is read AGAIN by its attempt id, and only if it is still the same provider and reference, still stored as
/// Initiated, AwaitingPayment (past its expiry and not yet marked Expired), Expired, Cancelled or Failed, and the clock NOW (read after that read, so the page's own asOf plays no part) is inside <c>[ExpiresAtUtc, ExpiresAtUtc + 168 h)</c>, the provider is asked ONCE about the reference just read, through the same gateway rule and the same limit and cancellation
/// rules as the inbox sweep (<see cref="PaymentGatewayReferenceLookup"/>). The answer, a server-side one, then goes through <see cref="PaymentChargeProcessing"/> exactly as an inbox row's does, with no inbox row made or needed: the same reference, amount, currency and merchant
/// checks, the same locks and idempotency. The moment the money is first observed is the one Capture reads after the answer came (never the page's, the read's or the lookup's start): a lookup that starts inside the window and is answered at or after its end is classified as late, by the rules that already exist
/// (Expired: <c>OutsideWindow</c>; Cancelled or Failed: <c>AttemptTerminal</c>, the attempt untouched).
/// <para>
/// All reads are finished before the provider is asked, and the caller holds no transaction or lock. There is no retry, no loop, no timer, no session and no registration: a lookup that cannot say (no gateway, unavailable, failed) writes nothing, and the caller decides when to try again.
/// A cancellation of the caller is raised. Nothing here is called by a host.
/// </para>
/// </summary>
public sealed class PaymentReconciliationLookup(
    IPaymentReconciliationCandidateReader candidates, IEnumerable<IPaymentGateway> gateways, PaymentChargeProcessing processing, TimeProvider clock, TimeSpan? lookupTimeout = null)
{
    private readonly TimeSpan? _lookupTimeout = lookupTimeout is { } limit && (limit <= TimeSpan.Zero || limit > PaymentInboxRecovery.MaxLookupTimeout)
        ? throw new ArgumentOutOfRangeException(nameof(lookupTimeout), "A lookup timeout is positive and at most MaxLookupTimeout, or null for none.")
        : lookupTimeout;

    public async Task<PaymentReconciliationLookupResult> ReconcileAsync(PaymentReconciliationCandidate candidate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (await candidates.FindAsync(candidate.AttemptId, cancellationToken) is not { } current)
        {
            return new PaymentReconciliationLookupResult(PaymentReconciliationLookupOutcome.AttemptMissing);
        }

        if (!string.Equals(current.Provider, candidate.Provider, StringComparison.Ordinal) || !string.Equals(current.ProviderReference, candidate.ProviderReference, StringComparison.Ordinal))
        {
            return new PaymentReconciliationLookupResult(PaymentReconciliationLookupOutcome.IdentityChanged);
        }

        if (current.Status is not (PaymentAttemptStatus.Initiated or PaymentAttemptStatus.AwaitingPayment or PaymentAttemptStatus.Expired or PaymentAttemptStatus.Cancelled or PaymentAttemptStatus.Failed))
        {
            return new PaymentReconciliationLookupResult(PaymentReconciliationLookupOutcome.StatusNotCandidate);
        }

        // Read after the attempt, before the provider is asked; the stored expiry is on the microsecond grid, so the instant is cut down to it (never up).
        var now = PaymentChargeEvidence.NormalizeInstant(clock.GetUtcNow());
        if (now < current.ExpiresAtUtc)
        {
            return new PaymentReconciliationLookupResult(PaymentReconciliationLookupOutcome.NotYetExpired);
        }

        if (now >= current.ExpiresAtUtc + PaymentChargeTriageRules.Window)
        {
            return new PaymentReconciliationLookupResult(PaymentReconciliationLookupOutcome.WindowEnded);
        }

        var (outcome, status) = await PaymentGatewayReferenceLookup.QueryAsync(gateways, current.Provider, current.ProviderReference, _lookupTimeout, cancellationToken);
        if (outcome != PaymentInboxLookupOutcome.Looked)
        {
            return new PaymentReconciliationLookupResult(outcome switch
            {
                PaymentInboxLookupOutcome.NoGateway => PaymentReconciliationLookupOutcome.NoGateway,
                PaymentInboxLookupOutcome.Unavailable => PaymentReconciliationLookupOutcome.Unavailable,
                _ => PaymentReconciliationLookupOutcome.Failed
            });
        }

        var processed = await processing.ProcessAsync(new PaymentReferenceLookup(current.Provider, current.ProviderReference, outcome, status), cancellationToken);
        return new PaymentReconciliationLookupResult(PaymentReconciliationLookupOutcome.Processed, processed);
    }
}
