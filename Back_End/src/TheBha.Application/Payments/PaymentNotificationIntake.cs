using System.Security.Cryptography;
using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>The three answers of the internal intake. Not an HTTP status: no endpoint exists yet, so nothing here is, or may become, a <c>2xx</c> for a provider.</summary>
public enum PaymentNotificationIntakeStatus
{
    /// <summary>A new <see cref="PaymentEventProcessingStatus.Received"/> row was committed.</summary>
    Accepted,

    /// <summary>The same <c>(Provider, ProviderEventId)</c> is already committed; the first row is untouched.</summary>
    Duplicate,

    /// <summary>The notification is not authentic or carries no storable event id. Nothing was written and no reason is given.</summary>
    Rejected
}

/// <summary>The inbox row of <see cref="PaymentProviderEvent"/>, written by the one operation the intake needs.</summary>
public interface IPaymentProviderEventStore
{
    /// <summary>
    /// Writes one <see cref="PaymentEventProcessingStatus.Received"/> row (with the authenticated merchant reference, exactly as received) and commits it. Returns <c>true</c> for the new row and <c>false</c> only when a committed row with the same <c>(Provider, ProviderEventId)</c> already exists
    /// (the one unique index of the table). Any other failure is thrown: it must never be taken for a duplicate.
    /// </summary>
    Task<bool> TryRecordReceivedAsync(string provider, string providerEventId, string providerReference, string payloadHash, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken);
}

/// <summary>
/// BHA-CHECKOUT-001-PR16A, S2 §4.6 item 1 without the endpoint (PR16B: the row also keeps the authenticated merchant reference, so a lookup can be made from the database alone after a restart, see <see cref="PaymentInboxRecovery"/>): takes the raw body and the headers of a notification, has the gateway authenticate them FIRST (no database connection, transaction or lock exists yet), and only for an authenticated
/// notification with a storable event id keeps one inbox row, de-duplicated by the unique <c>(Provider, ProviderEventId)</c>. The hash is SHA-256 over the original bytes; the body, the signature and the headers are neither stored nor logged (this class
/// has no logger). A notification is only a prompt to look (<see cref="IPaymentGateway.VerifyNotification"/>), and one that names no storable merchant reference is rejected like one without an event id: this does not query the provider, match an attempt, move money, touch a booking, or mark anything
/// <see cref="PaymentEventProcessingStatus.Processed"/>. A replay of a known event id, whatever its body, is <see cref="PaymentNotificationIntakeStatus.Duplicate"/> and changes nothing. Nothing registers this at runtime.
/// </summary>
public sealed class PaymentNotificationIntake(IPaymentGateway gateway, IPaymentProviderEventStore store, TimeProvider clock)
{
    public async Task<PaymentNotificationIntakeStatus> ReceiveAsync(ReadOnlyMemory<byte> rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var provider = gateway.Provider;
        if (!IsStorable(provider, PaymentFieldLimits.Provider))
        {
            throw new InvalidOperationException("The payment gateway reports a provider name that cannot be stored.");
        }

        var notification = gateway.VerifyNotification(new GatewayNotificationEnvelope(rawBody, headers));
        if (notification is not { SignatureValid: true, ProviderEventId: { } eventId, ProviderReference: { } reference } ||
            !IsStorable(eventId, PaymentFieldLimits.ProviderEventId) || !IsStorable(reference, PaymentFieldLimits.ProviderReference))
        {
            return PaymentNotificationIntakeStatus.Rejected;
        }

        var hash = Convert.ToHexString(SHA256.HashData(rawBody.Span)).ToLowerInvariant();
        var recorded = await store.TryRecordReceivedAsync(provider, eventId, reference, hash, clock.GetUtcNow().ToUniversalTime(), cancellationToken);
        return recorded ? PaymentNotificationIntakeStatus.Accepted : PaymentNotificationIntakeStatus.Duplicate;
    }

    /// <summary>Not blank, not padded (the domain trims, so a padded id would be stored as another text and merge with the plain one), no control characters, within the column.</summary>
    internal static bool IsStorable(string? value, int maximumLength) =>
        value is { Length: > 0 } && value.Length <= maximumLength && string.Equals(value, value.Trim(), StringComparison.Ordinal) && !value.Any(char.IsControl);
}
