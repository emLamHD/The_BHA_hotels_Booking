using System.Security.Cryptography;
using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>
/// The answers of the internal intake. Not an HTTP status: the webhook route (BHA-CHECKOUT-001 webhook intake) maps every accepted and every duplicate answer to the one same <c>200</c>, so a caller cannot tell them apart; the
/// finer duplicate answers exist so that a difference between a replay and the committed row is known inside the system (and tested), never to be reported to the sender.
/// </summary>
public enum PaymentNotificationIntakeStatus
{
    /// <summary>A new <see cref="PaymentEventProcessingStatus.Received"/> row was committed.</summary>
    Accepted,

    /// <summary>The same <c>(Provider, ProviderEventId)</c> is already committed, with the same payload hash and the same merchant reference; the first row is untouched.</summary>
    Duplicate,

    /// <summary>The key is already committed; the authenticated reference is the same but the bytes (their SHA-256) are not. The first row is untouched.</summary>
    DuplicateHashDiffers,

    /// <summary>The key is already committed; the bytes are the same but the authenticated reference is not (a row written before references were kept has none, so it differs from any). The first row is untouched.</summary>
    DuplicateReferenceDiffers,

    /// <summary>The key is already committed; both the bytes and the authenticated reference differ. The first row is untouched.</summary>
    DuplicateHashAndReferenceDiffer,

    /// <summary>The notification is not authentic or carries no storable event id. Nothing was written and no reason is given.</summary>
    Rejected
}

/// <summary>The only two facts of a committed inbox row that a replay is compared with: nothing else of the row (and nothing of the body) leaves the store.</summary>
public sealed record PaymentInboxStoredEvent(string PayloadHash, string? ProviderReference);

/// <summary>The inbox row of <see cref="PaymentProviderEvent"/>, written by the one operation the intake needs.</summary>
public interface IPaymentProviderEventStore
{
    /// <summary>
    /// Writes one <see cref="PaymentEventProcessingStatus.Received"/> row (with the authenticated merchant reference, exactly as received) and commits it. Returns <c>null</c> for the new row and, only when a committed row with the same <c>(Provider, ProviderEventId)</c> already
    /// exists (the one unique index of the table), that row's hash and reference, read back after its commit. Any other failure is thrown: it must never be taken for a duplicate.
    /// </summary>
    Task<PaymentInboxStoredEvent?> TryRecordReceivedAsync(string provider, string providerEventId, string providerReference, string payloadHash, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken);
}

/// <summary>
/// BHA-CHECKOUT-001-PR16A, S2 §4.6 item 1 without the endpoint (PR16B: the row also keeps the authenticated merchant reference, so a lookup can be made from the database alone after a restart, see <see cref="PaymentInboxRecovery"/>): takes the raw body and the headers of a notification, has the gateway authenticate them FIRST (no database connection, transaction or lock exists yet), and only for an authenticated
/// notification with a storable event id keeps one inbox row, de-duplicated by the unique <c>(Provider, ProviderEventId)</c>. The hash is SHA-256 over the original bytes; the body, the signature and the headers are neither stored nor logged (this class
/// has no logger). A notification is only a prompt to look (<see cref="IPaymentGateway.VerifyNotification"/>), and one that names no storable merchant reference is rejected like one without an event id: this does not query the provider, match an attempt, move money, touch a booking, or mark anything
/// <see cref="PaymentEventProcessingStatus.Processed"/>. A replay of a known event id, whatever its body, changes nothing: it is a duplicate, and the answer says whether its bytes, its reference or both differ from the committed row (BHA-CHECKOUT-001 webhook intake). The webhook route registers no gateway at runtime.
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
        var existing = await store.TryRecordReceivedAsync(provider, eventId, reference, hash, clock.GetUtcNow().ToUniversalTime(), cancellationToken);
        if (existing is null)
        {
            return PaymentNotificationIntakeStatus.Accepted;
        }

        var hashDiffers = !string.Equals(existing.PayloadHash, hash, StringComparison.Ordinal);
        var referenceDiffers = !string.Equals(existing.ProviderReference, reference, StringComparison.Ordinal);
        return (hashDiffers, referenceDiffers) switch
        {
            (false, false) => PaymentNotificationIntakeStatus.Duplicate,
            (true, false) => PaymentNotificationIntakeStatus.DuplicateHashDiffers,
            (false, true) => PaymentNotificationIntakeStatus.DuplicateReferenceDiffers,
            _ => PaymentNotificationIntakeStatus.DuplicateHashAndReferenceDiffer
        };
    }

    /// <summary>Not blank, not padded (the domain trims, so a padded id would be stored as another text and merge with the plain one), no control characters, within the column.</summary>
    internal static bool IsStorable(string? value, int maximumLength) =>
        value is { Length: > 0 } && value.Length <= maximumLength && string.Equals(value, value.Trim(), StringComparison.Ordinal) && !value.Any(char.IsControl);
}
