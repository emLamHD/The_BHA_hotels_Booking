using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-ROADMAP-G-02-IPN-GET-LOOPBACK: the harness of the local in-memory GET test, but over a real socket. A stand-alone Kestrel host listens on 127.0.0.1 with a port the OS picks and maps only <c>GET /api/vnpay/ipn</c>; a plain TCP client sends the bytes, so the raw query reaches the existing <see cref="VnpayIpnInternalIntake"/> as it left the client.
/// Like the in-memory harness it is not <c>Program</c> and nothing is registered in or routed by an application host. The answer is the harness's one empty 503 "done" signal: never a <c>RspCode</c>, never an acknowledgement. Every callback, key and merchant is synthetic and nothing is logged.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private sealed class IpnLoopbackHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private IpnLoopbackHarness(WebApplication app, IPEndPoint endpoint, List<HarnessCall> calls, List<(IPAddress? Local, IPAddress? Remote)> peers)
        {
            _app = app;
            Endpoint = endpoint;
            Calls = calls;
            Peers = peers;
        }

        public IPEndPoint Endpoint { get; }

        public List<HarnessCall> Calls { get; }

        public List<(IPAddress? Local, IPAddress? Remote)> Peers { get; }

        public static async Task<IpnLoopbackHarness> StartAsync(PaymentAttemptHttpTests owner, VnpayMerchantConfigSelector selector)
        {
            var calls = new List<HarnessCall>();
            var peers = new List<(IPAddress? Local, IPAddress? Remote)>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Configuration.Sources.Clear(); // no appsettings or environment can add a listener
            builder.Logging.ClearProviders(); // hosting would log the request URL, and with it the query
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Listen(IPAddress.Loopback, 0);
            });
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
                peers.Add((http.Connection.LocalIpAddress, http.Connection.RemoteIpAddress));
                var outcome = await intake.ReceiveAsync(IpnProvider, raw, http.RequestAborted);
                calls.Add(new HarnessCall(raw, outcome, asked.Count, tokens.All(token => token == http.RequestAborted), http.RequestAborted.CanBeCanceled));
                return Results.StatusCode(HarnessSignal);
            });

            try
            {
                await app.StartAsync();
                Assert.Empty(app.Services.GetServices<ILoggerProvider>());
                var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
                var uri = new Uri(Assert.Single(addresses)); // exactly one address, and it is the one asked for
                Assert.Equal(IPAddress.Loopback, IPAddress.Parse(uri.Host));
                Assert.NotEqual(0, uri.Port);
                return new IpnLoopbackHarness(app, new IPEndPoint(IPAddress.Loopback, uri.Port), calls, peers);
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }

        /// <summary>One request on a new TCP connection to the address read back from the server. The target is written as given (no Uri, so nothing is re-escaped). Returns the status, the header block and the body.</summary>
        public async Task<(int Status, string Head, string Body)> SendAsync(string method, string target)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var client = new TcpClient();
            await client.ConnectAsync(Endpoint.Address, Endpoint.Port, timeout.Token);
            await using var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"{method} {target} HTTP/1.1\r\nHost: {Endpoint}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), timeout.Token);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var text = await reader.ReadToEndAsync(timeout.Token);
            var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            Assert.True(split > 0, "a complete HTTP answer");
            return (int.Parse(text.Split(' ')[1]), text[..split], text[(split + 4)..]);
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    [Fact]
    public async Task A_GET_callback_over_a_loopback_socket_reaches_the_intake_with_its_raw_query_and_the_request_token_is_one_Received_row_and_the_same_callback_again_leaves_it_unchanged_each_answered_with_an_empty_503()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var matched = IpnRaw(chain, KeyA, amountTimes100: "20000", responseCode: "24"); // a prompt to look, never a proof of money
        var others = await IntakeOtherTablesAsync();
        await using var harness = await IpnLoopbackHarness.StartAsync(this, BoundMerchants());

        Factory.Clock.UtcNow = T1;
        var (status, head, body) = await harness.SendAsync("GET", HarnessPath + matched);

        Assert.Equal((HarnessSignal, string.Empty), (status, body)); // the harness signal and nothing else
        Assert.DoesNotContain("RspCode", head + body, StringComparison.OrdinalIgnoreCase);
        var peer = Assert.Single(harness.Peers);
        Assert.True(peer.Remote is { } remote && IPAddress.IsLoopback(remote), "the peer is a loopback address");
        Assert.Equal(harness.Endpoint.Address, peer.Local); // the connection arrived on the address the server reported
        var call = Assert.Single(harness.Calls);
        Assert.Equal((matched, VnpayIpnIntakeOutcome.InboxReceived, 1, true, true), (call.Raw, call.Outcome, call.AttemptReads, call.TokenForwarded, call.TokenCancelable)); // the exact string, one call, one attempt read, the request's token
        var evidence = await AuthenticEvidenceAsync(matched);
        var row = Assert.Single(await InboxAsync()); // read back from a new scope
        Assert.Equal(
            (IpnProvider, chain.Reference, evidence.ProviderEventId, evidence.PayloadHash, PaymentEventProcessingStatus.Received, T1, (PaymentProviderEventSource?)PaymentProviderEventSource.VnpayAuthenticatedIpn),
            (row.Provider, row.ProviderReference, row.ProviderEventId, row.PayloadHash, row.ProcessingStatus, row.ReceivedAtUtc, row.Source));
        await AssertDestinationsAsync(0, 1, "matched");
        Assert.Equal(others, await IntakeOtherTablesAsync()); // no charge, Tx D, folio, reservation or e-mail row
        var held = await InboxRowsAsync();

        Factory.Clock.UtcNow = T2;
        var (replayStatus, replayHead, replayBody) = await harness.SendAsync("GET", HarnessPath + matched); // the identical bytes on a new connection
        Assert.Equal((HarnessSignal, string.Empty), (replayStatus, replayBody)); // harness behavior only, not what a public route should answer
        Assert.DoesNotContain("RspCode", replayHead + replayBody, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, harness.Calls.Count);
        var replay = harness.Calls[1];
        Assert.Equal((matched, VnpayIpnIntakeOutcome.InboxDuplicate, 1, true, true), (replay.Raw, replay.Outcome, replay.AttemptReads, replay.TokenForwarded, replay.TokenCancelable));
        Assert.Equal(held, await InboxRowsAsync()); // every column and the xmin, read again from a new scope
        Assert.Equal(PaymentEventProcessingStatus.Received, Assert.Single(await InboxAsync()).ProcessingStatus);
        await AssertDestinationsAsync(0, 1, "replay");
        Assert.Equal(others, await IntakeOtherTablesAsync()); // still no charge, settlement, reservation, folio Payment or confirmation e-mail
    }

    [Fact]
    public async Task Another_method_on_the_IPN_path_or_a_GET_on_another_path_never_reaches_the_intake_and_writes_nothing()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = T1;
        var orphan = OrphanRaw(); // authentic: were it to reach the intake it would leave a triage row
        var others = await IntakeOtherTablesAsync();
        await using var harness = await IpnLoopbackHarness.StartAsync(this, BoundMerchants());

        Assert.Equal(StatusCodes.Status405MethodNotAllowed, (await harness.SendAsync("POST", HarnessPath + orphan)).Status);
        Assert.Equal(StatusCodes.Status404NotFound, (await harness.SendAsync("GET", "/api/vnpay" + orphan)).Status);

        Assert.Empty(harness.Calls);
        Assert.Empty(harness.Peers);
        await AssertDestinationsAsync(0, 0, "other method and path");
        Assert.Equal(others, await IntakeOtherTablesAsync());
    }
}
