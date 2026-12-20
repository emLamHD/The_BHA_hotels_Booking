using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Domain.Payments;

/// <summary>How an authentic IPN related to the attempt of its reference when it was observed. A callback that matched the merchant bound to an attempt is not here on purpose: that one belongs to the inbox, and this table never holds it.</summary>
public enum PaymentIpnRelation
{
    /// <summary>No attempt of the provider had the reference.</summary>
    NoAttempt,

    /// <summary>The attempt carried no merchant.</summary>
    MerchantNotBound,

    /// <summary>The attempt was bound to another merchant than the one that signed the callback.</summary>
    MerchantMismatch,
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-2: one AUTHENTIC provider callback that did not match an attempt's merchant, kept for triage by a person. It is not an inbox row (no status, nothing sweeps it, nothing marks it processed), not charge evidence and not a payment:
/// no charge, folio, booking or ACK ever follows from it. The first row committed under <c>(Provider, ProviderEventId)</c> is immutable: this type has no setter and no method that changes a field. The seven authenticated fields are kept exactly as the provider sent them (a number of
/// only zeros and a payment date included); <see cref="ReceivedAtUtc"/> is when the callback was received, not when any money was first seen. Neither the raw query, the signature nor a key is ever held.
/// </summary>
public sealed class PaymentIpnObservation
{
    private PaymentIpnObservation()
    {
    }

    public PaymentIpnObservation(
        Guid id,
        string provider,
        string providerEventId,
        string payloadHash,
        string providerReference,
        string tmnCode,
        long amountVnd,
        string responseCode,
        string transactionStatus,
        string transactionNo,
        string? payDate,
        PaymentIpnRelation relation,
        DateTimeOffset receivedAtUtc)
    {
        Id = DomainGuard.RequiredId(id, nameof(id));
        Provider = Exact(provider, nameof(provider), PaymentFieldLimits.Provider);
        ProviderEventId = Exact(providerEventId, nameof(providerEventId), PaymentFieldLimits.ProviderEventId);
        PayloadHash = BookingGuard.NormalizeHash(payloadHash, nameof(payloadHash));
        ProviderReference = Exact(providerReference, nameof(providerReference), PaymentFieldLimits.ProviderReference);
        TmnCode = Exact(tmnCode, nameof(tmnCode), PaymentChargeEvidence.MaxMerchantLength);
        AmountVnd = amountVnd > 0 ? amountVnd : throw new DomainException("amountVnd must be positive.");
        ResponseCode = Exact(responseCode, nameof(responseCode), 2);
        TransactionStatus = Exact(transactionStatus, nameof(transactionStatus), 2);
        TransactionNo = Exact(transactionNo, nameof(transactionNo), MaxTransactionNoLength);
        PayDate = payDate is null ? null : Exact(payDate, nameof(payDate), PayDateLength);
        Relation = Enum.IsDefined(relation) ? relation : throw new DomainException("relation is not a known value.");
        ReceivedAtUtc = BookingGuard.RequireUtc(receivedAtUtc, nameof(receivedAtUtc));
    }

    public const int MaxTransactionNoLength = 15;
    public const int PayDateLength = 14;

    /// <summary>Kept as given: a value that trimming would change is refused, never trimmed (a transaction number is compared as text).</summary>
    private static string Exact(string value, string parameterName, int maximumLength)
    {
        var normalized = DomainGuard.Required(value, parameterName, maximumLength);
        return string.Equals(normalized, value, StringComparison.Ordinal) ? value : throw new DomainException($"{parameterName} must not be padded.");
    }

    public Guid Id { get; private set; }
    public string Provider { get; private set; } = string.Empty;
    public string ProviderEventId { get; private set; } = string.Empty;
    public string PayloadHash { get; private set; } = string.Empty;
    public string ProviderReference { get; private set; } = string.Empty;
    public string TmnCode { get; private set; } = string.Empty;
    public long AmountVnd { get; private set; }
    public string ResponseCode { get; private set; } = string.Empty;
    public string TransactionStatus { get; private set; } = string.Empty;

    /// <summary>As the provider sent it, leading zeros kept; may be only zeros.</summary>
    public string TransactionNo { get; private set; } = string.Empty;

    /// <summary>The provider's 14 digits as sent, or null when none was sent. Not a time.</summary>
    public string? PayDate { get; private set; }

    public PaymentIpnRelation Relation { get; private set; }

    /// <summary>When the first of these callbacks was received, from the server's clock.</summary>
    public DateTimeOffset ReceivedAtUtc { get; private set; }
}
