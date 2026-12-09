using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

public enum PaymentChargeTriageStatus
{
    /// <summary>No Charge and no evidence for this identity.</summary>
    NotFound,

    /// <summary>Evidence only: no Charge exists and none is made here.</summary>
    EvidenceOnly,

    /// <summary>A Pending Charge that cannot be classified safely (see <see cref="PaymentChargeTriageHold"/>): nothing was written and nothing may be applied automatically.</summary>
    ReviewRequired,

    /// <summary>This call moved the Charge to UnderReview with <see cref="PaymentChargeTriageResult.Reason"/>.</summary>
    Classified,

    /// <summary>The Charge was already UnderReview: the stored reason is returned, no row or time changed.</summary>
    AlreadyClassified,

    /// <summary>The Charge is Applicable, Applied or Failed already: returned as stored.</summary>
    AlreadyDecided,

    /// <summary>The Charge stays Pending: Tx D still has to read the attempt again, check the stay and the stock under its lock.</summary>
    AwaitingApply,

    /// <summary>The Charge stays Pending and its attempt is NeedsReview already: it waits for review.</summary>
    AwaitingReview,

    /// <summary>The Charge has no attempt, but an attempt with its exact (Provider, ProviderReference) exists now: the Charge stays Pending and unlinked, and waits for a link review. Nothing is linked, changed or locked on the attempt.</summary>
    AwaitingLinkReview,

    /// <summary>The Charge was linked to an attempt while this call was waiting, on every round: nothing was written, call again.</summary>
    LinkChanged
}

/// <summary>Why a Pending Charge was left as it was instead of being classified.</summary>
public enum PaymentChargeTriageHold
{
    None,
    EvidenceMissing,
    ConflictMarked,
    DataMismatch,

    /// <summary>The attempt is Confirmed but no other Charge of it is Applied, so the second charge is not proven.</summary>
    SecondChargeUnproven
}

/// <param name="Reason">The review reason: set for <see cref="PaymentChargeTriageStatus.Classified"/> and <see cref="PaymentChargeTriageStatus.AlreadyClassified"/>.</param>
/// <param name="ConflictMarked">The evidence of this transaction carries a conflict mark: nothing may be applied to it automatically, whatever the Charge says.</param>
/// <param name="AttemptMovedToReview">This call moved the attempt to NeedsReview (a Mismatch).</param>
public sealed record PaymentChargeTriageResult(
    PaymentChargeTriageStatus Status,
    PaymentReviewReason? Reason = null,
    PaymentChargeTriageHold Hold = PaymentChargeTriageHold.None,
    bool ConflictMarked = false,
    bool AttemptMovedToReview = false);

/// <summary>
/// BHA-CHECKOUT-001-PR16E: classifies one durably recorded Charge from what is in the database now, under the attempt's lock (when it has one) and then the Charge's lock, in one transaction. It never calls the provider, applies no money
/// and writes no booking, hold, folio, outbox, refund or inbox row. Never called while the caller holds a lock.
/// </summary>
public interface IPaymentChargeTriageStore
{
    Task<PaymentChargeTriageResult> TriageAsync(string provider, string providerTransactionId, CancellationToken cancellationToken);
}

/// <summary>The decision, free of I/O: what S2 §4.6 and D5 say about ONE Pending Charge, given the rows read under the locks. <see cref="PaymentChargeTriageStatus.Classified"/> here is the decision to classify; the store applies it.</summary>
public static class PaymentChargeTriageRules
{
    /// <summary>D5: the window after an attempt's <c>ExpiresAtUtc</c> is a fixed number of hours, not calendar days.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(168);

