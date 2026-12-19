using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Domain.Payments;

/// <summary>
/// The outcome of the booking an online payment is for, not of the money (S2 §4.4: money lives in <see cref="PaymentTransaction"/>). Persisted as text; <c>CK_PaymentAttempts_Status</c> closes the set.
/// <see cref="Confirmed"/>, <see cref="Cancelled"/> and <see cref="Failed"/> are final for the booking outcome; money that arrives afterwards is still recorded on its own rows.
/// </summary>
public enum PaymentAttemptStatus
{
    Initiated,
    AwaitingPayment,
    Confirmed,
    Expired,
    Cancelled,
    Failed,
    NeedsReview
}

/// <summary>The edges of the S2 §4.4 attempt diagram and nothing else. Which edge a given payment takes (late money, stock recheck, refunds) is policy left to D5, D8 and D12, and is not decided here.</summary>
public static class PaymentAttemptStatusRules
{
    private static readonly Dictionary<PaymentAttemptStatus, PaymentAttemptStatus[]> Edges = new()
    {
        // Initiated → NeedsReview (PR16E): money of the wrong amount can arrive before the session is stored; the attempt is held for review then, and Tx C1 keeps whatever status it finds.
        [PaymentAttemptStatus.Initiated] = [PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Confirmed, PaymentAttemptStatus.Failed, PaymentAttemptStatus.Expired, PaymentAttemptStatus.NeedsReview],
        [PaymentAttemptStatus.AwaitingPayment] = [PaymentAttemptStatus.Confirmed, PaymentAttemptStatus.Expired, PaymentAttemptStatus.Cancelled, PaymentAttemptStatus.Failed, PaymentAttemptStatus.NeedsReview],
        [PaymentAttemptStatus.Expired] = [PaymentAttemptStatus.Confirmed, PaymentAttemptStatus.NeedsReview],
        [PaymentAttemptStatus.NeedsReview] = [PaymentAttemptStatus.Confirmed, PaymentAttemptStatus.Cancelled]
    };

    public static bool CanTransition(PaymentAttemptStatus from, PaymentAttemptStatus to) => Edges.TryGetValue(from, out var next) && next.Contains(to);

    public static bool IsFinal(PaymentAttemptStatus status) => !Edges.ContainsKey(status);

    /// <summary>The "linking invariant" of S2 §4.4: money may become <c>Applied</c> only against an attempt that can still reach <see cref="PaymentAttemptStatus.Confirmed"/>.</summary>
    public static bool CanStillConfirm(PaymentAttemptStatus status) => CanTransition(status, PaymentAttemptStatus.Confirmed);
}

/// <summary>
/// One online payment attempt (BHA-CHECKOUT-001-PR14, S2 §4.2): the root of a payment, tied to the server-side Active hold that keeps the stock (D11/H1) and to at most one Reservation, which exists only once the money is confirmed.
/// The price snapshot is not copied: the nights and promotion stay on the hold and are read from there. What is frozen here is the amounts the server decided (<see cref="Quote"/>) and the hold's own 15-minute lifetime (D4):
/// they are set once, in the constructor, and no member changes them.
/// </summary>
public sealed class PaymentAttempt
{
    private PaymentAttempt()
    {
    }

    /// <summary>
    /// Opens an attempt for an Active, unexpired hold that no signed-in guest owns (H1: the hold's access is a random hash nobody holds, so the public hold routes cannot reach it). The attempt starts when its hold started: both are written
    /// in one transaction with one clock reading, so <see cref="ExpiresAtUtc"/> is the hold's own expiry.
    /// </summary>
    public PaymentAttempt(
        Guid id,
        InventoryHold hold,
        PaymentOption option,
        Guid? customerAccountId,
        string? guestAccessTokenHash,
        string scopeHash,
        string keyHash,
        string requestFingerprint,
        string provider,
        string providerReference,
        DateTimeOffset utcNow,
        string? providerMerchant = null)
    {
        ArgumentNullException.ThrowIfNull(hold);
        BookingGuard.RequireUtc(utcNow, nameof(utcNow));
        if (hold.Status != BookingHoldStatus.Active || hold.IsExpiredAt(utcNow))
        {
            throw new DomainException("An attempt needs an Active, unexpired hold.");
        }

        if (hold.CustomerAccountId is not null)
        {
            throw new DomainException("The hold of an attempt must not belong to a customer account: the public hold routes would then reach it.");
        }

        var quote = PaymentAmountRules.Quote(option, hold.TotalAmount, hold.CurrencyCode);
        Id = DomainGuard.RequiredId(id, nameof(id));
        PropertyId = hold.PropertyId;
        HoldId = hold.Id;
        GuestAccessTokenHash = BookingGuard.ValidateOwnership(customerAccountId, guestAccessTokenHash);
        CustomerAccountId = customerAccountId;
        ScopeHash = BookingGuard.NormalizeHash(scopeHash, nameof(scopeHash));
        KeyHash = BookingGuard.NormalizeHash(keyHash, nameof(keyHash));
        RequestFingerprint = BookingGuard.NormalizeHash(requestFingerprint, nameof(requestFingerprint));
        Option = option;
        CurrencyCode = FolioEntry.Vnd;
        TotalAmount = quote.TotalAmount;
        PayableAmount = quote.PayableAmount;
        RulesVersion = quote.RulesVersion;
        Provider = DomainGuard.Required(provider, nameof(provider), PaymentFieldLimits.Provider);
        ProviderReference = DomainGuard.Required(providerReference, nameof(providerReference), PaymentFieldLimits.ProviderReference);
        // Exact text, kept as given (it is compared ordinally later): a merchant that cannot be stored as it is never becomes a trimmed one.
        ProviderMerchant = providerMerchant is null ? null : PaymentChargeEvidence.CanStore(providerMerchant, PaymentChargeEvidence.MaxMerchantLength) ? providerMerchant : throw new DomainException("providerMerchant cannot be stored as given.");
        Status = PaymentAttemptStatus.Initiated;
        CreatedAtUtc = hold.CreatedAtUtc;
        ExpiresAtUtc = hold.ExpiresAtUtc;
        UpdatedAtUtc = utcNow;
    }

