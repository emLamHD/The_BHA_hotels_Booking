using Microsoft.AspNetCore.Hosting;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A4: the durable checkout session of a gateway that issues a signed link it cannot rebuild, over HTTP on PostgreSQL, with the test assembly's fake in its opt-in stored-link mode (nothing in the product registers one). The link and the date text it was
/// signed with are written with the session reference in Tx C1, the first commit owns them, and what a guest is sent to is only what the store holds, read back and checked again. Races use barriers and the clock is moved inside a call, never a sleep.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string FixtureDate = "20250102030405";

    private Hosted StoredHost(FakeCheckoutGateway? fake = null, Action<IWebHostBuilder>? more = null) =>
        PayHostWith(fake ?? new FakeCheckoutGateway(Factory.ConnectionString) { StoresCheckoutUrl = true, TransactionDate = FixtureDate }, more: more);

    private Task<string> StoredSessionAsync() =>
        ScalarAsync<string>("""SELECT coalesce("ProviderSessionRef", '') || '|' || coalesce("CheckoutUrl", '') || '|' || coalesce("CheckoutTransactionDate", '') AS "Value" FROM "PaymentAttempts" """);

    private static string Tuple(PaymentSessionCreated session) => $"{session.ProviderSessionRef}|{session.CheckoutUrl}|{session.TransactionDate}";

    [Fact]
    public async Task A_stored_link_is_written_with_the_reference_returned_verbatim_and_read_back_from_a_new_scope_and_a_new_host_with_the_fixture_date_not_the_clock()
    {
        await SeedAsync();
        using var hosted = StoredHost();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (created, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(PublicFields, json.EnumerateObject().Select(property => property.Name).Order().ToArray()); // the link and the date reach the guest only as checkoutUrl
        var reference = await AttemptAsync("ProviderReference");
        var request = Assert.Single(hosted.Fake.Requests);
        var sessionRef = FakeCheckoutGateway.SessionRefOf(reference);
        var expected = hosted.Fake.StoredUrl(request, sessionRef, FixtureDate);
        Assert.Equal(expected, Url(json));
        Assert.Equal($"{sessionRef}|{expected}|{FixtureDate}", await StoredSessionAsync()); // the text as received, not rebuilt or reformatted
        Assert.NotEqual(FixtureDate, FixedUtc.ToString("yyyyMMddHHmmss")); // the date is the gateway's, neither the clock's nor the creation's
        Assert.NotEqual(FixtureDate, FixedUtc.AddMinutes(15).ToString("yyyyMMddHHmmss"));
        Assert.Equal(("AwaitingPayment", 1), (await AttemptAsync("Status"), hosted.Fake.Calls));
        await AssertOnePairOnlyAsync();
        var written = await WrittenAsync();

        // Each of these is a new request scope and a new connection; the last one is a new host with its own gateway that must not be called.
        var id = json.GetProperty("attemptId").GetGuid().ToString();
        Assert.Equal(expected, Url(await JsonAsync(await GetAsync(client, id, token))));
        var (replayed, replay) = await PostJsonAsync(client, key, token);
        Assert.Equal((HttpStatusCode.OK, expected), (replayed.StatusCode, Url(replay)));
        using var other = StoredHost();
        using var otherClient = other.Host.CreateClient();
        var (again, afterRestart) = await PostJsonAsync(otherClient, key, token);
        Assert.Equal((HttpStatusCode.OK, expected, 0), (again.StatusCode, Url(afterRestart), other.Fake.Calls));
        Assert.Equal(expected, Url(await JsonAsync(await GetAsync(otherClient, id, token))));
        Assert.Equal((written, 1), (await WrittenAsync(), hosted.Fake.Calls));
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task Two_requests_with_one_key_and_two_different_stored_sessions_both_get_the_committed_one_and_nothing_is_mixed_between_the_sessions()
    {
        await SeedAsync();
        var fake = new FakeCheckoutGateway(Factory.ConnectionString) { StoresCheckoutUrl = true, TransactionDate = FixtureDate };
        using var hosted = StoredHost(fake);
        using var client = hosted.Host.CreateClient();
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeCreate = _ =>
        {
            if (fake.Calls >= 2)
            {
                bothArrived.TrySetResult();
            }

            return bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(60));
        };

        // A gateway that broke its promise: each call opens another session, with another reference, another amount-bound link and another date.
        fake.Answer = (ordinal, _) => ordinal == 1
            ? fake.StoredSession(fake.Requests.First(), "fsess_first", "20250102030405")
            : fake.StoredSession(fake.Requests.First(), "fsess_second", "20260708091011");
        var token = NewToken();
        var key = NewKey();

        using var rival = hosted.Host.CreateClient(); // its own cookie jar
        var results = await Task.WhenAll(PostJsonAsync(client, key, token), PostJsonAsync(rival, key, token));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Created], results.Select(result => result.Response.StatusCode).Order().ToArray());
        var request = fake.Requests.First();
        var stored = await StoredSessionAsync();
        var candidates = new[] { Tuple(fake.StoredSession(request, "fsess_first", "20250102030405")), Tuple(fake.StoredSession(request, "fsess_second", "20260708091011")) };
        Assert.Contains(stored, candidates); // one whole session, never a reference of one with the link or the date of the other
        var winner = stored.Split('|');
        Assert.All(results, result => Assert.Equal(winner[1], Url(result.Json))); // both responses carry the committed link
        Assert.Equal((2, "AwaitingPayment"), (fake.Calls, await AttemptAsync("Status")));
        await AssertOnePairOnlyAsync();

        // A later request with yet another answer changes nothing and is shown the same link.
        fake.BeforeCreate = null;
        fake.Answer = (_, _) => fake.StoredSession(request, "fsess_third", "20270101010101");
        var (later, replay) = await PostJsonAsync(client, key, token);
        Assert.Equal((HttpStatusCode.OK, winner[1], stored), (later.StatusCode, Url(replay), await StoredSessionAsync()));
        Assert.Equal(2, fake.Calls);
    }

    [Theory]
    [InlineData("lost-answer")]
    [InlineData("failed-before-commit")]
    public async Task A_lost_answer_or_a_failure_before_Tx_C1_commits_shows_no_link_leaves_no_half_session_and_the_retry_stores_a_whole_one(string fault)
    {
        await SeedAsync();
        var failOnce = new FailFirstAttemptUpdate();
        using var hosted = StoredHost(more: fault == "failed-before-commit"
            ? builder => builder.ConfigureServices(services => services.AddScoped(_ => new TheBhaDbContext(new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(failOnce).Options)))
            : null);
        using var client = hosted.Host.CreateClient();
        if (fault == "lost-answer")
        {
            hosted.Fake.FailNextAfterSession();
        }

        var token = NewToken();
        var key = NewKey();
        var (failed, _) = await PostJsonAsync(client, key, token);

        Assert.False(failed.IsSuccessStatusCode);
        Assert.False(BodyOf(failed).TryGetProperty("checkoutUrl", out _)); // no link in a refusal
        Assert.Equal(("Initiated", "||"), (await AttemptAsync("Status"), await StoredSessionAsync()));
        await AssertOnePairOnlyAsync();

        var (recovered, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        var sessionRef = FakeCheckoutGateway.SessionRefOf(await AttemptAsync("ProviderReference"));
        var expected = hosted.Fake.StoredUrl(hosted.Fake.Requests.First(), sessionRef, FixtureDate);
        Assert.Equal(expected, Url(json));
        Assert.Equal($"{sessionRef}|{expected}|{FixtureDate}", await StoredSessionAsync());
        Assert.Equal("AwaitingPayment", await AttemptAsync("Status"));
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task The_stored_link_is_shown_to_its_owner_only_before_the_expiry_instant_and_a_replay_or_a_read_at_it_gets_none()
    {
        await SeedAsync();
        using var hosted = StoredHost();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        var (_, created) = await PostJsonAsync(client, key, token);
        var id = created.GetProperty("attemptId").GetGuid().ToString();
        try
        {
            Factory.Clock.UtcNow = FixedUtc.AddMinutes(15).AddSeconds(-1);
            var (before, replay) = await PostJsonAsync(client, key, token);
            Assert.Equal((HttpStatusCode.OK, Url(created)), (before.StatusCode, Url(replay)));
            Assert.Equal(Url(created), Url(await JsonAsync(await GetAsync(client, id, token))));
            var stranger = await GetAsync(client, id, NewToken()); // another guest token: not found, and no link anywhere in the answer
            Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
            Assert.DoesNotContain("pay.fake.test", await stranger.Content.ReadAsStringAsync());

            Factory.Clock.UtcNow = FixedUtc.AddMinutes(15);
            await AssertProblemAsync((await PostJsonAsync(client, key, token)).Response, HttpStatusCode.Conflict, "payment.attempt-expired", "pay.fake.test");
            var read = await JsonAsync(await GetAsync(client, id, token));
            Assert.Equal(("AwaitingPayment", JsonValueKind.Null), (read.GetProperty("status").GetString(), read.GetProperty("checkoutUrl").ValueKind));
            Assert.Equal(1, hosted.Fake.Calls);
        }
        finally
        {
            Factory.Clock.UtcNow = FixedUtc;
        }
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    [InlineData("NeedsReview")]
    public async Task An_attempt_that_is_no_longer_awaiting_payment_shows_no_stored_link_on_replay_or_read_and_calls_no_gateway(string status)
    {
        await SeedAsync();
        using var hosted = StoredHost();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        var (_, created) = await PostJsonAsync(client, key, token);
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{status}' """);

        var (response, replay) = await PostJsonAsync(client, key, token);
        var read = await JsonAsync(await GetAsync(client, created.GetProperty("attemptId").GetGuid().ToString(), token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var json in new[] { replay, read })
        {
            Assert.Equal((status, JsonValueKind.Null), (json.GetProperty("status").GetString(), json.GetProperty("checkoutUrl").ValueKind));
        }

        Assert.Equal(1, hosted.Fake.Calls);
    }

    [Theory]
    [InlineData("other-origin")]
    [InlineData("other-port")]
    [InlineData("http")]
    [InlineData("userinfo")]
    [InlineData("fragment")]
    [InlineData("relative")]
    [InlineData("backslash")]
    [InlineData("too-long")]
    [InlineData("non-ascii")]
    [InlineData("no-date")]
    [InlineData("short-date")]
    [InlineData("letters-date")]
    [InlineData("month-13")]
    [InlineData("hour-25")]
    [InlineData("non-ascii-digits")]
    [InlineData("padded-ref")]
    public async Task A_stored_session_with_a_wrong_link_or_a_missing_or_wrong_date_is_neither_stored_nor_shown_and_the_same_request_then_works(string tamper)
    {
        await SeedAsync();
        using var hosted = StoredHost();
        using var client = hosted.Host.CreateClient();
        hosted.Fake.Answer = (ordinal, answer) => ordinal != 1 ? answer : tamper switch
        {
            "other-origin" => answer with { CheckoutUrl = answer.CheckoutUrl.Replace("pay.fake.test", "evil.example") },
            "other-port" => answer with { CheckoutUrl = answer.CheckoutUrl.Replace("pay.fake.test", "pay.fake.test:8443") },
            "http" => answer with { CheckoutUrl = answer.CheckoutUrl.Replace("https://", "http://") },
            "userinfo" => answer with { CheckoutUrl = answer.CheckoutUrl.Replace("https://", "https://user:secret@") },
            "fragment" => answer with { CheckoutUrl = answer.CheckoutUrl + "#frag" },
            "relative" => answer with { CheckoutUrl = "/pay?txn=1" },
            "backslash" => answer with { CheckoutUrl = answer.CheckoutUrl.Replace("/pay?", "\\pay?") },
            "too-long" => answer with { CheckoutUrl = answer.CheckoutUrl + "&pad=" + new string('a', 2048) },
            "non-ascii" => answer with { CheckoutUrl = answer.CheckoutUrl + "&n=é" },
            "no-date" => answer with { TransactionDate = null },
            "short-date" => answer with { TransactionDate = "2025010203040" },
            "letters-date" => answer with { TransactionDate = "2025010203040a" },
            "month-13" => answer with { TransactionDate = "20251302030405" },
            "hour-25" => answer with { TransactionDate = "20250102250405" },
            "non-ascii-digits" => answer with { TransactionDate = "٢٠٢٥٠١٠٢٠٣٠٤٠٥" },
            _ => answer with { ProviderSessionRef = " " + answer.ProviderSessionRef }
        };
        var token = NewToken();
        var key = NewKey();

        var (refused, _) = await PostJsonAsync(client, key, token);

        await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable", "evil.example");
        Assert.Equal(("Initiated", "||"), (await AttemptAsync("Status"), await StoredSessionAsync()));
        await AssertOnePairOnlyAsync();

        var (recovered, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.StartsWith("https://pay.fake.test/pay?", Url(json));
        Assert.Equal((2, "AwaitingPayment"), (hosted.Fake.Calls, await AttemptAsync("Status")));
    }

    [Theory]
    [InlineData("legacy-row")]
    [InlineData("foreign-origin")]
    [InlineData("date-removed")]
    public async Task A_stored_link_gateway_never_falls_back_to_a_rebuilt_link_a_row_without_a_whole_acceptable_link_shows_none_and_calls_no_gateway(string damage)
    {
        await SeedAsync();
        var token = NewToken();
        var key = NewKey();
        string id;
        if (damage == "legacy-row")
        {
            // A row a rebuilt-link gateway wrote: a reference, no link. The stored-link gateway of the same provider must not turn it into one.
            using var legacy = PayHostWith();
            using var legacyClient = legacy.Host.CreateClient();
            var (_, made) = await PostJsonAsync(legacyClient, key, token);
            id = made.GetProperty("attemptId").GetGuid().ToString();
            Assert.Equal(string.Empty, await ScalarAsync<string>("""SELECT coalesce("CheckoutUrl", '') AS "Value" FROM "PaymentAttempts" """));
        }
        else
        {
            using var first = StoredHost();
            using var firstClient = first.Host.CreateClient();
            var (_, made) = await PostJsonAsync(firstClient, key, token);
            id = made.GetProperty("attemptId").GetGuid().ToString();
            await ExecuteAsync(damage == "foreign-origin"
                ? """UPDATE "PaymentAttempts" SET "CheckoutUrl" = 'https://evil.example/pay?txn=1' """
                : """UPDATE "PaymentAttempts" SET "CheckoutUrl" = NULL, "CheckoutTransactionDate" = NULL """);
        }

        using var hosted = StoredHost();
        using var client = hosted.Host.CreateClient();
        var written = await WrittenAsync();

        var read = await JsonAsync(await GetAsync(client, id, token));
        var (replayed, _) = await PostJsonAsync(client, key, token);

        Assert.Equal((JsonValueKind.Null, "AwaitingPayment"), (read.GetProperty("checkoutUrl").ValueKind, read.GetProperty("status").GetString()));
        await AssertProblemAsync(replayed, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable", "evil.example");
        Assert.Equal((0, written), (hosted.Fake.Calls, await WrittenAsync()));
    }

    [Fact]
    public async Task A_stored_link_and_its_date_never_reach_a_log()
    {
        await SeedAsync();
        var logs = new CapturingLoggerProvider();
        using var hosted = StoredHost(more: builder => builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        hosted.Fake.FailNextAfterSession();

        await PostJsonAsync(client, key, token);
        var (_, created) = await PostJsonAsync(client, key, token);
        await PostJsonAsync(client, key, token);
        await GetAsync(client, created.GetProperty("attemptId").GetGuid().ToString(), token);

        var reference = await AttemptAsync("ProviderReference");
        var text = string.Join('\n', logs.Messages);
        foreach (var secret in new[] { token, key, reference, FakeCheckoutGateway.SessionRefOf(reference), "pay.fake.test", Url(created), FixtureDate })
        {
            Assert.DoesNotContain(secret, text);
        }

        Assert.DoesNotContain("pay.fake.test", new StoredCheckoutLink(Url(created), FixtureDate).ToString()); // a record of the pair prints nothing of it
    }
}
