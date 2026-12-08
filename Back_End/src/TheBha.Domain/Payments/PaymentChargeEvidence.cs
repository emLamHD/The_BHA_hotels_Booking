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
    NoMerchantBasis = 8
}

/// <summary>
/// BHA-CHECKOUT-001-PR16D: what the provider's server-to-server lookup reported about ONE Paid transaction, kept as it came (reference, amount, currency, merchant) together with the first time the server observed it, whether or not a <see cref="PaymentTransaction"/> could be
/// made from it. One row per <c>(Provider, ProviderTransactionId)</c>, written once; the only later change is <see cref="MarkConflict"/>. Not the raw payload, signature or headers, and never a conversion of a foreign currency.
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
        string reportedCurrency,
        string reportedMerchant,
        PaymentChargeReview review,
        bool conflicting,
        DateTimeOffset observedAtUtc)
    {
        if ((review & ~(PaymentChargeReview.CurrencyNotVnd | PaymentChargeReview.AmountNotRepresentable | PaymentChargeReview.MerchantMismatch | PaymentChargeReview.NoMerchantBasis)) != 0)
        {
            throw new DomainException("review is invalid.");
        }

        var observed = BookingGuard.RequireUtc(observedAtUtc, nameof(observedAtUtc));
        return new PaymentChargeEvidence
        {
            Id = DomainGuard.RequiredId(id, nameof(id)),
            Provider = Identifier(provider, nameof(provider), PaymentFieldLimits.Provider),
            ProviderTransactionId = Identifier(providerTransactionId, nameof(providerTransactionId), PaymentFieldLimits.ProviderTransactionId),
            ProviderReference = Identifier(providerReference, nameof(providerReference), PaymentFieldLimits.ProviderReference),
            ReportedAmount = reportedAmount,
            ReportedCurrency = ExactText(reportedCurrency, nameof(reportedCurrency), MaxCurrencyLength),
            ReportedMerchant = ExactText(reportedMerchant, nameof(reportedMerchant), MaxMerchantLength),
            ReviewReasons = review,
            FirstObservedAtUtc = observed,
            ConflictObservedAtUtc = conflicting ? observed : null
        };
    }

    public Guid Id { get; private set; }
    public string Provider { get; private set; } = string.Empty;
    public string ProviderTransactionId { get; private set; } = string.Empty;

    /// <summary>The merchant reference the provider's answer was about.</summary>
    public string ProviderReference { get; private set; } = string.Empty;

    /// <summary>The number the provider reported, in the unit of <see cref="ReportedCurrency"/>: never assumed to be đồng, never converted, and not checked here (it may be zero or negative).</summary>
    public long ReportedAmount { get; private set; }

    /// <summary>Exactly as reported.</summary>
    public string ReportedCurrency { get; private set; } = string.Empty;

    /// <summary>Exactly as reported.</summary>
    public string ReportedMerchant { get; private set; } = string.Empty;

    /// <summary>Why no <see cref="PaymentTransaction"/> was made when this row was first written; <see cref="PaymentChargeReview.None"/> when one was. A later slice's view of the same facts may differ: this is the record of that moment.</summary>
    public PaymentChargeReview ReviewReasons { get; private set; }

    /// <summary>The server's clock, read when the lookup answer was taken and stored with the first durable write; never the notification's receive time, the provider's own time or a retry's time, and never moved back.</summary>
    public DateTimeOffset FirstObservedAtUtc { get; private set; }

    /// <summary>The first time the provider's data for this transaction contradicted itself, or null. Set once.</summary>
    public DateTimeOffset? ConflictObservedAtUtc { get; private set; }

    /// <summary>True when an observation reports the very data this row holds.</summary>
    public bool Reports(string providerReference, long amount, string currency, string merchant) =>
        string.Equals(ProviderReference, providerReference, StringComparison.Ordinal) && ReportedAmount == amount
        && string.Equals(ReportedCurrency, currency, StringComparison.Ordinal) && string.Equals(ReportedMerchant, merchant, StringComparison.Ordinal);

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

    /// <summary>Evidence is what the provider said, so padding is kept; only an empty value, a control character or an over-long value cannot be stored.</summary>
    private static string ExactText(string? value, string name, int maximumLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maximumLength || value.Any(char.IsControl))
        {
            throw new DomainException($"{name} must be 1 to {maximumLength} characters without control characters.");
        }

        return value;
    }
}