    public Guid Id { get; private set; }
    public Guid PropertyId { get; private set; }
    public Guid HoldId { get; private set; }

    /// <summary>Null until the money is confirmed; set together with <see cref="PaymentAttemptStatus.Confirmed"/>.</summary>
    public Guid? ReservationId { get; private set; }

    /// <summary>Exactly one of <see cref="CustomerAccountId"/> and <see cref="GuestAccessTokenHash"/> (D10: a guest's token is client-generated and only its hash is stored), as on a hold.</summary>
    public Guid? CustomerAccountId { get; private set; }

    public string? GuestAccessTokenHash { get; private set; }
    public string ScopeHash { get; private set; } = string.Empty;
    public string KeyHash { get; private set; } = string.Empty;
    public string RequestFingerprint { get; private set; } = string.Empty;
    public PaymentOption Option { get; private set; }
    public string CurrencyCode { get; private set; } = string.Empty;
    public long TotalAmount { get; private set; }
    public long PayableAmount { get; private set; }
    public int RulesVersion { get; private set; }
    public string Provider { get; private set; } = string.Empty;

    /// <summary>The merchant's own code for this attempt, sent to the gateway at session creation. Unique per provider.</summary>
    public string ProviderReference { get; private set; } = string.Empty;

    /// <summary>
    /// BHA-CHECKOUT-001-PR17A8B: the merchant this attempt's payment link is issued for, chosen once in Tx A from the server's own configuration and never changed (no member sets it after the constructor). An identifier, not a secret. Null on every row written before this existed and on every
    /// provider that does not bind a merchant: such a row is never given a merchant afterwards, from a link or from the Property's current configuration.
    /// </summary>
    public string? ProviderMerchant { get; private set; }

    public string? ProviderSessionRef { get; private set; }

    /// <summary>
    /// BHA-CHECKOUT-001-PR17A4: for a gateway that issues a signed link the server cannot rebuild, the final link exactly as the gateway returned it, and the transaction date text (14 digits) it was signed with, as received. Both set together with
    /// <see cref="ProviderSessionRef"/> or both null; never changed once set. Null on every row that was written before this existed and on every gateway that rebuilds its link from the reference.
    /// </summary>
    public string? CheckoutUrl { get; private set; }

    public string? CheckoutTransactionDate { get; private set; }
    public PaymentAttemptStatus Status { get; private set; }

    /// <summary>The gateway says more was collected than the known <see cref="PaymentTransaction"/> charges add up to. A flag only (it never rises and falls with a row of money); null and <see cref="ObservedAtUtc"/> go together.</summary>
    public long? ObservedPaidTotal { get; private set; }

