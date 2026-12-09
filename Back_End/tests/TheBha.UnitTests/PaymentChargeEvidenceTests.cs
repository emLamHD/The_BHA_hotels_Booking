using TheBha.Domain.Common;
using TheBha.Domain.Payments;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR16D C1: the evidence model on its own. What can be stored, the NULL and flag pairing, and that a NULL is never taken as proof that two observations are the same.</summary>
public sealed class PaymentChargeEvidenceTests
{
    private static readonly DateTimeOffset T1 = DateTimeOffset.Parse("2026-12-09T03:00:00Z");

    private static PaymentChargeEvidence Record(string? currency = "VND", string? merchant = "m", PaymentChargeReview review = PaymentChargeReview.None, bool conflicting = false) =>
        PaymentChargeEvidence.Record(Guid.NewGuid(), "p", "t1", "r1", 1000, currency, merchant, review, conflicting, T1);

    [Theory]
    [InlineData("VND", true)]
    [InlineData(" VND", true)]
    [InlineData("VND ", true)]
    [InlineData("a b", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("\t", false)]
    [InlineData("A\u0000B", false)]
    [InlineData("A\nB", false)]
    [InlineData("A\u007FB", false)]
    public void CanStore_accepts_padded_text_and_refuses_empty_white_space_control_characters_and_unpaired_surrogates(string value, bool expected) =>
        Assert.Equal(expected, PaymentChargeEvidence.CanStore(value, 16));

    /// <summary>The value is built here, not passed as test data: an emoji in InlineData reaches the test's display name, which the build lists in one spelling and the run reports in another (escaped surrogates), and the CI name gate counts that as two tests.</summary>
    [Fact]
    public void CanStore_accepts_a_valid_surrogate_pair_built_in_code_within_the_limit()
    {
        var emoji = "" + (char)0xD83D + (char)0xDE00;

        Assert.Equal("\U0001F600", emoji); // the very value the removed InlineData row carried
        Assert.True(PaymentChargeEvidence.CanStore(emoji, 16));
    }

    [Fact]
    public void CanStore_refuses_unpaired_surrogates_built_in_code_because_test_data_serialisation_would_repair_them()
    {
        Assert.False(PaymentChargeEvidence.CanStore("A" + (char)0xD800 + "B", 16)); // high surrogate followed by a letter
        Assert.False(PaymentChargeEvidence.CanStore("A" + (char)0xDC00 + "B", 16)); // lone low surrogate
        Assert.False(PaymentChargeEvidence.CanStore("A" + (char)0xD800, 16)); // high surrogate at the end
        Assert.False(PaymentChargeEvidence.CanStore("" + (char)0xDC00 + (char)0xD800, 16)); // pair in the wrong order
        Assert.True(PaymentChargeEvidence.CanStore("A" + (char)0xD83D + (char)0xDE00 + "B", 16));
    }

    [Fact]
    public void CanStore_refuses_null_and_a_value_over_the_limit_and_accepts_one_at_it()
    {
        Assert.False(PaymentChargeEvidence.CanStore(null, 16));
        Assert.True(PaymentChargeEvidence.CanStore(new string('x', 16), 16));
        Assert.False(PaymentChargeEvidence.CanStore(new string('x', 17), 16));
    }

    [Fact]
    public void A_field_is_NULL_exactly_when_its_unrecordable_flag_is_set()
    {
        Assert.Null(Record(currency: null, review: PaymentChargeReview.CurrencyUnrecordable).ReportedCurrency);
        Assert.Null(Record(merchant: null, review: PaymentChargeReview.MerchantUnrecordable).ReportedMerchant);
        Assert.Throws<DomainException>(() => Record(currency: null)); // a NULL with no flag
        Assert.Throws<DomainException>(() => Record(review: PaymentChargeReview.CurrencyUnrecordable)); // a flag with a value
        Assert.Throws<DomainException>(() => Record(merchant: null, review: PaymentChargeReview.CurrencyUnrecordable)); // the wrong flag
        Assert.Throws<DomainException>(() => Record(currency: "  ")); // a value that cannot be stored is not handed to the model
        Assert.Throws<DomainException>(() => Record(review: (PaymentChargeReview)64));
    }

    [Fact]
    public void Reports_is_true_only_when_every_field_is_stored_and_equal_and_never_for_a_NULL()
    {
        var whole = Record();
        Assert.True(whole.Reports("r1", 1000, "VND", "m"));
        Assert.False(whole.Reports("r2", 1000, "VND", "m"));
        Assert.False(whole.Reports("r1", 1001, "VND", "m"));
        Assert.False(whole.Reports("r1", 1000, "vnd", "m"));
        Assert.False(whole.Reports("r1", 1000, null, "m")); // a value stored, a dropped one reported
        Assert.False(whole.Reports("r1", 1000, "VND", null));

        var dropped = Record(currency: null, review: PaymentChargeReview.CurrencyUnrecordable);
        Assert.False(dropped.Reports("r1", 1000, null, "m")); // NULL against NULL proves nothing
        Assert.False(dropped.Reports("r1", 1000, "VND", "m")); // a value where a dropped one was stored
    }

    [Fact]
    public void A_conflict_is_never_marked_before_the_first_observation_and_is_marked_once()
    {
        var row = Record();

        Assert.True(row.MarkConflict(T1.AddMinutes(-5)));
        Assert.Equal(T1, row.ConflictObservedAtUtc);
        Assert.False(row.MarkConflict(T1.AddMinutes(9)));
        Assert.Equal(T1, row.ConflictObservedAtUtc);
    }

    // ---------- PR16G: the provider's paid-at ----------

    private static readonly DateTimeOffset Paid = DateTimeOffset.Parse("2026-12-09T02:59:00Z");

    [Fact]
    public void NormalizeInstant_gives_UTC_and_cuts_below_a_microsecond_without_ever_rounding_up()
    {
        var plus7 = new DateTimeOffset(Paid.UtcTicks + 7, TimeSpan.Zero).ToOffset(TimeSpan.FromHours(7));
        var nearlyNext = new DateTimeOffset(Paid.UtcTicks + 19, TimeSpan.Zero);

        Assert.Equal(new DateTimeOffset(Paid.UtcTicks, TimeSpan.Zero), PaymentChargeEvidence.NormalizeInstant(plus7));
        Assert.Equal(TimeSpan.Zero, PaymentChargeEvidence.NormalizeInstant(plus7).Offset);
        Assert.Equal(Paid.UtcTicks + 10, PaymentChargeEvidence.NormalizeInstant(nearlyNext).UtcTicks);
        Assert.Equal(Paid.UtcTicks, PaymentChargeEvidence.NormalizeInstant(Paid.ToOffset(TimeSpan.FromHours(-5))).UtcTicks);
    }

    [Fact]
    public void Record_stores_the_paid_at_normalised_or_NULL_when_the_provider_gave_none()
    {
        var with = PaymentChargeEvidence.Record(Guid.NewGuid(), "p", "t1", "r1", 1000, "VND", "m", PaymentChargeReview.None, false, T1, new DateTimeOffset(Paid.UtcTicks + 3, TimeSpan.Zero).ToOffset(TimeSpan.FromHours(9)));

        Assert.Equal(Paid, with.ProviderPaidAtUtc);
        Assert.Null(Record().ProviderPaidAtUtc);
        Assert.Equal(T1, with.FirstObservedAtUtc);
    }

    [Fact]
    public void FillProviderPaidAt_sets_a_missing_one_once_and_never_changes_a_stored_one()
    {
        var row = Record();

        Assert.True(row.FillProviderPaidAt(Paid.ToOffset(TimeSpan.FromHours(7))));
        Assert.Equal(Paid, row.ProviderPaidAtUtc);
        Assert.False(row.FillProviderPaidAt(Paid.AddHours(1)));
        Assert.False(row.FillProviderPaidAt(Paid));
        Assert.Equal(Paid, row.ProviderPaidAtUtc);
        Assert.Equal(T1, row.FirstObservedAtUtc);
        Assert.Null(row.ConflictObservedAtUtc);
    }

    [Fact]
    public void PaidAtDiffersFrom_needs_both_sides_to_know_it_and_ignores_offset_and_sub_microsecond_noise()
    {
        var known = PaymentChargeEvidence.Record(Guid.NewGuid(), "p", "t1", "r1", 1000, "VND", "m", PaymentChargeReview.None, false, T1, Paid);
        var unknown = Record();

        Assert.False(known.PaidAtDiffersFrom(null));
        Assert.False(unknown.PaidAtDiffersFrom(null));
        Assert.False(unknown.PaidAtDiffersFrom(Paid));
        Assert.False(known.PaidAtDiffersFrom(Paid.ToOffset(TimeSpan.FromHours(7))));
        Assert.False(known.PaidAtDiffersFrom(new DateTimeOffset(Paid.UtcTicks + 9, TimeSpan.Zero)));
        Assert.True(known.PaidAtDiffersFrom(new DateTimeOffset(Paid.UtcTicks + 10, TimeSpan.Zero)));
        Assert.True(known.PaidAtDiffersFrom(Paid.AddSeconds(-1)));
    }
}
