using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

public enum PaymentChargeEligibilityStatus
{
    /// <summary>No Charge and no evidence for this identity.</summary>
    NotFound,

    /// <summary>Evidence only: no Charge exists.</summary>
    EvidenceOnly,

    /// <summary>The PR16E gate did not say "wait for Tx D" (see <see cref="PaymentChargeEligibilityResult.Gate"/>): classified, held for review, already decided, not linked or waiting for review. Nothing was checked further.</summary>
    NotEligible,

    /// <summary>At this locked read: the Hold is still valid, the stay still qualifies and the stock holds for the stay without the attempt's own Hold counted.</summary>
    EligibleHoldValid,

    /// <summary>At this locked read: the Hold expired or was cancelled internally, the money was first seen inside the window, the stay still qualifies and the stock holds (D5).</summary>
    EligibleLateMoney,

    /// <summary>The Hold is not valid and the money was first seen at or after <c>ExpiresAtUtc</c> + 168 h, whatever status the attempt still carries.</summary>
    OutsideWindow,

    /// <summary>Late money inside the window, and the check proves there are not enough rooms (D5: Tx D will write <c>NoStockLate</c> later; nothing is written here).</summary>
    NoStockLate,

    /// <summary>The Hold is still valid but the stock check does not hold: a case for review, never "no stock" (only late money inside the window may be that).</summary>
    HoldValidStockShort,

    /// <summary>At least one night of the stay is under stop-sell. Told apart from a shortage, whichever other nights are short.</summary>
    StopSell,

    /// <summary>The stay no longer qualifies for a reason that is not stock (see <see cref="PaymentChargeEligibilityResult.StayIssue"/>).</summary>
    StayNotQualifying,

    /// <summary>The Hold does not fit the attempt (see <see cref="PaymentChargeEligibilityResult.HoldIssue"/>): review, never settle.</summary>
    InconsistentData,

    /// <summary>The Charge was linked to an attempt while this call was waiting, on every round: nothing was read as an answer, call again.</summary>
    LinkChanged
}

/// <summary>Why a stay no longer qualifies, apart from stock (BHA-CHECKOUT-001-PR16F, OC decision 1).</summary>
public enum PaymentStayIssue
{
    PropertyInactive,
    RoomTypeInactive,

    /// <summary>The check-in date is before the Property's local date.</summary>
    CheckInPassed
}

/// <summary>Why the Hold of an attempt cannot be trusted as the stay snapshot.</summary>
public enum PaymentHoldDataIssue
{
    HoldMissing,

    /// <summary>The Hold is already Confirmed although the attempt is not: a state that must not exist.</summary>
    HoldConfirmed,

    /// <summary>The Hold's Property, expiry or currency differs from the attempt's.</summary>
    HoldDiffersFromAttempt,

    /// <summary>The Hold has no item, items of more than one RoomType, or nights that are not the stay's nights.</summary>
    HoldItemsDiffer
}

/// <param name="Gate">The PR16E result when it stopped the check (<see cref="PaymentChargeEligibilityStatus.NotEligible"/>).</param>
/// <param name="Nights">The nights under stop-sell (<see cref="PaymentChargeEligibilityStatus.StopSell"/>) or short of rooms (<see cref="PaymentChargeEligibilityStatus.NoStockLate"/>, <see cref="PaymentChargeEligibilityStatus.HoldValidStockShort"/>).</param>
public sealed record PaymentChargeEligibilityResult(
    PaymentChargeEligibilityStatus Status,
    PaymentChargeTriageResult? Gate = null,
    PaymentStayIssue? StayIssue = null,
    PaymentHoldDataIssue? HoldIssue = null,
    IReadOnlyList<DateOnly>? Nights = null)
{
    /// <summary>True only for the two answers that say the stay can be settled as of the locked read. Such an answer is worth nothing once the locks are released: Tx D reads and checks everything again under its own locks.</summary>
    public bool IsEligibleAtLockedRead => Status is PaymentChargeEligibilityStatus.EligibleHoldValid or PaymentChargeEligibilityStatus.EligibleLateMoney;
}

/// <summary>
/// BHA-CHECKOUT-001-PR16F: asks, for one recorded Charge, whether its stay could be settled, from the rows and the stock read again under the attempt, charge, Hold-transition, RoomType-scope and inventory locks, in that order, in one
/// transaction that is always rolled back. It writes nothing (no NoStockLate, OutsideWindow, NeedsReview, Applicable or Applied), reprices nothing and calls no provider. Its answer is only an answer about the moment of the read.
/// </summary>
public interface IPaymentChargeEligibilityStore
{
    Task<PaymentChargeEligibilityResult> CheckAsync(string provider, string providerTransactionId, CancellationToken cancellationToken);
}