    /// <param name="referenceOwnerExists">Only read when the Charge has no attempt: an attempt with the evidence's exact (Provider, ProviderReference) exists in the latest committed data.</param>
    public static PaymentChargeTriageResult Decide(PaymentTransaction charge, PaymentChargeEvidence? evidence, PaymentAttempt? attempt, bool anotherChargeApplied, bool referenceOwnerExists = false)
    {
        ArgumentNullException.ThrowIfNull(charge);
        var conflict = evidence?.ConflictObservedAtUtc is not null;
        if (charge.Disposition != PaymentDisposition.Pending)
        {
            return charge.Disposition == PaymentDisposition.UnderReview
                ? new PaymentChargeTriageResult(PaymentChargeTriageStatus.AlreadyClassified, charge.ReviewReason, ConflictMarked: conflict)
                : new PaymentChargeTriageResult(PaymentChargeTriageStatus.AlreadyDecided, ConflictMarked: conflict);
        }

        var hold = Inconsistency(charge, evidence, attempt);
        if (hold != PaymentChargeTriageHold.None)
        {
            return new PaymentChargeTriageResult(PaymentChargeTriageStatus.ReviewRequired, Hold: hold, ConflictMarked: conflict);
        }

        if (attempt is null)
        {
            // No attempt on the Charge is not yet an unknown reference: one may have been created since the Charge was recorded. It is never linked here (that is Staff's, with the attempt's lock first).
            return referenceOwnerExists
                ? new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingLinkReview)
                : Classify(PaymentReviewReason.UnknownReference);
        }

        switch (attempt.Status)
        {
            case PaymentAttemptStatus.Cancelled or PaymentAttemptStatus.Failed:
                return Classify(PaymentReviewReason.AttemptTerminal);
            case PaymentAttemptStatus.Confirmed:
                return anotherChargeApplied
                    ? Classify(PaymentReviewReason.SecondCharge)
                    : new PaymentChargeTriageResult(PaymentChargeTriageStatus.ReviewRequired, Hold: PaymentChargeTriageHold.SecondChargeUnproven);
        }

        if (charge.Amount != attempt.PayableAmount)
        {
            return Classify(PaymentReviewReason.Mismatch, moveAttempt: attempt.Status != PaymentAttemptStatus.NeedsReview);
        }

        // The stored status decides, never the clock: an attempt still Initiated or AwaitingPayment past its expiry is Tx D's to expire and check.
        if (attempt.Status == PaymentAttemptStatus.Expired && evidence!.FirstObservedAtUtc >= attempt.ExpiresAtUtc + Window)
        {
            return Classify(PaymentReviewReason.OutsideWindow);
        }

        return new PaymentChargeTriageResult(attempt.Status == PaymentAttemptStatus.NeedsReview ? PaymentChargeTriageStatus.AwaitingReview : PaymentChargeTriageStatus.AwaitingApply);
    }

    private static PaymentChargeTriageResult Classify(PaymentReviewReason reason, bool moveAttempt = false) =>
        new(PaymentChargeTriageStatus.Classified, reason, AttemptMovedToReview: moveAttempt);

    /// <summary>What must hold before a Pending Charge is classified at all. A NULL stored field is never filled in: it is a difference.</summary>
    private static PaymentChargeTriageHold Inconsistency(PaymentTransaction charge, PaymentChargeEvidence? evidence, PaymentAttempt? attempt)
    {
        if (evidence is null)
        {
            return PaymentChargeTriageHold.EvidenceMissing;
        }

        if (evidence.ConflictObservedAtUtc is not null)
        {
            return PaymentChargeTriageHold.ConflictMarked;
        }

        var evidenceAgrees = evidence.ReviewReasons == PaymentChargeReview.None
            && string.Equals(evidence.Provider, charge.Provider, StringComparison.Ordinal)
            && string.Equals(evidence.ProviderTransactionId, charge.ProviderTransactionId, StringComparison.Ordinal)
            && string.Equals(evidence.ProviderReference, charge.ProviderReference, StringComparison.Ordinal)
            && evidence.ReportedAmount == charge.Amount
            && string.Equals(evidence.ReportedCurrency, charge.CurrencyCode, StringComparison.Ordinal)
            && evidence.ReportedMerchant is not null
            && evidence.FirstObservedAtUtc == charge.CreatedAtUtc;
        var attemptAgrees = attempt is null
            || (string.Equals(attempt.Provider, charge.Provider, StringComparison.Ordinal) && string.Equals(attempt.ProviderReference, charge.ProviderReference, StringComparison.Ordinal));
        return evidenceAgrees && attemptAgrees ? PaymentChargeTriageHold.None : PaymentChargeTriageHold.DataMismatch;
    }
}
