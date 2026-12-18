using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Domain.Payments;

public static class PaymentFieldLimits
{
    public const int Provider = 32;
    public const int ProviderReference = 64;
    public const int ProviderTransactionId = 128;
    public const int ProviderSessionRef = 256;
    public const int CheckoutUrl = 2048;
    public const int CheckoutTransactionDate = 14;
    public const int ProviderEventId = 128;
    public const int RefundRequestKey = 128;
}

/// <summary>One row of <c>PaymentTransactions</c> is either money collected or a request to give some back.</summary>
public enum PaymentTransactionKind
{
    Charge,
    Refund
}

/// <summary>What happened to a verified charge (S2 §4.4), apart from the booking outcome. <see cref="Applied"/> and <see cref="Failed"/> are final; refunds change totals on the charge, never this value.</summary>
public enum PaymentDisposition
{
    Pending,
    Applicable,
    Applied,
    UnderReview,
    Failed
}

/// <summary>
/// Why verified money was not applied automatically. <see cref="RefundMismatch"/> belongs to a <c>Refund</c> row (S2 §4.4 item 6: a refund the gateway confirmed for another amount); the rest to a <c>Charge</c>.
/// BHA-CHECKOUT-001-PR16J adds what Tx D decides when it is called: <see cref="StopSell"/>, <see cref="CheckInPassed"/>, <see cref="InconsistentHold"/>, <see cref="SnapshotMismatch"/> and <see cref="PaidAtOutOfRange"/> are written at once and are for
/// Staff to handle (only <see cref="NoStockLate"/> can still be applied from review); <see cref="WaitExpired"/> is a wait that reached its deadline and always comes with the <see cref="PaymentWaitReason"/> that was being waited for.
/// </summary>
public enum PaymentReviewReason
{
    AttemptTerminal,
    SecondCharge,
    Mismatch,
    UnknownReference,
    NoStockLate,
    OutsideWindow,
    RefundMismatch,
    StopSell,
    CheckInPassed,
    InconsistentHold,
    SnapshotMismatch,
    PaidAtOutOfRange,
    WaitExpired
}

/// <summary>What a still-<see cref="PaymentDisposition.Pending"/> charge is waiting for (BHA-CHECKOUT-001-PR16J, D1): a condition that can come true, until the wait deadline. Stored on the charge; never a decision.</summary>
public enum PaymentWaitReason
{
    GatewayTimeMissing,
    HoldValidStockShort,
    PropertyInactive,
    RoomTypeInactive
}

/// <summary>The life of one refund request. <see cref="Succeeded"/>, <see cref="Failed"/> and <see cref="Cancelled"/> end that row only; the charge it belongs to may be refunded again for what is left.</summary>
public enum PaymentRefundStatus
{
    Requested,
    Submitted,
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>What a charge looks like once its refund totals are read (S2 §4.4). Derived, never stored.</summary>
public enum PaymentRefundView
{
    None,
    RefundOpen,
    PartiallyRefunded,
    FullyRefunded
}

/// <summary>
/// The truth about money the gateway confirmed, kept apart from the attempt's status (BHA-CHECKOUT-001-PR14, S2 §4.2). A <c>Charge</c> is one collected amount, identified by the gateway's own transaction id; a <c>Refund</c> is one request to give
/// part of a charge back and points at it. This type keeps the shape of each kind, the monotonic <see cref="Disposition"/> and <see cref="RefundStatus"/>, and the totals of one charge
/// (<c>0 ≤ RefundedTotal ≤ RefundReservedTotal ≤ Amount</c>). It executes nothing: no gateway call, no ledger posting, no policy on late money, cancelled or no-show bookings (D5, D8, D12).
/// What it cannot see across rows (a charge's reserved total equals the sum of its open refunds; one refund per key) belongs to the locked transaction of the slice that writes them.
/// </summary>
public sealed class PaymentTransaction
{
    private PaymentTransaction()
    {
    }

