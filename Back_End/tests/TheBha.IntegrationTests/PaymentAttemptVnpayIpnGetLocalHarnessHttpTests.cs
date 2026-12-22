using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-ROADMAP-G-02-IPN-GET-LOCAL-HARNESS: a LOCAL, tests-only host maps <c>GET /api/vnpay/ipn</c> and hands the raw query and the request's cancellation token to the existing <see cref="VnpayIpnInternalIntake"/>, once.
/// The host is a stand-alone slim host on an in-memory server, not <c>Program</c>: nothing here is registered in, or routed by, any application host, and no application code changed. The provider, the merchants and the clock come from this fixture, never from the URL.
/// The HTTP answer is only the harness's "done" signal: one fixed non-success status and an empty body for every outcome, never a <c>RspCode</c> or a copy of the intake outcome, which is read from a sink the fixture owns. Every callback here is synthetic.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string HarnessPath = "/api/vnpay/ipn";
    private const int HarnessSignal = StatusCodes.Status503ServiceUnavailable;

    private sealed record HarnessCall(string? Raw, VnpayIpnIntakeOutcome Outcome, int AttemptReads, bool TokenForwarded, bool TokenCancelable);

    /// <summary>Remembers the token the reader was given, so the test can tell it is the request's own.</summary>
    private sealed class TokenNotingReader(IPaymentAttemptQuerySessionReader inner, List<(string Provider, string Reference)> asked, List<CancellationToken> tokens) : IPaymentAttemptQuerySessionReader
    {
        public Task<PaymentAttemptQuerySession?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken)
        {
            asked.Add((provider, providerReference));
            tokens.Add(cancellationToken);
            return inner.FindAsync(provider, providerReference, cancellationToken);
        }
    }

    private sealed class IpnGetHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public List<HarnessCall> Calls { get; }

        public TestServer Server { get; }

        private IpnGetHarness(WebApplication app, TestServer server, List<HarnessCall> calls)
        {
            _app = app;
            Server = server;
            Calls = calls;
        }

        public static async Task<IpnGetHarness> StartAsync(PaymentAttemptHttpTests owner, VnpayMerchantConfigSelector selector)
        {
            var calls = new List<HarnessCall>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders(); // hosting would log the request URL, and with it the query
            builder.WebHost.UseTestServer();
            var app = builder.Build();
            app.MapGet(HarnessPath, async (HttpContext http) =>
            {
                await using var context = owner.NewContext(); // a new scope for every call
                var asked = new List<(string Provider, string Reference)>();
                var tokens = new List<CancellationToken>();
                var reader = new TokenNotingReader(new PaymentAttemptQuerySessionReader(context), asked, tokens);
                var authenticator = new VnpayIpnBoundMerchantAuthenticator(selector, reader);
                var intake = new VnpayIpnInternalIntake(authenticator, new PaymentIpnObservationStore(context, owner.Factory.Clock), new PaymentProviderEventStore(context), owner.Factory.Clock);
                var raw = http.Request.QueryString.Value;
                var outcome = await intake.ReceiveAsync(IpnProvider, raw, http.RequestAborted);
                calls.Add(new HarnessCall(raw, outcome, asked.Count, tokens.All(token => token == http.RequestAborted), http.RequestAborted.CanBeCanceled));
                return Results.StatusCode(HarnessSignal);
            });
            await app.StartAsync();
            return new IpnGetHarness(app, app.GetTestServer(), calls);
        }

        /// <summary>One request with the query handed over as it is (no Uri, so nothing is re-escaped). Returns the status and the body length.</summary>
        public async Task<(int Status, long BodyLength)> SendAsync(string method, string path, string? raw)
        {
            var context = await Server.SendAsync(http =>
            {
                http.Request.Method = method;
                http.Request.Path = path;
                http.Request.QueryString = new QueryString(raw);
            });
            using var reader = new StreamReader(context.Response.Body);
            return (context.Response.StatusCode, (await reader.ReadToEndAsync()).Length);
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    [Fact]
    public async Task A_GET_callback_reaches_the_intake_once_with_its_raw_query_and_token_a_matched_one_is_one_Received_row_a_replay_keeps_it_and_the_answer_is_always_the_same_empty_signal()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var matched = IpnRaw(chain, KeyA, amountTimes100: "20000", responseCode: "24"); // a prompt to look, never a proof of money
        var others = await IntakeOtherTablesAsync();
        await using var harness = await IpnGetHarness.StartAsync(this, BoundMerchants());

        Factory.Clock.UtcNow = T1;
        Assert.Equal((HarnessSignal, 0L), await harness.SendAsync("GET", HarnessPath, matched));
        var call = Assert.Single(harness.Calls);
        Assert.Equal((matched, VnpayIpnIntakeOutcome.InboxReceived, 1, true, true), (call.Raw, call.Outcome, call.AttemptReads, call.TokenForwarded, call.TokenCancelable)); // the exact string, one call, one attempt read, the request's token
        var evidence = await AuthenticEvidenceAsync(matched);
        var row = Assert.Single(await InboxAsync());
        Assert.Equal(
            (IpnProvider, chain.Reference, evidence.ProviderEventId, evidence.PayloadHash, PaymentEventProcessingStatus.Received, T1, (PaymentProviderEventSource?)PaymentProviderEventSource.VnpayAuthenticatedIpn),
            (row.Provider, row.ProviderReference, row.ProviderEventId, row.PayloadHash, row.ProcessingStatus, row.ReceivedAtUtc, row.Source));
        await AssertDestinationsAsync(0, 1, "matched");
        var held = await InboxRowsAsync();

        Factory.Clock.UtcNow = T2;
        Assert.Equal((HarnessSignal, 0L), await harness.SendAsync("GET", HarnessPath, matched)); // the same signal for a replay
        Assert.Equal(VnpayIpnIntakeOutcome.InboxDuplicate, harness.Calls[^1].Outcome);
        Assert.Equal(held, await InboxRowsAsync()); // one row, the first time, the same xmin
        await AssertDestinationsAsync(0, 1, "replay");

        // Authentic for merchant B but the attempt is bound to A: the triage branch only, and the inbox is untouched.
        Assert.Equal((HarnessSignal, 0L), await harness.SendAsync("GET", HarnessPath, IpnRaw(chain, KeyB, tmnCode: MerchantB)));
        Assert.Equal((VnpayIpnIntakeOutcome.ObservationRecorded, 1), (harness.Calls[^1].Outcome, harness.Calls[^1].AttemptReads));
        await AssertDestinationsAsync(1, 1, "merchant mismatch");
        Assert.Equal(held, await InboxRowsAsync());
        Assert.Equal(others, await IntakeOtherTablesAsync()); // no charge, Tx D, folio, reservation or e-mail row
    }

    [Fact]
    public async Task A_refused_callback_reads_no_attempt_and_writes_nowhere_an_authentic_one_for_no_attempt_is_only_a_triage_row_and_another_method_or_path_never_reaches_the_intake()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = T1;
        var others = await IntakeOtherTablesAsync();
        var onlyB = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr)]);
        await using var harness = await IpnGetHarness.StartAsync(this, BoundMerchants());
        await using var withoutA = await IpnGetHarness.StartAsync(this, onlyB);

        // Refused before any lookup: nothing is read and nothing is written, and the raw bytes (a bad escape included) arrive as sent.
        var refusals = new (string Name, IpnGetHarness Host, string Raw, VnpayIpnIntakeOutcome Expected)[]
        {
            ("malformed escape", harness, "?vnp_TmnCode=TESTMRC1&vnp_Amount=%zz", VnpayIpnIntakeOutcome.QueryRefused),
            ("wrong key", harness, OrphanRaw(key: KeyB), VnpayIpnIntakeOutcome.NotAuthentic),
            ("merchant not configured", withoutA, OrphanRaw(), VnpayIpnIntakeOutcome.ConfigurationNotSelected),
        };

        foreach (var (name, host, raw, expected) in refusals)
        {
            Assert.Equal((HarnessSignal, 0L), await host.SendAsync("GET", HarnessPath, raw));
            var refused = host.Calls[^1];
            Assert.True((raw, expected, 0) == (refused.Raw, refused.Outcome, refused.AttemptReads), name);
            await AssertDestinationsAsync(0, 0, name);
        }

        // Authentic, no attempt of that merchant: the triage branch only, and a replay keeps the first row.
        var orphan = OrphanRaw();
        Assert.Equal((HarnessSignal, 0L), await harness.SendAsync("GET", HarnessPath, orphan));
        Assert.Equal((VnpayIpnIntakeOutcome.ObservationRecorded, 1), (harness.Calls[^1].Outcome, harness.Calls[^1].AttemptReads));
        await AssertDestinationsAsync(1, 0, "triage");
        var observed = await ObservationRowsAsync();
        Assert.Equal((HarnessSignal, 0L), await harness.SendAsync("GET", HarnessPath, orphan));
        Assert.Equal(VnpayIpnIntakeOutcome.ObservationDuplicate, harness.Calls[^1].Outcome);
        Assert.Equal(observed, await ObservationRowsAsync());
        await AssertDestinationsAsync(1, 0, "triage replay");

        // Another method or another path is not this route: the intake is not called.
        var calls = harness.Calls.Count;
        foreach (var (method, path) in new[] { ("POST", HarnessPath), ("PUT", HarnessPath), ("DELETE", HarnessPath), ("GET", "/api/vnpay"), ("GET", "/api/vnpay/ipn/extra"), ("GET", "/api/v1/payments/webhooks/vnpay") })
        {
            var (status, length) = await harness.SendAsync(method, path, orphan);
            Assert.True(status != HarnessSignal && length == 0, $"{method} {path}");
        }

        Assert.Equal(calls, harness.Calls.Count);
        await AssertDestinationsAsync(1, 0, "other methods and paths");
        Assert.Equal(others, await IntakeOtherTablesAsync());
    }

    [Fact]
    public async Task Building_the_harness_host_does_not_map_the_IPN_route_or_resolve_the_intake_in_the_default_hosts_and_the_webhook_stays_POST_only()
    {
        await using var harness = await IpnGetHarness.StartAsync(this, BoundMerchants());
        Assert.Contains(harness.Server.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(), endpoint => endpoint.RoutePattern.RawText?.TrimStart('/') == HarnessPath.TrimStart('/')); // the check below is made with the harness standing
        using var plain = PayHost();
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));

        foreach (var host in new[] { plain, bound.Host })
        {
            Assert.Null(host.Services.GetService<VnpayIpnInternalIntake>());
            Assert.Null(host.Services.GetService<VnpayIpnBoundMerchantAuthenticator>());
            var endpoints = host.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();
            Assert.NotEmpty(endpoints);
            Assert.DoesNotContain(endpoints, endpoint => (endpoint.RoutePattern.RawText ?? string.Empty).Contains("ipn", StringComparison.OrdinalIgnoreCase));
            Assert.All(
                endpoints.Where(endpoint => (endpoint.RoutePattern.RawText ?? string.Empty).Contains("payments/webhooks", StringComparison.OrdinalIgnoreCase)),
                endpoint => Assert.Equal(["POST"], endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.ToArray()));
            using var client = host.CreateClient();
            Assert.NotEqual(HarnessSignal, (int)(await client.GetAsync(HarnessPath)).StatusCode); // the application host answers nothing from the harness
        }
    }
}
