using TheBha.Application.Payments;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;

namespace TheBha.UnitTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16E: the decision of <see cref="PaymentChargeTriageRules"/>, free of I/O. Branch order (terminal, Confirmed, Mismatch, OutsideWindow, wait), the stored status deciding and never the clock, the consistency checks that keep a Pending Charge
/// unclassified, the 168-hour boundary at both sides, a Charge with no attempt (unknown only when nobody owns the reference), replay of what is already stored, and the one new domain edge.
/// </summary>
public sealed class PaymentChargeTriageTests
{
    private const string Merchant = "merchant-synthetic";
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 3, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', 64);

    private static PaymentAttempt NewAttempt(PaymentAttemptStatus status)
    {
        var hold = new InventoryHold(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, null, "Guest", "guest@example.com", "+84 912 345 678", new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 21), 1, 0, "VND",
            Now, Hash, Hash, Hash, [new NightlyCommitmentSnapshot(new DateOnly(2026, 12, 20), Guid.NewGuid(), 1_000_001m)]);
        var attempt = new PaymentAttempt(Guid.NewGuid(), hold, PaymentOption.Full, null, Hash, Hash, Hash, Hash, "fake", "ref-1", Now);
        var at = Now.AddSeconds(1);
        switch (status)
        {
            case PaymentAttemptStatus.AwaitingPayment: attempt.RecordSession("sess", at); break;
            case PaymentAttemptStatus.Expired: attempt.Expire(at); break;
            case PaymentAttemptStatus.NeedsReview: attempt.MarkNeedsReview(at); break;
            case PaymentAttemptStatus.Confirmed: attempt.Confirm(Guid.NewGuid(), at); break;
            case PaymentAttemptStatus.Failed: attempt.Fail(at); break;
            case PaymentAttemptStatus.Cancelled: attempt.RecordSession("sess", at); attempt.Cancel(at); break;
        }

