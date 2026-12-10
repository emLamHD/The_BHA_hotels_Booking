using System.Security.Cryptography;
using System.Text;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;
using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

public enum PaymentChargeSettlementStatus
{
    /// <summary>No Charge and no evidence for this identity.</summary>
    NotFound,

    /// <summary>Evidence only: no Charge exists.</summary>
    EvidenceOnly,

    /// <summary>The PR16E gate did not say "wait for Tx D" (see <see cref="PaymentChargeSettlementResult.Eligibility"/>): classified, held for review, already decided, not linked or waiting for review. Nothing was written.</summary>
    NotEligible,

    /// <summary>This call created the Direct reservation, its folio entries, the outbox event and the Calendar events, and applied the Charge, in one transaction.</summary>
    Settled,

    /// <summary>The Charge was applied by an earlier call; its stored links were checked and the same reservation is returned. Nothing was written.</summary>
    AlreadySettled,

    /// <summary>The Hold is not valid and the money was first seen at or after <c>ExpiresAtUtc</c> + 168 h: this call wrote <c>UnderReview(OutsideWindow)</c> on the Charge. The attempt is unchanged and no reservation exists.</summary>
    OutsideWindow,

    /// <summary>Late money inside the window and not enough rooms: this call wrote <c>UnderReview(NoStockLate)</c> on the Charge and moved the attempt to NeedsReview, in one transaction.</summary>
    NoStockLate,

    /// <summary>
    /// A guard stopped the call and nothing was written; <see cref="PaymentChargeSettlementResult.Review"/> says which: the clock is behind a row this call would update (<see cref="PaymentSettlementReview.ClockBehindStoredRow"/>, retry later)
    /// or an Applied Charge's links do not prove one settlement (<see cref="PaymentSettlementReview.ReplayInconsistent"/>, never repaired). The Charge stays as it was.
    /// </summary>
    ReviewRequired,

    /// <summary>
    /// BHA-CHECKOUT-001-PR16J: this call wrote <c>UnderReview</c> on the Charge for the reason in <see cref="PaymentChargeSettlementResult.Review"/> and, when the existing edge allows it, moved the attempt to NeedsReview, in one transaction.
    /// No reservation, folio entry, refund, outbox event or Calendar event exists or was made; what happens to the money is for Staff (refunds are PR18's).
    /// </summary>
    ReviewRecorded,

    /// <summary>
    /// BHA-CHECKOUT-001-PR16J: the Charge is still Pending and waits for something that can come true (<see cref="PaymentChargeSettlementResult.Wait"/>) until <see cref="PaymentChargeSettlementResult.WaitDeadlineUtc"/>. This call stored the
    /// reason only when it changed; the deadline comes from stored facts and no call moves it. Nothing else was written.
    /// </summary>
    Waiting,

    /// <summary>The Charge was linked to an attempt while this call was waiting, on every round: nothing was written, call again.</summary>
    LinkChanged
}

/// <summary>
/// Why Tx D did not settle a Charge that was Pending and matched to its attempt (BHA-CHECKOUT-001-PR16J). The immediate reasons (<see cref="InconsistentHold"/> to <see cref="PaidAtOutOfRange"/>) and <see cref="WaitExpired"/> were written as
/// <c>UnderReview</c>; the wait reasons (<see cref="GatewayTimeMissing"/> to <see cref="RoomTypeInactive"/>) leave the Charge Pending; the last two are guards that write nothing.
/// </summary>
public enum PaymentSettlementReview
{
    None,

    /// <summary>The Hold is not a usable stay snapshot (see <see cref="PaymentChargeEligibilityResult.HoldIssue"/>). Written at once.</summary>
    InconsistentHold,

    /// <summary>The Hold, the attempt and the Charge disagree on the money, or the Hold cannot be turned into a Direct reservation of exactly that price. Written at once.</summary>
    SnapshotMismatch,

    /// <summary>At least one night is under stop-sell (even for late money: that is never "no stock"). Written at once; lifting the stop-sell later does not reopen the Charge.</summary>
    StopSell,

    /// <summary>The check-in date is before the Property's local date (known only with the Property's own time zone), whatever else is inactive. Written at once.</summary>
    CheckInPassed,

    /// <summary>The provider's paid-at moment is before the attempt was created or after the first Paid observation: both facts are stored for good. Written at once.</summary>
    PaidAtOutOfRange,

    /// <summary>A wait reached its deadline: <c>UnderReview(WaitExpired)</c>, with the cause kept in the Charge's wait reason.</summary>
    WaitExpired,

    /// <summary>The provider's paid-at moment was never recorded: waits for the evidence to bring it (PR16G); server time is never substituted.</summary>
    GatewayTimeMissing,

    /// <summary>The Hold is still valid but the stock does not hold: waits until the Hold ends, then the stay and the stock are read again.</summary>
    HoldValidStockShort,

