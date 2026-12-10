using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.UnitTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16K: the contract of the processor that joins one finished lookup to Capture, Triage and Tx D, with a real <see cref="PaymentChargeCapture"/> built on stubs and scripted Triage/Tx D doubles that record every call
/// into one shared log. What is proved: the number and the ORDER of calls (Capture once; then, per Charge in Capture's order, Triage and Tx D before the next Charge), which answers stop where, that nothing but "ask again" is turned into a retry
/// and every other answer is handed on as the store gave it, that no eligibility check exists, and that cancellation and store failures leave the processor. The real stores, locks and rollback are covered on PostgreSQL.
/// </summary>
public sealed class PaymentChargeProcessingTests
{
    private const string Provider = "fake-test";
    private const string Reference = "ref_synthetic";
    private const string Merchant = "merchant-synthetic";
    private const long Payable = 1_000_000;
    private static readonly Guid AttemptId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PropertyId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-09T03:00:00Z");

    private static GatewayCharge Charge(string id, long amount = Payable) => new(id, GatewayChargeState.Paid, amount, "VND", Merchant);

    private static PaymentInboxLookup Looked(long? total = null, params GatewayCharge[] charges) =>
        new(new PaymentInboxEntry(Guid.NewGuid(), Provider, "evt_1", Reference, T0.AddHours(-1)), PaymentInboxLookupOutcome.Looked, new GatewayReferenceStatus(Reference, charges, total));

