using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.UnitTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16D: what the capture hands the store for one finished lookup, with stub readers and a stub store (the real durable write, the locks and the rollback are covered on PostgreSQL). The currency is compared exactly as it came, the clock is read once per capture,
/// and a ground that is missing means evidence only, never a guess.
/// </summary>
public sealed class PaymentChargeCaptureTests
{
    private const string Provider = "fake-test";
    private const string Reference = "ref_synthetic";
    private const string Merchant = "merchant-synthetic";
    private const long Payable = 1_000_000;
    private static readonly Guid AttemptId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PropertyId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-09T03:00:00Z");

    private static GatewayCharge Charge(string id = "tx-1", GatewayChargeState state = GatewayChargeState.Paid, long amount = Payable, string currency = "VND", string merchant = Merchant) =>
        new(id, state, amount, currency, merchant);

    private static PaymentInboxLookup Looked(params GatewayCharge[] charges) =>
        new(new PaymentInboxEntry(Guid.NewGuid(), Provider, "evt_1", Reference, T0.AddHours(-1)), PaymentInboxLookupOutcome.Looked, new GatewayReferenceStatus(Reference, charges, null));

    private sealed class Attempts(Func<PaymentAttemptSnapshot?> found) : IPaymentAttemptSnapshotReader
    {
        public Task<PaymentAttemptSnapshot?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken) => Task.FromResult(found());
    }

    private sealed class Merchants(string? expected) : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) => Task.FromResult(expected);
    }

    private sealed class Known(bool known) : IPaymentKnownMerchants
    {
        public int Asked { get; private set; }

        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(known);
        }
    }

    private sealed class Store(params PaymentChargeRecordStatus[] script) : IPaymentChargeStore
    {
        private int _next;

        public List<PaymentChargeObservation> Seen { get; } = [];

        public Task<PaymentChargeRecordStatus> RecordAsync(PaymentChargeObservation observation, CancellationToken cancellationToken)
        {
            Seen.Add(observation);
            return Task.FromResult(_next < script.Length ? script[_next++] : PaymentChargeRecordStatus.ChargeRecorded);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow() => T0.AddMinutes(Reads++);
    }

    private static (PaymentChargeCapture Capture, Store Store, Clock Clock, Known Known) Build(bool attempt = true, string? expected = Merchant, bool known = true, params PaymentChargeRecordStatus[] script)
    {
        var store = new Store(script);
        var clock = new Clock();
        var knownMerchants = new Known(known);
        var verifier = new PaymentChargeVerifier(new Attempts(() => attempt ? new PaymentAttemptSnapshot(AttemptId, PropertyId, Payable) : null), new Merchants(expected));
        return (new PaymentChargeCapture(verifier, knownMerchants, store, clock), store, clock, knownMerchants);
    }

    [Fact]
    public async Task A_matching_Paid_transaction_is_grounded_and_carries_the_attempt_and_the_reported_values()
    {
        var (capture, store, _, known) = Build();

        var result = await capture.CaptureAsync(Looked(Charge()), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.Equal(new PaymentChargeObservation(Provider, Reference, "tx-1", Payable, "VND", Merchant, AttemptId, true, PaymentChargeReview.None, false, T0), seen);
        Assert.Equal(new PaymentChargeCaptureEntry("tx-1", PaymentChargeCaptureOutcome.ChargeRecorded), Assert.Single(result.Entries));
        Assert.Equal(0, known.Asked); // with an attempt the expected merchant of its Property is the basis
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("vnd")]
    [InlineData(" VND")]
    [InlineData("VND ")]
    [InlineData("Vnd")]
    public async Task A_currency_that_is_not_exactly_VND_is_evidence_only_and_stored_as_reported(string currency)
    {
        var (capture, store, _, _) = Build();

        await capture.CaptureAsync(Looked(Charge(currency: currency)), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.False(seen.ChargeGrounded);
        Assert.Equal(PaymentChargeReview.CurrencyNotVnd, seen.Review);
        Assert.Equal(currency, seen.ReportedCurrency);
        Assert.Equal(Payable, seen.ReportedAmount); // no conversion
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    [InlineData(PaymentAmountRules.MaxTotalAmount + 1)]
    public async Task An_amount_that_is_not_a_supported_whole_dong_is_evidence_only(long amount)
    {
        var (capture, store, _, _) = Build();

        await capture.CaptureAsync(Looked(Charge(amount: amount)), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.False(seen.ChargeGrounded);
        Assert.Equal(PaymentChargeReview.AmountNotRepresentable, seen.Review);
        Assert.Equal(amount, seen.ReportedAmount);
    }

    [Fact]
    public async Task An_amount_that_differs_from_the_payable_amount_is_still_grounded_because_the_mismatch_is_decided_later()
    {
        var (capture, store, _, _) = Build();

        await capture.CaptureAsync(Looked(Charge(amount: Payable + 1)), CancellationToken.None);

        Assert.True(Assert.Single(store.Seen).ChargeGrounded);
    }

    [Fact]
    public async Task A_merchant_that_is_not_the_expected_one_is_evidence_only()
    {
        var (capture, store, _, _) = Build();

        await capture.CaptureAsync(Looked(Charge(merchant: "someone-else")), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.False(seen.ChargeGrounded);
        Assert.Equal(PaymentChargeReview.MerchantMismatch, seen.Review);
    }

    [Fact]
    public async Task An_attempt_whose_Property_has_no_expected_merchant_gives_evidence_only_with_no_merchant_basis()
    {
        var (capture, store, _, _) = Build(expected: null);

        await capture.CaptureAsync(Looked(Charge()), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.False(seen.ChargeGrounded);
        Assert.Equal(PaymentChargeReview.NoMerchantBasis, seen.Review);
        Assert.Equal(AttemptId, seen.AttemptId);
    }

    [Theory]
    [InlineData(true, true, null)]
    [InlineData(false, false, PaymentChargeReview.NoMerchantBasis)]
    public async Task With_no_attempt_a_charge_needs_a_merchant_the_server_recognises_and_carries_no_attempt(bool known, bool grounded, PaymentChargeReview? review)
    {
        var (capture, store, _, knownMerchants) = Build(attempt: false, known: known);

        await capture.CaptureAsync(Looked(Charge()), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.Null(seen.AttemptId);
        Assert.Equal(grounded, seen.ChargeGrounded);
        Assert.Equal(review ?? PaymentChargeReview.None, seen.Review);
        Assert.Equal(1, knownMerchants.Asked);
    }

    [Fact]
    public async Task One_id_reported_twice_with_different_data_is_kept_with_its_first_copy_and_a_conflict_and_no_charge()
    {
        var (capture, store, _, _) = Build();

        await capture.CaptureAsync(Looked(Charge(amount: 5), Charge(amount: 6)), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.True(seen.Conflicting);
        Assert.False(seen.ChargeGrounded);
        Assert.Equal(5, seen.ReportedAmount);
    }

    [Fact]
    public async Task Only_Paid_transactions_with_a_storable_id_are_written_and_the_others_are_counted_or_ignored()
    {
        var (capture, store, _, _) = Build();

        var result = await capture.CaptureAsync(Looked(Charge("tx-1"), Charge("tx-2", GatewayChargeState.Pending), Charge("tx-3", GatewayChargeState.Failed), Charge(" "), Charge("tx-4")), CancellationToken.None);

        Assert.Equal(["tx-1", "tx-4"], store.Seen.Select(seen => seen.ProviderTransactionId));
        Assert.Equal(1, result.UnidentifiedPaidCharges);
    }

    /// <summary>The unstorable values are built here, not passed as test data, so no test display name (and no TRX) carries them.</summary>
    private static string Bad(string kind) => kind switch
    {
        "empty" => "",
        "spaces" => "   ",
        "long" => new string('X', 200),
        "control" => "AB\u0007C",
        "newline" => "A\nB",
        "nul" => "A\0B",
        "surrogate" => "A\uD800B",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static TheoryData<string> BadKinds => new() { "empty", "spaces", "long", "control", "newline", "nul", "surrogate" };

    [Theory]
    [MemberData(nameof(BadKinds))]
    public async Task A_currency_that_cannot_be_stored_keeps_the_observation_as_NULL_with_its_own_flag_and_no_Charge(string kind)
    {
        var (capture, store, _, _) = Build(script: [PaymentChargeRecordStatus.EvidenceRecorded]);

        var result = await capture.CaptureAsync(Looked(Charge(currency: Bad(kind))), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.Null(seen.ReportedCurrency);
        Assert.Equal(PaymentChargeReview.CurrencyUnrecordable, seen.Review); // one flag for the field: not also CurrencyNotVnd
        Assert.False(seen.ChargeGrounded);
        Assert.Equal((Payable, Merchant, AttemptId, T0, "tx-1"), (seen.ReportedAmount, seen.ReportedMerchant, seen.AttemptId, seen.ObservedAtUtc, seen.ProviderTransactionId));
        Assert.Equal(PaymentChargeCaptureOutcome.EvidenceRecorded, Assert.Single(result.Entries).Outcome);
    }

    [Theory]
    [MemberData(nameof(BadKinds))]
    public async Task A_merchant_that_cannot_be_stored_keeps_the_observation_as_NULL_with_its_own_flag_and_no_Charge(string kind)
    {
        var (capture, store, _, known) = Build(script: [PaymentChargeRecordStatus.EvidenceRecorded]);

        await capture.CaptureAsync(Looked(Charge(merchant: Bad(kind))), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.Null(seen.ReportedMerchant);
        Assert.Equal(PaymentChargeReview.MerchantUnrecordable, seen.Review); // not also MerchantMismatch: nothing was compared
        Assert.False(seen.ChargeGrounded);
        Assert.Equal(("VND", Payable), (seen.ReportedCurrency, seen.ReportedAmount));
        Assert.Equal(0, known.Asked);
    }

    [Theory]
    [MemberData(nameof(BadKinds))]
    public async Task With_no_attempt_a_merchant_that_cannot_be_stored_is_never_looked_up(string kind)
    {
        var (capture, store, _, known) = Build(attempt: false, known: true, script: [PaymentChargeRecordStatus.EvidenceRecorded]);

        await capture.CaptureAsync(Looked(Charge(merchant: Bad(kind))), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.Null(seen.AttemptId);
        Assert.Equal(PaymentChargeReview.MerchantUnrecordable | PaymentChargeReview.NoMerchantBasis, seen.Review);
        Assert.False(seen.ChargeGrounded);
        Assert.Equal(0, known.Asked); // the value never reaches the lookup
    }

    [Fact]
    public async Task Both_a_currency_and_a_merchant_that_cannot_be_stored_give_both_flags_and_keep_the_amount_and_time()
    {
        var (capture, store, _, known) = Build(script: [PaymentChargeRecordStatus.EvidenceRecorded]);

        await capture.CaptureAsync(Looked(Charge(currency: Bad("control"), merchant: Bad("long"))), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.Equal((null, null, PaymentChargeReview.CurrencyUnrecordable | PaymentChargeReview.MerchantUnrecordable, Payable, T0), (seen.ReportedCurrency, seen.ReportedMerchant, seen.Review, seen.ReportedAmount, seen.ObservedAtUtc));
        Assert.Equal(0, known.Asked);
    }

    [Theory]
    [InlineData(" VND", PaymentChargeReview.CurrencyNotVnd)]
    [InlineData("VND ", PaymentChargeReview.CurrencyNotVnd)]
    public async Task Padding_around_text_is_kept_as_reported_while_only_white_space_is_dropped(string currency, PaymentChargeReview review)
    {
        var (capture, store, _, _) = Build(script: [PaymentChargeRecordStatus.EvidenceRecorded]);

        await capture.CaptureAsync(Looked(Charge(currency: currency)), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.Equal((currency, review), (seen.ReportedCurrency, seen.Review)); // not trimmed, not dropped
    }

    [Fact]
    public async Task Values_exactly_at_the_limits_are_stored_and_one_over_is_dropped()
    {
        var (capture, store, _, _) = Build(expected: new string('M', 128), script: [PaymentChargeRecordStatus.EvidenceRecorded, PaymentChargeRecordStatus.EvidenceRecorded]);

        await capture.CaptureAsync(Looked(Charge(currency: new string('C', 16), merchant: new string('M', 128))), CancellationToken.None);
        await capture.CaptureAsync(Looked(Charge(currency: new string('C', 17), merchant: new string('M', 129))), CancellationToken.None);

        Assert.Equal((new string('C', 16), new string('M', 128)), (store.Seen[0].ReportedCurrency, store.Seen[0].ReportedMerchant));
        Assert.Equal((null, null), (store.Seen[1].ReportedCurrency, store.Seen[1].ReportedMerchant));
    }

    [Fact]
    public async Task The_clock_is_read_once_and_a_retry_after_an_attempt_change_carries_the_same_time()
    {
        var (capture, store, clock, _) = Build(script: [PaymentChargeRecordStatus.AttemptChanged, PaymentChargeRecordStatus.ChargeRecorded]);

        var result = await capture.CaptureAsync(Looked(Charge()), CancellationToken.None);

        Assert.Equal(1, clock.Reads);
        Assert.Equal(2, store.Seen.Count);
        Assert.All(store.Seen, seen => Assert.Equal(T0, seen.ObservedAtUtc));
        Assert.Equal(PaymentChargeCaptureOutcome.ChargeRecorded, Assert.Single(result.Entries).Outcome);
    }

    [Fact]
    public async Task An_attempt_that_keeps_changing_stops_after_three_rounds_and_reports_a_retry()
    {
        var (capture, store, _, _) = Build(script: [PaymentChargeRecordStatus.AttemptChanged, PaymentChargeRecordStatus.AttemptChanged, PaymentChargeRecordStatus.AttemptChanged, PaymentChargeRecordStatus.AttemptChanged]);

        var result = await capture.CaptureAsync(Looked(Charge()), CancellationToken.None);

        Assert.Equal(3, store.Seen.Count);
        Assert.Equal(PaymentChargeCaptureOutcome.Retry, Assert.Single(result.Entries).Outcome);
    }

    [Theory]
    [InlineData(PaymentInboxLookupOutcome.MissingReference)]
    [InlineData(PaymentInboxLookupOutcome.Unavailable)]
    [InlineData(PaymentInboxLookupOutcome.Failed)]
    public async Task A_lookup_that_did_not_end_in_an_answer_writes_nothing(PaymentInboxLookupOutcome outcome)
    {
        var (capture, store, _, _) = Build();
        var entry = Looked(Charge()).Entry;

        var result = await capture.CaptureAsync(new PaymentInboxLookup(entry, outcome, null), CancellationToken.None);

        Assert.Empty(store.Seen);
        Assert.Empty(result.Entries);
        Assert.Equal(PaymentChargeVerificationOutcome.NotVerifiable, result.Verification);
    }

    [Theory]
    [InlineData(PaymentChargeRecordStatus.EvidenceRecorded, PaymentChargeCaptureOutcome.EvidenceRecorded)]
    [InlineData(PaymentChargeRecordStatus.ConflictMarked, PaymentChargeCaptureOutcome.ConflictMarked)]
    [InlineData(PaymentChargeRecordStatus.Replayed, PaymentChargeCaptureOutcome.Replayed)]
    public async Task The_stores_answer_is_reported_per_transaction(PaymentChargeRecordStatus status, PaymentChargeCaptureOutcome expected)
    {
        var (capture, _, _, _) = Build(script: [status]);

        var result = await capture.CaptureAsync(Looked(Charge()), CancellationToken.None);

        Assert.Equal(expected, Assert.Single(result.Entries).Outcome);
    }

    // ---------- PR16G: the provider's paid-at ----------

    [Fact]
    public async Task The_observation_carries_the_providers_paid_at_in_UTC_and_the_time_the_capture_observed_stays_its_own()
    {
        var paid = DateTimeOffset.Parse("2026-12-09T09:58:00+07:00");
        var (capture, store, _, _) = Build();

        await capture.CaptureAsync(Looked(Charge() with { ProviderPaidAtUtc = paid }, Charge("tx-2")), CancellationToken.None);

        Assert.Equal(DateTimeOffset.Parse("2026-12-09T02:58:00Z"), store.Seen[0].ProviderPaidAtUtc);
        Assert.Equal(TimeSpan.Zero, store.Seen[0].ProviderPaidAtUtc!.Value.Offset);
        Assert.Null(store.Seen[1].ProviderPaidAtUtc);
        Assert.All(store.Seen, seen => Assert.Equal(T0, seen.ObservedAtUtc));
    }

    [Fact]
    public async Task Two_different_paid_ats_for_one_id_reach_the_store_as_a_conflict_that_keeps_the_first()
    {
        var first = DateTimeOffset.Parse("2026-12-09T02:58:00Z");
        var (capture, store, _, _) = Build();

        await capture.CaptureAsync(Looked(Charge() with { ProviderPaidAtUtc = first }, Charge() with { ProviderPaidAtUtc = first.AddSeconds(5) }), CancellationToken.None);

        var seen = Assert.Single(store.Seen);
        Assert.True(seen.Conflicting);
        Assert.False(seen.ChargeGrounded);
        Assert.Equal(first, seen.ProviderPaidAtUtc);
    }

    [Fact]
    public async Task A_paid_at_recorded_by_the_store_is_reported_as_its_own_outcome()
    {
        var (capture, _, _, _) = Build(script: [PaymentChargeRecordStatus.ProviderPaidAtRecorded]);

        var result = await capture.CaptureAsync(Looked(Charge() with { ProviderPaidAtUtc = DateTimeOffset.Parse("2026-12-09T02:58:00Z") }), CancellationToken.None);

        Assert.Equal(PaymentChargeCaptureOutcome.ProviderPaidAtRecorded, Assert.Single(result.Entries).Outcome);
    }
}