    /// <summary>The Property is inactive: waits until it is active again, within the deadline.</summary>
    PropertyInactive,

    /// <summary>The RoomType is inactive: waits until it is active again, within the deadline.</summary>
    RoomTypeInactive,

    /// <summary>The clock read under the locks is earlier than a row this call would update. Nothing is written and nothing moves the deadline.</summary>
    ClockBehindStoredRow,

    /// <summary>The Charge is Applied but its stored links (folio entry, attempt, reservation) do not prove one coherent settlement.</summary>
    ReplayInconsistent
}

public sealed record PaymentChargeSettlementResult(
    PaymentChargeSettlementStatus Status,
    Guid? ReservationId = null,
    Guid? FolioEntryId = null,
    PaymentSettlementReview Review = PaymentSettlementReview.None,
    PaymentChargeEligibilityResult? Eligibility = null,
    PaymentWaitReason? Wait = null,
    DateTimeOffset? WaitDeadlineUtc = null);

/// <summary>
/// BHA-CHECKOUT-001-PR16H, Tx D (S2 §4.5 row D, ADR 0012 D5): settles ONE Pending Charge into exactly one Direct reservation, its folio entries, one outbox event and one Calendar event per unit, in ONE READ COMMITTED
/// transaction, or nothing. Every decision is made again from the rows read under the attempt, charge, Hold-transition, RoomType-scope and inventory locks (folio last); nothing from an earlier read-only check is carried over.
/// No provider call is made. Nothing registers it yet and no route or worker calls it.
/// </summary>
public interface IPaymentChargeSettlementStore
{
    Task<PaymentChargeSettlementResult> SettleAsync(string provider, string providerTransactionId, CancellationToken cancellationToken);
}

/// <summary>The decisions of Tx D that need no I/O.</summary>
public static class PaymentSettlementRules
{
    public const string PostingKeyPrefix = "payment:sha256:";

    /// <summary>
    /// The folio PostingKey of the Payment of one Charge: <c>payment:sha256:&lt;hex&gt;</c>, a SHA-256 over the (provider, transaction id) pair with each part length-prefixed, so two different pairs never share an encoding.
    /// The transaction id alone can fill the 128-character key limit, which is why it is hashed (OC decision).
    /// </summary>
    public static string PostingKey(string provider, string providerTransactionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(provider);
        ArgumentException.ThrowIfNullOrEmpty(providerTransactionId);
        var encoded = Encoding.UTF8.GetBytes($"thebha:payment-posting:v1:{provider.Length}:{provider}:{providerTransactionId.Length}:{providerTransactionId}");
        return PostingKeyPrefix + Convert.ToHexString(SHA256.HashData(encoded)).ToLowerInvariant();
    }

    /// <summary>The longest a Charge that is verified but cannot be settled yet waits, counted from the first Paid observation (PR16J D1).</summary>
    public static readonly TimeSpan WaitLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// When a wait ends: the earlier of the first Paid observation + <see cref="WaitLimit"/> and the attempt's expiry + the 168-hour window (D5), at the microsecond PostgreSQL keeps. Both inputs are stored facts that never change, so no retry, replay or
    /// change of reason can move it.
    /// </summary>
    public static DateTimeOffset WaitDeadline(DateTimeOffset firstObservedAtUtc, DateTimeOffset attemptExpiresAtUtc)
    {
        var byObservation = PaymentChargeEvidence.NormalizeInstant(firstObservedAtUtc) + WaitLimit;
        var byWindow = PaymentChargeEvidence.NormalizeInstant(attemptExpiresAtUtc) + PaymentChargeTriageRules.Window;
        return byObservation < byWindow ? byObservation : byWindow;
    }

    /// <summary>A wait is over at the deadline itself (<c>now &gt;= deadline</c>), like the 168-hour window.</summary>
    public static bool WaitReached(DateTimeOffset deadline, DateTimeOffset now) => PaymentChargeEvidence.NormalizeInstant(now) >= deadline;

    /// <summary>
    /// The provider's paid-at moment must exist and fit the lifecycle: not before the attempt was created and not after the first Paid observation, compared at the stored microsecond precision. Missing is a reason to wait; out of range is final
    /// (both bounds are stored facts). Server time never takes its place. A paid-at ahead of this call's clock cannot pass the clock guard, which runs after this and before any settlement.
    /// </summary>
    public static PaymentSettlementReview GatewayTime(DateTimeOffset? providerPaidAtUtc, DateTimeOffset attemptCreatedAtUtc, DateTimeOffset firstObservedAtUtc)
    {
        if (providerPaidAtUtc is not { } reported)
        {
            return PaymentSettlementReview.GatewayTimeMissing;
        }

        var paid = PaymentChargeEvidence.NormalizeInstant(reported);
        return paid < PaymentChargeEvidence.NormalizeInstant(attemptCreatedAtUtc) || paid > PaymentChargeEvidence.NormalizeInstant(firstObservedAtUtc)
            ? PaymentSettlementReview.PaidAtOutOfRange
            : PaymentSettlementReview.None;
    }