    private sealed class Attempts : IPaymentAttemptSnapshotReader
    {
        public Task<PaymentAttemptSnapshot?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken) =>
            Task.FromResult<PaymentAttemptSnapshot?>(new PaymentAttemptSnapshot(AttemptId, PropertyId, Payable));
    }

    private sealed class Merchants : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) => Task.FromResult<string?>(Merchant);
    }

    private sealed class Known : IPaymentKnownMerchants
    {
        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => T0;
    }

    private sealed class Log
    {
        public List<string> Calls { get; } = [];
    }

    /// <summary>Answers the script in order (the last answer repeats, ChargeRecorded when empty).</summary>
    private sealed class CaptureStore(Log log, params PaymentChargeRecordStatus[] script) : IPaymentChargeStore
    {
        private int _next;

        public Task<PaymentChargeRecordStatus> RecordAsync(PaymentChargeObservation observation, CancellationToken cancellationToken)
        {
            log.Calls.Add($"capture:{observation.ProviderTransactionId}");
            return Task.FromResult(_next < script.Length ? script[_next++] : PaymentChargeRecordStatus.ChargeRecorded);
        }
    }

    private sealed class TriageStore(Log log, Func<string, PaymentChargeTriageResult> answer) : IPaymentChargeTriageStore
    {
        public List<(string Provider, string Id, CancellationToken Token)> Seen { get; } = [];

        public Task<PaymentChargeTriageResult> TriageAsync(string provider, string providerTransactionId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            log.Calls.Add($"triage:{providerTransactionId}");
            Seen.Add((provider, providerTransactionId, cancellationToken));
            return Task.FromResult(answer(providerTransactionId));
        }
    }

    private sealed class SettlementStore(Log log, Func<string, PaymentChargeSettlementResult> answer) : IPaymentChargeSettlementStore
    {
        public List<(string Provider, string Id, CancellationToken Token)> Seen { get; } = [];

        public Task<PaymentChargeSettlementResult> SettleAsync(string provider, string providerTransactionId, CancellationToken cancellationToken)
        {
            log.Calls.Add($"settle:{providerTransactionId}");
            Seen.Add((provider, providerTransactionId, cancellationToken));
            return Task.FromResult(answer(providerTransactionId));
        }
    }

    private static PaymentChargeTriageResult Triaged(PaymentChargeTriageStatus status, bool conflict = false, PaymentReviewReason? reason = null) => new(status, reason, ConflictMarked: conflict);

    private static PaymentChargeSettlementResult Settled(PaymentChargeSettlementStatus status, PaymentSettlementReview review = PaymentSettlementReview.None) => new(status, Review: review);

    private static (PaymentChargeProcessing Processor, Log Log, TriageStore Triage, SettlementStore Settlement) Build(
        Func<string, PaymentChargeTriageResult>? triage = null, Func<string, PaymentChargeSettlementResult>? settle = null, params PaymentChargeRecordStatus[] capture)
    {
        var log = new Log();
        var verifier = new PaymentChargeVerifier(new Attempts(), new Merchants());
        var triageStore = new TriageStore(log, triage ?? (_ => Triaged(PaymentChargeTriageStatus.AwaitingApply)));
        var settlementStore = new SettlementStore(log, settle ?? (_ => Settled(PaymentChargeSettlementStatus.Settled)));
        var processor = new PaymentChargeProcessing(new PaymentChargeCapture(verifier, new Known(), new CaptureStore(log, capture), new FixedClock()), triageStore, settlementStore);
        return (processor, log, triageStore, settlementStore);
    }

    [Fact]
    public void The_processor_has_no_eligibility_store_to_call()
    {
        var parameters = typeof(PaymentChargeProcessing).GetConstructors().Single().GetParameters().Select(parameter => parameter.ParameterType).ToArray();

        Assert.Equal([typeof(PaymentChargeCapture), typeof(IPaymentChargeTriageStore), typeof(IPaymentChargeSettlementStore)], parameters);
    }

    [Theory]
    [InlineData(PaymentInboxLookupOutcome.Unavailable)]
    [InlineData(PaymentInboxLookupOutcome.Failed)]
    [InlineData(PaymentInboxLookupOutcome.NoGateway)]
    [InlineData(PaymentInboxLookupOutcome.MissingReference)]
    public async Task A_lookup_that_did_not_end_in_an_answer_is_handed_back_and_nothing_is_triaged_or_settled(PaymentInboxLookupOutcome outcome)
    {
        var (processor, log, _, _) = Build();
        var lookup = new PaymentInboxLookup(new PaymentInboxEntry(Guid.NewGuid(), Provider, "evt_1", outcome == PaymentInboxLookupOutcome.MissingReference ? null : Reference, T0), outcome);

        var result = await processor.ProcessAsync(lookup, CancellationToken.None);

        Assert.Equal(outcome, result.Lookup);
        Assert.Equal(PaymentChargeVerificationOutcome.NotVerifiable, result.Verification);
        Assert.Empty(result.Entries);
        Assert.Empty(log.Calls);
    }

    [Fact]
    public async Task A_total_with_no_transaction_and_a_Paid_entry_without_a_usable_id_are_reported_and_nothing_is_written()
    {
        var (processor, log, _, _) = Build();

        var total = await processor.ProcessAsync(Looked(total: 750_000), CancellationToken.None);
        var unidentified = await processor.ProcessAsync(Looked(null, Charge(" ")), CancellationToken.None);

        Assert.Equal(750_000, total.ReportedPaidTotalVnd);
        Assert.Empty(total.Entries);
        Assert.Equal(1, unidentified.UnidentifiedPaidCharges);
        Assert.Empty(unidentified.Entries);
        Assert.Empty(log.Calls);
    }

    [Theory]
    [InlineData(PaymentChargeRecordStatus.EvidenceRecorded, PaymentChargeCaptureOutcome.EvidenceRecorded)]
    [InlineData(PaymentChargeRecordStatus.ConflictMarked, PaymentChargeCaptureOutcome.ConflictMarked)]
    public async Task Evidence_only_and_a_conflict_mark_stop_at_Capture_with_the_reason_kept(PaymentChargeRecordStatus recorded, PaymentChargeCaptureOutcome expected)
    {
        var (processor, log, _, _) = Build(capture: recorded);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal((expected, PaymentChargeProcessingStatus.StoppedAtCapture, null), (entry.Capture, entry.Status, entry.RetryStep));
        Assert.Equal(["capture:tx-1"], log.Calls);
    }

    [Fact]
    public async Task A_Capture_that_ran_out_of_rounds_is_RetryLater_at_Capture_and_is_not_triaged_or_called_again()
    {
        var (processor, log, _, _) = Build(capture: [PaymentChargeRecordStatus.AttemptChanged, PaymentChargeRecordStatus.AttemptChanged, PaymentChargeRecordStatus.AttemptChanged]);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal((PaymentChargeCaptureOutcome.Retry, PaymentChargeProcessingStatus.RetryLater, PaymentChargeProcessingStep.Capture), (entry.Capture, entry.Status, entry.RetryStep));
        Assert.Equal(["capture:tx-1", "capture:tx-1", "capture:tx-1"], log.Calls); // Capture's own three rounds, nothing added by the processor
    }

    [Theory]
    [InlineData(PaymentChargeRecordStatus.ChargeRecorded)]
    [InlineData(PaymentChargeRecordStatus.ProviderPaidAtRecorded)]
    [InlineData(PaymentChargeRecordStatus.Replayed)]
    public async Task A_recorded_a_paid_at_completed_or_replayed_Charge_goes_to_Triage_once(PaymentChargeRecordStatus recorded)
    {
        var (processor, log, triage, _) = Build(_ => Triaged(PaymentChargeTriageStatus.EvidenceOnly), capture: recorded);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal(["capture:tx-1", "triage:tx-1"], log.Calls);
        Assert.Equal(PaymentChargeProcessingStatus.StoppedAtTriage, entry.Status);
        Assert.Equal((Provider, "tx-1"), (triage.Seen[0].Provider, triage.Seen[0].Id));
    }

    [Theory]
    [InlineData(PaymentChargeTriageStatus.Classified)]
    [InlineData(PaymentChargeTriageStatus.AlreadyClassified)]
    [InlineData(PaymentChargeTriageStatus.EvidenceOnly)]
    [InlineData(PaymentChargeTriageStatus.NotFound)]
    [InlineData(PaymentChargeTriageStatus.ReviewRequired)]
    [InlineData(PaymentChargeTriageStatus.AwaitingReview)]
    [InlineData(PaymentChargeTriageStatus.AwaitingLinkReview)]
    public async Task A_Triage_answer_that_is_not_waiting_for_Tx_D_stops_there_with_the_answer_kept(PaymentChargeTriageStatus status)
    {
        var answer = Triaged(status, reason: PaymentReviewReason.Mismatch);
        var (processor, log, _, _) = Build(_ => answer);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal(PaymentChargeProcessingStatus.StoppedAtTriage, entry.Status);
        Assert.Same(answer, entry.Triage);
        Assert.Null(entry.Settlement);
        Assert.Equal(["capture:tx-1", "triage:tx-1"], log.Calls);
    }

    [Theory]
    [InlineData(PaymentChargeTriageStatus.AwaitingApply)]
    [InlineData(PaymentChargeTriageStatus.AlreadyDecided)]
    public async Task A_conflict_flag_on_the_Triage_answer_stops_before_Tx_D_whatever_the_status(PaymentChargeTriageStatus status)
    {
        var (processor, log, _, _) = Build(_ => Triaged(status, conflict: true));

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal(PaymentChargeProcessingStatus.StoppedAtTriage, entry.Status);
        Assert.Equal(["capture:tx-1", "triage:tx-1"], log.Calls);
    }

    [Theory]
    [InlineData(PaymentChargeTriageStatus.AwaitingApply)]
    [InlineData(PaymentChargeTriageStatus.AlreadyDecided)]
    public async Task A_Charge_waiting_for_Tx_D_or_decided_already_goes_to_the_one_Tx_D_exactly_once_and_its_answer_is_handed_on_whole(PaymentChargeTriageStatus status)
    {
        var settled = new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.Settled, Guid.NewGuid(), Guid.NewGuid());
        var (processor, log, _, settlement) = Build(_ => Triaged(status), _ => settled);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal(["capture:tx-1", "triage:tx-1", "settle:tx-1"], log.Calls);
        Assert.Equal((PaymentChargeProcessingStatus.Settlement, null), (entry.Status, entry.RetryStep));
        Assert.Same(settled, entry.Settlement);
        Assert.Equal((Provider, "tx-1"), (settlement.Seen[0].Provider, settlement.Seen[0].Id));
    }

    [Theory]
    [InlineData(PaymentChargeSettlementStatus.AlreadySettled, PaymentSettlementReview.None)]
    [InlineData(PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.ReplayInconsistent)]
    [InlineData(PaymentChargeSettlementStatus.Settled, PaymentSettlementReview.None)]
    [InlineData(PaymentChargeSettlementStatus.OutsideWindow, PaymentSettlementReview.None)]
    [InlineData(PaymentChargeSettlementStatus.NoStockLate, PaymentSettlementReview.None)]
    [InlineData(PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.StopSell)]
    [InlineData(PaymentChargeSettlementStatus.EvidenceOnly, PaymentSettlementReview.None)]
    [InlineData(PaymentChargeSettlementStatus.NotFound, PaymentSettlementReview.None)]
    public async Task Every_other_Tx_D_answer_is_handed_on_as_given_and_a_damaged_replay_is_not_repaired_or_retried(PaymentChargeSettlementStatus status, PaymentSettlementReview review)
    {
        var answer = Settled(status, review);
        var (processor, log, _, _) = Build(_ => Triaged(PaymentChargeTriageStatus.AlreadyDecided), _ => answer);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal((PaymentChargeProcessingStatus.Settlement, null), (entry.Status, entry.RetryStep));
        Assert.Same(answer, entry.Settlement);
        Assert.Equal(["capture:tx-1", "triage:tx-1", "settle:tx-1"], log.Calls);
    }

    [Fact]
    public async Task A_wait_keeps_its_reason_and_deadline_and_is_not_called_a_success_or_a_retry()
    {
        var deadline = T0.AddMinutes(30);
        var answer = new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.Waiting, Wait: PaymentWaitReason.HoldValidStockShort, WaitDeadlineUtc: deadline);
        var (processor, _, _, _) = Build(settle: _ => answer);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal(PaymentChargeProcessingStatus.Settlement, entry.Status);
        Assert.Equal((PaymentChargeSettlementStatus.Waiting, PaymentWaitReason.HoldValidStockShort, deadline), (entry.Settlement!.Status, entry.Settlement.Wait, entry.Settlement.WaitDeadlineUtc));
    }

    [Fact]
    public async Task A_Triage_that_ran_out_of_rounds_is_RetryLater_at_Triage_with_its_answer_kept_and_Tx_D_is_not_called()
    {
        var answer = Triaged(PaymentChargeTriageStatus.LinkChanged);
        var (processor, log, triage, _) = Build(_ => answer);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal((PaymentChargeProcessingStatus.RetryLater, PaymentChargeProcessingStep.Triage), (entry.Status, entry.RetryStep));
        Assert.Same(answer, entry.Triage);
        Assert.Equal(["capture:tx-1", "triage:tx-1"], log.Calls);
        Assert.Single(triage.Seen);
    }

    [Fact]
    public async Task A_Tx_D_that_ran_out_of_rounds_is_RetryLater_at_Settle_with_both_answers_kept_and_is_asked_once()
    {
        var triaged = Triaged(PaymentChargeTriageStatus.AwaitingApply);
        var settled = Settled(PaymentChargeSettlementStatus.LinkChanged);
        var (processor, log, _, settlement) = Build(_ => triaged, _ => settled);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal((PaymentChargeProcessingStatus.RetryLater, PaymentChargeProcessingStep.Settle), (entry.Status, entry.RetryStep));
        Assert.Same(triaged, entry.Triage);
        Assert.Same(settled, entry.Settlement);
        Assert.Equal(["capture:tx-1", "triage:tx-1", "settle:tx-1"], log.Calls);
        Assert.Single(settlement.Seen);
    }

    [Fact]
    public async Task A_clock_behind_a_stored_row_is_RetryLater_at_Settle_with_the_reason_kept()
    {
        var settled = Settled(PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.ClockBehindStoredRow);
        var (processor, _, _, _) = Build(settle: _ => settled);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal((PaymentChargeProcessingStatus.RetryLater, PaymentChargeProcessingStep.Settle), (entry.Status, entry.RetryStep));
        Assert.Equal(PaymentSettlementReview.ClockBehindStoredRow, entry.Settlement!.Review);
    }

    [Fact]
    public async Task A_NotEligible_answer_whose_gate_would_classify_wrote_nothing_and_is_RetryLater_at_Triage()
    {
        var settled = new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.NotEligible, Eligibility: new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.NotEligible, Triaged(PaymentChargeTriageStatus.Classified, reason: PaymentReviewReason.Mismatch)));
        var (processor, log, _, _) = Build(settle: _ => settled);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal((PaymentChargeProcessingStatus.RetryLater, PaymentChargeProcessingStep.Triage), (entry.Status, entry.RetryStep));
        Assert.Same(settled, entry.Settlement);
        Assert.Equal(["capture:tx-1", "triage:tx-1", "settle:tx-1"], log.Calls); // no hidden second Triage
    }

    [Theory]
    [InlineData(PaymentChargeTriageStatus.AlreadyClassified)]
    [InlineData(PaymentChargeTriageStatus.AwaitingReview)]
    [InlineData(PaymentChargeTriageStatus.ReviewRequired)]
    public async Task A_NotEligible_answer_with_any_other_gate_is_a_settlement_answer_not_a_retry(PaymentChargeTriageStatus gate)
    {
        var settled = new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.NotEligible, Eligibility: new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.NotEligible, Triaged(gate)));
        var (processor, _, _, _) = Build(settle: _ => settled);

        var entry = Assert.Single((await processor.ProcessAsync(Looked(null, Charge("tx-1")), CancellationToken.None)).Entries);

        Assert.Equal((PaymentChargeProcessingStatus.Settlement, null), (entry.Status, entry.RetryStep));
    }

    [Fact]
    public async Task Capture_finishes_first_then_each_Charge_is_triaged_and_settled_in_Capture_order_before_the_next()
    {
        var (processor, log, _, _) = Build();

        var result = await processor.ProcessAsync(Looked(null, Charge("tx-b"), Charge("tx-a")), CancellationToken.None);

        Assert.Equal(["capture:tx-b", "capture:tx-a", "triage:tx-b", "settle:tx-b", "triage:tx-a", "settle:tx-a"], log.Calls);
        Assert.Equal(["tx-b", "tx-a"], result.Entries.Select(entry => entry.ProviderTransactionId));
    }

    [Fact]
    public async Task One_Charge_that_must_be_retried_does_not_stop_or_change_an_independent_one_in_the_same_lookup()
    {
        var (processor, log, _, _) = Build(
            id => id == "tx-1" ? Triaged(PaymentChargeTriageStatus.LinkChanged) : Triaged(PaymentChargeTriageStatus.AwaitingApply),
            id => id == "tx-2" ? Settled(PaymentChargeSettlementStatus.LinkChanged) : Settled(PaymentChargeSettlementStatus.Settled));

        var result = await processor.ProcessAsync(Looked(null, Charge("tx-1"), Charge("tx-2"), Charge("tx-3")), CancellationToken.None);

        Assert.Equal(
            [(PaymentChargeProcessingStatus.RetryLater, PaymentChargeProcessingStep.Triage), (PaymentChargeProcessingStatus.RetryLater, PaymentChargeProcessingStep.Settle), (PaymentChargeProcessingStatus.Settlement, (PaymentChargeProcessingStep?)null)],
            result.Entries.Select(entry => (entry.Status, entry.RetryStep)));
        Assert.Equal(["capture:tx-1", "capture:tx-2", "capture:tx-3", "triage:tx-1", "triage:tx-2", "settle:tx-2", "triage:tx-3", "settle:tx-3"], log.Calls);
    }

    [Fact]
    public async Task A_second_Charge_is_asked_after_the_first_has_finished_so_it_can_be_classified_by_what_the_first_wrote()
    {
        var firstSettled = false;
        var (processor, _, _, _) = Build(
            id => id == "tx-1" ? Triaged(PaymentChargeTriageStatus.AwaitingApply) : Triaged(firstSettled ? PaymentChargeTriageStatus.Classified : PaymentChargeTriageStatus.AwaitingApply, reason: PaymentReviewReason.SecondCharge),
            id =>
            {
                firstSettled = id == "tx-1";
                return Settled(PaymentChargeSettlementStatus.Settled);
            });

        var result = await processor.ProcessAsync(Looked(null, Charge("tx-1"), Charge("tx-2")), CancellationToken.None);

        Assert.Equal(PaymentChargeProcessingStatus.Settlement, result.Entries[0].Status);
        Assert.Equal((PaymentChargeProcessingStatus.StoppedAtTriage, PaymentReviewReason.SecondCharge), (result.Entries[1].Status, result.Entries[1].Triage!.Reason));
    }

    [Fact]
    public async Task The_same_id_twice_in_one_answer_is_one_entry_so_it_is_processed_once()
    {
        var (processor, log, _, _) = Build();

        var result = await processor.ProcessAsync(Looked(null, Charge("tx-1"), Charge("tx-1")), CancellationToken.None);

        Assert.Single(result.Entries);
        Assert.Equal(["capture:tx-1", "triage:tx-1", "settle:tx-1"], log.Calls);
    }

    [Fact]
    public async Task The_cancellation_token_reaches_every_store_and_a_cancelled_one_leaves_the_processor_with_nothing_swallowed()
    {
        using var source = new CancellationTokenSource();
        var (processor, log, triage, settlement) = Build();

        await processor.ProcessAsync(Looked(null, Charge("tx-1")), source.Token);

        Assert.Equal(source.Token, triage.Seen[0].Token);
        Assert.Equal(source.Token, settlement.Seen[0].Token);

        await source.CancelAsync();
        log.Calls.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessAsync(Looked(null, Charge("tx-2")), source.Token));
        Assert.DoesNotContain("triage:tx-2", log.Calls);
        Assert.DoesNotContain("settle:tx-2", log.Calls);
    }

    [Fact]
    public async Task A_store_failure_is_not_caught_and_later_Charges_are_not_started()
    {
        var (processor, log, _, _) = Build(id => id == "tx-1" ? throw new InvalidOperationException("store failed") : Triaged(PaymentChargeTriageStatus.AwaitingApply));

        await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(Looked(null, Charge("tx-1"), Charge("tx-2")), CancellationToken.None));

        Assert.Equal(["capture:tx-1", "capture:tx-2"], log.Calls.Where(call => call.StartsWith("capture", StringComparison.Ordinal)).ToArray());
        Assert.DoesNotContain("settle:tx-1", log.Calls);
        Assert.DoesNotContain("triage:tx-2", log.Calls);
    }
}
