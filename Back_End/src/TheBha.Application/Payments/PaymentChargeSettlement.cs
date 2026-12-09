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

    /// <summary>Nothing was written and nothing may be applied automatically; <see cref="PaymentChargeSettlementResult.Review"/> says why. The Charge stays as it was.</summary>
    ReviewRequired,

    /// <summary>The Charge was linked to an attempt while this call was waiting, on every round: nothing was written, call again.</summary>
    LinkChanged
}

/// <summary>Why a Charge that was Pending and matched to its attempt was left Pending with nothing written. Durable recording of these reasons belongs to a later slice, before any automatic caller.</summary>
public enum PaymentSettlementReview
{
    None,

    /// <summary>The Hold is not a usable stay snapshot (see <see cref="PaymentChargeEligibilityResult.HoldIssue"/>).</summary>
    InconsistentHold,

    /// <summary>The Hold, the attempt and the Charge disagree on the money, or the Hold cannot be turned into a Direct reservation of exactly that price.</summary>
    SnapshotMismatch,

    /// <summary>At least one night is under stop-sell (even for late money: that is never "no stock").</summary>
    StopSell,

    /// <summary>The Hold is still valid but the stock does not hold: a case for review, never "no stock".</summary>
    HoldValidStockShort,

    /// <summary>The stay no longer qualifies for a reason that is not stock (see <see cref="PaymentChargeEligibilityResult.StayIssue"/>).</summary>
    StayNotQualifying,

    /// <summary>The provider's paid-at moment was never recorded: server time is never substituted.</summary>
    GatewayTimeMissing,

    /// <summary>The provider's paid-at moment is before the attempt was created, after the first Paid observation, or after this call's clock.</summary>
    GatewayTimeOutOfRange,

    /// <summary>The clock read under the locks is earlier than a row this call would update.</summary>
    ClockBehindStoredRow,

    /// <summary>The Charge is Applied but its stored links (folio entry, attempt, reservation) do not prove one coherent settlement.</summary>
    ReplayInconsistent
}

public sealed record PaymentChargeSettlementResult(
    PaymentChargeSettlementStatus Status,
    Guid? ReservationId = null,
    Guid? FolioEntryId = null,
    PaymentSettlementReview Review = PaymentSettlementReview.None,
    PaymentChargeEligibilityResult? Eligibility = null);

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

    /// <summary>
    /// The provider's paid-at moment must exist and fit the lifecycle: not before the attempt was created, not after the first Paid observation, not after this call's clock. Everything is compared at the stored
    /// microsecond precision. Missing or out of range is a reason to leave the Charge Pending; server time never takes its place.
    /// </summary>
    public static PaymentSettlementReview GatewayTime(DateTimeOffset? providerPaidAtUtc, DateTimeOffset attemptCreatedAtUtc, DateTimeOffset firstObservedAtUtc, DateTimeOffset now)
    {
        if (providerPaidAtUtc is not { } reported)
        {
            return PaymentSettlementReview.GatewayTimeMissing;
        }

        var paid = PaymentChargeEvidence.NormalizeInstant(reported);
        return paid < PaymentChargeEvidence.NormalizeInstant(attemptCreatedAtUtc)
            || paid > PaymentChargeEvidence.NormalizeInstant(firstObservedAtUtc)
            || paid > PaymentChargeEvidence.NormalizeInstant(now)
            ? PaymentSettlementReview.GatewayTimeOutOfRange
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

    /// <summary>The review reason of an eligibility answer that is not "settle", not "write" and not a gate stop.</summary>
    public static PaymentSettlementReview ReviewOf(PaymentChargeEligibilityResult eligibility)
    {
        ArgumentNullException.ThrowIfNull(eligibility);
        return eligibility.Status switch
        {
            PaymentChargeEligibilityStatus.StopSell => PaymentSettlementReview.StopSell,
            PaymentChargeEligibilityStatus.HoldValidStockShort => PaymentSettlementReview.HoldValidStockShort,
            PaymentChargeEligibilityStatus.StayNotQualifying => PaymentSettlementReview.StayNotQualifying,
            PaymentChargeEligibilityStatus.InconsistentData => PaymentSettlementReview.InconsistentHold,
            _ => PaymentSettlementReview.None
        };
    }
}
