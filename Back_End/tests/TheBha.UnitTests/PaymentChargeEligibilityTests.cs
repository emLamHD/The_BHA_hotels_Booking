using TheBha.Application.Payments;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;

namespace TheBha.UnitTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16F: the stages of <see cref="PaymentChargeEligibilityRules"/>, free of I/O. The PR16E gate (only "wait for Tx D" goes on), the Hold as the stay snapshot, Hold validity at the expiry edge, the 168-hour
/// cutoff at both sides and whatever status the attempt still carries, the stay qualification of OC decision 1, and the stock matrix of decisions 2 and 3 (stop-sell wins, "no stock" only for late money, only review while the Hold is valid).
/// </summary>
public sealed class PaymentChargeEligibilityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 3, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', 64);
    private static readonly DateOnly CheckIn = new(2026, 12, 20);

    private static InventoryHold NewHold(int nights = 1, int rooms = 1) =>
        new(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), rooms, null, "Guest", "guest@example.com", "+84 912 345 678", CheckIn, CheckIn.AddDays(nights), 1, 0, "VND", Now, Hash, Hash, Hash,
            Enumerable.Range(0, nights).Select(offset => new NightlyCommitmentSnapshot(CheckIn.AddDays(offset), Guid.NewGuid(), 1_000_001m)).ToArray());

    private static PaymentAttempt NewAttempt(InventoryHold hold, PaymentAttemptStatus status = PaymentAttemptStatus.AwaitingPayment)
    {
        var attempt = new PaymentAttempt(Guid.NewGuid(), hold, PaymentOption.Full, null, Hash, Hash, Hash, Hash, "fake", "ref-1", Now);
        var at = Now.AddSeconds(1);
        switch (status)
        {
            case PaymentAttemptStatus.AwaitingPayment: attempt.RecordSession("sess", at); break;
            case PaymentAttemptStatus.Expired: attempt.Expire(at); break;
        }

        return attempt;
    }

    private static PaymentChargeEvidence Evidence(DateTimeOffset firstObserved) =>
        PaymentChargeEvidence.Record(Guid.NewGuid(), "fake", "tx-1", "ref-1", 1_000_001, "VND", "merchant-synthetic", PaymentChargeReview.None, false, firstObserved);

    // ---------- the PR16E gate ----------

    [Fact]
    public void Only_wait_for_Tx_D_goes_on_and_a_charge_PR16E_would_put_outside_the_window_is_reported_as_such()
    {
        Assert.Null(PaymentChargeEligibilityRules.Gate(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingApply)));
        Assert.Equal(
            PaymentChargeEligibilityStatus.OutsideWindow,
            PaymentChargeEligibilityRules.Gate(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.OutsideWindow))!.Status);
        foreach (var triage in new[]
                 {
                     new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.Mismatch, AttemptMovedToReview: true),
                     new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.AttemptTerminal),
                     new PaymentChargeTriageResult(PaymentChargeTriageStatus.ReviewRequired, Hold: PaymentChargeTriageHold.ConflictMarked, ConflictMarked: true),
                     new PaymentChargeTriageResult(PaymentChargeTriageStatus.AlreadyClassified, PaymentReviewReason.OutsideWindow),
                     new PaymentChargeTriageResult(PaymentChargeTriageStatus.AlreadyDecided),
                     new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingReview),
                     new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingLinkReview),
                     new PaymentChargeTriageResult(PaymentChargeTriageStatus.EvidenceOnly)
                 })
        {
            var result = PaymentChargeEligibilityRules.Gate(triage)!;
            Assert.Equal((PaymentChargeEligibilityStatus.NotEligible, triage), (result.Status, result.Gate));
            Assert.False(result.IsEligibleAtLockedRead);
        }
    }

    // ---------- the Hold as the stay snapshot ----------

    [Fact]
    public void A_Hold_that_fits_its_attempt_has_no_issue_and_every_other_shape_names_its_issue()
    {
        var hold = NewHold(nights: 2, rooms: 2);
        var attempt = NewAttempt(hold);
        Assert.Null(PaymentChargeEligibilityRules.CheckHold(attempt, hold));
        Assert.Equal(PaymentHoldDataIssue.HoldMissing, PaymentChargeEligibilityRules.CheckHold(attempt, null));
        Assert.Equal(PaymentHoldDataIssue.HoldDiffersFromAttempt, PaymentChargeEligibilityRules.CheckHold(attempt, NewHold(nights: 2, rooms: 2)));
    }

    [Fact]
    public void A_Confirmed_Hold_is_a_state_that_must_not_exist_for_an_attempt_that_is_not_Confirmed()
    {
        var hold = NewHold();
        var attempt = NewAttempt(hold);
        hold.Confirm(Guid.NewGuid(), "BHA-TEST-0001", Now.AddMinutes(1));
        Assert.Equal(PaymentHoldDataIssue.HoldConfirmed, PaymentChargeEligibilityRules.CheckHold(attempt, hold));
    }

    // ---------- Hold validity and the 168-hour cutoff ----------

    [Fact]
    public void A_Hold_is_valid_only_while_Active_and_before_its_expiry_and_a_cancelled_one_never_is()
    {
        var hold = NewHold();
        Assert.True(PaymentChargeEligibilityRules.HoldIsValid(hold, hold.ExpiresAtUtc.AddTicks(-10)));
        Assert.False(PaymentChargeEligibilityRules.HoldIsValid(hold, hold.ExpiresAtUtc));
        Assert.False(PaymentChargeEligibilityRules.HoldIsValid(hold, hold.ExpiresAtUtc.AddMinutes(1)));
        hold.Cancel();
        Assert.False(PaymentChargeEligibilityRules.HoldIsValid(hold, hold.CreatedAtUtc));
    }

    [Theory]
    [InlineData(PaymentAttemptStatus.Initiated)]
    [InlineData(PaymentAttemptStatus.AwaitingPayment)]
    [InlineData(PaymentAttemptStatus.Expired)]
    public void Money_first_seen_at_or_after_the_168_hour_cutoff_goes_no_further_whatever_status_the_attempt_carries(PaymentAttemptStatus status)
    {
        var attempt = NewAttempt(NewHold(), status);
        var cutoff = attempt.ExpiresAtUtc + PaymentChargeTriageRules.Window;
        Assert.Null(PaymentChargeEligibilityRules.Window(false, attempt, Evidence(cutoff.AddTicks(-10))));
        Assert.Equal(PaymentChargeEligibilityStatus.OutsideWindow, PaymentChargeEligibilityRules.Window(false, attempt, Evidence(cutoff))!.Status);
        Assert.Equal(PaymentChargeEligibilityStatus.OutsideWindow, PaymentChargeEligibilityRules.Window(false, attempt, Evidence(cutoff.AddDays(3)))!.Status);
    }

    [Fact]
    public void The_cutoff_never_applies_while_the_Hold_is_valid()
    {
        var attempt = NewAttempt(NewHold());
        Assert.Null(PaymentChargeEligibilityRules.Window(true, attempt, Evidence(attempt.ExpiresAtUtc + PaymentChargeTriageRules.Window)));
    }

    // ---------- the stay (OC decision 1) ----------

    [Theory]
    [InlineData(true, true, 0, null)]
    [InlineData(true, true, -1, null)]
    [InlineData(false, true, 0, PaymentStayIssue.PropertyInactive)]
    [InlineData(false, false, 0, PaymentStayIssue.PropertyInactive)]
    [InlineData(true, false, 0, PaymentStayIssue.RoomTypeInactive)]
    [InlineData(true, true, 1, PaymentStayIssue.CheckInPassed)]
    [InlineData(true, false, 1, PaymentStayIssue.RoomTypeInactive)]
    public void The_stay_qualifies_while_the_Property_and_RoomType_are_active_and_the_check_in_is_not_before_the_local_date(bool propertyActive, bool roomTypeActive, int todayAfterCheckIn, PaymentStayIssue? expected)
    {
        var result = PaymentChargeEligibilityRules.Stay(propertyActive, roomTypeActive, CheckIn, CheckIn.AddDays(todayAfterCheckIn));
        Assert.Equal(expected, result?.StayIssue);
        Assert.Equal(expected is null ? null : (PaymentChargeEligibilityStatus?)PaymentChargeEligibilityStatus.StayNotQualifying, result?.Status);
    }

    // ---------- the stock (OC decisions 2 and 3) ----------

    [Theory]
    [InlineData(true, false, false, PaymentChargeEligibilityStatus.EligibleHoldValid)]
    [InlineData(false, false, false, PaymentChargeEligibilityStatus.EligibleLateMoney)]
    [InlineData(true, false, true, PaymentChargeEligibilityStatus.HoldValidStockShort)]
    [InlineData(false, false, true, PaymentChargeEligibilityStatus.NoStockLate)]
    [InlineData(true, true, false, PaymentChargeEligibilityStatus.StopSell)]
    [InlineData(false, true, false, PaymentChargeEligibilityStatus.StopSell)]
    [InlineData(true, true, true, PaymentChargeEligibilityStatus.StopSell)]
    [InlineData(false, true, true, PaymentChargeEligibilityStatus.StopSell)]
    public void Stop_sell_wins_over_a_shortage_and_no_stock_is_only_late_money_while_a_valid_Hold_is_only_review(bool holdIsValid, bool stopSell, bool shortage, PaymentChargeEligibilityStatus expected)
    {
        DateOnly[] stopSellNights = stopSell ? [CheckIn] : [];
        DateOnly[] shortNights = shortage ? [CheckIn.AddDays(1)] : [];
        var result = PaymentChargeEligibilityRules.Stock(holdIsValid, stopSellNights, shortNights);
        Assert.Equal(expected, result.Status);
        Assert.Equal(expected is PaymentChargeEligibilityStatus.EligibleHoldValid or PaymentChargeEligibilityStatus.EligibleLateMoney, result.IsEligibleAtLockedRead);
        Assert.Equal(stopSell ? stopSellNights : shortage ? shortNights : null, result.Nights);
    }
}
