using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>Whether a merchant id the provider reported is one of The BHA's, with no Property to ask about (a transaction whose reference matches no attempt). Server-side data only; a lookup answer or a notification never says so. A read contract with no runtime implementation, DI or configuration yet.</summary>
public interface IPaymentKnownMerchants
{
    Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken);
}

/// <summary>
/// One Paid transaction the provider's lookup reported, ready to be written. <see cref="ReportedCurrency"/> and <see cref="ReportedMerchant"/> are NULL when the provider's value could not be stored safely (the matching Unrecordable flag is then in <see cref="Review"/>). <see cref="ChargeGrounded"/> is the use case's verdict that every ground for a <see cref="PaymentTransaction"/> exists; the store only writes it. <see cref="AttemptId"/> is the attempt matched
/// by the exact reference when the observation was made (null when none): the store re-reads it under its locks. <see cref="ObservedAtUtc"/> is the server clock read once when the answer was taken, before any lock, and is the same on every retry of one capture.
/// </summary>
public sealed record PaymentChargeObservation(
    string Provider,
    string ProviderReference,
    string ProviderTransactionId,
    long ReportedAmount,
    string? ReportedCurrency,
    string? ReportedMerchant,
    Guid? AttemptId,
    bool ChargeGrounded,
    PaymentChargeReview Review,
    bool Conflicting,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset? ProviderPaidAtUtc = null);

public enum PaymentChargeRecordStatus
{
    /// <summary>First time seen: the evidence and one Pending Charge were written together.</summary>
    ChargeRecorded,

    /// <summary>First time seen: only the evidence was written (a ground was missing, or the data contradicted itself).</summary>
    EvidenceRecorded,

    /// <summary>Seen before and this observation contradicts what is stored: the conflict mark was set now. Nothing else changed.</summary>
    ConflictMarked,

    /// <summary>Seen before and nothing changed (identical data, or the conflict was already marked). The stored time and rows are as they were.</summary>
    Replayed,

    /// <summary>PR16G: seen before, the observation provably reports this very row, the row has no conflict mark and no provider paid-at: the provider's paid-at was stored, once. Nothing else changed, and no Charge was made.</summary>
    ProviderPaidAtRecorded,

    /// <summary>Under its locks the store found another owner of the reference than the observation assumed. Nothing was written and every lock is released; the caller observes again.</summary>
    AttemptChanged
}

/// <summary>Writes one observation durably, under the attempt's lock (when there is one) and then the charge's lock, in one transaction. Never called while the caller holds a lock, and never calls the provider.</summary>
public interface IPaymentChargeStore
{
    Task<PaymentChargeRecordStatus> RecordAsync(PaymentChargeObservation observation, CancellationToken cancellationToken);
}

public enum PaymentChargeCaptureOutcome
{
    ChargeRecorded,
    EvidenceRecorded,
    ConflictMarked,
    Replayed,

    /// <summary>PR16G: the provider's paid-at was added to evidence that had none. Nothing else changed.</summary>
    ProviderPaidAtRecorded,

    /// <summary>The owner of the reference kept changing under the locks; nothing was written for this transaction. Capture again later.</summary>
    Retry
}

public sealed record PaymentChargeCaptureEntry(string ProviderTransactionId, PaymentChargeCaptureOutcome Outcome);

/// <summary>What a capture did with one lookup: how the lookup verified, one entry per Paid transaction with a storable id (in the provider's order), and how many Paid entries had no storable id and so were not captured.</summary>
public sealed record PaymentChargeCaptureResult(PaymentChargeVerificationOutcome Verification, IReadOnlyList<PaymentChargeCaptureEntry> Entries, int UnidentifiedPaidCharges);

/// <summary>
/// BHA-CHECKOUT-001-PR16D, S2 §4.6 items 2 and 6 up to the first durable write: takes one finished lookup of <see cref="PaymentInboxRecovery"/>, has <see cref="PaymentChargeVerifier"/> compare it (nothing comes from a notification), and writes what the provider reported about each Paid transaction
/// that has a storable id: ALWAYS the evidence (with the server's first-observed time), and a Pending <see cref="PaymentTransaction"/> only when every ground exists: the currency is exactly <c>VND</c> (compared as it came, so <c>vnd</c> or <c> VND</c> is evidence only), the amount is a
/// positive whole number of đồng inside the supported range, the transaction is not conflicting, and the merchant is The BHA's: for a matched attempt, the merchant the server expects for its Property; with no attempt, one the server recognises. The charge carries the attempt's id only in the first case.
/// An amount that differs from the attempt's <c>PayableAmount</c> does NOT stop the charge (S2 §4.6 item 6: the money is recorded first and the later slice classifies it as a mismatch). Nothing here decides anything about the attempt, the booking, the ledger, the inbox row or a refund; it never calls the provider.
/// <para>
/// A currency or merchant the provider reported that cannot be stored safely (empty, only white space, over-long, a control character, an unpaired surrogate) is NOT a reason to lose the observation: the field is stored as NULL with its Unrecordable flag, the value is never trimmed, cut,
/// replaced, logged or used for a lookup, and no Charge is made. The first-observed time is kept all the same. A NULL proves nothing about what was sent, so a later observation against a row that has one is never taken as a plain replay.
/// </para>
/// <para>
/// A repeat with identical data writes nothing, even when a row that has only evidence would now have every ground: the later slice decides what to do with evidence-only rows. A transaction whose data contradicts itself, in one answer or against the stored evidence, is kept with a conflict mark that slice must respect.
/// </para>
/// </summary>
public sealed class PaymentChargeCapture(PaymentChargeVerifier verifier, IPaymentKnownMerchants knownMerchants, IPaymentChargeStore store, TimeProvider clock)
{
    private const int MaxRounds = 3;

