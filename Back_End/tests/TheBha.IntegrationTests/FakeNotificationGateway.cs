using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TheBha.Application.Payments;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16A: a test-only gateway that only authenticates notifications: an HMAC over the exact bytes, with a key made fresh for each instance (so no key text exists in the repository), carried in a header.
/// Nothing registers it at runtime. The reference lookup counts its calls and throws: the inbox must never make one.
/// </summary>
public sealed class FakeNotificationGateway : IPaymentGateway
{
    public const string SignatureHeader = "X-Fake-Signature";

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private int _queries;

    public string Provider => "fake-test";

    /// <summary>How many lookups were made: the inbox makes none.</summary>
    public int Queries => Volatile.Read(ref _queries);

    /// <summary>Called inside <see cref="VerifyNotification"/>, before it answers (a probe of what exists at that moment).</summary>
    public Action? OnVerify { get; set; }

    /// <summary>A body carrying the event id and the reference, signed with this instance's key. A null id or reference leaves the field out.</summary>
    public (byte[] Body, IReadOnlyDictionary<string, string> Headers) Signed(string? eventId, string? reference = "ref_synthetic")
    {
        var fields = new Dictionary<string, string>();
        if (eventId is not null)
        {
            fields["eventId"] = eventId;
        }

        if (reference is not null)
        {
            fields["reference"] = reference;
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(fields);
        return (body, new Dictionary<string, string> { [SignatureHeader] = Convert.ToHexString(HMACSHA256.HashData(_key, body)).ToLowerInvariant() });
    }

    public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope)
    {
        OnVerify?.Invoke();
        var body = envelope.RawBody.Span;
        if (!envelope.Headers.TryGetValue(SignatureHeader, out var signature) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(_key, body)).ToLowerInvariant()), Encoding.ASCII.GetBytes(signature)))
        {
            return new GatewayNotification(false, null, null, null);
        }

        using var document = JsonDocument.Parse(envelope.RawBody);
        string? Field(string name) => document.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
        return new GatewayNotification(true, Field("eventId"), Field("reference"), null);
    }

    public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException("The inbox opens no session.");

    public Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _queries);
        throw new NotSupportedException("The inbox must not look the reference up.");
    }
}
