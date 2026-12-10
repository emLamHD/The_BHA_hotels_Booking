using TheBha.Application.Payments;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;
using TheBha.Domain.Promotions;

namespace TheBha.UnitTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16H: the parts of Tx D that need no I/O (<see cref="PaymentSettlementRules"/>). The folio PostingKey (a fixed shape inside the 128-character limit, one key per (provider, transaction id) pair whatever the characters),
/// the provider's paid-at moment against the lifecycle at the stored microsecond precision, and whether the Hold, the attempt and the Charge describe one price, for the full amount, the rounded deposit and a promotion.
/// </summary>
public sealed class PaymentChargeSettlementRulesTests
{
    private static readonly DateTimeOffset Created = new(2026, 12, 9, 3, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', 64);
    private static readonly DateOnly CheckIn = new(2026, 12, 20);

    private static InventoryHold NewHold(decimal unit = 1_000_001m, decimal? list = null, int nights = 1, int rooms = 1, AppliedPromotionSnapshot? promotion = null) =>
        new(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), rooms, null, "Guest", "guest@example.com", "+84 912 345 678", CheckIn, CheckIn.AddDays(nights), 1, 0, "VND", Created, Hash, Hash, Hash,
            Enumerable.Range(0, nights).Select(offset => new NightlyCommitmentSnapshot(CheckIn.AddDays(offset), Guid.NewGuid(), unit, list)).ToArray(),
            promotion);

    private static PaymentAttempt NewAttempt(InventoryHold hold, PaymentOption option = PaymentOption.Full) =>
        new(Guid.NewGuid(), hold, option, null, Hash, Hash, Hash, Hash, "fake", "ref-1", Created);

    private static PaymentTransaction NewCharge(PaymentAttempt attempt, long? amount = null) =>
        PaymentTransaction.NewCharge(Guid.NewGuid(), "fake", "ref-1", "tx-1", amount ?? attempt.PayableAmount, "VND", attempt.Id, Created.AddMinutes(5));

    // ---------- the folio PostingKey ----------

    [Fact]
    public void The_posting_key_has_a_fixed_shape_inside_the_folio_limit_and_is_stable()
    {
        var key = PaymentSettlementRules.PostingKey("fake-test", "txn_1");

        Assert.StartsWith("payment:sha256:", key, StringComparison.Ordinal);
        Assert.Equal(15 + 64, key.Length);
        Assert.Matches("^payment:sha256:[0-9a-f]{64}$", key);
        Assert.Equal(key, PaymentSettlementRules.PostingKey("fake-test", "txn_1"));
        Assert.True(PaymentSettlementRules.PostingKey(new string('p', PaymentFieldLimits.Provider), new string('t', PaymentFieldLimits.ProviderTransactionId)).Length <= BookingFieldLimits.PostingKey);
    }

    [Theory]
    [InlineData("a:b", "c", "a", "b:c")]
    [InlineData("a", "bc", "ab", "c")]
    [InlineData("fake", "txn_1", "fake", "TXN_1")]
    [InlineData("fake", "txn_1", "fake", "txn_1 ")]
    public void Two_different_provider_and_transaction_pairs_never_share_a_key(string provider1, string txn1, string provider2, string txn2) =>
        Assert.NotEqual(PaymentSettlementRules.PostingKey(provider1, txn1), PaymentSettlementRules.PostingKey(provider2, txn2));

    [Fact]
    public void An_empty_identity_has_no_key()
    {
        Assert.Throws<ArgumentException>(() => PaymentSettlementRules.PostingKey("", "txn_1"));
        Assert.Throws<ArgumentException>(() => PaymentSettlementRules.PostingKey("fake", ""));
    }

    // ---------- the provider's paid-at moment ----------

    private static readonly DateTimeOffset AttemptCreated = new DateTimeOffset(2026, 12, 9, 3, 0, 0, 123, 456, TimeSpan.Zero).AddTicks(7);
    private static readonly DateTimeOffset FirstObserved = AttemptCreated.AddMinutes(5);
    private static readonly DateTimeOffset Now = FirstObserved.AddMinutes(1);

    [Theory]
    [InlineData(0, true)] // exactly when the attempt was created, at the stored precision
    [InlineData(60, true)]
    [InlineData(300, true)] // exactly the first Paid observation
    [InlineData(-1, false)] // a microsecond before the attempt existed
    [InlineData(301, false)] // after the first Paid observation
    public void The_provider_paid_moment_must_fit_the_lifecycle_at_the_stored_precision(int secondsAfterCreated, bool fits)
    {
        var paid = PaymentChargeEvidence.NormalizeInstant(AttemptCreated).AddSeconds(secondsAfterCreated);
        if (secondsAfterCreated == -1)
        {
            paid = PaymentChargeEvidence.NormalizeInstant(AttemptCreated).AddTicks(-10);
        }

        Assert.Equal(fits ? PaymentSettlementReview.None : PaymentSettlementReview.PaidAtOutOfRange, PaymentSettlementRules.GatewayTime(paid, AttemptCreated, FirstObserved));
    }