    /// <summary>A charge starts <see cref="PaymentDisposition.Pending"/>: it is recorded before any decision is made about it. <paramref name="attemptId"/> is null when no attempt could be matched.</summary>
    public static PaymentTransaction NewCharge(
        Guid id,
        string provider,
        string providerReference,
        string providerTransactionId,
        long amount,
        string currencyCode,
        Guid? attemptId,
        DateTimeOffset utcNow)
    {
        var charge = Create(id, provider, providerReference, PaymentTransactionKind.Charge, amount, currencyCode, utcNow);
        charge.ProviderTransactionId = DomainGuard.Required(providerTransactionId, nameof(providerTransactionId), PaymentFieldLimits.ProviderTransactionId);
        charge.AttemptId = attemptId is { } linked ? DomainGuard.RequiredId(linked, nameof(attemptId)) : null;
        charge.Disposition = PaymentDisposition.Pending;
        charge.RefundReservedTotal = 0;
        charge.RefundedTotal = 0;
        return charge;
    }

    private static PaymentTransaction Create(Guid id, string provider, string providerReference, PaymentTransactionKind kind, long amount, string currencyCode, DateTimeOffset utcNow)
    {
        if (BookingGuard.NormalizeCurrency(currencyCode) != FolioEntry.Vnd)
        {
            throw new DomainException("currencyCode must be VND: online payment holds whole đồng only.");
        }

        return new PaymentTransaction
        {
            Id = DomainGuard.RequiredId(id, nameof(id)),
            Provider = DomainGuard.Required(provider, nameof(provider), PaymentFieldLimits.Provider),
            ProviderReference = DomainGuard.Required(providerReference, nameof(providerReference), PaymentFieldLimits.ProviderReference),
            Kind = kind,
            Amount = PaymentAmountRules.RequireSupported(amount, nameof(amount)),
            CurrencyCode = FolioEntry.Vnd,
            CreatedAtUtc = BookingGuard.RequireUtc(utcNow, nameof(utcNow)),
            UpdatedAtUtc = utcNow
        };
    }

    public Guid Id { get; private set; }
    public string Provider { get; private set; } = string.Empty;
    public string ProviderReference { get; private set; } = string.Empty;
    public PaymentTransactionKind Kind { get; private set; }

    /// <summary>Whole đồng, greater than zero. For a refund, the amount asked back.</summary>
    public long Amount { get; private set; }

    public string CurrencyCode { get; private set; } = string.Empty;

    /// <summary>The gateway's id of this transaction: always present on a charge (S2 assumption C3, <c>[UNVERIFIED]</c> with any real provider); on a refund only once the gateway or Staff gives one.</summary>
    public string? ProviderTransactionId { get; private set; }

    /// <summary>A refund's charge. <see cref="OriginalKind"/> is always <see cref="PaymentTransactionKind.Charge"/> next to it: it exists so that a composite foreign key can only point at a charge, never at another refund.</summary>
    public Guid? OriginalTransactionId { get; private set; }

    public PaymentTransactionKind? OriginalKind { get; private set; }
    public PaymentReviewReason? ReviewReason { get; private set; }
    public DateTimeOffset? VerifiedAtUtc { get; private set; }

    /// <summary>Charge only: the attempt this money belongs to. May stay null (no match); changes once, from null to a value.</summary>
    public Guid? AttemptId { get; private set; }

    /// <summary>Charge only.</summary>
    public PaymentDisposition? Disposition { get; private set; }

    /// <summary>
    /// Charge only (BHA-CHECKOUT-001-PR16J): what a <see cref="PaymentDisposition.Pending"/> charge waits for, or, kept as the cause, on a charge held for <see cref="PaymentReviewReason.WaitExpired"/>. It is cleared when the charge leaves
    /// <see cref="PaymentDisposition.Pending"/> any other way. It never moves the wait deadline, which comes from stored facts (the first-observed moment and the attempt's expiry).
    /// </summary>
    public PaymentWaitReason? WaitReason { get; private set; }

    /// <summary>Charge only: the folio <c>Payment</c> entry, present exactly when <see cref="Disposition"/> is <see cref="PaymentDisposition.Applied"/>.</summary>
    public Guid? FolioEntryId { get; private set; }

    /// <summary>Charge only: the sum of its refund requests that are still alive (Requested, Submitted, Succeeded).</summary>
    public long? RefundReservedTotal { get; private set; }

    /// <summary>Charge only: the sum of its refunds that succeeded.</summary>
    public long? RefundedTotal { get; private set; }

    /// <summary>Refund only.</summary>
    public PaymentRefundStatus? RefundStatus { get; private set; }

