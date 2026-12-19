using System.Text.Json;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8C, offline: the QueryDR transport signs and checks one call with the merchant that call is given, and the lookup takes that merchant from the attempt row, through the A8A selector, with <see cref="VnpayMerchantUse.SignQueryDr"/> only. A fake reader and a fake handler; no database, no network.
/// Requests are checked and answers are signed by <see cref="VnpayQueryDrBoundSupport"/>, which uses nothing of the code under test. Every code, key, host and address is made up.
/// </summary>
public sealed class VnpayQueryDrBoundMerchantTests
{
    private const string Endpoint = "https://qdr-bound.invalid/merchant_webapi/api/transaction";
    private const string KeyA = "TEST_ONLY_FAKE_SECRET_A8C1";
    private const string KeyB = "TEST_ONLY_FAKE_SECRET_A8C2";
    private const string Reference = "bha_0123456789abcdef0123456789abcdef";
    private const string TxnRef = "bha0123456789abcdef0123456789abcdef";
    private const string StoredDate = "20261219120000";
    private static readonly DateTimeOffset Queried = new(2026, 12, 20, 0, 0, 5, TimeSpan.FromHours(7));

    private static readonly VnpayMerchantConfig MerchantA = new("TESTMRC1", KeyA, VnpayMerchantUse.SignQueryDr);
    private static readonly VnpayMerchantConfig MerchantB = new("TESTMRC2", KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.SignQueryDr);

    private static VnpayQueryDrRequest RequestFor(string tmnCode) => new(Reference, StoredDate, "REQ20261219D001", Queried, tmnCode, "192.0.2.10", VnpayQueryDrSessionLookup.OrderInfo);

    private static VnpayQueryDrHttpTransport Transport(HttpMessageHandler handler, out HttpClient client)
    {
        client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        return VnpayQueryDrHttpTransport.CreateKeyless(client, new VnpayQueryDrEndpointOptions(Endpoint, TimeSpan.FromSeconds(30)), TimeProvider.System);
    }

    /// <summary>Answers each request with an answer signed with the key of the merchant whose code the request carries, for that request's reference.</summary>
    private static VnpayQueryDrBoundSupport.RecordingHandler Honest(string amount = "150000000") => new(body =>
    {
        var code = body.GetProperty("vnp_TmnCode").GetString()!;
        return VnpayQueryDrBoundSupport.SignedAnswer(code == MerchantA.TmnCode ? KeyA : KeyB, code, body.GetProperty("vnp_TxnRef").GetString()!, amount);
    });

    [Fact]
    public async Task One_transport_and_one_client_serve_two_merchants_and_each_call_is_signed_and_checked_with_its_own_code_and_key()
    {
        var handler = Honest();
        var transport = Transport(handler, out var client);
        var headersBefore = client.DefaultRequestHeaders.Count();

        var a = await transport.QueryAsync(RequestFor(MerchantA.TmnCode), 1_500_000L, MerchantA);
        var b = await transport.QueryAsync(RequestFor(MerchantB.TmnCode), 1_500_000L, MerchantB);

        Assert.Equal((VnpayQueryDrCallOutcome.Verified, VnpayQueryDrCallOutcome.Verified), (a.Outcome, b.Outcome));
        Assert.Equal((MerchantA.TmnCode, MerchantB.TmnCode), (a.Transaction!.TmnCode, b.Transaction!.TmnCode));
        Assert.Equal(2, handler.Calls);
        using var first = JsonDocument.Parse(handler.Bodies[0]);
        using var second = JsonDocument.Parse(handler.Bodies[1]);
        Assert.Equal((MerchantA.TmnCode, MerchantB.TmnCode), (first.RootElement.GetProperty("vnp_TmnCode").GetString(), second.RootElement.GetProperty("vnp_TmnCode").GetString()));
        Assert.True(VnpayQueryDrBoundSupport.RequestIsSignedWith(KeyA, first.RootElement));
        Assert.False(VnpayQueryDrBoundSupport.RequestIsSignedWith(KeyB, first.RootElement)); // not the other key
        Assert.True(VnpayQueryDrBoundSupport.RequestIsSignedWith(KeyB, second.RootElement));
        Assert.False(VnpayQueryDrBoundSupport.RequestIsSignedWith(KeyA, second.RootElement));
        Assert.Equal(headersBefore, client.DefaultRequestHeaders.Count()); // the shared client was not configured for either merchant
    }

