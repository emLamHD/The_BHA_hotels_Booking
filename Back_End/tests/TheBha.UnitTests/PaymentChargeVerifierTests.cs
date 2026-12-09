using TheBha.Application.Payments;

namespace TheBha.UnitTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16C: what the verifier makes of one finished lookup, with stub readers (the real attempt read and the whole path from a committed inbox row are covered on PostgreSQL). Only a Paid transaction with a storable id is ever compared; the
/// reference, amount, currency and merchant must each be exactly right; nothing is believed that is ambiguous; and nothing here changes, calls the provider or reads an attempt's status.
/// </summary>
public sealed class PaymentChargeVerifierTests
{
    private const string Provider = "fake-test";
    private const string Reference = "ref_synthetic";
    private const string Merchant = "merchant-synthetic";
    private const long Payable = 1_000_000;
    private static readonly Guid AttemptId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PropertyId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static GatewayCharge Charge(string? id = "tx-1", GatewayChargeState state = GatewayChargeState.Paid, long amount = Payable, string? currency = "VND", string? merchant = Merchant) =>
        new(id!, state, amount, currency!, merchant!);

    private static PaymentInboxLookup Looked(IReadOnlyList<GatewayCharge>? charges, long? total = null, string reference = Reference, string statusReference = Reference) =>
        new(new PaymentInboxEntry(Guid.NewGuid(), Provider, "evt_1", reference, DateTimeOffset.Parse("2026-12-09T03:00:00Z")), PaymentInboxLookupOutcome.Looked, new GatewayReferenceStatus(statusReference, charges!, total));

    private sealed class Attempts(PaymentAttemptSnapshot? found) : IPaymentAttemptSnapshotReader
    {
        public List<(string Provider, string Reference)> Asked { get; } = [];

