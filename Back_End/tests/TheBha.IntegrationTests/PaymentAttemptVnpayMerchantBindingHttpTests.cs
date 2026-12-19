using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8B: the merchant of a payment attempt is chosen once, in Tx A, and the PAY link is issued for that merchant only. Through the real checkout route on PostgreSQL, with two synthetic merchants (and one that may not issue) behind the A8A selector. The merchant source
/// stands in for the server's configuration and is changed from inside the gateway call (after Tx A, before signing) or from a hook that fires once the winner has read it: never a sleep. Nothing here is registered by the product; every code, key, host and address is made up.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string MerchantA = "TESTMRC1";
    private const string MerchantB = "TESTMRC2";
    private const string MerchantVerifyOnly = "TESTMRC3";
    private const string KeyA = "TEST_ONLY_FAKE_SECRET_A8B1";
    private const string KeyB = "TEST_ONLY_FAKE_SECRET_A8B2";
    private const string KeyVerifyOnly = "TEST_ONLY_FAKE_SECRET_A8B3";
    private static readonly VnpayPayEndpointOptions BoundEndpoint = new("https://pay.example.test/paymentv2/vpcpay.html", "https://shop.example.test/vnpay/return", "other", "vn");

    private static VnpayMerchantConfigSelector BoundMerchants(bool aIssues = true) => new(
    [
        new VnpayMerchantConfig(MerchantA, KeyA, (aIssues ? VnpayMerchantUse.IssuePay : VnpayMerchantUse.None) | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr),
        new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr),
        new VnpayMerchantConfig(MerchantVerifyOnly, KeyVerifyOnly, VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr)
    ]);

    /// <summary>The server's own answer to "which merchant is this property's", counted and changeable. <see cref="AfterAnswer"/> runs right after the answer is given (call ordinal from 1).</summary>
    private sealed class PropertyMerchantFixture(string? current) : IPaymentExpectedMerchants
    {
        private int _calls;

        public string? Current { get; set; } = current;

        public Action<int>? AfterAnswer { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public System.Collections.Concurrent.ConcurrentQueue<(string Provider, Guid PropertyId)> Asked { get; } = new();

        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken)
        {
            Asked.Enqueue((provider, propertyId));
            var ordinal = Interlocked.Increment(ref _calls);
            var answer = Current;
            AfterAnswer?.Invoke(ordinal);
            return Task.FromResult(answer);
        }
    }

    private sealed record BoundHosted(WebApplicationFactory<Program> Host, VnpayAdapterTestGateway Gateway, PropertyMerchantFixture Property) : IDisposable
    {
        public void Dispose() => Host.Dispose();
    }

    /// <summary>
    /// A host composed the way a binding provider's would be, except for what the test varies: <paramref name="binds"/> is the gateway's own capability (with false the one-merchant adapter stands in, as for a provider that binds none) and <paramref name="withResolver"/>
    /// whether the merchant source is registered at all.
    /// </summary>
    private BoundHosted BoundHost(PropertyMerchantFixture property, VnpayMerchantConfigSelector? selector = null, bool binds = true, bool withResolver = true)
    {
        selector ??= BoundMerchants();
        var adapter = binds ? new VnpayPayOutboundAdapter(BoundEndpoint, selector, Factory.Clock) : new VnpayPayOutboundAdapter(VnpayOptions, Factory.Clock);
        var gateway = new VnpayAdapterTestGateway(adapter, Factory.Clock) { BindsMerchant = binds };
        var seam = new ClientAddressSeam { Address = IPAddress.Parse(EdgeAddress) };
        var host = PayHost(
            builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IPaymentCheckoutGateway>(gateway);
                services.AddSingleton<IStartupFilter>(new ClientAddressFilter(seam));
                if (withResolver)
                {
                    services.AddSingleton<IPaymentIssuingMerchants>(new VnpayIssuingMerchants(property, selector));
                }
            }),
            settings: [.. Allowed]);
        return new BoundHosted(host, gateway, property);
    }

    private static void AssertSignedFor(string url, string key)
    {
        var split = url.IndexOf("&vnp_SecureHash=", StringComparison.Ordinal);
        var expected = Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(url[(url.IndexOf('?') + 1)..split]))).ToLowerInvariant();
        Assert.Equal(expected, url[(split + "&vnp_SecureHash=".Length)..]);
    }

    /// <summary>Status, bound merchant, session reference and stored link of the one attempt in the database, as text.</summary>
    private Task<string> BoundRowAsync() =>
        ScalarAsync<string>("""SELECT "Status" || '|' || coalesce("ProviderMerchant", '-') || '|' || coalesce("ProviderSessionRef", '') || '|' || coalesce("CheckoutUrl", '') AS "Value" FROM "PaymentAttempts" """);

    /// <summary>The merchant stored on one attempt, found by its id (two attempts made at one fixed clock reading have no order of their own).</summary>
    private Task<string> MerchantOfAsync(JsonElement attempt) =>
        ScalarAsync<string>($"""SELECT coalesce("ProviderMerchant", '-') AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.GetProperty("attemptId").GetGuid()}' """);

    [Fact]
    public async Task A_new_attempt_is_bound_to_the_property_merchant_in_Tx_A_its_url_is_signed_for_that_merchant_and_it_reads_back_from_a_new_scope_and_a_new_host()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        using var client = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (created, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(PublicFields, json.EnumerateObject().Select(member => member.Name).Order().ToArray()); // the merchant is not a public field
        var url = Url(json);
        Assert.Equal(("vnpay", MerchantA, "AwaitingPayment"), (await AttemptAsync("Provider"), await AttemptAsync("ProviderMerchant"), await AttemptAsync("Status")));
        Assert.Equal(MerchantA, PayQuery(url)["vnp_TmnCode"]);
        AssertSignedFor(url, KeyA);
        Assert.Equal(MerchantA, Assert.Single(bound.Gateway.Requests).ProviderMerchant);
        Assert.Equal(("vnpay", PropertyId), Assert.Single(property.Asked));
        Assert.EndsWith(url, await BoundRowAsync(), StringComparison.Ordinal);
        await AssertOnePairOnlyAsync();

        // A new request scope reads the merchant with the attempt.
        using (var scope = bound.Host.Services.CreateScope())
        {
            Assert.True(PaymentAttemptSecurity.TryHashToken(token, out var tokenHash));
            var read = await scope.ServiceProvider.GetRequiredService<IPaymentAttemptStore>().ReadAsync(json.GetProperty("attemptId").GetGuid(), null, tokenHash, CancellationToken.None);
            Assert.Equal(MerchantA, read.Attempt!.ProviderMerchant);
        }

        // A new host that now names another merchant and has its own gateway: the stored link, no call, no question about the property.
        var written = await WrittenAsync();
        var moved = new PropertyMerchantFixture(MerchantB);
        using var other = BoundHost(moved, BoundMerchants(aIssues: false));
        using var otherClient = other.Host.CreateClient();
        var (replayed, replay) = await PostJsonAsync(otherClient, key, token);
        Assert.Equal((HttpStatusCode.OK, url, 0, 0), (replayed.StatusCode, Url(replay), other.Gateway.Calls, moved.Calls));
        Assert.Equal(url, Url(await JsonAsync(await GetAsync(otherClient, json.GetProperty("attemptId").GetGuid().ToString(), token))));
        Assert.Equal((written, MerchantA), (await WrittenAsync(), await AttemptAsync("ProviderMerchant")));
    }

    [Fact]
    public async Task A_property_with_no_merchant_or_one_that_may_not_issue_or_does_not_exist_gets_no_attempt_no_hold_and_no_gateway_call_and_the_default_host_has_no_merchant_source()
    {
        await SeedAsync();
        var written = await WrittenAsync();

        foreach (var merchant in new string?[] { null, MerchantVerifyOnly, "TESTMRC9", "testmrc1" })
        {
            using var bound = BoundHost(new PropertyMerchantFixture(merchant));
            using var client = bound.Host.CreateClient();

            var (refused, _) = await PostJsonAsync(client, NewKey(), NewToken());

            await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.provider-unavailable");
            Assert.Equal((written, 0), (await WrittenAsync(), bound.Gateway.Calls));
        }

        using var plain = PayHost();
        Assert.Null(plain.Services.GetService<IPaymentIssuingMerchants>());
        Assert.Null(plain.Services.GetService<IPaymentCheckoutGateway>());
    }

    [Fact]
    public async Task A_gateway_that_binds_no_merchant_is_served_the_old_way_even_with_a_merchant_source_registered_in_the_same_host_and_the_source_is_never_asked()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var plain = BoundHost(property, binds: false);
        using var client = plain.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (created, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var url = Url(json);
        Assert.Equal(VnpayOptions.TmnCode, PayQuery(url)["vnp_TmnCode"]); // the one merchant of the old adapter, not the property's
        AssertSigned(url);
        Assert.Equal("AwaitingPayment", await AttemptAsync("Status"));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL"""));
        Assert.Null(Assert.Single(plain.Gateway.Requests).ProviderMerchant);
        await AssertOnePairOnlyAsync();
        var written = await WrittenAsync();

        var (replayed, replay) = await PostJsonAsync(client, key, token);

        Assert.Equal((HttpStatusCode.OK, url, 1, 0), (replayed.StatusCode, Url(replay), plain.Gateway.Calls, property.Calls)); // the stored link, no second signing, the source never asked
        Assert.Equal(written, await WrittenAsync());
    }

    [Fact]
    public async Task A_gateway_that_binds_a_merchant_with_no_merchant_source_registered_is_refused_before_any_hold_or_attempt_and_signs_nothing()
    {
        await SeedAsync();
        var written = await WrittenAsync();
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA), withResolver: false);
        using var client = bound.Host.CreateClient();

        var (refused, _) = await PostJsonAsync(client, NewKey(), NewToken());

        await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.provider-unavailable");
        Assert.Equal((written, 0), (await WrittenAsync(), bound.Gateway.Calls)); // no hold, no attempt, no PAY signing
        Assert.Null(bound.Host.Services.GetService<IPaymentIssuingMerchants>());
    }

    [Fact]
    public async Task A_property_that_changes_merchant_after_Tx_A_does_not_move_the_old_attempt_and_the_next_new_attempt_takes_the_new_merchant_and_a_replay_never_asks()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        bound.Gateway.BeforeCreate = _ =>
        {
            property.Current = MerchantB; // after Tx A committed, before the URL is signed
            return Task.CompletedTask;
        };
        using var client = bound.Host.CreateClient();
        var firstToken = NewToken();
        var firstKey = NewKey();

        var (first, firstJson) = await PostJsonAsync(client, firstKey, firstToken);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(MerchantA, PayQuery(Url(firstJson))["vnp_TmnCode"]); // signed for the merchant on the attempt, not the one the property names now
        AssertSignedFor(Url(firstJson), KeyA);
        bound.Gateway.BeforeCreate = null;

        var (second, secondJson) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 6));

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(MerchantB, PayQuery(Url(secondJson))["vnp_TmnCode"]);
        AssertSignedFor(Url(secondJson), KeyB);
        Assert.Equal((MerchantA, MerchantB), (await MerchantOfAsync(firstJson), await MerchantOfAsync(secondJson)));
        var (asked, signed, written) = (property.Calls, bound.Gateway.Calls, await WrittenAsync());

        var (replayed, replay) = await PostJsonAsync(client, firstKey, firstToken);

        Assert.Equal((HttpStatusCode.OK, Url(firstJson)), (replayed.StatusCode, Url(replay)));
        Assert.Equal((asked, signed, written), (property.Calls, bound.Gateway.Calls, await WrittenAsync())); // no question, no signing, no write
    }

    [Fact]
    public async Task An_attempt_whose_merchant_lost_the_right_to_issue_before_signing_gets_no_url_from_another_merchant_and_is_served_again_when_the_right_is_back()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        bound.Gateway.BeforeCreate = _ =>
        {
            property.Current = MerchantB;
            bound.Gateway.UseAdapter(new VnpayPayOutboundAdapter(BoundEndpoint, BoundMerchants(aIssues: false), Factory.Clock)); // A no longer issues; B does
            return Task.CompletedTask;
        };
        using var client = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (refused, _) = await PostJsonAsync(client, key, token);
        await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        var (again, _) = await PostJsonAsync(client, key, token);
        await AssertProblemAsync(again, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");

        Assert.Equal($"Initiated|{MerchantA}||", await BoundRowAsync()); // still A, no session, no link of B
        Assert.Equal(2, bound.Gateway.Calls);
        Assert.All(bound.Gateway.Requests, request => Assert.Equal(MerchantA, request.ProviderMerchant));
        Assert.Equal(1, property.Calls); // only Tx A of the first request asked

        bound.Gateway.BeforeCreate = null;
        bound.Gateway.UseAdapter(new VnpayPayOutboundAdapter(BoundEndpoint, BoundMerchants(), Factory.Clock)); // the right is back

        var (served, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(MerchantA, PayQuery(Url(json))["vnp_TmnCode"]);
        AssertSignedFor(Url(json), KeyA);
        Assert.Equal(($"AwaitingPayment|{MerchantA}|", 1), ((await BoundRowAsync())[..("AwaitingPayment|" + MerchantA + "|").Length], property.Calls));
    }

    [Fact]
    public async Task Two_requests_with_one_key_both_use_the_merchant_of_the_attempt_that_won_while_the_property_already_names_another_one()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        property.AfterAnswer = _ => property.Current = MerchantB; // the winner has read A; anyone who asks later is told B
        using var bound = BoundHost(property);
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bound.Gateway.BeforeCreate = _ =>
        {
            if (bound.Gateway.Calls >= 2)
            {
                bothArrived.TrySetResult();
            }

            return bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(60));
        };
        using var client = bound.Host.CreateClient();
        using var rival = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var results = await Task.WhenAll(PostJsonAsync(client, key, token), PostJsonAsync(rival, key, token));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Created], results.Select(result => result.Response.StatusCode).Order().ToArray());
        Assert.Equal(1, property.Calls); // the other request was a replay: it never asked the property
        Assert.All(bound.Gateway.Requests, request => Assert.Equal(MerchantA, request.ProviderMerchant));
        Assert.Equal(2, bound.Gateway.Calls);
        var winner = Url(results[0].Json);
        Assert.All(results, result => Assert.Equal(winner, Url(result.Json)));
        Assert.Equal(MerchantA, PayQuery(winner)["vnp_TmnCode"]);
        AssertSignedFor(winner, KeyA);
        Assert.Equal(MerchantA, await AttemptAsync("ProviderMerchant"));
        await AssertOnePairOnlyAsync();

        var (next, nextJson) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 6)); // the property does name B now
        Assert.Equal(HttpStatusCode.Created, next.StatusCode);
        Assert.Equal(MerchantB, PayQuery(Url(nextJson))["vnp_TmnCode"]);
    }

    [Fact]
    public async Task A_gateway_answer_that_names_no_merchant_or_another_one_is_stopped_in_Tx_C1_before_any_session_is_written_and_the_honest_answer_is_stored_afterwards()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        using var client = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        var answers = new Func<PaymentSessionCreated, PaymentSessionCreated>[]
        {
            made => made with { ProviderMerchant = null },
            made => made with { ProviderMerchant = MerchantB },
            made => made with { ProviderMerchant = "testmrc1" }
        };
        string? written = null;

        foreach (var answer in answers)
        {
            bound.Gateway.Answer = answer;

            var (refused, _) = await PostJsonAsync(client, key, token);

            await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
            Assert.Equal($"Initiated|{MerchantA}||", await BoundRowAsync());
            if (written is not null)
            {
                Assert.Equal(written, await WrittenAsync()); // not even a version moved
            }

            written = await WrittenAsync();
        }

        Assert.Equal(3, bound.Gateway.Calls);
        bound.Gateway.Answer = null;

        var (stored, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        AssertSignedFor(Url(json), KeyA);
        Assert.Equal(MerchantA, PayQuery(Url(json))["vnp_TmnCode"]);
        Assert.StartsWith($"AwaitingPayment|{MerchantA}|", await BoundRowAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_legacy_attempt_with_no_merchant_gets_no_link_new_or_stored_from_a_provider_that_binds_a_merchant_and_is_not_given_one_from_the_property_or_the_link()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var legacy = VnpayHost(); // one merchant, no merchant source: its rows carry no merchant
        using var legacyClient = legacy.Host.CreateClient();
        var firstToken = NewToken();
        var firstKey = NewKey();
        var (stored, storedJson) = await PostJsonAsync(legacyClient, firstKey, firstToken);
        Assert.Equal(HttpStatusCode.Created, stored.StatusCode);
        legacy.Gateway.BeforeCreate = _ => throw new PaymentGatewayUnavailableException();
        var secondToken = NewToken();
        var secondKey = NewKey();
        var (pending, _) = await PostJsonAsync(legacyClient, secondKey, secondToken, Body(offset: 6));
        await AssertProblemAsync(pending, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        Assert.Equal(2, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL"""));
        var written = await WrittenAsync();

        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        using var client = bound.Host.CreateClient();

        var (storedReplay, _) = await PostJsonAsync(client, firstKey, firstToken);
        await AssertProblemAsync(storedReplay, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        var (pendingReplay, _) = await PostJsonAsync(client, secondKey, secondToken, Body(offset: 6));
        await AssertProblemAsync(pendingReplay, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        var read = await JsonAsync(await GetAsync(client, storedJson.GetProperty("attemptId").GetGuid().ToString(), firstToken));
        Assert.True(!read.TryGetProperty("checkoutUrl", out var shown) || shown.ValueKind == JsonValueKind.Null); // the stored link is not shown either

        Assert.Equal((0, 0), (bound.Gateway.Calls, property.Calls));
        Assert.Equal(written, await WrittenAsync());
        Assert.Equal(2, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL"""));
    }
}