    [Fact]
    public async Task An_answer_signed_with_another_merchant_key_or_naming_another_merchant_or_reference_or_amount_is_refused_and_gives_no_transaction()
    {
        var variants = new (string Name, Func<JsonElement, string> Answer, VnpayQueryDrRejection Why)[]
        {
            ("key B, code A", _ => VnpayQueryDrBoundSupport.SignedAnswer(KeyB, MerchantA.TmnCode, TxnRef, "150000000"), VnpayQueryDrRejection.SignatureMismatch),
            ("key A, code B", _ => VnpayQueryDrBoundSupport.SignedAnswer(KeyA, MerchantB.TmnCode, TxnRef, "150000000"), VnpayQueryDrRejection.MerchantMismatch),
            ("key B, code B", _ => VnpayQueryDrBoundSupport.SignedAnswer(KeyB, MerchantB.TmnCode, TxnRef, "150000000"), VnpayQueryDrRejection.SignatureMismatch),
            ("other reference", _ => VnpayQueryDrBoundSupport.SignedAnswer(KeyA, MerchantA.TmnCode, "bha00000000000000000000000000000000", "150000000"), VnpayQueryDrRejection.ReferenceMismatch),
            ("other amount", _ => VnpayQueryDrBoundSupport.SignedAnswer(KeyA, MerchantA.TmnCode, TxnRef, "149999900"), VnpayQueryDrRejection.AmountMismatch),
        };

        foreach (var (name, answer, why) in variants)
        {
            var transport = Transport(new VnpayQueryDrBoundSupport.RecordingHandler(answer), out _);

            var result = await transport.QueryAsync(RequestFor(MerchantA.TmnCode), 1_500_000L, MerchantA);

            Assert.True((VnpayQueryDrCallOutcome.ResponseRejected, why) == (result.Outcome, result.Rejection), name);
            Assert.Null(result.Transaction);
        }
    }

