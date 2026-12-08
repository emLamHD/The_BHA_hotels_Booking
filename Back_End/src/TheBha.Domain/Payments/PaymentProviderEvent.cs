using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Domain.Payments;

/// <summary>What became of a received gateway notification. The three outcomes are final.</summary>
public enum PaymentEventProcessingStatus
{
    Received,
    Processed,
    Ignored,
    Rejected
}

/// <summary>
/// One gateway notification, kept for de-duplication and as evidence (BHA-CHECKOUT-001-PR14, S2 §4.2). Only a hash of the payload is kept: neither card data nor the raw body is stored. A notification whose signature was not valid
/// is born <see cref="PaymentEventProcessingStatus.Rejected"/> and can never be processed. BHA-CHECKOUT-001-PR16B adds the authenticated merchant reference the notification named, kept exactly as received so that a later lookup can
/// ask the provider about it after a restart; a row from before that carries none and stays without one.
/// </summary>
public sealed class PaymentProviderEvent
{
    private PaymentProviderEvent()
    {
    }

    public PaymentProviderEvent(Guid id, string provider, string providerEventId, bool signatureValid, string payloadHash, DateTimeOffset receivedAtUtc, string? providerReference = null)
    {
        Id = DomainGuard.RequiredId(id, nameof(id));
        Provider = DomainGuard.Required(provider, nameof(provider), PaymentFieldLimits.Provider);
        ProviderEventId = DomainGuard.Required(providerEventId, nameof(providerEventId), PaymentFieldLimits.ProviderEventId);
        SignatureValid = signatureValid;
        PayloadHash = BookingGuard.NormalizeHash(payloadHash, nameof(payloadHash));
        ReceivedAtUtc = BookingGuard.RequireUtc(receivedAtUtc, nameof(receivedAtUtc));
        ProcessingStatus = signatureValid ? PaymentEventProcessingStatus.Received : PaymentEventProcessingStatus.Rejected;
        ProviderReference = providerReference is null ? null : ExactReference(providerReference);
    }

    /// <summary>A reference is kept as it came: not trimmed, not re-cased, so the same text can be given back to the provider. Blank, padded, with a control character or over-long is refused.</summary>
    private static string ExactReference(string value)
    {
        var trimmed = DomainGuard.Required(value, nameof(value), PaymentFieldLimits.ProviderReference);
        if (!string.Equals(trimmed, value, StringComparison.Ordinal) || value.Any(char.IsControl))
        {
            throw new DomainException("The provider reference must not be padded or contain control characters.");
        }

        return value;
    }

    public Guid Id { get; private set; }
    public string Provider { get; private set; } = string.Empty;
    public string ProviderEventId { get; private set; } = string.Empty;
    public DateTimeOffset ReceivedAtUtc { get; private set; }
    public bool SignatureValid { get; private set; }
    public string PayloadHash { get; private set; } = string.Empty;

    /// <summary>The merchant reference the authenticated notification named; null on a row written before it was kept.</summary>
    public string? ProviderReference { get; private set; }
    public PaymentEventProcessingStatus ProcessingStatus { get; private set; }

    /// <summary>The attempt the notification turned out to be about, when one could be matched.</summary>
    public Guid? AttemptId { get; private set; }

    public void MarkProcessed(Guid? attemptId)
    {
        if (!SignatureValid)
        {
            throw new DomainException("A notification with an invalid signature cannot be processed.");
        }

        Finish(PaymentEventProcessingStatus.Processed);
        AttemptId = attemptId is { } id ? DomainGuard.RequiredId(id, nameof(attemptId)) : null;
    }

    public void MarkIgnored() => Finish(PaymentEventProcessingStatus.Ignored);

    public void MarkRejected() => Finish(PaymentEventProcessingStatus.Rejected);

    private void Finish(PaymentEventProcessingStatus next)
    {
        if (ProcessingStatus != PaymentEventProcessingStatus.Received)
        {
            throw new DomainException($"A notification that is {ProcessingStatus} cannot become {next}.");
        }

        ProcessingStatus = next;
    }
}
