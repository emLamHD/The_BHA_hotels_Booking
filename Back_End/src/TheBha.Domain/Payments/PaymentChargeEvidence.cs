using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Domain.Payments;

/// <summary>Why a Paid transaction the provider reported was kept as evidence only and no <see cref="PaymentTransaction"/> was made from it. Combinable: a transaction can have several. None of this is a decision about the money, only a record of what was missing.</summary>
[Flags]
public enum PaymentChargeReview
{
    None = 0,

    /// <summary>The currency the provider reported is not exactly <c>VND</c> (compared as it came, no case folding or trimming). The number is not converted.</summary>
    CurrencyNotVnd = 1,

    /// <summary>The amount the provider reported is not a positive whole number of đồng inside the supported range.</summary>
    AmountNotRepresentable = 2,

    /// <summary>The merchant the provider reported is not the one the server expects for the attempt's Property.</summary>
    MerchantMismatch = 4,

    /// <summary>The server has no basis to say the merchant is The BHA's: no expected merchant for the attempt's Property, or, with no attempt, a merchant it does not recognise.</summary>
    NoMerchantBasis = 8,

    /// <summary>The currency the provider reported cannot be stored safely (empty, only white space, over-long, or with a control character or an unpaired surrogate), so <see cref="PaymentChargeEvidence.ReportedCurrency"/> is NULL. The value itself is not kept anywhere.</summary>
    CurrencyUnrecordable = 16,

    /// <summary>Same for the merchant: <see cref="PaymentChargeEvidence.ReportedMerchant"/> is NULL and the value is not kept anywhere.</summary>
    MerchantUnrecordable = 32
}

/// <summary>
/// BHA-CHECKOUT-001-PR16D: what the provider's server-to-server lookup reported about ONE Paid transaction, kept as it came (reference, amount, currency, merchant) together with the first time the server observed it, whether or not a <see cref="PaymentTransaction"/> could be
/// made from it. One row per <c>(Provider, ProviderTransactionId)</c>, written once; the only later changes are <see cref="MarkConflict"/> and, once, <see cref="FillProviderPaidAt"/> (PR16G). Not the raw payload, signature or headers, and never a conversion of a foreign currency.
/// <para>
/// Rule for the slices that apply money: while <see cref="ConflictObservedAtUtc"/> is set for a transaction, nothing may be applied to a booking or ledger automatically. The mark means the provider's data for this transaction contradicted itself (inside one answer, where the
/// first listed copy is what is kept here, or across observations, where the first-stored data is kept).
/// </para>
/// </summary>
public sealed class PaymentChargeEvidence
{
    public const int MaxCurrencyLength = 16;
    public const int MaxMerchantLength = 128;

    private PaymentChargeEvidence()
    {
    }

