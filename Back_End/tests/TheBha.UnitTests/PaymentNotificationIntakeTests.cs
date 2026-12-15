using System.Security.Cryptography;
using System.Text;
using TheBha.Application.Payments;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR16A: the order and the outcomes of the internal inbox intake, with a stub gateway and a stub store (the real table is covered on PostgreSQL by the integration tests).</summary>
public sealed class PaymentNotificationIntakeTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-09T03:00:00Z");
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("{\"synthetic\":\"body\"}");
    private static readonly IReadOnlyDictionary<string, string> Headers = new Dictionary<string, string> { ["X-Synthetic"] = "header" };

    private sealed class StubGateway(GatewayNotification answer, List<string> log) : IPaymentGateway
    {
        public string Provider { get; init; } = "fake-test";
        public GatewayNotificationEnvelope? Seen { get; private set; }

        public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope)
        {
            log.Add("verify");
            Seen = envelope;
            return answer;
        }

        public Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken) => throw new NotSupportedException("The intake must not look the reference up.");
    }

    private sealed class StubStore(List<string> log, Func<PaymentInboxStoredEvent?>? answer = null) : IPaymentProviderEventStore
    {
        public List<(string Provider, string EventId, string Reference, string Hash, DateTimeOffset At)> Calls { get; } = [];

        public Task<PaymentInboxStoredEvent?> TryRecordReceivedAsync(string provider, string providerEventId, string providerReference, string payloadHash, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken)
        {
            log.Add("store");
            Calls.Add((provider, providerEventId, providerReference, payloadHash, receivedAtUtc));
            return Task.FromResult(answer?.Invoke());
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Task<PaymentNotificationIntakeStatus> ReceiveAsync(StubGateway gateway, StubStore store) =>
        new PaymentNotificationIntake(gateway, store, new FixedClock()).ReceiveAsync(Body, Headers, CancellationToken.None);

    [Fact]
    public async Task A_verified_notification_is_authenticated_first_then_kept_once_with_the_hash_of_the_original_bytes_and_the_clock_time()
    {
        var log = new List<string>();
        var gateway = new StubGateway(new GatewayNotification(true, "evt_1", "Ref_Mixed.Case-1", "txn_ignored"), log);
        var store = new StubStore(log);

        var status = await ReceiveAsync(gateway, store);

        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, status);
        Assert.Equal(["verify", "store"], log);
        Assert.Equal(("fake-test", "evt_1", "Ref_Mixed.Case-1", Convert.ToHexString(SHA256.HashData(Body)).ToLowerInvariant(), Now), Assert.Single(store.Calls));
        Assert.Equal(Body, gateway.Seen!.RawBody.ToArray());
        Assert.Same(Headers, gateway.Seen.Headers);
    }

    [Fact]
    public async Task A_known_event_id_is_a_duplicate_and_a_store_failure_is_not_swallowed()
    {
        var log = new List<string>();
        var gateway = new StubGateway(new GatewayNotification(true, "evt_1", "ref_1", null), log);

        Assert.Equal(PaymentNotificationIntakeStatus.Duplicate, await ReceiveAsync(gateway, new StubStore(log, () => Committed(Body, "ref_1"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(gateway, new StubStore(log, () => throw new InvalidOperationException("injected"))));
    }

    private static PaymentInboxStoredEvent Committed(byte[] body, string? reference) => new(Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant(), reference);

    [Theory]
    [InlineData("same", "same", PaymentNotificationIntakeStatus.Duplicate)]
    [InlineData("other-bytes", "same", PaymentNotificationIntakeStatus.DuplicateHashDiffers)]
    [InlineData("same", "ref_other", PaymentNotificationIntakeStatus.DuplicateReferenceDiffers)]
    [InlineData("other-bytes", "ref_other", PaymentNotificationIntakeStatus.DuplicateHashAndReferenceDiffer)]
    [InlineData("same", null, PaymentNotificationIntakeStatus.DuplicateReferenceDiffers)] // a row from before references were kept
    public async Task A_known_event_id_says_whether_its_bytes_its_reference_or_both_differ_from_the_committed_row(string committedBody, string? committedReference, PaymentNotificationIntakeStatus expected)
    {
        var gateway = new StubGateway(new GatewayNotification(true, "evt_1", "same", null), []);
        var committed = Committed(committedBody == "same" ? Body : Encoding.UTF8.GetBytes(committedBody), committedReference == "same" ? "same" : committedReference);

        Assert.Equal(expected, await ReceiveAsync(gateway, new StubStore([], () => committed)));
    }

    [Fact]
    public async Task An_unauthentic_notification_is_rejected_and_never_reaches_the_store()
    {
        var log = new List<string>();
        var store = new StubStore(log);

        Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(new StubGateway(new GatewayNotification(false, "evt_1", "ref", "txn"), log), store));

        Assert.Equal(["verify"], log);
        Assert.Empty(store.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" evt_1")]
    [InlineData("evt_1 ")]
    [InlineData("evt\n1")]
    [InlineData("evt\t1")]
    public async Task An_authentic_notification_without_a_storable_event_id_is_rejected_and_never_reaches_the_store(string? eventId)
    {
        var store = new StubStore([]);

        Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(new StubGateway(new GatewayNotification(true, eventId, "ref_1", null), []), store));

        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task The_event_id_limit_is_the_column_width()
    {
        var store = new StubStore([]);

        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await ReceiveAsync(new StubGateway(new GatewayNotification(true, new string('e', 128), "ref_1", null), []), store));
        Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(new StubGateway(new GatewayNotification(true, new string('e', 129), "ref_1", null), []), store));
        Assert.Single(store.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" ref_1")]
    [InlineData("ref_1 ")]
    [InlineData("ref\n1")]
    public async Task An_authentic_notification_without_a_storable_merchant_reference_is_rejected_and_never_reaches_the_store(string? reference)
    {
        var store = new StubStore([]);

        Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(new StubGateway(new GatewayNotification(true, "evt_1", reference, null), []), store));

        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task The_reference_limit_is_the_column_width_and_its_case_is_kept()
    {
        var store = new StubStore([]);
        var exact = new string('R', 32) + new string('r', 32);

        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await ReceiveAsync(new StubGateway(new GatewayNotification(true, "evt_1", exact, null), []), store));
        Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(new StubGateway(new GatewayNotification(true, "evt_1", exact + "x", null), []), store));
        Assert.Equal(exact, Assert.Single(store.Calls).Reference);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" fake-test")]
    public async Task A_provider_name_that_cannot_be_stored_is_a_defect_not_an_answer(string provider)
    {
        var store = new StubStore([]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(new StubGateway(new GatewayNotification(true, "evt_1", "ref_1", null), []) { Provider = provider }, store));

        Assert.Empty(store.Calls);
    }
}
