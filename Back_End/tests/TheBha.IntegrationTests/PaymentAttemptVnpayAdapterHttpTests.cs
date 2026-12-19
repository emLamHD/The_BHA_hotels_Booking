using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A5, A2 and A3: the VNPAY PAY outbound adapter behind the real checkout route, on PostgreSQL. Nothing in the product registers the adapter, so the test host composes it with a stand-in for IPN verification and QueryDR (later slices) and
/// with a test-only seam that sets the connection address the way a socket would; every address, key and host is a documentation or <c>.test</c> value. The clock is the host's own controllable clock, moved inside the gateway call, never a sleep.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string VnpaySecret = "TEST_ONLY_FAKE_SECRET_0003";
    private const string EdgeAddress = "203.0.113.9";
    private static readonly VnpayPayOptions VnpayOptions = new("https://pay.example.test/paymentv2/vpcpay.html", "https://shop.example.test/vnpay/return", "TESTTMN1", "other", "vn", VnpaySecret);

    /// <summary>The adapter behind the port, as a test host would compose it. The notification and lookup halves are not part of this slice and say so.</summary>
    private sealed class VnpayAdapterTestGateway(VnpayPayOutboundAdapter adapter, PostgreSqlWebApplicationFactory.MutableTimeProvider clock) : IPaymentCheckoutGateway
    {
        /// <summary>PR17A8B: the provider's capability as the adapter's composer declares it; off for every earlier test.</summary>
        public bool BindsMerchant { get; init; }

        /// <summary>PR17A8B: replaces the answer the adapter gave (a missing or another merchant). Null keeps it.</summary>
        public Func<PaymentSessionCreated, PaymentSessionCreated>? Answer { get; set; }

        /// <summary>PR17A8B: the composer changes the adapter between calls (a merchant that lost its right to issue).</summary>
        public void UseAdapter(VnpayPayOutboundAdapter next) => adapter = next;

        private readonly object _gate = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<CreatePaymentSession> _calls = new();
        private int _ordinal;

        public string Provider => "vnpay";

        public string CheckoutOrigin => adapter.CheckoutOrigin;

        public bool StoresCheckoutUrl => adapter.StoresCheckoutUrl;

        public int Calls => _calls.Count;

        public IReadOnlyCollection<CreatePaymentSession> Requests => [.. _calls];

        /// <summary>Awaited first in every call (a barrier).</summary>
        public Func<CreatePaymentSession, Task>? BeforeCreate { get; set; }

        /// <summary>Where the clock stands at the moment of signing, by the call's ordinal from 1: set under a lock, right before the adapter reads it.</summary>
        public Func<int, DateTimeOffset>? IssueAt { get; set; }

        public string BuildCheckoutUrl(string providerSessionRef) => throw new InvalidOperationException("A stored-link gateway's link cannot be rebuilt.");

        public async Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken)
        {
            _calls.Enqueue(request);
            if (BeforeCreate is { } before)
            {
                await before(request).WaitAsync(cancellationToken);
            }

            lock (_gate)
            {
                if (IssueAt is { } at)
                {
                    clock.UtcNow = at(Interlocked.Increment(ref _ordinal));
                }

                var made = adapter.CreateSession(request);
                return Answer is { } change ? change(made) : made;
            }
        }

        public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope) => throw new NotSupportedException("IPN is a later slice.");

        public Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken) => throw new NotSupportedException("QueryDR is a later slice.");
    }

    private sealed class ClientAddressSeam
    {
        public IPAddress? Address { get; set; }
    }

    /// <summary>First in the pipeline, so it stands where the server's own connection information stands: whatever forwarded-headers middleware the host has comes after it, exactly as it does after a socket.</summary>
    private sealed class ClientAddressFilter(ClientAddressSeam seam) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = seam.Address;
                return following(context);
            });
            next(app);
        };
    }

    private sealed record VnpayHosted(WebApplicationFactory<Program> Host, VnpayAdapterTestGateway Gateway, ClientAddressSeam Seam) : IDisposable
    {
        public void Dispose() => Host.Dispose();
    }

    private VnpayHosted VnpayHost(string? address = EdgeAddress, Action<IWebHostBuilder>? more = null, params (string Key, string Value)[] settings)
    {
        var gateway = new VnpayAdapterTestGateway(new VnpayPayOutboundAdapter(VnpayOptions, Factory.Clock), Factory.Clock);
        var seam = new ClientAddressSeam { Address = address is null ? null : IPAddress.Parse(address) };
        var host = PayHost(
            builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<IPaymentCheckoutGateway>(gateway);
                    services.AddSingleton<IStartupFilter>(new ClientAddressFilter(seam));
                });
                more?.Invoke(builder);
            },
            settings: [.. Allowed, .. settings]);
        return new VnpayHosted(host, gateway, seam);
    }

    private static Dictionary<string, string> PayQuery(string url) =>
        url[(url.IndexOf('?') + 1)..].Split('&').Select(pair => pair.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);

    private static void AssertSigned(string url)
    {
        var split = url.IndexOf("&vnp_SecureHash=", StringComparison.Ordinal);
        var signed = url[(url.IndexOf('?') + 1)..split];
        var expected = Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(VnpaySecret), Encoding.UTF8.GetBytes(signed))).ToLowerInvariant();
        Assert.Equal(expected, url[(split + "&vnp_SecureHash=".Length)..]);
        Assert.DoesNotContain("vnp_BankCode", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_vnpay_url_is_signed_at_the_clock_of_signing_and_stored_whole_and_a_replay_with_another_address_and_clock_in_a_new_scope_and_a_new_host_returns_the_stored_one()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var vnpay = VnpayHost();
        var issued = FixedUtc.AddMinutes(10).AddMilliseconds(250); // later than CreatedAtUtc, still inside the attempt's life
        vnpay.Gateway.IssueAt = _ => issued;
        using var client = vnpay.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (created, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var reference = await AttemptAsync("ProviderReference");
        var stored = await StoredSessionAsync();
        var parts = stored.Split('|');
        Assert.Equal(VnpayReference.ToTxnRef(reference), parts[0]); // the VNPAY reference is the stored session reference, the internal one is untouched
        Assert.StartsWith("bha_", reference, StringComparison.Ordinal);
        Assert.Equal(parts[1], Url(json)); // the link the guest got is the committed one, whole
        var query = PayQuery(parts[1]);
        Assert.Equal(parts[0], query["vnp_TxnRef"]);
        Assert.Equal(parts[2], query["vnp_CreateDate"]); // the stored date is, character for character, the signed one
        Assert.Equal(VnpayTimestamp.Format(issued), parts[2]);
        Assert.NotEqual(VnpayTimestamp.Format(FixedUtc), parts[2]); // not the attempt's creation time
        Assert.Equal(VnpayTimestamp.Format(FixedUtc.AddMinutes(15)), query["vnp_ExpireDate"]); // the attempt's own expiry
        Assert.Equal(("150000000", EdgeAddress, "TESTTMN1", "BHA+hotel+booking+payment"), (query["vnp_Amount"], query["vnp_IpAddr"], query["vnp_TmnCode"], query["vnp_OrderInfo"]));
        AssertSigned(parts[1]);
        Assert.Equal(("AwaitingPayment", 1), (await AttemptAsync("Status"), vnpay.Gateway.Calls));
        var written = await WrittenAsync();

        // A new request scope, another address and another clock: the stored URL, no call, no new date.
        vnpay.Seam.Address = IPAddress.Parse("198.51.100.200");
        Factory.Clock.UtcNow = FixedUtc.AddMinutes(12);
        var (replayed, replay) = await PostJsonAsync(client, key, token);
        Assert.Equal((HttpStatusCode.OK, parts[1], stored), (replayed.StatusCode, Url(replay), await StoredSessionAsync()));
        Assert.Equal(parts[1], Url(await JsonAsync(await GetAsync(client, json.GetProperty("attemptId").GetGuid().ToString(), token))));

        // A new host with its own gateway, yet another address and clock, and no address at all: still no call.
        using var other = VnpayHost(address: null);
        other.Gateway.IssueAt = _ => FixedUtc.AddMinutes(13);
        Factory.Clock.UtcNow = FixedUtc.AddMinutes(13);
        using var otherClient = other.Host.CreateClient();
        var (again, afterRestart) = await PostJsonAsync(otherClient, key, token);
        Assert.Equal((HttpStatusCode.OK, parts[1], 0), (again.StatusCode, Url(afterRestart), other.Gateway.Calls));
        Assert.Equal((written, 1, stored), (await WrittenAsync(), vnpay.Gateway.Calls, await StoredSessionAsync()));
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task A_url_signed_after_midnight_in_Vietnam_for_an_attempt_made_before_it_carries_the_new_day_in_the_signed_date_the_stored_date_and_the_expiry()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = new DateTimeOffset(2026, 7, 22, 16, 55, 0, TimeSpan.Zero); // 23:55 on the 22nd in GMT+7
        using var vnpay = VnpayHost();
        vnpay.Gateway.IssueAt = _ => new DateTimeOffset(2026, 7, 22, 17, 0, 30, TimeSpan.Zero); // 00:00:30 on the 23rd; the attempt expires at 17:10Z
        using var client = vnpay.Host.CreateClient();

        var (created, json) = await PostJsonAsync(client, NewKey(), NewToken());

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var parts = (await StoredSessionAsync()).Split('|');
        var query = PayQuery(Url(json));
        Assert.Equal(("20260723000030", "20260723000030", "20260723001000"), (parts[2], query["vnp_CreateDate"], query["vnp_ExpireDate"]));
        Assert.Equal("20260722235500", VnpayTimestamp.Format(new DateTimeOffset(2026, 7, 22, 16, 55, 0, TimeSpan.Zero))); // the attempt's own day was the 22nd
        AssertSigned(Url(json));
    }

    [Fact]
    public async Task Two_requests_with_one_key_and_two_issue_instants_store_one_url_and_both_answers_carry_the_committed_one_with_its_own_signed_date()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var vnpay = VnpayHost();
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vnpay.Gateway.BeforeCreate = _ =>
        {
            if (vnpay.Gateway.Calls >= 2)
            {
                bothArrived.TrySetResult();
            }

            return bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(60));
        };
        vnpay.Gateway.IssueAt = ordinal => FixedUtc.AddMinutes(ordinal); // the first signer is at +1 minute, the second at +2
        using var client = vnpay.Host.CreateClient();
        using var rival = vnpay.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var results = await Task.WhenAll(PostJsonAsync(client, key, token), PostJsonAsync(rival, key, token));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Created], results.Select(result => result.Response.StatusCode).Order().ToArray());
        var parts = (await StoredSessionAsync()).Split('|');
        Assert.Contains(parts[2], new[] { VnpayTimestamp.Format(FixedUtc.AddMinutes(1)), VnpayTimestamp.Format(FixedUtc.AddMinutes(2)) });
        Assert.Equal(parts[2], PayQuery(parts[1])["vnp_CreateDate"]); // the winner's URL and its own date, never one signed at another instant
        Assert.All(results, result => Assert.Equal(parts[1], Url(result.Json)));
        Assert.Equal(2, vnpay.Gateway.Calls);
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task The_address_is_the_connection_address_and_a_forwarding_header_from_an_untrusted_peer_changes_nothing()
    {
        await SeedAsync();
        using var vnpay = VnpayHost();
        using var client = vnpay.Host.CreateClient();

        var (created, json) = await PostJsonAsync(client, NewKey(), NewToken(), tweak: request =>
        {
            request.Headers.Add("X-Forwarded-For", "198.51.100.77");
            request.Headers.Add("X-Real-IP", "198.51.100.78");
            request.Headers.Add("Forwarded", "for=198.51.100.79");
        });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var url = Url(json);
        Assert.Equal(EdgeAddress, PayQuery(url)["vnp_IpAddr"]);
        Assert.DoesNotContain("198.51.100.7", url, StringComparison.Ordinal);
        Assert.Equal(IPAddress.Parse(EdgeAddress), Assert.Single(vnpay.Gateway.Requests).ClientAddress);
    }

    [Fact]
    public async Task A_forwarded_address_is_used_only_from_a_configured_proxy_because_the_address_is_read_after_the_forwarded_headers_middleware()
    {
        await SeedAsync();
        using var vnpay = VnpayHost(EdgeAddress, null, ("Hosting:TrustedProxy:Enabled", "true"), ("Hosting:TrustedProxy:KnownProxies:0", EdgeAddress));
        using var client = vnpay.Host.CreateClient();

        var (created, json) = await PostJsonAsync(client, NewKey(), NewToken(), tweak: request => request.Headers.Add("X-Forwarded-For", "198.51.100.77"));

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("198.51.100.77", PayQuery(Url(json))["vnp_IpAddr"]); // the proxy's own entry, as the existing middleware decided
    }

    [Theory]
    [InlineData("::ffff:203.0.113.10", "203.0.113.10")]
    [InlineData("2001:db8::1", "2001%3Adb8%3A%3A1")]
    public async Task An_IPv4_mapped_address_is_signed_as_IPv4_and_an_IPv6_one_as_IPv6(string connection, string signed)
    {
        await SeedAsync();
        using var vnpay = VnpayHost(connection);
        using var client = vnpay.Host.CreateClient();

        var (created, json) = await PostJsonAsync(client, NewKey(), NewToken());

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(signed, PayQuery(Url(json))["vnp_IpAddr"]);
        AssertSigned(Url(json));
    }

    [Fact]
    public async Task A_missing_address_gets_the_sanitized_503_and_no_session_even_with_forwarding_headers_and_the_same_request_succeeds_once_there_is_one()
    {
        await SeedAsync();
        using var vnpay = VnpayHost(address: null);
        using var client = vnpay.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (failed, _) = await PostJsonAsync(client, key, token, tweak: request => request.Headers.Add("X-Forwarded-For", "198.51.100.77"));

        await AssertProblemAsync(failed, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable", await AttemptAsync("ProviderReference"));
        Assert.Equal(("||", "Initiated", 1), (await StoredSessionAsync(), await AttemptAsync("Status"), vnpay.Gateway.Calls)); // the attempt is kept for a retry; no reference, link or date
        Assert.Null(Assert.Single(vnpay.Gateway.Requests).ClientAddress);

        vnpay.Seam.Address = IPAddress.Parse(EdgeAddress);
        var (retried, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal((await StoredSessionAsync()).Split('|')[1], Url(json));
        Assert.Equal(("AwaitingPayment", 2), (await AttemptAsync("Status"), vnpay.Gateway.Calls));
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task An_expired_attempt_gets_no_url_whether_it_expired_before_the_call_or_inside_it()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var vnpay = VnpayHost(address: null);
        using var client = vnpay.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        await PostJsonAsync(client, key, token); // no address: the attempt is made, the session is not

        // Before the call: the use case's own expiry check answers, and the adapter is not asked.
        vnpay.Seam.Address = IPAddress.Parse(EdgeAddress);
        Factory.Clock.UtcNow = FixedUtc.AddMinutes(15);
        var (late, _) = await PostJsonAsync(client, key, token);
        await AssertProblemAsync(late, HttpStatusCode.Conflict, "payment.attempt-expired");
        Assert.Equal(("||", 1), (await StoredSessionAsync(), vnpay.Gateway.Calls));

        // Inside the call: the clock reaches the expiry between the use case's check and the signing, so the adapter itself refuses.
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var racing = VnpayHost();
        racing.Gateway.IssueAt = _ => FixedUtc.AddMinutes(15);
        using var racingClient = racing.Host.CreateClient();
        var (refused, _) = await PostJsonAsync(racingClient, NewKey(), NewToken());
        await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        Assert.Equal(("||", 1), (await StoredSessionAsync(), racing.Gateway.Calls));
    }

    [Fact]
    public async Task A_replay_of_a_committed_vnpay_session_and_a_legacy_provider_do_not_need_an_address()
    {
        await SeedAsync();
        using var vnpay = VnpayHost();
        using var client = vnpay.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        var (_, json) = await PostJsonAsync(client, key, token);

        vnpay.Seam.Address = null;
        var (replayed, replay) = await PostJsonAsync(client, key, token);

        Assert.Equal((HttpStatusCode.OK, Url(json), 1), (replayed.StatusCode, Url(replay), vnpay.Gateway.Calls));

        await SeedAsync();
        using var legacy = PayHostWith(more: builder => builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter>(new ClientAddressFilter(new ClientAddressSeam())))); // the fake that rebuilds its link, on a connection with no address (TestServer's own default is 127.0.0.1)
        using var legacyClient = legacy.Host.CreateClient();
        var (made, legacyJson) = await PostJsonAsync(legacyClient, NewKey(), NewToken());
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        Assert.StartsWith(Paid, Url(legacyJson), StringComparison.Ordinal);
        Assert.Null(Assert.Single(legacy.Fake.Requests).ClientAddress);
    }

    [Fact]
    public async Task The_default_host_registers_neither_a_payment_gateway_nor_the_vnpay_adapter()
    {
        using var host = PayHost(settings: Allowed);

        Assert.Null(host.Services.GetService<IPaymentCheckoutGateway>());
        Assert.Null(host.Services.GetService<VnpayPayOutboundAdapter>());
        Assert.Null(host.Services.GetService<VnpayPayOptions>());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_address_the_signed_url_the_key_and_the_references_never_reach_a_log_or_a_problem_body()
    {
        await SeedAsync();
        var logs = new CapturingLoggerProvider();
        using var vnpay = VnpayHost(more: builder => builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
        using var client = vnpay.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        vnpay.Seam.Address = null;
        var (failed, failure) = await PostJsonAsync(client, key, token, tweak: request => request.Headers.Add("X-Forwarded-For", "198.51.100.77"));
        vnpay.Seam.Address = IPAddress.Parse(EdgeAddress);
        var (_, created) = await PostJsonAsync(client, key, token);
        await PostJsonAsync(client, key, token);
        await GetAsync(client, created.GetProperty("attemptId").GetGuid().ToString(), token);

        var reference = await AttemptAsync("ProviderReference");
        var text = string.Join('\n', logs.Messages) + failure.GetRawText();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        foreach (var secret in new[] { token, key, reference, VnpayReference.ToTxnRef(reference), EdgeAddress, "198.51.100.77", VnpaySecret, "pay.example.test", Url(created), PayQuery(Url(created))["vnp_SecureHash"], PayQuery(Url(created))["vnp_CreateDate"] })
        {
            Assert.DoesNotContain(secret, text);
        }
    }
}