    public static PaymentChargeEvidence Record(
        Guid id,
        string provider,
        string providerTransactionId,
        string providerReference,
        long reportedAmount,
        string? reportedCurrency,
        string? reportedMerchant,
        PaymentChargeReview review,
        bool conflicting,
        DateTimeOffset observedAtUtc,
        DateTimeOffset? providerPaidAtUtc = null)
    {
        const PaymentChargeReview all = PaymentChargeReview.CurrencyNotVnd | PaymentChargeReview.AmountNotRepresentable | PaymentChargeReview.MerchantMismatch | PaymentChargeReview.NoMerchantBasis
            | PaymentChargeReview.CurrencyUnrecordable | PaymentChargeReview.MerchantUnrecordable;
        if ((review & ~all) != 0)
        {
            throw new DomainException("review is invalid.");
        }

        // A field is NULL exactly when its Unrecordable flag says the provider's value could not be stored: the flag is the only trace of it.
        if ((reportedCurrency is null) != review.HasFlag(PaymentChargeReview.CurrencyUnrecordable) || (reportedMerchant is null) != review.HasFlag(PaymentChargeReview.MerchantUnrecordable))
        {
            throw new DomainException("A reported currency or merchant is missing exactly when its unrecordable flag is set.");
        }

        var observed = BookingGuard.RequireUtc(observedAtUtc, nameof(observedAtUtc));
        return new PaymentChargeEvidence
        {
            Id = DomainGuard.RequiredId(id, nameof(id)),
            Provider = Identifier(provider, nameof(provider), PaymentFieldLimits.Provider),
            ProviderTransactionId = Identifier(providerTransactionId, nameof(providerTransactionId), PaymentFieldLimits.ProviderTransactionId),
            ProviderReference = Identifier(providerReference, nameof(providerReference), PaymentFieldLimits.ProviderReference),
            ReportedAmount = reportedAmount,
            ReportedCurrency = reportedCurrency is null ? null : ExactText(reportedCurrency, nameof(reportedCurrency), MaxCurrencyLength),
            ReportedMerchant = reportedMerchant is null ? null : ExactText(reportedMerchant, nameof(reportedMerchant), MaxMerchantLength),
            ReviewReasons = review,
            FirstObservedAtUtc = observed,
            ConflictObservedAtUtc = conflicting ? observed : null,
            ProviderPaidAtUtc = providerPaidAtUtc is { } paid ? NormalizeInstant(paid) : null
        };
    }

