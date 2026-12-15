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
    private int _verified;

    public string Provider => "fake-test";

    /// <summary>How many lookups were made: the inbox makes none.</summary>
    public int Queries => Volatile.Read(ref _queries);

    /// <summary>How many times <see cref="VerifyNotification"/> was called.</summary>
    public int Verified => Volatile.Read(ref _verified);

    /// <summary>The bytes and the headers of the last notification handed to <see cref="VerifyNotification"/>, as the gateway saw them (copied: the buffer behind the span is the caller's).</summary>
    public (byte[] Body, IReadOnlyDictionary<string, string> Headers)? LastSeen { get; private set; }

    /// <summary>Called inside <see cref="VerifyNotification"/>, before it answers (a probe of what exists at that moment).</summary>
    public Action? OnVerify { get; set; }

    /// <summary>When set, every authenticated notification names this reference whatever its body says (an adapter that reads the reference from somewhere the hash does not cover): the same bytes can then differ from a committed row in the reference alone.</summary>
    public string? ReferenceOverride { get; set; }

    /// <summary>A body carrying the event id and the reference, signed with this instance's key. A null id or reference leaves the field out; a note only changes the bytes (so the hash) of the same event.</summary>
    public (byte[] Body, IReadOnlyDictionary<string, string> Headers) Signed(string? eventId, string? reference = "ref_synthetic", string? note = null)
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

        if (note is not null)
        {
            fields["note"] = note;
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(fields);
        return (body, new Dictionary<string, string> { [SignatureHeader] = Convert.ToHexString(HMACSHA256.HashData(_key, body)).ToLowerInvariant() });
    }

    /// <summary>The signature header of exactly these bytes (a body that is not what <c>Signed</c> would write: spaces, an escaped character, a key order a parse would change).</summary>
    public IReadOnlyDictionary<string, string> SignatureFor(byte[] body) =>
        new Dictionary<string, string> { [SignatureHeader] = Convert.ToHexString(HMACSHA256.HashData(_key, body)).ToLowerInvariant() };

    public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope)
    {
        Interlocked.Increment(ref _verified);
        LastSeen = (envelope.RawBody.ToArray(), envelope.Headers);
        OnVerify?.Invoke();
        var body = envelope.RawBody.Span;
        if (!envelope.Headers.TryGetValue(SignatureHeader, out var signature) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(_key, body)).ToLowerInvariant()), Encoding.ASCII.GetBytes(signature)))
        {
            return new GatewayNotification(false, null, null, null);
        }

        using var document = JsonDocument.Parse(envelope.RawBody);
        string? Field(string name) => document.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
        return new GatewayNotification(true, Field("eventId"), ReferenceOverride ?? Field("reference"), null);
    }

    public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException("The inbox opens no session.");

    public Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _queries);
        throw new NotSupportedException("The inbox must not look the reference up.");
    }
}