/// <summary>The decision, free of I/O, in the stages the store reaches them (each stage needs rows the stage before it protects).</summary>
public static class PaymentChargeEligibilityRules
{
    /// <summary>The PR16E gate: only "wait for Tx D" goes on. A Charge PR16E would classify as OutsideWindow is reported as such; every other outcome stops here with the PR16E result.</summary>
    public static PaymentChargeEligibilityResult? Gate(PaymentChargeTriageResult triage)
    {
        ArgumentNullException.ThrowIfNull(triage);
        return triage.Status switch
        {
            PaymentChargeTriageStatus.AwaitingApply => null,
            PaymentChargeTriageStatus.Classified when triage.Reason == PaymentReviewReason.OutsideWindow => new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.OutsideWindow, triage),
            _ => new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.NotEligible, triage)
        };
    }

    /// <summary>Whether the Hold is the stay snapshot of this attempt. Reads nothing but the two objects.</summary>
    public static PaymentHoldDataIssue? CheckHold(PaymentAttempt attempt, InventoryHold? hold)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (hold is null)
        {
            return PaymentHoldDataIssue.HoldMissing;
        }

        if (hold.Status == BookingHoldStatus.Confirmed)
        {
            return PaymentHoldDataIssue.HoldConfirmed;
        }

        if (hold.Id != attempt.HoldId || hold.PropertyId != attempt.PropertyId || hold.ExpiresAtUtc != attempt.ExpiresAtUtc || !string.Equals(hold.CurrencyCode, attempt.CurrencyCode, StringComparison.Ordinal))
        {
            return PaymentHoldDataIssue.HoldDiffersFromAttempt;
        }

        if (hold.CheckOut <= hold.CheckIn || hold.Items.Count == 0 || hold.Items.Select(item => item.RoomTypeId).Distinct().Count() != 1)
        {
            return PaymentHoldDataIssue.HoldItemsDiffer;
        }

        var stayDates = Enumerable.Range(0, hold.CheckOut.DayNumber - hold.CheckIn.DayNumber).Select(hold.CheckIn.AddDays).ToArray();
        return hold.Items.All(item => item.Nights.Select(night => night.StayDate).Order().SequenceEqual(stayDates)) ? null : PaymentHoldDataIssue.HoldItemsDiffer;
    }

    /// <summary>The Hold is valid when it is Active and <paramref name="now"/> is before its expiry. A Hold cancelled internally, or expired, takes the late-money path of D5.</summary>
    public static bool HoldIsValid(InventoryHold hold, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(hold);
        return hold.Status == BookingHoldStatus.Active && !hold.IsExpiredAt(now);
    }

    /// <summary>
    /// D5.3 on the late-money path: money first seen at or after <c>ExpiresAtUtc</c> + 168 h goes no further, whatever status the attempt still carries (nothing marks it Expired yet). The stored first-observed moment decides,
    /// never the time of this call. A valid Hold is not on that path.
    /// </summary>
    public static PaymentChargeEligibilityResult? Window(bool holdIsValid, PaymentAttempt attempt, PaymentChargeEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(evidence);
        return !holdIsValid && evidence.FirstObservedAtUtc >= attempt.ExpiresAtUtc + PaymentChargeTriageRules.Window
            ? new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.OutsideWindow)
            : null;
    }

    /// <summary>OC decision 1: the Property and the RoomType (of that Property) are active and the check-in is not before the Property's local date. Not the rate plan, the price, promotions or intake switches.</summary>
    public static PaymentChargeEligibilityResult? Stay(bool propertyActive, bool roomTypeActive, DateOnly checkIn, DateOnly propertyLocalToday)
    {
        PaymentStayIssue? issue = !propertyActive ? PaymentStayIssue.PropertyInactive
            : !roomTypeActive ? PaymentStayIssue.RoomTypeInactive
            : checkIn < propertyLocalToday ? PaymentStayIssue.CheckInPassed
            : null;
        return issue is { } found ? new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.StayNotQualifying, StayIssue: found) : null;
    }

    /// <summary>OC decisions 2 and 3: a stop-sell night wins over a shortage on another night; a shortage is "no stock" only for late money inside the window, and only a case for review while the Hold is valid.</summary>
    public static PaymentChargeEligibilityResult Stock(bool holdIsValid, IReadOnlyList<DateOnly> stopSellNights, IReadOnlyList<DateOnly> shortNights)
    {
        ArgumentNullException.ThrowIfNull(stopSellNights);
        ArgumentNullException.ThrowIfNull(shortNights);
        if (stopSellNights.Count > 0)
        {
            return new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.StopSell, Nights: stopSellNights);
        }

        if (shortNights.Count > 0)
        {
            return new PaymentChargeEligibilityResult(holdIsValid ? PaymentChargeEligibilityStatus.HoldValidStockShort : PaymentChargeEligibilityStatus.NoStockLate, Nights: shortNights);
        }

        return new PaymentChargeEligibilityResult(holdIsValid ? PaymentChargeEligibilityStatus.EligibleHoldValid : PaymentChargeEligibilityStatus.EligibleLateMoney);
    }
}