    [Fact]
    public void Sub_microsecond_noise_and_another_offset_are_the_same_instant_and_a_missing_moment_is_never_replaced()
    {
        var created = PaymentChargeEvidence.NormalizeInstant(AttemptCreated);
        Assert.Equal(PaymentSettlementReview.None, PaymentSettlementRules.GatewayTime(created.AddTicks(9).ToOffset(TimeSpan.FromHours(7)).AddTicks(-9), AttemptCreated, FirstObserved));
        Assert.Equal(PaymentSettlementReview.GatewayTimeMissing, PaymentSettlementRules.GatewayTime(null, AttemptCreated, FirstObserved));
    }

    // ---------- one price ----------

    [Fact]
    public void A_full_payment_and_a_rounded_deposit_that_match_the_Hold_have_no_issue()
    {
        var full = NewHold(unit: 1_500_000m, nights: 2, rooms: 2);
        var fullAttempt = NewAttempt(full);
        Assert.Equal(6_000_000, fullAttempt.TotalAmount);
        Assert.Equal(PaymentSettlementReview.None, PaymentSettlementRules.Snapshot(fullAttempt, NewCharge(fullAttempt), full));

        var deposit = NewHold(unit: 1_000_001m);
        var depositAttempt = NewAttempt(deposit, PaymentOption.Deposit30);
        Assert.Equal(300_001, depositAttempt.PayableAmount); // ceil(30% of 1 000 001)
        Assert.Equal(PaymentSettlementReview.None, PaymentSettlementRules.Snapshot(depositAttempt, NewCharge(depositAttempt), deposit));
    }

    [Fact]
    public void A_Charge_a_total_or_a_Hold_that_differs_is_a_snapshot_mismatch()
    {
        var hold = NewHold();
        var attempt = NewAttempt(hold);

        Assert.Equal(PaymentSettlementReview.SnapshotMismatch, PaymentSettlementRules.Snapshot(attempt, NewCharge(attempt, attempt.PayableAmount - 1), hold));
        Assert.Equal(PaymentSettlementReview.SnapshotMismatch, PaymentSettlementRules.Snapshot(attempt, NewCharge(attempt, attempt.PayableAmount + 1), hold));
        Assert.Equal(PaymentSettlementReview.SnapshotMismatch, PaymentSettlementRules.Snapshot(attempt, NewCharge(attempt), NewHold(unit: 1_000_002m)));
        Assert.Equal(PaymentSettlementReview.SnapshotMismatch, PaymentSettlementRules.Snapshot(attempt, NewCharge(attempt), NewHold(nights: 2)));
    }

    [Fact]
    public void A_discount_the_stored_promotion_explains_is_one_price_and_one_it_does_not_explain_is_not()
    {
        var promotion = new AppliedPromotionSnapshot(Guid.NewGuid(), 1, "weekend", "Weekend", PromotionDiscountKind.Percent, 20m, null);
        var promoted = NewHold(unit: 800_000m, list: 1_000_000m, nights: 2, promotion: promotion);
        var attempt = NewAttempt(promoted);
        Assert.Equal(1_600_000, attempt.TotalAmount);
        Assert.Equal(PaymentSettlementReview.None, PaymentSettlementRules.Snapshot(attempt, NewCharge(attempt), promoted));

        // The same Hold read without its promotion row cannot explain the discount: never settled from a half-read Hold.
        var withoutRow = NewHold(unit: 800_000m, list: 1_000_000m, nights: 2, promotion: promotion);
        typeof(InventoryHold).GetProperty(nameof(InventoryHold.PromotionApplication))!.SetValue(withoutRow, null);
        var other = NewAttempt(withoutRow);
        Assert.Equal(PaymentSettlementReview.SnapshotMismatch, PaymentSettlementRules.Snapshot(other, NewCharge(other), withoutRow));
    }