        public Task<PaymentAttemptSnapshot?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Asked.Add((provider, providerReference));
            return Task.FromResult(found);
        }
    }

    private sealed class Merchants(string? expected) : IPaymentExpectedMerchants
    {
        public List<(string Provider, Guid PropertyId)> Asked { get; } = [];

        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Asked.Add((provider, propertyId));
            return Task.FromResult(expected);
        }
    }

    private static (PaymentChargeVerifier Verifier, Attempts Attempts, Merchants Merchants) Build(bool attempt = true, string? merchant = Merchant)
    {
        var attempts = new Attempts(attempt ? new PaymentAttemptSnapshot(AttemptId, PropertyId, Payable) : null);
        var merchants = new Merchants(merchant);
        return (new PaymentChargeVerifier(attempts, merchants), attempts, merchants);
    }

    private static Task<PaymentChargeVerification> VerifyAsync(PaymentInboxLookup lookup, bool attempt = true, string? merchant = Merchant) =>
        Build(attempt, merchant).Verifier.VerifyAsync(lookup, CancellationToken.None);

    [Fact]
    public async Task A_Paid_transaction_with_the_right_amount_currency_and_merchant_matches_and_the_readers_get_the_stored_values()
    {
        var (verifier, attempts, merchants) = Build();

        var result = await verifier.VerifyAsync(Looked([Charge()]), CancellationToken.None);

        Assert.Equal(PaymentChargeVerificationOutcome.Compared, result.Outcome);
        Assert.Equal((AttemptId, PropertyId), (result.AttemptId, result.PropertyId));
        Assert.Equal(new PaymentChargeVerdict("tx-1", PaymentChargeVerdictKind.Matched, PaymentChargeDivergence.None), Assert.Single(result.Verdicts));
        Assert.Equal((Provider, Reference), Assert.Single(attempts.Asked));
        Assert.Equal((Provider, PropertyId), Assert.Single(merchants.Asked));
    }

    [Theory]
    [InlineData(PaymentInboxLookupOutcome.MissingReference)]
    [InlineData(PaymentInboxLookupOutcome.NoGateway)]
    [InlineData(PaymentInboxLookupOutcome.Unavailable)]
    [InlineData(PaymentInboxLookupOutcome.Failed)]
    public async Task A_lookup_that_did_not_end_in_an_answer_is_not_verifiable_and_nothing_is_read(PaymentInboxLookupOutcome outcome)
    {
        var (verifier, attempts, merchants) = Build();
        var entry = Looked([Charge()]).Entry;

        var result = await verifier.VerifyAsync(new PaymentInboxLookup(entry, outcome), CancellationToken.None);

        Assert.Equal(PaymentChargeVerificationOutcome.NotVerifiable, result.Outcome);
        Assert.Empty(result.Verdicts);
        Assert.Empty(attempts.Asked);
        Assert.Empty(merchants.Asked);
    }

    [Theory]
    [InlineData("REF_SYNTHETIC")]
    [InlineData("ref_synthetic ")]
    [InlineData("ref_other")]
    public async Task An_answer_about_another_reference_than_the_stored_one_is_a_reference_mismatch_and_no_attempt_is_read(string answered)
    {
        var (verifier, attempts, merchants) = Build();

        var result = await verifier.VerifyAsync(Looked([Charge()], statusReference: answered), CancellationToken.None);

        Assert.Equal(PaymentChargeVerificationOutcome.ReferenceMismatch, result.Outcome);
        Assert.Empty(result.Verdicts);
        Assert.Empty(attempts.Asked);
        Assert.Empty(merchants.Asked);
    }

    [Fact]
    public async Task No_attempt_for_the_reference_is_its_own_outcome_with_no_verdict_and_the_merchant_is_not_asked()
    {
        var (verifier, _, merchants) = Build(attempt: false);

        var result = await verifier.VerifyAsync(Looked([Charge()]), CancellationToken.None);

        Assert.Equal(PaymentChargeVerificationOutcome.NoAttempt, result.Outcome);
        Assert.Null(result.AttemptId);
        Assert.Empty(result.Verdicts);
        Assert.Empty(merchants.Asked);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Without_an_expected_merchant_there_is_no_basis_and_nothing_matches(string? expected)
    {
        var result = await VerifyAsync(Looked([Charge()]), merchant: expected);

        Assert.Equal(PaymentChargeVerificationOutcome.NoExpectedMerchant, result.Outcome);
        Assert.Equal(AttemptId, result.AttemptId);
        Assert.Empty(result.Verdicts);
    }

    [Theory]
    [InlineData(Payable - 1, "VND", Merchant, PaymentChargeDivergence.Amount)]
    [InlineData(Payable + 1, "VND", Merchant, PaymentChargeDivergence.Amount)]
    [InlineData(Payable, "USD", Merchant, PaymentChargeDivergence.Currency)]
    [InlineData(Payable, "vnd", Merchant, PaymentChargeDivergence.Currency)]
    [InlineData(Payable, " VND", Merchant, PaymentChargeDivergence.Currency)]
    [InlineData(Payable, null, Merchant, PaymentChargeDivergence.Currency)]
    [InlineData(Payable, "VND", "other-merchant", PaymentChargeDivergence.Merchant)]
    [InlineData(Payable, "VND", "MERCHANT-SYNTHETIC", PaymentChargeDivergence.Merchant)]
    [InlineData(Payable, "VND", null, PaymentChargeDivergence.Merchant)]
    [InlineData(Payable + 5, "USD", "other-merchant", PaymentChargeDivergence.Amount | PaymentChargeDivergence.Currency | PaymentChargeDivergence.Merchant)]
    public async Task A_Paid_transaction_that_differs_is_diverged_with_every_difference_listed_and_is_never_a_match(long amount, string? currency, string? merchant, PaymentChargeDivergence expected)
    {
        var result = await VerifyAsync(Looked([Charge(amount: amount, currency: currency, merchant: merchant)]));

        Assert.Equal(PaymentChargeVerificationOutcome.Compared, result.Outcome);
        Assert.Equal(new PaymentChargeVerdict("tx-1", PaymentChargeVerdictKind.Diverged, expected), Assert.Single(result.Verdicts));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_total_without_transactions_makes_no_transaction_and_no_verdict(bool nullList)
    {
        var lookup = Looked(nullList ? null : [], total: Payable);

        var result = await VerifyAsync(lookup);

        Assert.Equal(PaymentChargeVerificationOutcome.Compared, result.Outcome);
        Assert.Empty(result.Verdicts);
        Assert.Equal(0, result.UnidentifiedPaidCharges);
        Assert.Equal(Payable, result.Lookup.Status!.PaidTotalVnd); // reported as it was, never turned into a charge
    }

    [Fact]
    public async Task Pending_Failed_and_Cancelled_transactions_are_not_collected_charges_even_when_everything_else_is_right()
    {
        var result = await VerifyAsync(Looked([Charge("tx-p", GatewayChargeState.Pending), Charge("tx-f", GatewayChargeState.Failed), Charge("tx-c", GatewayChargeState.Cancelled)]));

        Assert.Equal(PaymentChargeVerificationOutcome.Compared, result.Outcome);
        Assert.Empty(result.Verdicts);
        Assert.Equal(0, result.UnidentifiedPaidCharges);
    }

    [Fact]
    public async Task Each_Paid_transaction_keeps_its_own_verdict_in_the_order_listed_and_a_second_one_is_not_judged_here()
    {
        var result = await VerifyAsync(Looked([Charge("tx-2"), Charge("tx-1", amount: Payable - 1), Charge("tx-3", GatewayChargeState.Failed), Charge("tx-4")]));

        Assert.Equal(
            [
                new PaymentChargeVerdict("tx-2", PaymentChargeVerdictKind.Matched, PaymentChargeDivergence.None),
                new PaymentChargeVerdict("tx-1", PaymentChargeVerdictKind.Diverged, PaymentChargeDivergence.Amount),
                new PaymentChargeVerdict("tx-4", PaymentChargeVerdictKind.Matched, PaymentChargeDivergence.None)
            ],
            result.Verdicts);
    }

    [Fact]
    public async Task One_transaction_repeated_with_identical_data_appears_once()
    {
        var result = await VerifyAsync(Looked([Charge(), Charge(), Charge("tx-2"), Charge()]));

        Assert.Equal(["tx-1", "tx-2"], result.Verdicts.Select(verdict => verdict.ProviderTransactionId));
        Assert.All(result.Verdicts, verdict => Assert.Equal(PaymentChargeVerdictKind.Matched, verdict.Kind));
    }

    [Theory]
    [InlineData(GatewayChargeState.Paid, Payable + 1, "VND", Merchant)]
    [InlineData(GatewayChargeState.Paid, Payable, "USD", Merchant)]
    [InlineData(GatewayChargeState.Paid, Payable, "VND", "other-merchant")]
    [InlineData(GatewayChargeState.Failed, Payable, "VND", Merchant)]
    [InlineData(GatewayChargeState.Pending, Payable, "VND", Merchant)]
    public async Task One_transaction_id_with_contradicting_data_is_conflicting_whichever_copy_comes_first(GatewayChargeState state, long amount, string currency, string merchant)
    {
        var other = Charge("tx-1", state, amount, currency, merchant);
        foreach (var charges in new[] { new[] { Charge(), other, Charge("tx-2") }, new[] { other, Charge(), Charge("tx-2") } })
        {
            var result = await VerifyAsync(Looked(charges));

            Assert.Equal(
                [
                    new PaymentChargeVerdict("tx-1", PaymentChargeVerdictKind.Conflicting, PaymentChargeDivergence.None),
                    new PaymentChargeVerdict("tx-2", PaymentChargeVerdictKind.Matched, PaymentChargeDivergence.None)
                ],
                result.Verdicts);
        }
    }

    [Fact]
    public async Task One_transaction_id_that_is_never_Paid_gives_no_verdict_even_with_contradicting_copies()
    {
        var result = await VerifyAsync(Looked([Charge("tx-1", GatewayChargeState.Pending), Charge("tx-1", GatewayChargeState.Failed)]));

        Assert.Empty(result.Verdicts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" tx-1")]
    [InlineData("tx-1 ")]
    [InlineData("tx\n1")]
    public async Task A_Paid_transaction_without_a_storable_id_gets_no_verdict_but_is_counted(string? id)
    {
        var result = await VerifyAsync(Looked([Charge(id), Charge("tx-2")]));

        Assert.Equal("tx-2", Assert.Single(result.Verdicts).ProviderTransactionId);
        Assert.Equal(1, result.UnidentifiedPaidCharges);
    }

    [Fact]
    public async Task An_over_long_id_and_a_null_element_are_handled_without_throwing()
    {
        var result = await VerifyAsync(Looked([Charge(new string('t', 129)), null!, Charge(new string('t', 128))]));

        Assert.Equal(new string('t', 128), Assert.Single(result.Verdicts).ProviderTransactionId);
        Assert.Equal(1, result.UnidentifiedPaidCharges);
    }

    [Fact]
    public async Task The_callers_cancellation_is_honoured_and_not_turned_into_an_outcome()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Build().Verifier.VerifyAsync(Looked([Charge()]), cancelled.Token));
    }

    // ---------- PR16G: the provider's paid-at ----------

    private static readonly DateTimeOffset PaidAt = DateTimeOffset.Parse("2026-12-09T02:59:00Z");

    private static GatewayCharge PaidAtOf(DateTimeOffset? at, string id = "tx-1", GatewayChargeState state = GatewayChargeState.Paid) => Charge(id, state) with { ProviderPaidAtUtc = at };

    [Fact]
    public async Task A_paid_at_is_carried_as_the_UTC_microsecond_instant_and_a_charge_without_one_carries_none()
    {
        var result = await VerifyAsync(Looked([PaidAtOf(new DateTimeOffset(PaidAt.UtcTicks + 7, TimeSpan.Zero).ToOffset(TimeSpan.FromHours(7))), PaidAtOf(null, "tx-2")]));

        Assert.Equal(PaidAt, result.Observed[0].Charge.ProviderPaidAtUtc);
        Assert.Equal(TimeSpan.Zero, result.Observed[0].Charge.ProviderPaidAtUtc!.Value.Offset);
        Assert.Null(result.Observed[1].Charge.ProviderPaidAtUtc);
        Assert.All(result.Observed, observed => Assert.False(observed.Conflicting));
        Assert.All(result.Verdicts, verdict => Assert.Equal(PaymentChargeVerdictKind.Matched, verdict.Kind));
    }

    [Fact]
    public async Task Copies_of_one_id_that_name_the_same_instant_in_other_offsets_or_differ_below_a_microsecond_do_not_conflict()
    {
        var result = await VerifyAsync(Looked([PaidAtOf(PaidAt), PaidAtOf(PaidAt.ToOffset(TimeSpan.FromHours(7))), PaidAtOf(new DateTimeOffset(PaidAt.UtcTicks + 9, TimeSpan.Zero))]));

        var only = Assert.Single(result.Observed);
        Assert.False(only.Conflicting);
        Assert.Equal(PaidAt, only.Charge.ProviderPaidAtUtc);
        Assert.Equal(PaymentChargeVerdictKind.Matched, Assert.Single(result.Verdicts).Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_that_gives_no_paid_at_adds_nothing_and_never_hides_the_one_another_copy_gives(bool missingFirst)
    {
        var copies = missingFirst ? new[] { PaidAtOf(null), PaidAtOf(PaidAt) } : [PaidAtOf(PaidAt), PaidAtOf(null)];

        var result = await VerifyAsync(Looked(copies));

        var only = Assert.Single(result.Observed);
        Assert.False(only.Conflicting);
        Assert.Equal(PaidAt, only.Charge.ProviderPaidAtUtc);
    }

    [Fact]
    public async Task Two_different_known_paid_ats_for_one_id_conflict_and_the_first_listed_is_the_one_kept()
    {
        var result = await VerifyAsync(Looked([PaidAtOf(null), PaidAtOf(PaidAt), PaidAtOf(PaidAt.AddSeconds(1))]));

        var only = Assert.Single(result.Observed);
        Assert.True(only.Conflicting);
        Assert.Equal(PaidAt, only.Charge.ProviderPaidAtUtc);
        Assert.Equal(new PaymentChargeVerdict("tx-1", PaymentChargeVerdictKind.Conflicting, PaymentChargeDivergence.None), Assert.Single(result.Verdicts));
    }

    [Fact]
    public async Task A_paid_at_on_a_transaction_that_is_never_Paid_is_not_a_charge_at_all()
    {
        var result = await VerifyAsync(Looked([PaidAtOf(PaidAt, "tx-p", GatewayChargeState.Pending)]));

        Assert.Empty(result.Observed);
        Assert.Empty(result.Verdicts);
    }
}