    [Fact]
    public async Task A_merchant_without_the_QueryDR_use_or_not_the_one_the_request_names_is_refused_before_anything_is_sent_and_a_keyless_transport_has_no_one_key_call()
    {
        var handler = Honest();
        var transport = Transport(handler, out _);
        var issueOnly = new VnpayMerchantConfig("TESTMRC1", KeyA, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn);

        var noUse = await transport.QueryAsync(RequestFor(MerchantA.TmnCode), 1_500_000L, issueOnly);
        var other = await transport.QueryAsync(RequestFor(MerchantB.TmnCode), 1_500_000L, MerchantA); // the request's code is B, the key given is A's
        var padded = await transport.QueryAsync(RequestFor("testmrc1"), 1_500_000L, MerchantA); // no case folding

        Assert.All(new[] { noUse, other, padded }, result => Assert.Equal(VnpayQueryDrCallOutcome.InvalidInput, result.Outcome));
        Assert.Equal(0, handler.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.QueryAsync(RequestFor(MerchantA.TmnCode), 1_500_000L));
        await Assert.ThrowsAsync<ArgumentNullException>(() => transport.QueryAsync(RequestFor(MerchantA.TmnCode), 1_500_000L, (VnpayMerchantConfig)null!));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void The_keyless_transport_checks_its_endpoint_and_timeout_like_the_keyed_one_and_prints_no_setting()
    {
        using var client = new HttpClient();
        foreach (var endpoint in new[] { string.Empty, " " + Endpoint, "http://qdr-bound.invalid/x", "https://user:pw@qdr-bound.invalid/x", Endpoint + "#f", "not a url" })
        {
            var failure = Assert.Throws<ArgumentException>(() => VnpayQueryDrHttpTransport.CreateKeyless(client, new VnpayQueryDrEndpointOptions(endpoint, TimeSpan.FromSeconds(30)), TimeProvider.System));
            Assert.DoesNotContain("qdr-bound", failure.Message);
        }

        Assert.Throws<ArgumentException>(() => VnpayQueryDrHttpTransport.CreateKeyless(client, new VnpayQueryDrEndpointOptions(Endpoint, TimeSpan.Zero), TimeProvider.System));
        Assert.Throws<ArgumentException>(() => VnpayQueryDrHttpTransport.CreateKeyless(client, new VnpayQueryDrEndpointOptions(Endpoint, TimeSpan.FromSeconds(121)), TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => VnpayQueryDrHttpTransport.CreateKeyless(null!, new VnpayQueryDrEndpointOptions(Endpoint, TimeSpan.FromSeconds(30)), TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => VnpayQueryDrHttpTransport.CreateKeyless(client, null!, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => VnpayQueryDrHttpTransport.CreateKeyless(client, new VnpayQueryDrEndpointOptions(Endpoint, TimeSpan.FromSeconds(30)), null!));
        Assert.DoesNotContain("qdr-bound", new VnpayQueryDrEndpointOptions(Endpoint, TimeSpan.FromSeconds(30)).ToString());
        Assert.DoesNotContain("192.0.2.10", new VnpayQueryDrBoundLookupOptions("vnpay", "192.0.2.10").ToString());
    }

    private sealed class FakeReader(PaymentAttemptQuerySession? row, List<string>? log = null) : IPaymentAttemptQuerySessionReader
    {
        public int Calls { get; private set; }

        public Task<PaymentAttemptQuerySession?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken)
        {
            Calls++;
            log?.Add("read");
            return Task.FromResult(provider == "vnpay" && providerReference == Reference ? row : null);
        }
    }

    private static VnpayMerchantConfigSelector Selector(params VnpayMerchantConfig[] merchants) => new(merchants);

    private static Task<VnpayQueryDrLookupResult> AskAsync(FakeReader reader, VnpayQueryDrBoundSupport.RecordingHandler handler, VnpayMerchantConfigSelector selector, string reference = Reference)
    {
        var transport = Transport(handler, out _);
        return new VnpayQueryDrBoundMerchantLookup(reader, transport, selector, new VnpayQueryDrBoundLookupOptions("vnpay", "192.0.2.10")).QueryAsync(reference, "REQ20261219D001", Queried);
    }

    [Fact]
    public async Task The_lookup_stops_before_the_handler_for_no_attempt_no_bound_merchant_no_configuration_no_QueryDR_use_and_no_stored_date_and_never_guesses_a_merchant()
    {
        var selector = Selector(MerchantA, MerchantB);
        var cases = new (string Name, PaymentAttemptQuerySession? Row, VnpayMerchantConfigSelector Selector, string Reference, VnpayQueryDrLookupOutcome Expected)[]
        {
            ("no attempt", null, selector, Reference, VnpayQueryDrLookupOutcome.NoAttempt),
            ("unknown reference", new(1_500_000L, StoredDate, "TESTMRC1"), selector, "bha_ffffffffffffffffffffffffffffffff", VnpayQueryDrLookupOutcome.NoAttempt),
            ("merchant not bound", new(1_500_000L, StoredDate), selector, Reference, VnpayQueryDrLookupOutcome.MerchantNotBound), // two merchants configured: neither is "the" merchant
            ("merchant not bound, one configured", new(1_500_000L, StoredDate), Selector(MerchantA), Reference, VnpayQueryDrLookupOutcome.MerchantNotBound), // not even the only one
            ("no configuration", new(1_500_000L, StoredDate, "TESTMRC1"), Selector(MerchantB), Reference, VnpayQueryDrLookupOutcome.NoMerchantConfiguration), // B is there and may sign; it is not used for A
            ("case differs", new(1_500_000L, StoredDate, "testmrc1"), selector, Reference, VnpayQueryDrLookupOutcome.NoMerchantConfiguration),
            ("padded", new(1_500_000L, StoredDate, "TESTMRC1 "), selector, Reference, VnpayQueryDrLookupOutcome.NoMerchantConfiguration),
            ("no QueryDR use", new(1_500_000L, StoredDate, "TESTMRC1"), Selector(new VnpayMerchantConfig("TESTMRC1", KeyA, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn), MerchantB), Reference, VnpayQueryDrLookupOutcome.MerchantNotPermitted),
            ("no stored date", new(1_500_000L, null, "TESTMRC1"), selector, Reference, VnpayQueryDrLookupOutcome.NoTransactionDate),
        };

        foreach (var (name, row, chosen, reference, expected) in cases)
        {
            var handler = Honest();
            var reader = new FakeReader(row);

            var result = await AskAsync(reader, handler, chosen, reference);

            Assert.True(expected == result.Outcome, name);
            Assert.True((0, null) == (handler.Calls, result.Call), name);
            Assert.Equal(1, reader.Calls);
        }
    }

    [Fact]
    public async Task The_lookup_reads_the_row_first_then_asks_with_the_merchant_of_that_row_and_the_stored_date_and_amount_even_when_another_merchant_may_issue()
    {
        var log = new List<string>();
        var reader = new FakeReader(new PaymentAttemptQuerySession(1_500_000L, StoredDate, "TESTMRC1"), log);
        var handler = new VnpayQueryDrBoundSupport.RecordingHandler(body =>
        {
            log.Add("http");
            return VnpayQueryDrBoundSupport.SignedAnswer(KeyA, "TESTMRC1", body.GetProperty("vnp_TxnRef").GetString()!, "150000000");
        });

        var result = await AskAsync(reader, handler, Selector(MerchantA, MerchantB)); // A signs QueryDR only (it cannot issue); B is the only one that issues

        Assert.Equal([ "read", "http" ], log); // the read was finished before the request left
        Assert.Equal((VnpayQueryDrLookupOutcome.Called, VnpayQueryDrCallOutcome.Verified, "TESTMRC1"), (result.Outcome, result.Call!.Outcome, result.Call.Transaction!.TmnCode));
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var root = body.RootElement;
        Assert.Equal(("TESTMRC1", TxnRef, StoredDate), (root.GetProperty("vnp_TmnCode").GetString(), root.GetProperty("vnp_TxnRef").GetString(), root.GetProperty("vnp_TransactionDate").GetString()));
        Assert.True(VnpayQueryDrBoundSupport.RequestIsSignedWith(KeyA, root));
        Assert.False(VnpayQueryDrBoundSupport.RequestIsSignedWith(KeyB, root));
    }

    [Fact]
    public async Task A_stored_date_that_is_not_a_real_date_is_refused_by_the_request_builder_as_InvalidInput_and_nothing_is_sent_and_no_date_is_made_up()
    {
        foreach (var date in new[] { "2026121912", "20261319120000", "2026-12-19 12:00", "19990101000000" })
        {
            var handler = Honest();

            var result = await AskAsync(new FakeReader(new PaymentAttemptQuerySession(1_500_000L, date, "TESTMRC1")), handler, Selector(MerchantA));

            Assert.Equal((VnpayQueryDrLookupOutcome.Called, VnpayQueryDrCallOutcome.InvalidInput, 0), (result.Outcome, result.Call!.Outcome, handler.Calls));
        }
    }

    [Fact]
    public void The_lookup_checks_its_settings_and_the_old_lookup_keeps_its_own_outcomes()
    {
        var reader = new FakeReader(null);
        var transport = Transport(Honest(), out _);
        var selector = Selector(MerchantA);
        var options = new VnpayQueryDrBoundLookupOptions("vnpay", "192.0.2.10");

        foreach (var provider in new[] { string.Empty, " ", " vnpay", "vnpay " })
        {
            Assert.Throws<ArgumentException>(() => new VnpayQueryDrBoundMerchantLookup(reader, transport, selector, options with { Provider = provider }));
        }

        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrBoundMerchantLookup(null!, transport, selector, options));
        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrBoundMerchantLookup(reader, null!, selector, options));
        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrBoundMerchantLookup(reader, transport, null!, options));
        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrBoundMerchantLookup(reader, transport, selector, null!));
        Assert.DoesNotContain("TESTMRC1", new PaymentAttemptQuerySession(1L, StoredDate, "TESTMRC1").ToString());
    }
}