    public string? RefundRequestKey { get; private set; }

    /// <summary>Refund only: a hash of what was asked (charge, amount, who, why). The same key with the same fingerprint is the same request; with another it is a conflict.</summary>
    public string? RequestFingerprint { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }
    public int Version { get; private set; }

    public PaymentRefundView RefundView
    {
        get
        {
            RequireKind(PaymentTransactionKind.Charge);
            if (RefundedTotal == Amount)
            {
                return PaymentRefundView.FullyRefunded;
            }

            if (RefundReservedTotal == 0)
            {
                return PaymentRefundView.None;
            }

            return RefundReservedTotal > RefundedTotal ? PaymentRefundView.RefundOpen : PaymentRefundView.PartiallyRefunded;
        }
    }

    // ---- Charge ----

    /// <summary>Links an unmatched charge to its attempt, once. The same attempt again is a no-op; another is refused.</summary>
    public void LinkToAttempt(Guid attemptId, DateTimeOffset utcNow)
    {
        RequireKind(PaymentTransactionKind.Charge);
        var id = DomainGuard.RequiredId(attemptId, nameof(attemptId));
        if (AttemptId is { } linked)
        {
            if (linked != id)
            {
                throw new DomainException("The charge already belongs to another attempt.");
            }

            return;
        }

        Touch(utcNow);
        AttemptId = id;
    }

    /// <summary>The gateway confirmed the money: right reference, amount, currency and merchant (checked by the caller). Not yet applied to a booking.</summary>
    public void MarkApplicable(DateTimeOffset utcNow) => MoveCharge(PaymentDisposition.Applicable, utcNow, [PaymentDisposition.Pending]);

    /// <summary>Verified money that is not applied automatically. From <see cref="PaymentDisposition.Pending"/> or <see cref="PaymentDisposition.Applicable"/>.</summary>
    public void MarkUnderReview(PaymentReviewReason reason, DateTimeOffset utcNow)
    {
        if (!Enum.IsDefined(reason) || reason is PaymentReviewReason.RefundMismatch or PaymentReviewReason.WaitExpired)
        {
            throw new DomainException("reason is not a reason for a charge to be reviewed.");
        }

        MoveCharge(PaymentDisposition.UnderReview, utcNow, [PaymentDisposition.Pending, PaymentDisposition.Applicable]);
        ReviewReason = reason;
    }

    /// <summary>
    /// A wait that reached its deadline (PR16J D1): from <see cref="PaymentDisposition.Pending"/> only. The wait reason already stored is kept as the cause; <paramref name="observed"/> is used only when the charge never stored one (it met a wait
    /// reason for the first time at or after the deadline).
    /// </summary>
    public void MarkWaitExpired(PaymentWaitReason observed, DateTimeOffset utcNow)
    {
        if (!Enum.IsDefined(observed))
        {
            throw new DomainException("observed is not a wait reason.");
        }

        if (Disposition != PaymentDisposition.Pending)
        {
            throw new DomainException("Only a pending charge can have its wait expire.");
        }

        var cause = WaitReason ?? observed;
        MoveCharge(PaymentDisposition.UnderReview, utcNow, [PaymentDisposition.Pending]);
        ReviewReason = PaymentReviewReason.WaitExpired;
        WaitReason = cause;
    }

    /// <summary>Stores what a pending charge waits for. Returns false and changes nothing (no version, no timestamp) when that is already stored: a replay is not a write.</summary>
    public bool RecordWait(PaymentWaitReason reason, DateTimeOffset utcNow)
    {
        RequireKind(PaymentTransactionKind.Charge);
        if (!Enum.IsDefined(reason))
        {
            throw new DomainException("reason is not a wait reason.");
        }

        if (Disposition != PaymentDisposition.Pending)
        {
            throw new DomainException("Only a pending charge can wait.");
        }

        if (WaitReason == reason)
        {
            return false;
        }

        Touch(utcNow);
        WaitReason = reason;
        return true;
    }

    public void MarkFailed(DateTimeOffset utcNow) => MoveCharge(PaymentDisposition.Failed, utcNow, [PaymentDisposition.Pending]);