    /// <summary>
    /// The one way an instant the provider reported is compared and stored: UTC, cut down to the microsecond PostgreSQL keeps (never rounded up), so the value read back is exactly the value written, and the same instant in another offset, or one that
    /// differs only below a microsecond, is the same instant.
    /// </summary>
    public static DateTimeOffset NormalizeInstant(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - utc.Ticks % (TimeSpan.TicksPerMillisecond / 1000), TimeSpan.Zero);
    }

    public Guid Id { get; private set; }
    public string Provider { get; private set; } = string.Empty;
    public string ProviderTransactionId { get; private set; } = string.Empty;

    /// <summary>The merchant reference the provider's answer was about.</summary>
    public string ProviderReference { get; private set; } = string.Empty;

    /// <summary>The number the provider reported, in the unit of <see cref="ReportedCurrency"/>: never assumed to be đồng, never converted, and not checked here (it may be zero or negative).</summary>
    public long ReportedAmount { get; private set; }

    /// <summary>Exactly as reported (padding kept), or NULL when it could not be stored safely: then <see cref="PaymentChargeReview.CurrencyUnrecordable"/> is set.</summary>
    public string? ReportedCurrency { get; private set; }

    /// <summary>Exactly as reported (padding kept), or NULL when it could not be stored safely: then <see cref="PaymentChargeReview.MerchantUnrecordable"/> is set.</summary>
    public string? ReportedMerchant { get; private set; }

    /// <summary>Why no <see cref="PaymentTransaction"/> was made when this row was first written; <see cref="PaymentChargeReview.None"/> when one was. A later slice's view of the same facts may differ: this is the record of that moment.</summary>
    public PaymentChargeReview ReviewReasons { get; private set; }

    /// <summary>The server's clock, read when the lookup answer was taken and stored with the first durable write; never the notification's receive time, the provider's own time or a retry's time, and never moved back.</summary>
    public DateTimeOffset FirstObservedAtUtc { get; private set; }

    /// <summary>The first time the provider's data for this transaction contradicted itself, or null. Set once.</summary>
    public DateTimeOffset? ConflictObservedAtUtc { get; private set; }

    /// <summary>
    /// BHA-CHECKOUT-001-PR16G: the moment the PROVIDER says it collected the money, as its own server-to-server lookup of this Paid transaction reported it (S2 §4.8: the later <c>Payment.OccurredAtUtc</c>); NULL while no lookup has reported one. Never the
    /// webhook's time, the lookup's time or a retry's, and never invented. It is independent of <see cref="FirstObservedAtUtc"/>, which alone decides the D5 window. Stored as <see cref="NormalizeInstant"/> gives it; set once, then never changed or moved.
    /// </summary>
    public DateTimeOffset? ProviderPaidAtUtc { get; private set; }

    /// <summary>
    /// True only when an observation PROVES it reports the very data this row holds. A NULL on either side proves nothing: a dropped value says nothing about what the provider sent, so two NULLs are not "the same", and a NULL against a value is a difference. The caller then marks the row
    /// for review instead of treating the observation as a replay.
    /// </summary>
    public bool Reports(string providerReference, long amount, string? currency, string? merchant) =>
        string.Equals(ProviderReference, providerReference, StringComparison.Ordinal) && ReportedAmount == amount
        && ReportedCurrency is not null && string.Equals(ReportedCurrency, currency, StringComparison.Ordinal)
        && ReportedMerchant is not null && string.Equals(ReportedMerchant, merchant, StringComparison.Ordinal);

    /// <summary>Sets the provider's paid-at ONLY when none is stored yet, and returns whether it did. The caller has already proven the observation reports this very row and that the row carries no conflict mark.</summary>
    public bool FillProviderPaidAt(DateTimeOffset providerPaidAtUtc)
    {
        if (ProviderPaidAtUtc is not null)
        {
            return false;
        }

        ProviderPaidAtUtc = NormalizeInstant(providerPaidAtUtc);
        return true;
    }

    /// <summary>True only when BOTH this row and the observation know a paid-at and they are different instants. A missing one on either side is no difference: it proves nothing.</summary>
    public bool PaidAtDiffersFrom(DateTimeOffset? providerPaidAtUtc) =>
        ProviderPaidAtUtc is { } stored && providerPaidAtUtc is { } reported && stored != NormalizeInstant(reported);

    /// <summary>Keeps the first mark: a later contradiction does not move it. Returns whether this call set it.</summary>
    public bool MarkConflict(DateTimeOffset observedAtUtc)
    {
        if (ConflictObservedAtUtc is not null)
        {
            return false;
        }

        // The clock is read before the locks, so a writer that waited longer can carry an earlier time than the row it contradicts: never before the first observation (CK_PaymentChargeEvidence_Times), or the conflict would fail to persist.
        var observed = BookingGuard.RequireUtc(observedAtUtc, nameof(observedAtUtc));
        ConflictObservedAtUtc = observed < FirstObservedAtUtc ? FirstObservedAtUtc : observed;
        return true;
    }

    /// <summary>Kept as given: the same text must be handed back to the provider, so it is neither trimmed nor re-cased. Not blank, not padded, no control character, within the column.</summary>
    private static string Identifier(string value, string name, int maximumLength)
    {
        var trimmed = DomainGuard.Required(value, name, maximumLength);
        if (!string.Equals(trimmed, value, StringComparison.Ordinal) || value.Any(char.IsControl))
        {
            throw new DomainException($"{name} must not be padded or contain control characters.");
        }

        return value;
    }

    /// <summary>
    /// The one test of whether a provider-reported currency or merchant can be stored as it came: not empty, not only white space, within <paramref name="maximumLength"/>, with no control character (NUL included, which PostgreSQL cannot hold) and no unpaired surrogate (which UTF-8 cannot
    /// encode). Padding around other text is allowed and kept: " VND" is stored as reported and is simply not <c>VND</c>.
    /// </summary>
    public static bool CanStore(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumLength)
        {
            return false;
        }

        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsControl(character) || (char.IsHighSurrogate(character) ? index + 1 >= value.Length || !char.IsLowSurrogate(value[++index]) : char.IsLowSurrogate(character)))
            {
                return false;
            }
        }

        return true;
    }

    private static string ExactText(string value, string name, int maximumLength) =>
        CanStore(value, maximumLength) ? value : throw new DomainException($"{name} cannot be stored as reported.");
}