    [Fact]
    public void The_review_reason_of_an_eligibility_answer_follows_the_answer_and_a_passed_check_in_wins_over_an_inactive_property()
    {
        Assert.Equal(PaymentSettlementReview.StopSell, PaymentSettlementRules.ReviewOf(new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.StopSell), false));
        Assert.Equal(PaymentSettlementReview.HoldValidStockShort, PaymentSettlementRules.ReviewOf(new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.HoldValidStockShort), false));
        Assert.Equal(PaymentSettlementReview.InconsistentHold, PaymentSettlementRules.ReviewOf(new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.InconsistentData), false));
        Assert.Equal(PaymentSettlementReview.None, PaymentSettlementRules.ReviewOf(new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.EligibleHoldValid), false));

        PaymentChargeEligibilityResult Stay(PaymentStayIssue issue) => new(PaymentChargeEligibilityStatus.StayNotQualifying, StayIssue: issue);
        Assert.Equal(PaymentSettlementReview.PropertyInactive, PaymentSettlementRules.ReviewOf(Stay(PaymentStayIssue.PropertyInactive), false));
        Assert.Equal(PaymentSettlementReview.RoomTypeInactive, PaymentSettlementRules.ReviewOf(Stay(PaymentStayIssue.RoomTypeInactive), false));
        Assert.Equal(PaymentSettlementReview.CheckInPassed, PaymentSettlementRules.ReviewOf(Stay(PaymentStayIssue.CheckInPassed), false));
        Assert.Equal(PaymentSettlementReview.CheckInPassed, PaymentSettlementRules.ReviewOf(Stay(PaymentStayIssue.PropertyInactive), true)); // known from the Property's own time zone
        Assert.Equal(PaymentSettlementReview.CheckInPassed, PaymentSettlementRules.ReviewOf(Stay(PaymentStayIssue.RoomTypeInactive), true));
    }

    [Fact]
    public void Each_reason_is_either_written_at_once_or_waited_for_and_never_both()
    {
        var written = new[] { PaymentSettlementReview.InconsistentHold, PaymentSettlementReview.SnapshotMismatch, PaymentSettlementReview.StopSell, PaymentSettlementReview.CheckInPassed, PaymentSettlementReview.PaidAtOutOfRange };
        var waited = new[] { PaymentSettlementReview.GatewayTimeMissing, PaymentSettlementReview.HoldValidStockShort, PaymentSettlementReview.PropertyInactive, PaymentSettlementReview.RoomTypeInactive };
        Assert.All(written, review => Assert.True(PaymentSettlementRules.ReasonOf(review) is not null && PaymentSettlementRules.WaitOf(review) is null));
        Assert.All(waited, review => Assert.True(PaymentSettlementRules.WaitOf(review) is not null && PaymentSettlementRules.ReasonOf(review) is null));
        foreach (var other in new[] { PaymentSettlementReview.None, PaymentSettlementReview.WaitExpired, PaymentSettlementReview.ClockBehindStoredRow, PaymentSettlementReview.ReplayInconsistent })
        {
            Assert.Null(PaymentSettlementRules.ReasonOf(other));
            Assert.Null(PaymentSettlementRules.WaitOf(other));
        }
    }

    // ---------- the wait deadline (PR16J D1) ----------

    [Fact]
    public void The_wait_deadline_is_thirty_minutes_after_the_first_observation_unless_the_window_ends_sooner_and_is_reached_at_the_deadline_itself()
    {
        var expires = AttemptCreated.AddMinutes(15);
        var observed = expires.AddMinutes(-2);
        var deadline = PaymentSettlementRules.WaitDeadline(observed, expires);
        Assert.Equal(PaymentChargeEvidence.NormalizeInstant(observed).AddMinutes(30), deadline);
        Assert.False(PaymentSettlementRules.WaitReached(deadline, deadline.AddTicks(-10))); // one microsecond before
        Assert.True(PaymentSettlementRules.WaitReached(deadline, deadline)); // exactly at it
        Assert.True(PaymentSettlementRules.WaitReached(deadline, deadline.AddTicks(10)));
        Assert.True(PaymentSettlementRules.WaitReached(deadline, deadline.AddTicks(9))); // below the stored precision it is the same microsecond
        Assert.False(PaymentSettlementRules.WaitReached(deadline, deadline.AddTicks(-1))); // and a tick before the deadline is the microsecond before it

        // Seen in the last 10 minutes of the 168 hours: the window ends first (D5), 10 minutes after the observation.
        var late = PaymentChargeEvidence.NormalizeInstant(expires) + TimeSpan.FromHours(168) - TimeSpan.FromMinutes(10);
        Assert.Equal(PaymentChargeEvidence.NormalizeInstant(expires) + TimeSpan.FromHours(168), PaymentSettlementRules.WaitDeadline(late, expires));
        // Exactly 30 minutes before the window ends both rules agree.
        var edge = PaymentChargeEvidence.NormalizeInstant(expires) + TimeSpan.FromHours(168) - TimeSpan.FromMinutes(30);
        Assert.Equal(PaymentChargeEvidence.NormalizeInstant(expires) + TimeSpan.FromHours(168), PaymentSettlementRules.WaitDeadline(edge, expires));
    }

    [Fact]
    public void The_wait_deadline_depends_only_on_the_stored_facts_and_the_stored_precision()
    {
        var noisy = FirstObserved.AddTicks(2); // sub-microsecond noise (the fixture already sits 7 ticks into its microsecond) on the stored instant
        Assert.Equal(PaymentSettlementRules.WaitDeadline(FirstObserved, AttemptCreated.AddMinutes(15)), PaymentSettlementRules.WaitDeadline(noisy.ToOffset(TimeSpan.FromHours(7)), AttemptCreated.AddMinutes(15)));
        Assert.Equal(PaymentSettlementRules.WaitDeadline(FirstObserved, AttemptCreated.AddMinutes(15)), PaymentSettlementRules.WaitDeadline(FirstObserved, AttemptCreated.AddMinutes(15))); // a retry computes the same
    }
}