    /// <summary>
    /// The charge is posted to a booking's folio. From <see cref="PaymentDisposition.Applicable"/>, or from a review for <see cref="PaymentReviewReason.NoStockLate"/> only while no refund is reserved (S2 §4.4: any other
    /// reason can only be refunded). The attempt must be known: a payment entry belongs to a reservation through it. Whether the attempt can still reach Confirmed is checked where the attempt is read, under its lock.
    /// </summary>
    public void Apply(Guid folioEntryId, DateTimeOffset utcNow)
    {
        RequireKind(PaymentTransactionKind.Charge);
        var entryId = DomainGuard.RequiredId(folioEntryId, nameof(folioEntryId));
        if (AttemptId is null)
        {
            throw new DomainException("A charge without an attempt cannot be applied.");
        }

        var fromReview = Disposition == PaymentDisposition.UnderReview;
        if (fromReview && (ReviewReason != PaymentReviewReason.NoStockLate || RefundReservedTotal != 0))
        {
            throw new DomainException("Only a charge held for NoStockLate with no refund reserved can be applied from review.");
        }

        MoveCharge(PaymentDisposition.Applied, utcNow, [PaymentDisposition.Applicable, PaymentDisposition.UnderReview]);
        FolioEntryId = entryId;
        ReviewReason = null;
    }

    /// <summary>
    /// Reserves <paramref name="amount"/> of this charge for a refund and returns the request row, in one step: the reserved total and the new row cannot disagree here. Only a charge under review or applied can be refunded, only up to what is not
    /// reserved yet, and never more than once for the same <paramref name="refundRequestKey"/> (the unique key and the lock on this charge are the caller's). Nothing is sent to the gateway and nothing is posted.
    /// </summary>
    public PaymentTransaction RequestRefund(Guid refundId, string refundRequestKey, string requestFingerprint, long amount, DateTimeOffset utcNow)
    {
        RequireKind(PaymentTransactionKind.Charge);
        if (Disposition is not (PaymentDisposition.UnderReview or PaymentDisposition.Applied))
        {
            throw new DomainException("Only a charge under review or applied can be refunded.");
        }

        PaymentAmountRules.RequireSupported(amount, nameof(amount));
        if (amount > Amount - RefundReservedTotal!.Value)
        {
            throw new DomainException("The refund is more than what is left of the charge.");
        }

        var refund = Create(refundId, Provider, ProviderReference, PaymentTransactionKind.Refund, amount, CurrencyCode, utcNow);
        refund.OriginalTransactionId = Id;
        refund.OriginalKind = PaymentTransactionKind.Charge;
        refund.RefundStatus = PaymentRefundStatus.Requested;
        refund.RefundRequestKey = DomainGuard.Required(refundRequestKey, nameof(refundRequestKey), PaymentFieldLimits.RefundRequestKey);
        refund.RequestFingerprint = BookingGuard.NormalizeHash(requestFingerprint, nameof(requestFingerprint));
        Touch(utcNow);
        RefundReservedTotal += amount;
        return refund;
    }

    // ---- Refund ----

    /// <summary>Hands a requested refund over (to the gateway, or to Staff for a manual one).</summary>
    public void MarkSubmitted(DateTimeOffset utcNow) => MoveRefund(PaymentRefundStatus.Submitted, utcNow, [PaymentRefundStatus.Requested]);

    /// <summary>The gateway (or Staff, from the statement) confirmed exactly the amount asked: the charge's refunded total grows by it.</summary>
    public void MarkSucceeded(PaymentTransaction charge, DateTimeOffset utcNow)
    {
        RequireOriginal(charge);
        if (charge.RefundedTotal + Amount > charge.RefundReservedTotal)
        {
            throw new DomainException("The charge has not reserved this much for refunds.");
        }

        charge.EnsureCanTouch(utcNow);
        MoveRefund(PaymentRefundStatus.Succeeded, utcNow, [PaymentRefundStatus.Submitted]);
        charge.Touch(utcNow);
        charge.RefundedTotal += Amount;
        VerifiedAtUtc = utcNow;
        ReviewReason = null;
    }

    /// <summary>The refund did not happen: its part of the charge is free to be asked again.</summary>
    public void MarkFailed(PaymentTransaction charge, DateTimeOffset utcNow) => Release(charge, PaymentRefundStatus.Failed, utcNow, [PaymentRefundStatus.Requested, PaymentRefundStatus.Submitted]);