    /// <summary>
    /// Whether the Hold, the attempt and the Charge describe one price: VND, attempt total = the Hold's total in whole đồng (the Hold's total is the sum of its night lines), the payable amount inside the total and equal to what the
    /// attempt's own option decided, the Charge equal to the payable amount, and a discount that the stored promotion explains. Reads nothing but the three objects; never reprices.
    /// </summary>
    public static PaymentSettlementReview Snapshot(PaymentAttempt attempt, PaymentTransaction charge, InventoryHold hold)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(charge);
        ArgumentNullException.ThrowIfNull(hold);
        try
        {
            if (hold.CurrencyCode != FolioEntry.Vnd || attempt.CurrencyCode != FolioEntry.Vnd || charge.CurrencyCode != FolioEntry.Vnd)
            {
                return PaymentSettlementReview.SnapshotMismatch;
            }

            if (PaymentAmountRules.ToTotal(hold.TotalAmount, hold.CurrencyCode) != attempt.TotalAmount
                || attempt.PayableAmount <= 0
                || attempt.PayableAmount > attempt.TotalAmount
                || charge.Amount != attempt.PayableAmount
                || (attempt.RulesVersion == PaymentAmountRules.CurrentVersion && PaymentAmountRules.Quote(attempt.Option, attempt.TotalAmount).PayableAmount != attempt.PayableAmount))
            {
                return PaymentSettlementReview.SnapshotMismatch;
            }

            var nights = hold.Items.SelectMany(item => item.Nights).ToArray();
            var discount = nights.Sum(night => night.ListUnitAmount) - hold.TotalAmount;
            return discount == (hold.PromotionApplication?.DiscountTotalAmount ?? 0m) ? PaymentSettlementReview.None : PaymentSettlementReview.SnapshotMismatch;
        }
        catch (Exception exception) when (exception is DomainException or OverflowException)
        {
            return PaymentSettlementReview.SnapshotMismatch;
        }
    }

    /// <summary>
    /// The reason of an eligibility answer that is not "settle", not "write" and not a gate stop. <paramref name="checkInPassed"/> is the locked read's own fact (check-in before the Property's local date, known only with its time zone):
    /// it wins over an inactive Property or RoomType, which PR16F's answer cannot tell.
    /// </summary>
    public static PaymentSettlementReview ReviewOf(PaymentChargeEligibilityResult eligibility, bool checkInPassed)
    {
        ArgumentNullException.ThrowIfNull(eligibility);
        return eligibility.Status switch
        {
            PaymentChargeEligibilityStatus.StopSell => PaymentSettlementReview.StopSell,
            PaymentChargeEligibilityStatus.HoldValidStockShort => PaymentSettlementReview.HoldValidStockShort,
            PaymentChargeEligibilityStatus.InconsistentData => PaymentSettlementReview.InconsistentHold,
            PaymentChargeEligibilityStatus.StayNotQualifying => (checkInPassed || eligibility.StayIssue == PaymentStayIssue.CheckInPassed, eligibility.StayIssue) switch
            {
                (true, _) => PaymentSettlementReview.CheckInPassed,
                (_, PaymentStayIssue.PropertyInactive) => PaymentSettlementReview.PropertyInactive,
                (_, PaymentStayIssue.RoomTypeInactive) => PaymentSettlementReview.RoomTypeInactive,
                _ => PaymentSettlementReview.None
            },
            _ => PaymentSettlementReview.None
        };
    }

    /// <summary>What a Pending Charge waits for, when this reason is one it waits for.</summary>
    public static PaymentWaitReason? WaitOf(PaymentSettlementReview review) => review switch
    {
        PaymentSettlementReview.GatewayTimeMissing => PaymentWaitReason.GatewayTimeMissing,
        PaymentSettlementReview.HoldValidStockShort => PaymentWaitReason.HoldValidStockShort,
        PaymentSettlementReview.PropertyInactive => PaymentWaitReason.PropertyInactive,
        PaymentSettlementReview.RoomTypeInactive => PaymentWaitReason.RoomTypeInactive,
        _ => null
    };

    /// <summary>The review reason stored on the Charge, when this reason is one that is written at once.</summary>
    public static PaymentReviewReason? ReasonOf(PaymentSettlementReview review) => review switch
    {
        PaymentSettlementReview.InconsistentHold => PaymentReviewReason.InconsistentHold,
        PaymentSettlementReview.SnapshotMismatch => PaymentReviewReason.SnapshotMismatch,
        PaymentSettlementReview.StopSell => PaymentReviewReason.StopSell,
        PaymentSettlementReview.CheckInPassed => PaymentReviewReason.CheckInPassed,
        PaymentSettlementReview.PaidAtOutOfRange => PaymentReviewReason.PaidAtOutOfRange,
        _ => null
    };
}