    public DateTimeOffset? ObservedAtUtc { get; private set; }
    public DateTimeOffset ExpiresAtUtc { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    /// <summary>Optimistic-concurrency token: counts the changes made to this row.</summary>
    public int Version { get; private set; }

    public PaymentQuote Quote => new(Option, TotalAmount, PayableAmount, RulesVersion);

    /// <summary>The frozen amounts hold until the attempt's own expiry (D2). After it, what happens to money that still arrives is the late-money policy (D5), not a recalculation.</summary>
    public bool SnapshotAppliesAt(DateTimeOffset utcNow) => BookingGuard.RequireUtc(utcNow, nameof(utcNow)) < ExpiresAtUtc;

    /// <summary>
    /// Keeps the gateway's session (once; the same one again is a no-op) and moves <see cref="PaymentAttemptStatus.Initiated"/> to <see cref="PaymentAttemptStatus.AwaitingPayment"/>. In any other status the session is kept and the status is not touched.
    /// The session is the reference, and for a stored-link gateway the link and its transaction date as a pair: another reference, another link or another date than the stored ones is refused, and so is a link offered for a row that has none.
    /// </summary>
    public void RecordSession(string providerSessionRef, DateTimeOffset utcNow, string? checkoutUrl = null, string? checkoutTransactionDate = null)
    {
        var reference = DomainGuard.Required(providerSessionRef, nameof(providerSessionRef), PaymentFieldLimits.ProviderSessionRef);
        if ((checkoutUrl is null) != (checkoutTransactionDate is null))
        {
            throw new DomainException("checkoutUrl and checkoutTransactionDate go together.");
        }

        if (checkoutUrl is not null)
        {
            // Kept untouched: a link is signed text, so it is neither trimmed nor reformatted.
            if (checkoutUrl.Length is 0 or > PaymentFieldLimits.CheckoutUrl || string.IsNullOrWhiteSpace(checkoutUrl))
            {
                throw new DomainException("checkoutUrl is not storable.");
            }

            if (checkoutTransactionDate!.Length != PaymentFieldLimits.CheckoutTransactionDate || !checkoutTransactionDate.All(char.IsAsciiDigit))
            {
                throw new DomainException("checkoutTransactionDate is not storable.");
            }
        }

        if (ProviderSessionRef is not null && !HoldsSession(reference, checkoutUrl, checkoutTransactionDate))
        {
            throw new DomainException("providerSessionRef is already set to another value.");
        }

        var moves = Status == PaymentAttemptStatus.Initiated;
        if (ProviderSessionRef is null || moves)
        {
            Touch(utcNow);
            ProviderSessionRef = reference;
            CheckoutUrl = checkoutUrl;
            CheckoutTransactionDate = checkoutTransactionDate;
            if (moves)
            {
                Status = PaymentAttemptStatus.AwaitingPayment;
            }
        }
    }

    /// <summary>Whether the stored session is exactly this one: the same reference and the same link and date (all text compared as it is), a missing link matching only a missing link.</summary>
    public bool HoldsSession(string providerSessionRef, string? checkoutUrl, string? checkoutTransactionDate) =>
        string.Equals(ProviderSessionRef, providerSessionRef, StringComparison.Ordinal) && string.Equals(CheckoutUrl, checkoutUrl, StringComparison.Ordinal) &&
        string.Equals(CheckoutTransactionDate, checkoutTransactionDate, StringComparison.Ordinal);

    /// <summary>The booking exists: the attempt is confirmed and points at it in the same step.</summary>
    public void Confirm(Guid reservationId, DateTimeOffset utcNow)
    {
        var id = DomainGuard.RequiredId(reservationId, nameof(reservationId));
        MoveTo(PaymentAttemptStatus.Confirmed, utcNow);
        ReservationId = id;
    }

    public void Expire(DateTimeOffset utcNow) => MoveTo(PaymentAttemptStatus.Expired, utcNow);

    public void Cancel(DateTimeOffset utcNow) => MoveTo(PaymentAttemptStatus.Cancelled, utcNow);

    public void Fail(DateTimeOffset utcNow) => MoveTo(PaymentAttemptStatus.Failed, utcNow);

    public void MarkNeedsReview(DateTimeOffset utcNow) => MoveTo(PaymentAttemptStatus.NeedsReview, utcNow);

    /// <summary>Raises the flag (never lowers it) when the gateway reports a larger collected total than before.</summary>
    public void ObservePaidTotal(long paidTotal, DateTimeOffset utcNow)
    {
        PaymentAmountRules.RequireSupported(paidTotal, nameof(paidTotal));
        if (ObservedPaidTotal is { } known && paidTotal <= known)
        {
            return;
        }

        Touch(utcNow);
        ObservedPaidTotal = paidTotal;
        ObservedAtUtc = utcNow;
    }

    private void MoveTo(PaymentAttemptStatus next, DateTimeOffset utcNow)
    {
        if (!PaymentAttemptStatusRules.CanTransition(Status, next))
        {
            throw new DomainException($"An attempt cannot go from {Status} to {next}.");
        }

        Touch(utcNow);
        Status = next;
    }

    private void Touch(DateTimeOffset utcNow)
    {
        BookingGuard.RequireUtc(utcNow, nameof(utcNow));
        if (utcNow < UpdatedAtUtc)
        {
            throw new DomainException("utcNow cannot be earlier than the last update.");
        }

        UpdatedAtUtc = utcNow;
        Version++;
    }
}