    /// <summary>The request was withdrawn before it was submitted.</summary>
    public void Cancel(PaymentTransaction charge, DateTimeOffset utcNow) => Release(charge, PaymentRefundStatus.Cancelled, utcNow, [PaymentRefundStatus.Requested]);

    /// <summary>The gateway confirmed another amount than the one asked: the row stays <see cref="PaymentRefundStatus.Submitted"/> under review and no total moves.</summary>
    public void MarkRefundMismatch(DateTimeOffset utcNow)
    {
        RequireKind(PaymentTransactionKind.Refund);
        if (RefundStatus != PaymentRefundStatus.Submitted)
        {
            throw new DomainException("Only a submitted refund can be flagged for review.");
        }

        Touch(utcNow);
        ReviewReason = PaymentReviewReason.RefundMismatch;
    }

    /// <summary>The gateway's id of a refund, once it has one (a manual refund may never get one).</summary>
    public void AssignProviderTransactionId(string providerTransactionId, DateTimeOffset utcNow)
    {
        RequireKind(PaymentTransactionKind.Refund);
        var id = DomainGuard.Required(providerTransactionId, nameof(providerTransactionId), PaymentFieldLimits.ProviderTransactionId);
        if (ProviderTransactionId is not null)
        {
            if (ProviderTransactionId != id)
            {
                throw new DomainException("The refund already has another provider transaction id.");
            }

            return;
        }

        Touch(utcNow);
        ProviderTransactionId = id;
    }

    private void Release(PaymentTransaction charge, PaymentRefundStatus next, DateTimeOffset utcNow, PaymentRefundStatus[] from)
    {
        RequireOriginal(charge);
        if (charge.RefundReservedTotal - Amount < charge.RefundedTotal)
        {
            throw new DomainException("Releasing this refund would leave less reserved than was already refunded.");
        }

        charge.EnsureCanTouch(utcNow);
        MoveRefund(next, utcNow, from);
        charge.Touch(utcNow);
        charge.RefundReservedTotal -= Amount;
        ReviewReason = null;
    }

    private void MoveCharge(PaymentDisposition next, DateTimeOffset utcNow, PaymentDisposition[] from)
    {
        RequireKind(PaymentTransactionKind.Charge);
        if (Disposition is not { } current || !from.Contains(current))
        {
            throw new DomainException($"A charge cannot go from {Disposition} to {next}.");
        }

        Touch(utcNow);
        Disposition = next;
        if (next is PaymentDisposition.Applicable or PaymentDisposition.UnderReview)
        {
            VerifiedAtUtc ??= utcNow;
        }

        // What the charge waited for goes with the wait; only a wait that expired (MarkWaitExpired sets the reason after this) keeps it as the cause.
        WaitReason = null;
    }

    private void MoveRefund(PaymentRefundStatus next, DateTimeOffset utcNow, PaymentRefundStatus[] from)
    {
        RequireKind(PaymentTransactionKind.Refund);
        if (RefundStatus is not { } current || !from.Contains(current))
        {
            throw new DomainException($"A refund cannot go from {RefundStatus} to {next}.");
        }

        Touch(utcNow);
        RefundStatus = next;
    }

    private void RequireOriginal(PaymentTransaction charge)
    {
        ArgumentNullException.ThrowIfNull(charge);
        RequireKind(PaymentTransactionKind.Refund);
        if (charge.Kind != PaymentTransactionKind.Charge || charge.Id != OriginalTransactionId)
        {
            throw new DomainException("charge is not the charge this refund belongs to.");
        }
    }

    private void RequireKind(PaymentTransactionKind kind)
    {
        if (Kind != kind)
        {
            throw new DomainException($"This is a {Kind}, not a {kind}.");
        }
    }

    private void EnsureCanTouch(DateTimeOffset utcNow)
    {
        BookingGuard.RequireUtc(utcNow, nameof(utcNow));
        if (utcNow < UpdatedAtUtc)
        {
            throw new DomainException("utcNow cannot be earlier than the last update.");
        }
    }

    private void Touch(DateTimeOffset utcNow)
    {
        EnsureCanTouch(utcNow);
        UpdatedAtUtc = utcNow;
        Version++;
    }
}