        Assert.Equal(status, attempt.Status);
        return attempt;
    }

    private static PaymentTransaction NewCharge(long amount, Guid? attemptId, DateTimeOffset? at = null) =>
        PaymentTransaction.NewCharge(Guid.NewGuid(), "fake", "ref-1", "tx-1", amount, "VND", attemptId, at ?? Now.AddMinutes(5));

    private static PaymentChargeEvidence Evidence(PaymentTransaction charge, PaymentChargeReview review = PaymentChargeReview.None, bool conflicting = false, long? amount = null, string? currency = "VND", string? merchant = Merchant, string reference = "ref-1") =>
        PaymentChargeEvidence.Record(Guid.NewGuid(), "fake", "tx-1", reference, amount ?? charge.Amount, currency, merchant, review, conflicting, charge.CreatedAtUtc);

    private static PaymentChargeTriageResult Decide(PaymentAttempt? attempt, long? amount = null, bool another = false, bool owner = false, PaymentChargeEvidence? evidence = null, bool noEvidence = false)
    {
        var charge = NewCharge(amount ?? attempt?.PayableAmount ?? 1_000_001, attempt?.Id);
        return PaymentChargeTriageRules.Decide(charge, noEvidence ? null : evidence ?? Evidence(charge), attempt, another, owner);
    }

    [Theory]
    [InlineData(PaymentAttemptStatus.Cancelled, PaymentReviewReason.AttemptTerminal)]
    [InlineData(PaymentAttemptStatus.Failed, PaymentReviewReason.AttemptTerminal)]
    public void A_terminal_attempt_makes_AttemptTerminal_even_when_the_amount_is_wrong_and_changes_no_attempt(PaymentAttemptStatus status, PaymentReviewReason reason)
    {
        var attempt = NewAttempt(status);
        foreach (var wrong in new[] { attempt.PayableAmount, attempt.PayableAmount + 1 })
        {
            var result = Decide(attempt, amount: wrong);
            Assert.Equal((PaymentChargeTriageStatus.Classified, reason, false), (result.Status, result.Reason, result.AttemptMovedToReview));
        }
    }

    [Fact]
    public void A_confirmed_attempt_is_a_second_charge_only_when_another_Charge_is_Applied_otherwise_it_needs_review_and_nothing_is_classified()
    {
        var attempt = NewAttempt(PaymentAttemptStatus.Confirmed);
        var second = Decide(attempt, another: true);
        Assert.Equal((PaymentChargeTriageStatus.Classified, PaymentReviewReason.SecondCharge, false), (second.Status, second.Reason, second.AttemptMovedToReview));
        Assert.Equal(PaymentChargeTriageStatus.Classified, Decide(attempt, amount: attempt.PayableAmount + 7, another: true).Status);

        var unproven = Decide(attempt, another: false);
        Assert.Equal((PaymentChargeTriageStatus.ReviewRequired, PaymentChargeTriageHold.SecondChargeUnproven, (PaymentReviewReason?)null), (unproven.Status, unproven.Hold, unproven.Reason));
    }

    [Theory]
    [InlineData(PaymentAttemptStatus.Initiated, true)]
    [InlineData(PaymentAttemptStatus.AwaitingPayment, true)]
    [InlineData(PaymentAttemptStatus.Expired, true)]
    [InlineData(PaymentAttemptStatus.NeedsReview, false)]
    public void A_wrong_amount_is_a_Mismatch_and_moves_the_attempt_to_review_unless_it_is_already_there(PaymentAttemptStatus status, bool moves)
    {
        var attempt = NewAttempt(status);
        foreach (var amount in new[] { attempt.PayableAmount - 1, attempt.PayableAmount + 1 })
        {
            var result = Decide(attempt, amount: amount);
            Assert.Equal((PaymentChargeTriageStatus.Classified, PaymentReviewReason.Mismatch, moves), (result.Status, result.Reason, result.AttemptMovedToReview));
        }
    }

    [Fact]
    public void An_Expired_attempt_classifies_OutsideWindow_at_exactly_168_hours_and_after_but_not_one_microsecond_before_and_the_stored_moment_decides()
    {
        var attempt = NewAttempt(PaymentAttemptStatus.Expired);
        var edge = attempt.ExpiresAtUtc + TimeSpan.FromHours(168);
        var micro = TimeSpan.FromTicks(10); // PostgreSQL keeps microseconds

        PaymentChargeTriageResult At(DateTimeOffset observed)
        {
            var charge = NewCharge(attempt.PayableAmount, attempt.Id, observed);
            return PaymentChargeTriageRules.Decide(charge, Evidence(charge), attempt, false);
        }

        Assert.Equal(PaymentChargeTriageStatus.AwaitingApply, At(edge - micro).Status);
        Assert.Equal((PaymentChargeTriageStatus.Classified, PaymentReviewReason.OutsideWindow, false), (At(edge).Status, At(edge).Reason, At(edge).AttemptMovedToReview));
        Assert.Equal(PaymentReviewReason.OutsideWindow, At(edge + micro).Reason);
        Assert.Equal(PaymentChargeTriageStatus.AwaitingApply, At(attempt.ExpiresAtUtc - micro).Status);
    }

    [Fact]
    public void A_wrong_amount_wins_over_the_window_and_the_window_applies_only_to_a_matching_Expired_attempt()
    {
        var expired = NewAttempt(PaymentAttemptStatus.Expired);
        var late = expired.ExpiresAtUtc + TimeSpan.FromHours(200);
        var charge = NewCharge(expired.PayableAmount + 1, expired.Id, late);
        Assert.Equal(PaymentReviewReason.Mismatch, PaymentChargeTriageRules.Decide(charge, Evidence(charge), expired, false).Reason);

        foreach (var status in new[] { PaymentAttemptStatus.Initiated, PaymentAttemptStatus.AwaitingPayment })
        {
            var attempt = NewAttempt(status);
            var past = NewCharge(attempt.PayableAmount, attempt.Id, attempt.ExpiresAtUtc + TimeSpan.FromHours(500));
            // The stored status decides, never the clock: an attempt that looks long expired but is not marked so is Tx D's to expire and check.
            Assert.Equal(PaymentChargeTriageStatus.AwaitingApply, PaymentChargeTriageRules.Decide(past, Evidence(past), attempt, false).Status);
        }
    }

    [Fact]
    public void A_matching_charge_waits_for_Tx_D_or_for_review_and_is_never_classified_or_applied()
    {
        foreach (var status in new[] { PaymentAttemptStatus.Initiated, PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Expired })
        {
            var result = Decide(NewAttempt(status));
            Assert.Equal((PaymentChargeTriageStatus.AwaitingApply, (PaymentReviewReason?)null, false), (result.Status, result.Reason, result.AttemptMovedToReview));
        }

        Assert.Equal(PaymentChargeTriageStatus.AwaitingReview, Decide(NewAttempt(PaymentAttemptStatus.NeedsReview)).Status);
    }

    [Fact]
    public void A_charge_with_no_attempt_is_unknown_only_when_nobody_owns_its_reference_otherwise_it_waits_for_a_link_review()
    {
        var unknown = Decide(null, owner: false);
        Assert.Equal((PaymentChargeTriageStatus.Classified, PaymentReviewReason.UnknownReference, false), (unknown.Status, unknown.Reason, unknown.AttemptMovedToReview));

        var owned = Decide(null, owner: true);
        Assert.Equal((PaymentChargeTriageStatus.AwaitingLinkReview, (PaymentReviewReason?)null, false), (owned.Status, owned.Reason, owned.AttemptMovedToReview));
    }

    [Fact]
    public void A_Pending_charge_whose_evidence_is_missing_conflicting_or_different_is_never_classified_whatever_the_attempt_says()
    {
        var attempt = NewAttempt(PaymentAttemptStatus.Cancelled); // would be AttemptTerminal if it were consistent
        var charge = NewCharge(attempt.PayableAmount, attempt.Id);

        (PaymentChargeEvidence? Evidence, PaymentChargeTriageHold Hold)[] cases =
        [
            (null, PaymentChargeTriageHold.EvidenceMissing),
            (Evidence(charge, conflicting: true), PaymentChargeTriageHold.ConflictMarked),
            (Evidence(charge, review: PaymentChargeReview.MerchantMismatch), PaymentChargeTriageHold.DataMismatch),
            (Evidence(charge, amount: charge.Amount + 1), PaymentChargeTriageHold.DataMismatch),
            (Evidence(charge, currency: "vnd"), PaymentChargeTriageHold.DataMismatch),
            (Evidence(charge, currency: null, review: PaymentChargeReview.CurrencyUnrecordable), PaymentChargeTriageHold.DataMismatch),
            (Evidence(charge, merchant: null, review: PaymentChargeReview.MerchantUnrecordable), PaymentChargeTriageHold.DataMismatch),
            (Evidence(charge, reference: "ref-other"), PaymentChargeTriageHold.DataMismatch),
            (PaymentChargeEvidence.Record(Guid.NewGuid(), "fake", "tx-1", "ref-1", charge.Amount, "VND", Merchant, PaymentChargeReview.None, false, charge.CreatedAtUtc.AddSeconds(1)), PaymentChargeTriageHold.DataMismatch)
        ];
        foreach (var (evidence, hold) in cases)
        {
            var result = PaymentChargeTriageRules.Decide(charge, evidence, attempt, false);
            Assert.Equal((PaymentChargeTriageStatus.ReviewRequired, hold, (PaymentReviewReason?)null, false), (result.Status, result.Hold, result.Reason, result.AttemptMovedToReview));
            Assert.Equal(hold == PaymentChargeTriageHold.ConflictMarked, result.ConflictMarked);
        }

        // An attempt whose reference is not the Charge's is a data mismatch too.
        var other = new PaymentAttempt(Guid.NewGuid(), new InventoryHold(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, null, "G", "g@example.com", "+84 912 345 678", new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 21), 1, 0, "VND", Now, Hash, Hash, Hash, [new NightlyCommitmentSnapshot(new DateOnly(2026, 12, 20), Guid.NewGuid(), 1_000_001m)]), PaymentOption.Full, null, Hash, Hash, Hash, Hash, "fake", "ref-2", Now);
        var linked = NewCharge(other.PayableAmount, other.Id);
        Assert.Equal(PaymentChargeTriageHold.DataMismatch, PaymentChargeTriageRules.Decide(linked, Evidence(linked), other, false).Hold);
    }

    [Fact]
    public void A_charge_that_is_not_Pending_is_returned_as_stored_with_the_conflict_flag_of_its_evidence()
    {
        var attempt = NewAttempt(PaymentAttemptStatus.AwaitingPayment);
        var reviewed = NewCharge(attempt.PayableAmount, attempt.Id);
        reviewed.MarkUnderReview(PaymentReviewReason.Mismatch, Now.AddMinutes(6));
        foreach (var conflicting in new[] { false, true })
        {
            var result = PaymentChargeTriageRules.Decide(reviewed, Evidence(reviewed, conflicting: conflicting), attempt, false);
            Assert.Equal((PaymentChargeTriageStatus.AlreadyClassified, PaymentReviewReason.Mismatch, conflicting), (result.Status, result.Reason, result.ConflictMarked));
        }

        // Even with no evidence at all the stored answer stands, and it carries no conflict.
        var bare = PaymentChargeTriageRules.Decide(reviewed, null, attempt, false);
        Assert.Equal((PaymentChargeTriageStatus.AlreadyClassified, false), (bare.Status, bare.ConflictMarked));

        var applicable = NewCharge(attempt.PayableAmount, attempt.Id);
        applicable.MarkApplicable(Now.AddMinutes(6));
        var decided = PaymentChargeTriageRules.Decide(applicable, Evidence(applicable, conflicting: true), attempt, false);
        Assert.Equal((PaymentChargeTriageStatus.AlreadyDecided, true), (decided.Status, decided.ConflictMarked));
    }

    [Fact]
    public void The_one_new_edge_lets_an_Initiated_attempt_go_to_NeedsReview_and_keeps_every_other_edge_as_it_was()
    {
        var attempt = NewAttempt(PaymentAttemptStatus.Initiated);
        Assert.True(PaymentAttemptStatusRules.CanTransition(PaymentAttemptStatus.Initiated, PaymentAttemptStatus.NeedsReview));
        attempt.MarkNeedsReview(Now.AddSeconds(2));
        Assert.Equal(PaymentAttemptStatus.NeedsReview, attempt.Status);

        // A session stored afterwards (Tx C1) keeps the status it finds.
        attempt.RecordSession("sess", Now.AddSeconds(3));
        Assert.Equal((PaymentAttemptStatus.NeedsReview, "sess"), (attempt.Status, attempt.ProviderSessionRef));

        Assert.False(PaymentAttemptStatusRules.CanTransition(PaymentAttemptStatus.Initiated, PaymentAttemptStatus.Cancelled));
        Assert.False(PaymentAttemptStatusRules.CanTransition(PaymentAttemptStatus.NeedsReview, PaymentAttemptStatus.Initiated));
    }
}
