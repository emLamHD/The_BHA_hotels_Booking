using System.Data.Common;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;
using Xunit.Sdk;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR15C2: create, replay and recovery of a payment session over HTTP, through the real host, on PostgreSQL, with a fake capability that exists only in this assembly. The fake counts its calls and the sessions it really made, and
/// looks at the database from a second connection at each call, so "outside every transaction and lock", "one logical session" and "one pair" are read from observable state. Races use barriers and the clock is moved inside a call, never a sleep.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string Paid = "https://pay.fake.test/checkout/";

    private sealed record Hosted(WebApplicationFactory<Program> Host, FakeCheckoutGateway Fake) : IDisposable
    {
        public void Dispose() => Host.Dispose();
    }

    private Hosted PayHostWith(FakeCheckoutGateway? fake = null, bool allow = true, bool accepting = true, Action<IWebHostBuilder>? more = null)
    {
        fake ??= new FakeCheckoutGateway(Factory.ConnectionString);
        var settings = new List<(string, string)>();
        if (allow)
        {
            settings.AddRange(Allowed);
        }

        if (!accepting)
        {
            settings.Add(("Booking:AcceptingNewReservations", "false"));
        }

        return new Hosted(PayHost(builder => { builder.ConfigureTestServices(services => services.AddSingleton<IPaymentCheckoutGateway>(fake)); more?.Invoke(builder); }, settings: [.. settings]), fake);
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Json)> PostJsonAsync(HttpClient client, string key, string? token, Dictionary<string, object?>? body = null, Action<HttpRequestMessage>? tweak = null)
    {
        var response = await PostAsync(client, body ?? Body(), key, token, tweak: tweak);
        var json = await JsonAsync(response); // the helper consumes the body, so it is kept for the assertions that look at it again
        Bodies.Add(response, json);
        return (response, json);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpResponseMessage, object> Bodies = new();

    private static JsonElement BodyOf(HttpResponseMessage response) => Bodies.TryGetValue(response, out var kept) ? (JsonElement)kept : throw new InvalidOperationException("The body was not kept.");

    private static string Url(JsonElement json) => json.GetProperty("checkoutUrl").GetString()!;

    private Task<string> AttemptAsync(string column) => ScalarAsync<string>($"""SELECT "{column}"::text AS "Value" FROM "PaymentAttempts" """);

    private const string OnePair = "InventoryHolds=1, InventoryHoldItems=1, InventoryHoldItemNights=1, BookingPromotionApplications=0, PaymentAttempts=1, PaymentTransactions=0, Reservations=0, FolioEntries=0, EmailOutboxEvents=0, CalendarEvents=0";

    private async Task AssertOnePairOnlyAsync() => Assert.Equal(OnePair, (await WrittenAsync()).Split(", Versions=")[0]);

    private static Func<CreatePaymentSession, Task> Once(Action<Func<CreatePaymentSession, Task>?> clear, Exception failure) => _ =>
    {
        clear(null);
        throw failure;
    };

    private async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code, string? body = null)
    {
        var json = Bodies.TryGetValue(response, out var kept) ? (JsonElement)kept : await JsonAsync(response);
        Assert.Equal((status, code), (response.StatusCode, Code(json)));
        AssertNoStore(response);
        Assert.False(response.Headers.Contains("Retry-After")); // no time to retry is promised
        if (body is not null)
        {
            Assert.DoesNotContain(body, json.GetRawText());
        }
    }

    [Theory]
    [InlineData("Full", 1_500_000L)]
    [InlineData("Deposit30", 450_000L)]
    public async Task A_new_attempt_is_201_with_a_relative_Location_and_the_link_and_the_gateway_ran_outside_every_lock_and_transaction(string option, long payable)
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();

        var (response, json) = await PostJsonAsync(client, NewKey(), token, Body(option: option), request => request.Headers.Host = "evil.example");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        AssertNoStore(response);
        var id = json.GetProperty("attemptId").GetGuid();
        Assert.Equal($"/api/v1/payment-attempts/{id}", response.Headers.Location!.OriginalString);
        Assert.False(response.Headers.Location.IsAbsoluteUri);
        Assert.DoesNotContain("evil.example", response.Headers.Location.OriginalString);
        var reference = await AttemptAsync("ProviderReference");
        Assert.Equal(PublicFields, json.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.Equal(Paid + FakeCheckoutGateway.SessionRefOf(reference), Url(json));
        Assert.Equal(("AwaitingPayment", "VND", "1500000", payable.ToString()), (json.GetProperty("status").GetString(), json.GetProperty("currencyCode").GetString(), json.GetProperty("totalAmount").GetString(), json.GetProperty("payableAmount").GetString()));
        var raw = json.GetRawText();
        Assert.DoesNotContain(reference, raw);
        Assert.DoesNotContain(token, raw);

        // What the gateway was given: the attempt's own stored reference, the frozen payable amount and the frozen expiry, and nothing was open while it ran.
        var call = Assert.Single(hosted.Fake.Requests);
        Assert.Equal((id, reference, payable, FixedUtc.AddMinutes(15)), (call.AttemptId, call.ProviderReference, call.AmountVnd, call.ExpiresAtUtc));
        Assert.Equal([(0L, 0L)], hosted.Fake.Probes);
        Assert.Equal(("AwaitingPayment", FakeCheckoutGateway.SessionRefOf(reference)), (await AttemptAsync("Status"), await AttemptAsync("ProviderSessionRef")));
        Assert.Equal("Active", await ScalarAsync<string>("""SELECT "Status" AS "Value" FROM "InventoryHolds" """));
        await AssertOnePairOnlyAsync();

        // The owner reads the same link back; the read writes nothing and does not call the gateway.
        var written = await WrittenAsync();
        var read = await GetAsync(client, id.ToString(), token);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(Url(json), Url(await JsonAsync(read)));
        Assert.Equal((written, 1), (await WrittenAsync(), hosted.Fake.Calls));
    }

    [Fact]
    public async Task The_same_key_and_body_again_is_a_200_replay_with_the_same_attempt_and_link_without_the_gateway_even_after_every_gate_closed()
    {
        await SeedAsync();
        var fake = new FakeCheckoutGateway(Factory.ConnectionString);
        var token = NewToken();
        var key = NewKey();
        JsonElement first;
        using (var open = PayHostWith(fake))
        using (var client = open.Host.CreateClient())
        {
            first = (await PostJsonAsync(client, key, token)).Json;
        }

        var written = await WrittenAsync();
        foreach (var (allow, accepting) in new[] { (true, true), (true, false), (false, true), (false, false) })
        {
            using var hosted = PayHostWith(fake, allow, accepting);
            using var client = hosted.Host.CreateClient();
            var (response, replay) = await PostJsonAsync(client, key, token);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.Equal((first.GetProperty("attemptId").GetGuid(), Url(first)), (replay.GetProperty("attemptId").GetGuid(), Url(replay)));
        }

        Assert.Equal((written, 1, 1), (await WrittenAsync(), fake.Calls, fake.LogicalSessions));
    }

    [Fact]
    public async Task A_new_attempt_needs_the_stop_the_allowlist_and_a_capability_in_that_order_and_nothing_less_opens_it_and_runtime_has_no_capability()
    {
        await SeedAsync();
        var written = await WrittenAsync();
        var fake = new FakeCheckoutGateway(Factory.ConnectionString);

        foreach (var (hosted, status, code) in new[]
                 {
                     (PayHostWith(fake, allow: true, accepting: false), HttpStatusCode.ServiceUnavailable, "booking.closed"),
                     (PayHostWith(fake, allow: false), HttpStatusCode.Conflict, "payment.online-unavailable"),
                     (PayHostWith(fake, allow: false, accepting: false), HttpStatusCode.ServiceUnavailable, "booking.closed")
                 })
        {
            using (hosted)
            using (var client = hosted.Host.CreateClient())
            {
                await AssertProblemAsync((await PostJsonAsync(client, NewKey(), NewToken())).Response, status, code);
            }
        }

        // A lone allowlist opens nothing: without a registered capability there is no provider, so it stops at the provider gate, before the quota and stock locks, and writes no row.
        using (var runtime = PayHost(settings: Allowed))
        using (var client = runtime.CreateClient())
        {
            Assert.Null(runtime.Services.GetService<IPaymentCheckoutGateway>());
            await AssertProblemAsync((await PostJsonAsync(client, NewKey(), NewToken())).Response, HttpStatusCode.ServiceUnavailable, "payment.provider-unavailable");
        }

        Assert.Equal((written, 0), (await WrittenAsync(), fake.Calls));
    }

    [Theory]
    [InlineData(false, "unavailable")]
    [InlineData(false, "timeout")]
    [InlineData(false, "canceled")]
    [InlineData(true, "unavailable")]
    [InlineData(true, "timeout")]
    [InlineData(true, "canceled")]
    public async Task A_gateway_failure_keeps_the_attempt_and_the_hold_and_the_same_request_completes_it_with_the_same_reference(bool afterSession, string kind)
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var fake = hosted.Fake;
        Exception failure = kind switch
        {
            "unavailable" => new PaymentGatewayUnavailableException(),
            "timeout" => new TimeoutException(),
            _ => new TaskCanceledException("the adapter's own timeout")
        };
        if (afterSession)
        {
            fake.AfterCreate = Once(hook => fake.AfterCreate = hook, failure);
        }
        else
        {
            fake.BeforeCreate = Once(hook => fake.BeforeCreate = hook, failure);
        }

        var token = NewToken();
        var key = NewKey();
        var (failed, _) = await PostJsonAsync(client, key, token);

        await AssertProblemAsync(failed, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable", await AttemptAsync("ProviderReference"));
        Assert.Contains("same", BodyOf(failed).GetProperty("detail").GetString());
        Assert.Equal(("Initiated", "", "Active"), (await AttemptAsync("Status"), await ScalarAsync<string>("""SELECT coalesce("ProviderSessionRef", '') AS "Value" FROM "PaymentAttempts" """), await ScalarAsync<string>("""SELECT "Status" AS "Value" FROM "InventoryHolds" """)));
        Assert.Equal((1, afterSession ? 1 : 0), (fake.Calls, fake.LogicalSessions));
        await AssertOnePairOnlyAsync();
        var before = await AttemptAsync("ExpiresAtUtc");

        var (recovered, json) = await PostJsonAsync(client, key, token);

        // The recovery is a replay (200) of the same attempt, asked once more with the same reference, and still one logical session, one attempt and one hold.
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(Paid + FakeCheckoutGateway.SessionRefOf(await AttemptAsync("ProviderReference")), Url(json));
        Assert.Equal(("AwaitingPayment", before), (await AttemptAsync("Status"), await AttemptAsync("ExpiresAtUtc")));
        Assert.Equal((2, 1, 1), (fake.Calls, fake.LogicalSessions, fake.Requests.Select(request => request.ProviderReference).Distinct().Count()));
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task A_request_cancelled_during_the_gateway_call_is_not_turned_into_an_answer_and_the_attempt_stays_for_a_replay()
    {
        await SeedAsync();
        var logs = new CapturingLoggerProvider();
        using var hosted = PayHostWith(more: builder => builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
        using var client = hosted.Host.CreateClient();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource();
        hosted.Fake.BeforeCreate = _ =>
        {
            reached.TrySetResult();
            return never.Task;
        };
        using var cancel = new CancellationTokenSource();
        var token = NewToken();
        var key = NewKey();

        var post = PostAsync(client, Body(), key, token, cancellationToken: cancel.Token);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => post);

        // Tx A had committed: the pair is kept as it was, nothing is locked, and no "session unavailable" was made out of the cancellation.
        Assert.Equal(("Initiated", ""), (await AttemptAsync("Status"), await ScalarAsync<string>("""SELECT coalesce("ProviderSessionRef", '') AS "Value" FROM "PaymentAttempts" """)));
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) """));
        await AssertOnePairOnlyAsync();
        Assert.DoesNotContain("payment session could not be opened", string.Join('\n', logs.Messages));

        hosted.Fake.BeforeCreate = null;
        var (replay, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.StartsWith(Paid, Url(json));
        Assert.Equal((2, 1), (hosted.Fake.Calls, hosted.Fake.LogicalSessions));
    }

    private sealed class FailFirstAttemptUpdate : DbCommandInterceptor
    {
        private int _tripped;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.StartsWith("UPDATE \"PaymentAttempts\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _tripped, 1) == 0
                ? throw new InvalidOperationException("injected: Tx C1 failed before commit")
                : ValueTask.FromResult(result);
    }

    [Fact]
    public async Task A_failure_before_Tx_C1_commits_leaves_the_attempt_Initiated_with_no_reference_and_the_same_request_retries_it()
    {
        await SeedAsync();
        var failOnce = new FailFirstAttemptUpdate(); // one instance for every request of the host: only the first update fails
        using var hosted = PayHostWith(more: builder => builder.ConfigureServices(services =>
            services.AddScoped(_ => new TheBhaDbContext(new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(failOnce).Options))));
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var failed = (await PostJsonAsync(client, key, token)).Response;

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.DoesNotContain("injected", BodyOf(failed).GetRawText());
        Assert.Equal(("Initiated", ""), (await AttemptAsync("Status"), await ScalarAsync<string>("""SELECT coalesce("ProviderSessionRef", '') AS "Value" FROM "PaymentAttempts" """)));
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) """)); // nothing left locked

        var (recovered, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(("AwaitingPayment", 2, 1), (await AttemptAsync("Status"), hosted.Fake.Calls, hosted.Fake.LogicalSessions));
        Assert.Equal(Paid + FakeCheckoutGateway.SessionRefOf(await AttemptAsync("ProviderReference")), Url(json));
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task Two_requests_with_one_key_at_once_make_one_pair_and_one_logical_session_and_both_get_the_same_usable_link()
    {
        await SeedAsync();
        var failures = new ServerFailureCollector(); // diagnostics only: it records, it never changes what the host does
        using var hosted = PayHostWith(more: builder => builder.ConfigureLogging(logging => logging.AddProvider(failures)));
        using var client = hosted.Host.CreateClient();
        var fake = hosted.Fake;
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeCreate = _ =>
        {
            if (fake.Calls >= 2)
            {
                bothArrived.TrySetResult();
            }

            return bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(60));
        };
        var token = NewToken();
        var key = NewKey();

        using var rival = hosted.Host.CreateClient(); // its own cookie jar: two requests sharing one would race on the antiforgery cookie
        var results = await Task.WhenAll(PostJsonAsync(client, key, token), PostJsonAsync(rival, key, token));

        try
        {
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Created], results.Select(result => result.Response.StatusCode).Order().ToArray());
        }
        catch (XunitException unexpected)
        {
            throw new XunitException(unexpected.Message + Environment.NewLine + failures.Summarize(results.Select(result => (result.Response.StatusCode, result.Json))), unexpected);
        }

        Assert.Single(results.Select(result => result.Json.GetProperty("attemptId").GetGuid()).Distinct());
        Assert.Single(results.Select(result => Url(result.Json)).Distinct());
        Assert.Equal((2, 1), (fake.Calls, fake.LogicalSessions));
        Assert.Equal("AwaitingPayment", await AttemptAsync("Status"));
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task A_second_session_reference_is_refused_and_the_first_stored_one_is_kept_and_shown_only_to_its_own_request()
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var fake = hosted.Fake;
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeCreate = _ =>
        {
            if (fake.Calls >= 2)
            {
                bothArrived.TrySetResult();
            }

            return bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(60));
        };

        // An adapter that broke its promise (a different session each call): one request's reference is stored first, the other's must not replace it.
        fake.Answer = (ordinal, answer) => ordinal == 1 ? answer : new PaymentSessionCreated("fsess_second", fake.BuildCheckoutUrl("fsess_second"));
        var token = NewToken();
        var key = NewKey();

        using var rival = hosted.Host.CreateClient(); // its own cookie jar: two requests sharing one would race on the antiforgery cookie
        var results = await Task.WhenAll(PostJsonAsync(client, key, token), PostJsonAsync(rival, key, token));

        var shown = results.Where(result => result.Response.IsSuccessStatusCode).ToArray();
        var refused = results.Where(result => !result.Response.IsSuccessStatusCode).ToArray();
        Assert.Single(shown);
        await AssertProblemAsync(Assert.Single(refused).Response, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        Assert.EndsWith(await AttemptAsync("ProviderSessionRef"), Url(shown[0].Json));
        Assert.Equal("AwaitingPayment", await AttemptAsync("Status"));
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task A_late_answer_after_the_expiry_expires_an_Initiated_attempt_keeps_the_reference_and_leaves_the_hold()
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var fake = hosted.Fake;
        fake.AfterCreate = _ =>
        {
            Factory.Clock.UtcNow = FixedUtc.AddMinutes(15);
            return Task.CompletedTask;
        };
        var token = NewToken();
        var key = NewKey();
        try
        {
            var (late, _) = await PostJsonAsync(client, key, token);

            await AssertProblemAsync(late, HttpStatusCode.Conflict, "payment.attempt-expired");
            Assert.Equal(("Expired", FakeCheckoutGateway.SessionRefOf(await AttemptAsync("ProviderReference")), "Active"), (await AttemptAsync("Status"), await AttemptAsync("ProviderSessionRef"), await ScalarAsync<string>("""SELECT "Status" AS "Value" FROM "InventoryHolds" """)));

            // Nothing reopens or extends it: another ask is the same refusal and the gateway is not asked again.
            await AssertProblemAsync((await PostJsonAsync(client, key, token)).Response, HttpStatusCode.Conflict, "payment.attempt-expired");
            Assert.Equal(1, fake.Calls);
            await AssertOnePairOnlyAsync();
        }
        finally
        {
            Factory.Clock.UtcNow = FixedUtc;
        }
    }

    [Fact]
    public async Task The_expiry_instant_is_final_one_second_before_it_replays_and_reads_the_link_and_at_it_the_post_is_refused_and_the_read_hides_the_link()
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        var (_, created) = await PostJsonAsync(client, key, token);
        var id = created.GetProperty("attemptId").GetGuid().ToString();
        try
        {
            Factory.Clock.UtcNow = FixedUtc.AddMinutes(15).AddSeconds(-1);
            var (before, replay) = await PostJsonAsync(client, key, token);
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
            Assert.Equal(PublicFields, replay.EnumerateObject().Select(property => property.Name).Order().ToArray()); // a replayed POST carries no server time
            Assert.Equal(Url(created), Url(replay));
            var last = await JsonAsync(await GetAsync(client, id, token));
            Assert.Equal(Url(created), Url(last));
            Assert.Equal((FixedUtc.AddMinutes(15).AddSeconds(-1), FixedUtc.AddMinutes(15)), (last.GetProperty("serverTimeUtc").GetDateTimeOffset(), last.GetProperty("expiresAtUtc").GetDateTimeOffset()));

            Factory.Clock.UtcNow = FixedUtc.AddMinutes(15);
            await AssertProblemAsync((await PostJsonAsync(client, key, token)).Response, HttpStatusCode.Conflict, "payment.attempt-expired");
            var read = await JsonAsync(await GetAsync(client, id, token));
            Assert.Equal(("AwaitingPayment", JsonValueKind.Null), (read.GetProperty("status").GetString(), read.GetProperty("checkoutUrl").ValueKind)); // the stored status, no link
            Assert.Equal(read.GetProperty("expiresAtUtc").GetDateTimeOffset(), read.GetProperty("serverTimeUtc").GetDateTimeOffset()); // at the instant itself the server says elapsed
            Assert.Equal(1, hosted.Fake.Calls);
        }
        finally
        {
            Factory.Clock.UtcNow = FixedUtc;
        }
    }

    [Fact]
    public async Task An_Initiated_attempt_at_its_expiry_is_refused_before_the_gateway_is_called_and_is_not_changed()
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        hosted.Fake.FailNextBeforeSession();
        var token = NewToken();
        var key = NewKey();
        await PostJsonAsync(client, key, token);
        var written = await WrittenAsync();
        try
        {
            Factory.Clock.UtcNow = FixedUtc.AddMinutes(15);

            await AssertProblemAsync((await PostJsonAsync(client, key, token)).Response, HttpStatusCode.Conflict, "payment.attempt-expired");

            Assert.Equal((1, written, "Initiated"), (hosted.Fake.Calls, await WrittenAsync(), await AttemptAsync("Status")));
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
    [InlineData("Confirmed")]
    public async Task An_attempt_that_moved_on_is_a_200_snapshot_with_no_link_and_no_gateway_call_on_replay_and_read(string status)
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        var (_, created) = await PostJsonAsync(client, key, token);
        await ExecuteAsync(await MoveOnSqlAsync(status));
        var written = await WrittenAsync();

        var (response, replay) = await PostJsonAsync(client, key, token);
        var read = await JsonAsync(await GetAsync(client, created.GetProperty("attemptId").GetGuid().ToString(), token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var json in new[] { replay, read })
        {
            Assert.Equal((status, JsonValueKind.Null), (json.GetProperty("status").GetString(), json.GetProperty("checkoutUrl").ValueKind));
        }

        Assert.Equal((written, 1), (await WrittenAsync(), hosted.Fake.Calls));
    }

    /// <summary>The SQL that puts the only attempt in a status the session step never sets; Confirmed needs a real Reservation, made through the Direct route.</summary>
    private async Task<string> MoveOnSqlAsync(string status)
    {
        if (status != "Confirmed")
        {
            return $"""UPDATE "PaymentAttempts" SET "Status" = '{status}' """;
        }

        using var direct = Host();
        using var client = direct.CreateClient();
        var booked = await PostAsync(client, "confirmed-fixture", base.Body(startOffset: 9), NewToken());
        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);
        return $"""UPDATE "PaymentAttempts" SET "Status" = 'Confirmed', "ReservationId" = '{(await JsonAsync(booked)).GetProperty("reservationId").GetGuid()}' """;
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("NeedsReview")]
    [InlineData("Confirmed")]
    public async Task A_status_that_advances_while_the_gateway_runs_is_reported_after_Tx_C1_and_never_lowered(string status)
    {
        await SeedAsync();
        var advance = await MoveOnSqlAsync(status); // for Confirmed the Reservation exists before the request; the hook only runs the UPDATE
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        hosted.Fake.AfterCreate = _ => ExecuteAsync(advance);

        var (response, json) = await PostJsonAsync(client, NewKey(), NewToken());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // not 201: the session is not usable
        Assert.Equal((status, JsonValueKind.Null), (json.GetProperty("status").GetString(), json.GetProperty("checkoutUrl").ValueKind));
        Assert.Equal((status, FakeCheckoutGateway.SessionRefOf(await AttemptAsync("ProviderReference"))), (await AttemptAsync("Status"), await AttemptAsync("ProviderSessionRef")));
    }

    [Fact]
    public async Task An_Initiated_attempt_is_completed_by_a_replay_with_its_old_reference_while_every_gate_is_closed_and_without_pricing_again()
    {
        await SeedAsync();
        var fake = new FakeCheckoutGateway(Factory.ConnectionString);
        var token = NewToken();
        var key = NewKey();
        using (var open = PayHostWith(fake))
        using (var client = open.Host.CreateClient())
        {
            fake.FailNextBeforeSession();
            await AssertProblemAsync((await PostJsonAsync(client, key, token)).Response, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        }

        // The price changes and the stop and the allowlist close: a new attempt could not be made, and a re-priced one would be 409 payment.price-changed.
        await ExecuteAsync($"""UPDATE "DailyRoomRates" SET "Amount" = 1700000 WHERE "RoomTypeId" = '{DeluxeId}' """);
        var reference = await AttemptAsync("ProviderReference");
        using var closed = PayHostWith(fake, allow: false, accepting: false);
        using var closedClient = closed.Host.CreateClient();

        var (response, json) = await PostJsonAsync(closedClient, key, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Paid + FakeCheckoutGateway.SessionRefOf(reference), Url(json));
        Assert.Equal(("AwaitingPayment", "1500000", 2, 1), (await AttemptAsync("Status"), await AttemptAsync("TotalAmount"), fake.Calls, fake.LogicalSessions));
        Assert.Equal([reference], fake.Requests.Select(request => request.ProviderReference).Distinct().ToArray());
        Assert.Equal([1_500_000L], fake.Requests.Select(request => request.AmountVnd).Distinct().ToArray());
        await AssertOnePairOnlyAsync();
    }

    [Fact]
    public async Task A_customer_session_owns_the_attempt_and_its_link_and_no_other_credential_sees_either()
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var owner = hosted.Host.CreateClient();
        await CreateCustomerAsync(hosted.Host, owner, "owner@example.com");
        var key = NewKey();

        var (created, first) = await PostJsonAsync(owner, key, null);
        var (replayed, second) = await PostJsonAsync(owner, key, null);

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.OK), (created.StatusCode, replayed.StatusCode));
        Assert.Equal(Url(first), Url(second));
        var id = first.GetProperty("attemptId").GetGuid().ToString();
        Assert.Equal(Url(first), Url(await JsonAsync(await GetAsync(owner, id, null))));

        using var guest = hosted.Host.CreateClient();
        using var other = hosted.Host.CreateClient();
        await CreateCustomerAsync(hosted.Host, other, "other@example.com");
        var unknown = await NotFoundBodyAsync(await GetAsync(guest, Guid.NewGuid().ToString(), NewToken()));
        foreach (var response in new[]
                 {
                     await GetAsync(guest, id, NewToken()), await GetAsync(guest, id, null), await GetAsync(other, id, null), await GetAsync(owner, id, NewToken())
                 })
        {
            var body = await NotFoundBodyAsync(response);
            Assert.Equal(unknown, body); // the very answer of an id that does not exist
            Assert.DoesNotContain("pay.fake.test", body);
        }

        Assert.Equal(1, hosted.Fake.Calls);
    }

    [Fact]
    public async Task Two_posted_attempts_are_each_read_with_the_token_sent_to_their_own_post_and_neither_token_reads_the_other()
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var tokenA = NewToken(); // the caller holds each token before its POST
        var tokenB = NewToken();

        var (createdA, a) = await PostJsonAsync(client, NewKey(), tokenA, Body(offset: 3, email: "a@example.com"));
        var (createdB, b) = await PostJsonAsync(client, NewKey(), tokenB, Body(offset: 6, option: "Deposit30", email: "b@example.com"));

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (createdA.StatusCode, createdB.StatusCode));
        var idA = a.GetProperty("attemptId").GetGuid().ToString();
        var idB = b.GetProperty("attemptId").GetGuid().ToString();
        Assert.NotEqual(idA, idB);
        foreach (var (response, json, id) in new[] { (createdA, a, idA), (createdB, b, idB) })
        {
            Assert.Equal($"/api/v1/payment-attempts/{id}", response.Headers.Location!.OriginalString);
            var reference = hosted.Fake.Requests.Single(request => request.AttemptId.ToString() == id).ProviderReference;
            Assert.Equal(Paid + FakeCheckoutGateway.SessionRefOf(reference), Url(json)); // asserted only, never requested
            var answer = $"{response.Headers}{response.Content.Headers}{json.GetRawText()}";
            // Not DoesNotContain: its failure message would print the token.
            Assert.False(answer.Contains(tokenA, StringComparison.Ordinal) || answer.Contains(tokenB, StringComparison.Ordinal), "A create response echoed a caller token.");
        }

        async Task AssertReadsAsync(string id, string token, JsonElement created)
        {
            var response = await GetAsync(client, id, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertNoStore(response);
            var read = await JsonAsync(response);
            Assert.Equal(
                (id, created.GetProperty("payableAmount").GetString(), Url(created)),
                (read.GetProperty("attemptId").GetString(), read.GetProperty("payableAmount").GetString(), Url(read)));
        }

        var written = await WrittenAsync();
        await AssertReadsAsync(idA, tokenA, a);
        await AssertReadsAsync(idB, tokenB, b);

        var unknown = await NotFoundBodyAsync(await GetAsync(client, Guid.NewGuid().ToString(), tokenA));
        Assert.EndsWith("payment.attempt-not-found", unknown);
        foreach (var response in new[] { await GetAsync(client, idA, tokenB), await GetAsync(client, idB, tokenA) })
        {
            AssertNoStore(response);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(unknown, await NotFoundBodyAsync(response)); // a real token of the other attempt gets the answer of an id that does not exist
            foreach (var field in PublicFields.Where(name => name != "status")) // a problem has its own "status"
            {
                Assert.DoesNotContain($"\"{field}\"", body);
            }
        }

        await AssertReadsAsync(idA, tokenA, a); // A still pairs after B was read and both swaps were refused
        Assert.Equal((written, 2), (await WrittenAsync(), hosted.Fake.Calls)); // the reads wrote nothing and never reached the gateway
    }

    [Theory]
    [InlineData("other-origin")]
    [InlineData("http")]
    [InlineData("userinfo")]
    [InlineData("fragment")]
    [InlineData("relative")]
    [InlineData("other-path")]
    [InlineData("backslash")]
    [InlineData("padded-ref")]
    [InlineData("empty-ref")]
    [InlineData("long-ref")]
    [InlineData("control-ref")]
    public async Task An_answer_the_server_cannot_trust_is_neither_stored_nor_shown_and_the_same_request_then_works(string tamper)
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var fake = hosted.Fake;
        fake.Answer = (_, answer) => tamper switch
        {
            "other-origin" => answer with { CheckoutUrl = "https://evil.example/checkout/" + answer.ProviderSessionRef },
            "http" => answer with { CheckoutUrl = answer.CheckoutUrl.Replace("https://", "http://") },
            "userinfo" => answer with { CheckoutUrl = answer.CheckoutUrl.Replace("https://", "https://user:pass@") },
            "fragment" => answer with { CheckoutUrl = answer.CheckoutUrl + "#x" },
            "relative" => answer with { CheckoutUrl = "/checkout/" + answer.ProviderSessionRef },
            "other-path" => answer with { CheckoutUrl = Paid + "someone-else" },
            "backslash" => answer with { CheckoutUrl = answer.CheckoutUrl.Replace("/checkout/", "\\checkout\\") },
            "padded-ref" => new PaymentSessionCreated(" " + answer.ProviderSessionRef, fake.BuildCheckoutUrl(" " + answer.ProviderSessionRef)),
            "empty-ref" => new PaymentSessionCreated(string.Empty, fake.BuildCheckoutUrl(string.Empty)),
            "long-ref" => new PaymentSessionCreated(new string('s', 257), fake.BuildCheckoutUrl(new string('s', 257))),
            _ => new PaymentSessionCreated(answer.ProviderSessionRef + "\n", fake.BuildCheckoutUrl(answer.ProviderSessionRef + "\n"))
        };
        var token = NewToken();
        var key = NewKey();

        var (refused, _) = await PostJsonAsync(client, key, token);

        await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable", "evil.example");
        Assert.Equal(("Initiated", ""), (await AttemptAsync("Status"), await ScalarAsync<string>("""SELECT coalesce("ProviderSessionRef", '') AS "Value" FROM "PaymentAttempts" """)));
        await AssertOnePairOnlyAsync();

        fake.Answer = null;
        var (recovered, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.StartsWith(Paid, Url(json));
        Assert.Equal((2, 1), (fake.Calls, fake.LogicalSessions));
    }

    [Fact]
    public async Task Another_providers_capability_or_none_cannot_replay_or_show_the_link_and_a_capability_with_a_bad_origin_shows_none()
    {
        await SeedAsync();
        var token = NewToken();
        var key = NewKey();
        string id;
        using (var make = PayHostWith())
        using (var client = make.Host.CreateClient())
        {
            id = (await PostJsonAsync(client, key, token)).Json.GetProperty("attemptId").GetGuid().ToString();
        }

        var written = await WrittenAsync();
        var others = new[]
        {
            (new FakeCheckoutGateway(Factory.ConnectionString) { Provider = "other-provider" }, "payment.provider-unavailable"),
            (new FakeCheckoutGateway(Factory.ConnectionString) { CheckoutOrigin = "http://pay.fake.test" }, "payment.session-unavailable"),
            (new FakeCheckoutGateway(Factory.ConnectionString) { CheckoutOrigin = "https://pay.fake.test/path?x=1" }, "payment.session-unavailable")
        };
        foreach (var (other, code) in others)
        {
            using var hosted = PayHostWith(other);
            using var client = hosted.Host.CreateClient();
            var read = await JsonAsync(await GetAsync(client, id, token));
            Assert.Equal(("AwaitingPayment", JsonValueKind.Null), (read.GetProperty("status").GetString(), read.GetProperty("checkoutUrl").ValueKind));
            await AssertProblemAsync((await PostJsonAsync(client, key, token)).Response, HttpStatusCode.ServiceUnavailable, code);
            Assert.Equal(0, other.Calls);
        }

        // No capability at all: the attempt is still readable, without a link, and a replay says there is no provider.
        using (var none = PayHost(settings: Allowed))
        using (var client = none.CreateClient())
        {
            Assert.Equal(JsonValueKind.Null, (await JsonAsync(await GetAsync(client, id, token))).GetProperty("checkoutUrl").ValueKind);
            await AssertProblemAsync((await PostJsonAsync(client, key, token)).Response, HttpStatusCode.ServiceUnavailable, "payment.provider-unavailable");
        }

        Assert.Equal(written, await WrittenAsync());
    }

    [Fact]
    public async Task A_capability_with_a_bad_origin_cannot_make_a_usable_session_for_a_new_attempt_which_stays_Initiated()
    {
        await SeedAsync();
        using var hosted = PayHostWith(new FakeCheckoutGateway(Factory.ConnectionString) { CheckoutOrigin = "http://pay.fake.test" });
        using var client = hosted.Host.CreateClient();

        await AssertProblemAsync((await PostJsonAsync(client, NewKey(), NewToken())).Response, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");

        Assert.Equal("Initiated", await AttemptAsync("Status"));
        await AssertOnePairOnlyAsync();
    }

    private sealed class StubCreation(PaymentAttemptCreationResult result) : IPaymentAttemptCreation
    {
        public Task<PaymentAttemptCreationResult> CreateAsync(string? idempotencyKey, string? guestAttemptToken, PaymentAttemptRequest request, CancellationToken cancellationToken, System.Net.IPAddress? clientAddress = null) => Task.FromResult(result);
    }

    public static TheoryData<PaymentAttemptCreationStatus, PaymentAttemptConflictReason?, int, string> Mapping => new()
    {
        { PaymentAttemptCreationStatus.NotFound, null, 404, "booking.selection-not-found" },
        { PaymentAttemptCreationStatus.AttemptNotFound, null, 404, "payment.attempt-not-found" },
        { PaymentAttemptCreationStatus.Conflict, PaymentAttemptConflictReason.RoomsUnavailable, 409, "payment.rooms-unavailable" },
        { PaymentAttemptCreationStatus.Conflict, PaymentAttemptConflictReason.PricingUnavailable, 409, "payment.pricing-unavailable" },
        { PaymentAttemptCreationStatus.Conflict, PaymentAttemptConflictReason.PricingOutOfRange, 409, "payment.pricing-out-of-range" },
        { PaymentAttemptCreationStatus.Conflict, PaymentAttemptConflictReason.OfferNotBookable, 409, "payment.offer-not-bookable" },
        { PaymentAttemptCreationStatus.Conflict, null, 409, "payment.offer-not-bookable" },
        { PaymentAttemptCreationStatus.IdempotencyConflict, null, 409, "payment.idempotency-conflict" },
        { PaymentAttemptCreationStatus.AmountUnsupported, null, 409, "payment.amount-unsupported" },
        { PaymentAttemptCreationStatus.AttemptExpired, null, 409, "payment.attempt-expired" },
        { PaymentAttemptCreationStatus.QuotaExceeded, null, 429, "payment.quota-exceeded" },
        { PaymentAttemptCreationStatus.ProviderUnavailable, null, 503, "payment.provider-unavailable" },
        { PaymentAttemptCreationStatus.SessionUnavailable, null, 503, "payment.session-unavailable" },
        { (PaymentAttemptCreationStatus)999, null, 500, "error.unexpected" }
    };

    [Theory]
    [MemberData(nameof(Mapping))]
    public async Task Every_outcome_the_stores_report_has_one_status_one_code_and_a_fixed_public_detail(PaymentAttemptCreationStatus status, PaymentAttemptConflictReason? reason, int http, string code)
    {
        await SeedAsync();
        var result = new PaymentAttemptCreationResult(status, null, "LEAK-store-message", ConflictReason: reason);
        using var host = PayHost(builder => builder.ConfigureTestServices(services => services.AddScoped<IPaymentAttemptCreation>(_ => new StubCreation(result))), settings: Allowed);
        using var client = host.CreateClient();

        var (response, json) = await PostJsonAsync(client, NewKey(), NewToken());

        Assert.Equal((http, code), ((int)response.StatusCode, Code(json)));
        AssertNoStore(response);
        Assert.DoesNotContain("LEAK", json.GetRawText());
        Assert.False(response.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task The_refusals_a_real_request_can_reach_carry_their_code_leave_nothing_written_and_never_reach_the_gateway()
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var written = await WrittenAsync();

        // The price changed: only the price to confirm is added, as strings, and no quote object.
        var (stale, changed) = await PostJsonAsync(client, NewKey(), token, Body(total: "1400000", payable: "1400000"));
        await AssertProblemAsync(stale, HttpStatusCode.Conflict, "payment.price-changed");
        Assert.Equal(("1500000", "1500000", "VND", false), (changed.GetProperty("totalAmount").GetString(), changed.GetProperty("payableAmount").GetString(), changed.GetProperty("currencyCode").GetString(), changed.TryGetProperty("quote", out _)));
        var extras = changed.EnumerateObject().Select(property => property.Name).Except(["type", "title", "status", "detail", "instance", "traceId", "code"]).Order().ToArray();
        Assert.Equal(["currencyCode", "payableAmount", "totalAmount"], extras);

        await AssertProblemAsync((await PostJsonAsync(client, NewKey(), token, new Dictionary<string, object?>(Body()) { ["ratePlanId"] = Guid.NewGuid() })).Response, HttpStatusCode.NotFound, "booking.selection-not-found");
        await ExecuteAsync($"""UPDATE "DailyRoomRates" SET "Amount" = 1500000.5 WHERE "RoomTypeId" = '{DeluxeId}' AND "StayDate" = '{LocalToday.AddDays(7):yyyy-MM-dd}'""");
        await AssertProblemAsync((await PostJsonAsync(client, NewKey(), token, Body(offset: 7, total: "1500001", payable: "1500001"))).Response, HttpStatusCode.Conflict, "payment.amount-unsupported");
        await ExecuteAsync($"""DELETE FROM "DailyRoomRates" WHERE "RoomTypeId" = '{DeluxeId}' AND "StayDate" = '{LocalToday.AddDays(8):yyyy-MM-dd}'""");
        await AssertProblemAsync((await PostJsonAsync(client, NewKey(), token, Body(offset: 8))).Response, HttpStatusCode.Conflict, "payment.pricing-unavailable");

        Assert.Equal((written, 0), (await WrittenAsync(), hosted.Fake.Calls));
    }

    [Fact]
    public async Task A_taken_room_a_reused_key_and_a_fourth_attempt_for_one_e_mail_are_409_409_and_429_and_the_gateway_is_not_called_for_them()
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        Assert.Equal(HttpStatusCode.Created, (await PostJsonAsync(client, key, token, Body(roomType: FamilyId, total: "2200000", payable: "2200000", email: "first@example.com"))).Response.StatusCode);
        var calls = hosted.Fake.Calls;
        var written = await WrittenAsync();

        await AssertProblemAsync((await PostJsonAsync(client, NewKey(), NewToken(), Body(roomType: FamilyId, total: "2200000", payable: "2200000", email: "rival@example.com"))).Response, HttpStatusCode.Conflict, "payment.rooms-unavailable");
        await AssertProblemAsync((await PostJsonAsync(client, key, token, Body(roomType: FamilyId, total: "2200000", payable: "2200000", email: "first@example.com", adults: 2))).Response, HttpStatusCode.Conflict, "payment.idempotency-conflict");
        Assert.Equal((written, calls), (await WrittenAsync(), hosted.Fake.Calls));

        foreach (var offset in new[] { 3, 6, 9 })
        {
            Assert.Equal(HttpStatusCode.Created, (await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: offset, email: "busy@example.com"))).Response.StatusCode);
        }

        written = await WrittenAsync();
        calls = hosted.Fake.Calls;
        await AssertProblemAsync((await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 12, email: "busy@example.com"))).Response, HttpStatusCode.TooManyRequests, "payment.quota-exceeded");
        Assert.Equal((written, calls), (await WrittenAsync(), hosted.Fake.Calls));
    }

    [Fact]
    public async Task Neither_the_session_reference_nor_the_link_nor_the_provider_reference_nor_the_credentials_reach_any_log()
    {
        await SeedAsync();
        var logs = new CapturingLoggerProvider();
        using var hosted = PayHostWith(more: builder => builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        hosted.Fake.FailNextAfterSession();

        await PostJsonAsync(client, key, token); // 503 session-unavailable: the one path that logs
        var (_, created) = await PostJsonAsync(client, key, token);
        await PostJsonAsync(client, key, token);
        await GetAsync(client, created.GetProperty("attemptId").GetGuid().ToString(), token);

        var reference = await AttemptAsync("ProviderReference");
        var text = string.Join('\n', logs.Messages);
        Assert.Contains("payment session could not be opened", text);
        foreach (var secret in new[] { token, key, reference, FakeCheckoutGateway.SessionRefOf(reference), "pay.fake.test", Url(created) })
        {
            Assert.DoesNotContain(secret, text);
        }
    }

    private sealed class SyntheticServerFailure(string message) : Exception(message);

    private sealed class SyntheticControlFailure(string message) : Exception(message);

    /// <summary>
    /// Validates the collector itself, not a historical failure: a valid request makes the fake gateway throw a synthetic exception, the host's own error handler turns it into the 500 and logs it, and the collector's summary is read
    /// for the response's trace id. A second valid request of the same attempt fails with another exception type, so a summary that mixed the two requests' logs would show it.
    /// </summary>
    [Fact]
    public async Task The_failure_collector_ties_each_synthetic_server_exception_to_the_500_it_made_and_keeps_every_marker_out_of_its_summary()
    {
        await SeedAsync();
        var failures = new ServerFailureCollector();
        var logs = new CapturingLoggerProvider(); // an independent witness that the marker really reached the host's logs
        using var hosted = PayHostWith(more: builder => builder.ConfigureLogging(logging => logging.AddProvider(failures).AddProvider(logs)));
        using var client = hosted.Host.CreateClient();
        var markerA = "MARKER-" + Guid.NewGuid().ToString("N");
        var markerB = "MARKER-" + Guid.NewGuid().ToString("N");
        Exception next = new SyntheticServerFailure(markerA);
        hosted.Fake.BeforeCreate = _ => throw next;
        var token = NewToken();
        var key = NewKey();

        var first = await PostJsonAsync(client, key, token);
        next = new SyntheticControlFailure(markerB);
        var second = await PostJsonAsync(client, key, token); // a replay of the same attempt: Tx B asks the gateway again, under a request and a trace of its own

        Assert.Equal([HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError], [first.Response.StatusCode, second.Response.StatusCode]);
        Assert.True(first.Json.TryGetProperty("traceId", out var traceElementA), "The first 500 body carries no traceId.");
        Assert.True(second.Json.TryGetProperty("traceId", out var traceElementB), "The second 500 body carries no traceId.");
        var traceA = traceElementA.GetString()!;
        var traceB = traceElementB.GetString()!;
        Assert.NotEqual(traceA, traceB);
        var logged = string.Join('\n', logs.Messages);
        Assert.Contains(markerA, logged);
        Assert.Contains(markerB, logged);
        Assert.DoesNotContain("MARKER-", first.Json.GetRawText() + second.Json.GetRawText());
        var typeA = typeof(SyntheticServerFailure).FullName!;
        var typeB = typeof(SyntheticControlFailure).FullName!;
        var reference = await AttemptAsync("ProviderReference");

        var both = failures.Summarize([(first.Response.StatusCode, first.Json), (second.Response.StatusCode, second.Json)]).Split(Environment.NewLine);
        var (header, one, two, rest) = (both[0], both[1..3], both[3..5], both[5..]);
        Assert.StartsWith("Server-side diagnostics", header);
        Assert.Equal(("response #1:", "exception:"), (one[0][..12], one[1].TrimStart()[..10]));
        Assert.Contains("status=500", one[0]);
        Assert.Contains($"traceId={traceA}", one[0]);
        Assert.Contains("pairedExceptions=1", one[0]);
        Assert.Contains(typeA, one[1]);
        Assert.DoesNotContain(typeB, one[0] + one[1]);
        Assert.Contains($"traceId={traceB}", two[0]);
        Assert.Contains("pairedExceptions=1", two[0]);
        Assert.Contains(typeB, two[1]);
        Assert.DoesNotContain(typeA, two[0] + two[1]);
        Assert.Equal(["exceptions logged by the host that no response could be paired with: 0"], rest);

        // Asked about the first response only, the second request's exception must stay out of the first response's lines and appear only as an unpaired one.
        var alone = failures.Summarize([(first.Response.StatusCode, first.Json)]).Split(Environment.NewLine);
        Assert.Contains(typeA, alone[2]);
        Assert.DoesNotContain(typeB, string.Join('\n', alone[..3]));
        Assert.Equal("exceptions logged by the host that no response could be paired with: 1", alone[3]);
        Assert.Contains(typeB, alone[4]);
        Assert.Equal(5, alone.Length);

        foreach (var summary in new[] { string.Join('\n', both), string.Join('\n', alone) })
        {
            foreach (var forbidden in new[] { markerA, markerB, "MARKER-", key, token, reference, ContactEmail, "Guest Name", "+84 123 4567", Factory.ConnectionString, "Password", "Username", "Host=", "INSERT", "SELECT", "UPDATE" })
            {
                Assert.DoesNotContain(forbidden, summary, StringComparison.Ordinal);
            }
        }
    }

    private const string GuestCookie = ".TheBha.PaymentAttemptRead";
    private const string GuestCookiePurpose = "TheBha.PaymentAttempt.GuestRead.v1";

    private Hosted CookieHost(FakeCheckoutGateway? fake = null) =>
        PayHostWith(fake, more: builder => builder.UseSetting("Booking:OnlinePayment:GuestReadCookie:Enabled", "true"));

    // The test sends Cookie itself: the container would neither return a Secure cookie over http nor present an expired one.
    private static HttpClient Bare(Hosted hosted) => hosted.Host.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

    private const string SiteHeader = "Sec-Fetch-Site";

    // Fetch Metadata goes only on the cookie requests below: every other request of this class keeps reading and posting without it.
    private static void SameOriginFetch(HttpRequestMessage request) => request.Headers.Add(SiteHeader, "same-origin");

    private static Action<HttpRequestMessage> FromOrigin(string origin = CustomerOrigin) => request =>
    {
        request.Headers.Add("Origin", origin);
        SameOriginFetch(request);
    };

    private static Action<HttpRequestMessage> WithSite(string[] values, string? origin = null) => request =>
    {
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        foreach (var value in values)
        {
            Assert.True(request.Headers.TryAddWithoutValidation(SiteHeader, value));
        }
    };

    private static string[] GuestCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? [.. values.Where(value => value.StartsWith(GuestCookie + "=", StringComparison.Ordinal))] : [];

    private static string CookiePair(HttpResponseMessage response) => Assert.Single(GuestCookies(response)).Split(';')[0];

    private static Task<HttpResponseMessage> CookieGetAsync(HttpClient client, string id, string? cookie, Action<HttpRequestMessage>? tweak = null, bool sameOrigin = true) =>
        SendGetAsync(client, id, request =>
        {
            if (sameOrigin)
            {
                SameOriginFetch(request);
            }

            if (cookie is not null)
            {
                request.Headers.Add("Cookie", cookie);
            }

            tweak?.Invoke(request);
        });

    private static IDataProtector GuestProtector(Hosted hosted, string purpose = GuestCookiePurpose) =>
        hosted.Host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(purpose);

    private async Task<DateTimeOffset> CreatedAtAsync(Guid id)
    {
        await using var context = Factory.CreateDbContext();
        return (await context.PaymentAttempts.AsNoTracking().SingleAsync(row => row.Id == id)).CreatedAtUtc;
    }

    [Fact]
    public async Task The_guest_read_cookie_is_off_by_default_and_an_opted_in_create_scopes_one_to_its_attempt_without_changing_the_body()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc.AddTicks(7); // PostgreSQL keeps microseconds only: the deadline must survive that
        var fake = new FakeCheckoutGateway(Factory.ConnectionString);
        var token = NewToken();
        var key = NewKey();
        using var on = CookieHost(fake);
        using var client = on.Host.CreateClient();
        var (created, json) = await PostJsonAsync(client, key, token, tweak: request =>
        {
            FromOrigin()(request);
            request.Headers.Host = "evil.example";
            request.Headers.Add("X-Forwarded-Host", "evil.example");
        });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(PublicFields, json.EnumerateObject().Select(property => property.Name).Order().ToArray());
        var id = json.GetProperty("attemptId").GetGuid();
        var deadline = (await CreatedAtAsync(id)).AddHours(24).ToUnixTimeSeconds();
        var parts = Assert.Single(GuestCookies(created)).Split("; ");
        Assert.Equal(
            new[] { $"expires={DateTimeOffset.FromUnixTimeSeconds(deadline):R}", "httponly", $"path=/api/v1/payment-attempts/{id:D}", "samesite=lax", "secure" }.Order().ToArray(),
            parts[1..].Order().ToArray()); // no domain, so host-only
        Assert.Equal($"1|{id:D}|{deadline}", GuestProtector(on).Unprotect(parts[0][(GuestCookie.Length + 1)..])); // nothing else: no token, hash, contact or reference

        using var bare = Bare(on);
        var written = await WrittenAsync();
        var read = await CookieGetAsync(bare, id.ToString(), parts[0]);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        AssertNoStore(read);
        Assert.Empty(GuestCookies(read)); // a read never renews it
        var cookieRead = await JsonAsync(read);
        Assert.Equal(Url(json), Url(cookieRead));
        Assert.Equal(Factory.Clock.UtcNow, cookieRead.GetProperty("serverTimeUtc").GetDateTimeOffset()); // the cookie path gives it too
        Assert.Equal((written, 1), (await WrittenAsync(), fake.Calls));

        using var off = PayHostWith(fake);
        using var offClient = off.Host.CreateClient();
        var (replayed, _) = await PostJsonAsync(offClient, key, token, tweak: FromOrigin());
        Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
        Assert.Empty(GuestCookies(replayed));
        await NotFoundBodyAsync(await CookieGetAsync(offClient, id.ToString(), parts[0]));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(offClient, id.ToString(), token)).StatusCode);
    }

    [Fact]
    public async Task A_guest_read_cookie_reads_only_its_own_attempt_and_never_stands_in_for_a_failed_or_account_credential()
    {
        await SeedAsync();
        using var hosted = CookieHost();
        using var client = hosted.Host.CreateClient();
        var (createdA, a) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 3, email: "a@example.com"), FromOrigin());
        var (createdB, b) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 6, email: "b@example.com"), FromOrigin());
        var (idA, idB) = (a.GetProperty("attemptId").GetGuid().ToString(), b.GetProperty("attemptId").GetGuid().ToString());
        var (cookieA, cookieB) = (CookiePair(createdA), CookiePair(createdB));
        var valueA = cookieA[(GuestCookie.Length + 1)..];
        var payload = GuestProtector(hosted).Unprotect(valueA);
        var deadline = long.Parse(payload.Split('|')[2]);
        string Minted(string text, string purpose = GuestCookiePurpose) => $"{GuestCookie}={GuestProtector(hosted, purpose).Protect(text)}";

        using var account = hosted.Host.CreateClient();
        await CreateCustomerAsync(hosted.Host, account, "other@example.com");
        var (accountCreated, accountJson) = await PostJsonAsync(account, NewKey(), null, Body(offset: 9), FromOrigin());
        Assert.Equal(HttpStatusCode.Created, accountCreated.StatusCode);
        Assert.Empty(GuestCookies(accountCreated));

        using var bare = Bare(hosted);
        var written = await WrittenAsync();
        foreach (var (id, cookie) in new[] { (idA, cookieA), (idB, cookieB) })
        {
            var read = await CookieGetAsync(bare, id, cookie);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            Assert.Equal(id, (await JsonAsync(read)).GetProperty("attemptId").GetString());
        }

        var unknown = await NotFoundBodyAsync(await CookieGetAsync(bare, Guid.NewGuid().ToString(), cookieA));
        // Even a genuine value naming an account's attempt and its real deadline reads nothing: the row must be guest-owned.
        var owned = accountJson.GetProperty("attemptId").GetGuid();
        var accountOwned = Minted($"1|{owned:D}|{(await CreatedAtAsync(owned)).AddHours(24).ToUnixTimeSeconds()}");
        var refused = new (string Id, string? Cookie, Action<HttpRequestMessage>? Tweak)[]
        {
            (idB, cookieA, null),
            (idA, cookieB, null),
            (idA, null, null),
            (owned.ToString(), accountOwned, null),
            (idA.ToUpperInvariant(), cookieA, null),
            (idA, cookieA[..^4] + "AAAA", null),
            (idA, $"{GuestCookie}=not base64 !", null),
            (idA, GuestCookie, null),
            (idA, $"{cookieA}; {cookieA}", null),
            (idA, $"{cookieB}; {cookieA}", null),
            (idA, Minted(payload, GuestCookiePurpose + "x"), null),
            (idA, Minted("2" + payload[1..]), null),
            (idA, Minted(payload + "|x"), null),
            (idA, Minted($"1|{idA}|{deadline + 1}"), null),
            (idA, cookieA, request => request.Headers.Add("X-Payment-Attempt-Token", NewToken())),
            (idA, cookieA, request => request.Headers.Add("X-Payment-Attempt-Token", "malformed"))
        };
        foreach (var (id, cookie, tweak) in refused)
        {
            Assert.Equal(unknown, await NotFoundBodyAsync(await CookieGetAsync(bare, id, cookie, tweak)));
        }

        // HttpClient drops an empty header, so this one is put on the server's request: present but empty is still explicit.
        async Task<int> DirectAsync(bool emptyToken) => (await hosted.Host.Server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Scheme = "https";
            context.Request.Path = $"{Route}/{idA}";
            context.Request.Headers.Cookie = cookieA;
            context.Request.Headers[SiteHeader] = "same-origin";
            if (emptyToken)
            {
                context.Request.Headers["X-Payment-Attempt-Token"] = string.Empty;
            }
        })).Response.StatusCode;
        Assert.Equal((200, 404), (await DirectAsync(false), await DirectAsync(true)));

        // A signed-in account sends its own session beside the cookie: the account path alone decides.
        await NotFoundBodyAsync(await CookieGetAsync(account, idA, cookieA));
        var stale = await CookieGetAsync(bare, idA, $".TheBha.Customer=not-a-session; {cookieA}");
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        var repeated = await CookieGetAsync(bare, idA, cookieA, request => request.Headers.Add("X-Payment-Attempt-Token", new[] { NewToken(), NewToken() }));
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);

        var (post, problem) = await PostJsonAsync(client, NewKey(), null, tweak: request =>
        {
            SameOriginFetch(request);
            request.Headers.Add("Cookie", cookieA);
        });
        Assert.Equal((HttpStatusCode.Unauthorized, "payment.credential-invalid"), (post.StatusCode, Code(problem)));
        Assert.Equal(written, await WrittenAsync());
    }

    [Fact]
    public async Task The_guest_read_cookie_is_issued_only_to_a_trusted_origin_on_success_and_ends_24_hours_after_the_create_however_often_it_is_reissued()
    {
        await SeedAsync();
        using var hosted = CookieHost();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (priceChanged, _) = await PostJsonAsync(client, NewKey(), NewToken(), Body(total: "1"), FromOrigin());
        hosted.Fake.FailNextAfterSession();
        var (unavailable, _) = await PostJsonAsync(client, key, token, tweak: FromOrigin());
        var noCsrf = await PostAsync(client, Body(), key, token, csrf: false, tweak: FromOrigin());
        Assert.Equal(
            [HttpStatusCode.Conflict, HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadRequest],
            [priceChanged.StatusCode, unavailable.StatusCode, noCsrf.StatusCode]);
        Assert.All(new[] { priceChanged, unavailable, noCsrf }, response => Assert.Empty(GuestCookies(response)));

        // The attempt exists now. A replay with no Origin, a foreign one, or one that only matches the spoofed Host gets the answer and no cookie.
        foreach (var tweak in new Action<HttpRequestMessage>?[]
                 {
                     SameOriginFetch, FromOrigin("https://evil.example"), request => { FromOrigin("https://evil.example")(request); request.Headers.Host = "evil.example"; }
                 })
        {
            var (response, _) = await PostJsonAsync(client, key, token, tweak: tweak);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty(GuestCookies(response));
        }

        var (first, json) = await PostJsonAsync(client, key, token, tweak: FromOrigin());
        var id = json.GetProperty("attemptId").GetGuid();
        Factory.Clock.UtcNow = FixedUtc.AddMinutes(10);
        var (second, _) = await PostJsonAsync(client, key, token, tweak: FromOrigin());
        string Expires(HttpResponseMessage response) => Assert.Single(GuestCookies(response)).Split("; ").Single(part => part.StartsWith("expires=", StringComparison.Ordinal));
        Assert.Equal(Expires(first), Expires(second));
        Assert.Equal(
            GuestProtector(hosted).Unprotect(CookiePair(first)[(GuestCookie.Length + 1)..]),
            GuestProtector(hosted).Unprotect(CookiePair(second)[(GuestCookie.Length + 1)..]));

        using var bare = Bare(hosted);
        var written = await WrittenAsync();
        var cookie = CookiePair(first);
        foreach (var at in new[] { FixedUtc.AddMinutes(16), FixedUtc.AddHours(24).AddSeconds(-1) }) // payment expired, read window open
        {
            Factory.Clock.UtcNow = at;
            var read = await CookieGetAsync(bare, id.ToString(), cookie);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            AssertNoStore(read);
            Assert.Equal(JsonValueKind.Null, (await JsonAsync(read)).GetProperty("checkoutUrl").ValueKind);
        }

        Factory.Clock.UtcNow = FixedUtc.AddHours(24);
        await NotFoundBodyAsync(await CookieGetAsync(bare, id.ToString(), cookie)); // still presented: the API refuses, not the browser
        Assert.Equal(written, await WrittenAsync());
    }

    [Fact]
    public async Task The_guest_read_cookie_needs_exactly_one_same_origin_fetch_site_to_be_issued_or_used_and_header_and_session_reads_need_none()
    {
        await SeedAsync();
        using var hosted = CookieHost();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        // Missing, comma-joined, another relation, another case, unknown. Two header values cannot be sent through HttpClient unambiguously; they are put on the server's request below.
        string[][] rejected = [[], ["same-origin, same-origin"], ["same-origin, cross-site"], ["same-site"], ["cross-site"], ["none"], ["Same-Origin"], ["unknown"]];

        var (created, json) = await PostJsonAsync(client, key, token, tweak: WithSite(["cross-site"], CustomerOrigin));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Empty(GuestCookies(created));
        var id = json.GetProperty("attemptId").GetGuid().ToString();
        foreach (var site in rejected)
        {
            var (response, replay) = await PostJsonAsync(client, key, token, tweak: WithSite(site, CustomerOrigin));
            Assert.Equal((HttpStatusCode.OK, id, Url(json)), (response.StatusCode, replay.GetProperty("attemptId").GetString(), Url(replay)));
            Assert.Empty(GuestCookies(response));
        }

        var cookie = CookiePair((await PostJsonAsync(client, key, token, tweak: FromOrigin())).Response); // the same request was eligible all along

        using var bare = Bare(hosted);
        var written = await WrittenAsync();
        var unknown = await NotFoundBodyAsync(await CookieGetAsync(bare, Guid.NewGuid().ToString(), cookie));
        foreach (var site in rejected)
        {
            Assert.Equal(unknown, await NotFoundBodyAsync(await CookieGetAsync(bare, id, cookie, WithSite(site), sameOrigin: false)));
        }

        async Task<int> ServerGetAsync(params string[] sites) => (await hosted.Host.Server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Scheme = "https";
            context.Request.Path = $"{Route}/{id}";
            context.Request.Headers.Cookie = cookie;
            context.Request.Headers[SiteHeader] = sites;
        })).Response.StatusCode;
        Assert.Equal(
            (200, 404, 404),
            (await ServerGetAsync("same-origin"), await ServerGetAsync("same-origin", "same-origin"), await ServerGetAsync("same-origin", "cross-site")));
        Assert.Equal(HttpStatusCode.OK, (await CookieGetAsync(bare, id, cookie)).StatusCode);

        // The token header and the account session are untouched by Fetch Metadata, present or not.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(bare, id, token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CookieGetAsync(bare, id, cookie: null, request => { WithSite(["cross-site"])(request); request.Headers.Add("X-Payment-Attempt-Token", token); }, sameOrigin: false)).StatusCode);
        Assert.Equal(written, await WrittenAsync());

        using var account = hosted.Host.CreateClient();
        await CreateCustomerAsync(hosted.Host, account, "other@example.com");
        var (accountCreated, accountJson) = await PostJsonAsync(account, NewKey(), null, Body(offset: 9));
        Assert.Equal(HttpStatusCode.Created, accountCreated.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(account, accountJson.GetProperty("attemptId").GetString()!, null)).StatusCode);
    }

    [Fact]
    public async Task The_read_samples_the_clock_once_for_the_expiry_decision_and_the_instant_it_reports()
    {
        await SeedAsync();
        using var hosted = PayHostWith();
        using var client = hosted.Host.CreateClient();
        var token = NewToken();
        var (_, created) = await PostJsonAsync(client, NewKey(), token);
        var stored = await ReadAsync(created.GetProperty("attemptId").GetGuid(), token);
        var clock = new SteppingClock(FixedUtc); // every further sample is an hour later, past the attempt's life

        var read = await new TheBha.Application.Payments.PaymentAttemptSessionRead(new Answers(stored), hosted.Fake, clock).GetAsync(stored.Attempt!.AttemptId, token, default);

        Assert.Equal((1, (DateTimeOffset?)FixedUtc), (clock.Samples, read.ServerTimeUtc));
        Assert.Equal(Url(created), read.CheckoutUrl);
    }

    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        public int Samples { get; private set; }
        public override DateTimeOffset GetUtcNow() => start.AddHours(Samples++);
    }

    private sealed class Answers(TheBha.Application.Payments.PaymentAttemptReadResult result) : TheBha.Application.Payments.IPaymentAttemptRead
    {
        public Task<TheBha.Application.Payments.PaymentAttemptReadResult> GetAsync(Guid attemptId, string? guestAttemptToken, CancellationToken cancellationToken) => Task.FromResult(result);
    }
}