    /// <summary>The webhook path: an inbox row's finished lookup. Only the provider, stored reference and answer of it are read.</summary>
    public Task<PaymentChargeCaptureResult> CaptureAsync(PaymentInboxLookup lookup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        return CaptureAsync(lookup.ToReferenceLookup(), cancellationToken);
    }

    public async Task<PaymentChargeCaptureResult> CaptureAsync(PaymentReferenceLookup lookup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        // Read once, before any lock and before any retry: waiting for a lock, or asking again, never moves the time.
        var observedAtUtc = clock.GetUtcNow().ToUniversalTime();
        var outcomes = new Dictionary<string, PaymentChargeCaptureOutcome>(StringComparer.Ordinal);
        var order = new List<string>();
        PaymentChargeVerification? first = null;
        HashSet<string>? pending = null;

        for (var round = 0; round < MaxRounds && (pending is null || pending.Count > 0); round++)
        {
            var verification = await verifier.VerifyAsync(lookup, cancellationToken);
            first ??= verification;
            pending ??= [];
            var retry = new HashSet<string>(StringComparer.Ordinal);
            foreach (var observed in verification.Observed)
            {
                var id = observed.Charge.ProviderTransactionId;
                if (round == 0)
                {
                    order.Add(id);
                }
                else if (!pending.Contains(id))
                {
                    continue;
                }

                var status = await store.RecordAsync(await BuildAsync(verification, observed, observedAtUtc, cancellationToken), cancellationToken);
                if (status == PaymentChargeRecordStatus.AttemptChanged)
                {
                    retry.Add(id);
                    outcomes[id] = PaymentChargeCaptureOutcome.Retry;
                    continue;
                }

                outcomes[id] = status switch
                {
                    PaymentChargeRecordStatus.ChargeRecorded => PaymentChargeCaptureOutcome.ChargeRecorded,
                    PaymentChargeRecordStatus.EvidenceRecorded => PaymentChargeCaptureOutcome.EvidenceRecorded,
                    PaymentChargeRecordStatus.ConflictMarked => PaymentChargeCaptureOutcome.ConflictMarked,
                    PaymentChargeRecordStatus.ProviderPaidAtRecorded => PaymentChargeCaptureOutcome.ProviderPaidAtRecorded,
                    _ => PaymentChargeCaptureOutcome.Replayed
                };
            }

            pending = retry;
        }

        return new PaymentChargeCaptureResult(first!.Outcome, [.. order.Select(id => new PaymentChargeCaptureEntry(id, outcomes[id]))], first.UnidentifiedPaidCharges);
    }

    private async Task<PaymentChargeObservation> BuildAsync(PaymentChargeVerification verification, PaymentObservedCharge observed, DateTimeOffset observedAtUtc, CancellationToken cancellationToken)
    {
        var charge = observed.Charge;
        var review = PaymentChargeReview.None;

        // One flag per field: a value that cannot be stored becomes NULL + its Unrecordable flag, and takes no part in any check below (no CurrencyNotVnd, no MerchantMismatch, no lookup with it).
        var currency = PaymentChargeEvidence.CanStore(charge.CurrencyCode, PaymentChargeEvidence.MaxCurrencyLength) ? charge.CurrencyCode : null;
        var merchant = PaymentChargeEvidence.CanStore(charge.MerchantId, PaymentChargeEvidence.MaxMerchantLength) ? charge.MerchantId : null;
        if (currency is null)
        {
            review |= PaymentChargeReview.CurrencyUnrecordable;
        }
        else if (!string.Equals(currency, FolioEntry.Vnd, StringComparison.Ordinal))
        {
            review |= PaymentChargeReview.CurrencyNotVnd;
        }

        if (charge.AmountVnd is < 1 or > PaymentAmountRules.MaxTotalAmount)
        {
            review |= PaymentChargeReview.AmountNotRepresentable;
        }

        var provider = verification.Lookup.Provider;
        if (merchant is null)
        {
            review |= PaymentChargeReview.MerchantUnrecordable;
        }

        switch (verification.Outcome)
        {
            case PaymentChargeVerificationOutcome.Compared:
                if (merchant is not null && verification.Verdicts.First(verdict => verdict.ProviderTransactionId == charge.ProviderTransactionId).Divergence.HasFlag(PaymentChargeDivergence.Merchant))
                {
                    review |= PaymentChargeReview.MerchantMismatch;
                }

                break;
            case PaymentChargeVerificationOutcome.NoAttempt:
                if (merchant is null || !await knownMerchants.IsKnownAsync(provider, merchant, cancellationToken))
                {
                    review |= PaymentChargeReview.NoMerchantBasis; // with no merchant that can be stored there is nothing to recognise, and nothing was asked
                }

                break;
            default:
                review |= PaymentChargeReview.NoMerchantBasis; // an attempt was found but the server has no merchant to expect for its Property
                break;
        }

        return new PaymentChargeObservation(
            provider, verification.Lookup.ProviderReference!, charge.ProviderTransactionId, charge.AmountVnd, currency, merchant,
            verification.AttemptId, review == PaymentChargeReview.None && !observed.Conflicting, review, observed.Conflicting, observedAtUtc, charge.ProviderPaidAtUtc);
    }
}
