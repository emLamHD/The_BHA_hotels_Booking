namespace TheBha.Application.Payments;

/// <summary>The step of one Charge's processing at which an answer says "ask again later" (nothing was written by that step).</summary>
public enum PaymentChargeProcessingStep
{
    Capture,
    Triage,
    Settle
}

public enum PaymentChargeProcessingStatus
{
    /// <summary>Capture wrote the evidence only, or marked a conflict: the Charge is not triaged or settled.</summary>
    StoppedAtCapture,

    /// <summary>Triage answered and said Tx D is not to be called (classified, held, evidence only, waiting for review, conflict marked...). <see cref="PaymentChargeProcessingEntry.Triage"/> has the answer.</summary>
    StoppedAtTriage,

    /// <summary>Tx D answered with something other than "ask again": <see cref="PaymentChargeProcessingEntry.Settlement"/> has it as the store returned it (settled, waiting, review recorded, replay results, guards).</summary>
    Settlement,

    /// <summary>A step could not decide and wrote nothing: <see cref="PaymentChargeProcessingEntry.RetryStep"/> says which. Every earlier answer is kept as it was.</summary>
    RetryLater
}

/// <summary>What became of ONE Paid transaction of a lookup: its Capture outcome and, when they were reached, the Triage and Tx D answers, untouched.</summary>
public sealed record PaymentChargeProcessingEntry(
    string ProviderTransactionId,
    PaymentChargeCaptureOutcome Capture,
    PaymentChargeProcessingStatus Status,
    PaymentChargeProcessingStep? RetryStep = null,
    PaymentChargeTriageResult? Triage = null,
    PaymentChargeSettlementResult? Settlement = null);

/// <summary>The lookup's own outcome and verification, the Paid entries without a usable id (<see cref="UnidentifiedPaidCharges"/>), a total the provider reported without transactions, and one entry per Capture entry in Capture's order.</summary>
public sealed record PaymentChargeProcessingResult(
    PaymentInboxLookupOutcome Lookup,
    PaymentChargeVerificationOutcome Verification,
    long? ReportedPaidTotalVnd,
    int UnidentifiedPaidCharges,
    IReadOnlyList<PaymentChargeProcessingEntry> Entries);

/// <summary>
/// BHA-CHECKOUT-001-PR16K, S2 §4.6 items 2 to 6 as one internal call: takes ONE finished <see cref="PaymentInboxLookup"/> (an authenticated inbox row, committed by the intake, that <see cref="PaymentInboxRecovery"/> has asked the provider about)
/// and hands it to <see cref="PaymentChargeCapture"/> exactly once. Then, for each Capture entry in Capture's order and one entry fully before the next, it asks <see cref="IPaymentChargeTriageStore"/> and, only when Triage says the Charge still
/// waits for Tx D (or was decided already, to verify the replay) and carries no conflict mark, <see cref="IPaymentChargeSettlementStore"/>. Tx D reads everything again under its locks, so no eligibility check is made first: a check read before Tx D
/// would be worth nothing after its locks are released, and used as a gate it would keep Tx D from writing a wait or a review.
/// <para>
/// The processor decides nothing about money, the stay or the attempt, writes nothing, opens no transaction, takes no lock, never calls the provider and has no loop, sleep or timer: each step runs at most once per Charge. A step that
/// ends in <c>LinkChanged</c> after the store's own three rounds, or in <c>ClockBehindStoredRow</c>, is <see cref="PaymentChargeProcessingStatus.RetryLater"/> for that Charge and that step only, with the original answer kept. A cancellation and a store
/// failure leave to the caller; what was committed before stays committed, and a replay carries on from it. The caller must hold no transaction or lock. The API host registers it only when Booking:OnlinePayment:InboxWorker:Enabled is true (see PaymentInboxRecoveryWorkerRegistration), for PaymentInboxRecoveryWorker; there is no route or retry record.
/// </para>
/// </summary>
public sealed class PaymentChargeProcessing(PaymentChargeCapture capture, IPaymentChargeTriageStore triage, IPaymentChargeSettlementStore settlement)
{
    /// <summary>The webhook path: an inbox row's finished lookup. Only the provider, stored reference and answer of it are read.</summary>
    public Task<PaymentChargeProcessingResult> ProcessAsync(PaymentInboxLookup lookup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        return ProcessAsync(lookup.ToReferenceLookup(), cancellationToken);
    }

    /// <summary>The same processing for a lookup that no inbox row asked for (the active reconciliation lookup): nothing of the inbox is read, and none is made up.</summary>
    public async Task<PaymentChargeProcessingResult> ProcessAsync(PaymentReferenceLookup lookup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        var captured = await capture.CaptureAsync(lookup, cancellationToken);
        var entries = new List<PaymentChargeProcessingEntry>(captured.Entries.Count);
        foreach (var item in captured.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(await ProcessEntryAsync(lookup.Provider, item, cancellationToken));
        }

        return new PaymentChargeProcessingResult(lookup.Outcome, captured.Verification, lookup.Status?.PaidTotalVnd, captured.UnidentifiedPaidCharges, entries);
    }

    private async Task<PaymentChargeProcessingEntry> ProcessEntryAsync(string provider, PaymentChargeCaptureEntry item, CancellationToken cancellationToken)
    {
        var id = item.ProviderTransactionId;
        switch (item.Outcome)
        {
            case PaymentChargeCaptureOutcome.Retry:
                return new PaymentChargeProcessingEntry(id, item.Outcome, PaymentChargeProcessingStatus.RetryLater, PaymentChargeProcessingStep.Capture);
            case PaymentChargeCaptureOutcome.EvidenceRecorded or PaymentChargeCaptureOutcome.ConflictMarked:
                return new PaymentChargeProcessingEntry(id, item.Outcome, PaymentChargeProcessingStatus.StoppedAtCapture);
        }

        var triaged = await triage.TriageAsync(provider, id, cancellationToken);
        if (triaged.Status == PaymentChargeTriageStatus.LinkChanged)
        {
            return new PaymentChargeProcessingEntry(id, item.Outcome, PaymentChargeProcessingStatus.RetryLater, PaymentChargeProcessingStep.Triage, triaged);
        }

        if (triaged.ConflictMarked || triaged.Status is not (PaymentChargeTriageStatus.AwaitingApply or PaymentChargeTriageStatus.AlreadyDecided))
        {
            return new PaymentChargeProcessingEntry(id, item.Outcome, PaymentChargeProcessingStatus.StoppedAtTriage, Triage: triaged);
        }

        var settled = await settlement.SettleAsync(provider, id, cancellationToken);
        var retryStep = settled switch
        {
            { Status: PaymentChargeSettlementStatus.LinkChanged } => PaymentChargeProcessingStep.Settle,
            { Status: PaymentChargeSettlementStatus.ReviewRequired, Review: PaymentSettlementReview.ClockBehindStoredRow } => PaymentChargeProcessingStep.Settle,

            // Tx D only READ that Triage would classify this Charge: nothing was written, so the next processing has to start at Triage.
            { Status: PaymentChargeSettlementStatus.NotEligible, Eligibility.Gate.Status: PaymentChargeTriageStatus.Classified } => PaymentChargeProcessingStep.Triage,
            _ => (PaymentChargeProcessingStep?)null
        };

        return new PaymentChargeProcessingEntry(
            id, item.Outcome, retryStep is null ? PaymentChargeProcessingStatus.Settlement : PaymentChargeProcessingStatus.RetryLater, retryStep, triaged, settled);
    }
}
