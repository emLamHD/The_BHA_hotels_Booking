using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 webhook intake: <c>POST /api/v1/payments/webhooks/{provider}</c> through the real host, on PostgreSQL, with the test-only <see cref="FakeNotificationGateway"/> (nothing registers a gateway at runtime).
/// Observable signals only: the table read from an independent context, a hold in front of the INSERT, a barrier for two requests that really race for the unique index, and EF interceptors that fail a command before it runs or after it has run.
/// An interceptor failure after the INSERT is a lost answer after a commit (one statement is its own transaction); it is NOT a lost connection at PostgreSQL's COMMIT, which these tests cannot produce.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentWebhookHttpTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Route = "/api/v1/payments/webhooks/fake-test";
    private const string CustomerOrigin = "https://customer.example";
    private const int Cap = 65_536;
    private static readonly DateTimeOffset FirstAt = DateTimeOffset.Parse("2026-12-09T03:00:00Z");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private WebApplicationFactory<Program> WebhookHost(IPaymentGateway[] gateways, InboxProbe? probe = null, CapturingLoggerProvider? logs = null, RequestShapes? shapes = null) =>
        Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Cors:AllowedOrigins:0", CustomerOrigin);
            if (logs is not null)
            {
                builder.ConfigureLogging(logging =>
                {
                    logging.SetMinimumLevel(LogLevel.Trace);
                    logging.AddProvider(logs);
                });
            }

            builder.ConfigureServices(services =>
            {
                foreach (var gateway in gateways)
                {
                    services.AddSingleton(gateway);
                }

                if (shapes is not null)
                {
                    services.AddSingleton<IStartupFilter>(shapes);
                }

                if (probe is not null)
                {
                    services.RemoveAll<DbContextOptions<TheBhaDbContext>>();
                    services.RemoveAll<TheBhaDbContext>();
                    services.AddDbContext<TheBhaDbContext>(options =>
                        options.UseNpgsql(Factory.ConnectionString, npgsql => npgsql.MigrationsAssembly("TheBha.Infrastructure")).AddInterceptors(probe, probe.Connections));
                }
            });
        });

    private static HttpRequestMessage Post(byte[] body, IReadOnlyDictionary<string, string> headers, string route = Route)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = new ByteArrayContent(body) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return request;
    }

    private static string HashOf(byte[] body) => Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();

    private Task<long> RowsAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentProviderEvents" """);

    private Task<string> RowsTextAsync() =>
        ScalarAsync<string>(
            """
            SELECT coalesce(string_agg("ProviderEventId" || '|' || "PayloadHash" || '|' || to_char("ReceivedAtUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') || '|' || "ProcessingStatus" || '|' || "SignatureValid"::text || '|' || coalesce("AttemptId"::text, 'NULL') || '|' || coalesce("ProviderReference", 'NULL'), ';' ORDER BY "ProviderEventId"), '') AS "Value"
            FROM "PaymentProviderEvents"
            """);

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, DateTimeOffset? at = null)
    {
        var before = Factory.Clock.UtcNow;
        Factory.Clock.UtcNow = at ?? FirstAt;
        try
        {
            return await client.SendAsync(request);
        }
        finally
        {
            Factory.Clock.UtcNow = before;
        }
    }

    private static async Task<(int Status, string? Title, string? Detail, string? Code)> ProblemAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string? Text(string name) => document.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
        return ((int)response.StatusCode, Text("title"), Text("detail"), Text("code"));
    }

    private static void AssertNoStore(HttpResponseMessage response) => Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

    [Fact]
    public async Task A_host_with_no_gateway_refuses_every_provider_before_the_database_and_writes_nothing()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var probe = new InboxProbe();
        using var host = WebhookHost([], probe);
        using var client = host.CreateClient();

        var response = await SendAsync(client, Post(body, headers));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        AssertNoStore(response);
        Assert.Equal((0L, 0, 0), (await RowsAsync(), probe.Opened, gateway.Verified));
        Assert.Empty(host.Services.GetServices<IPaymentGateway>());
    }

    [Fact]
    public async Task Only_exactly_one_gateway_with_the_exact_name_is_a_provider_and_the_refusal_comes_before_the_body_and_the_database()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var twin = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var probe = new InboxProbe();

        using (var host = WebhookHost([gateway], probe))
        using (var client = host.CreateClient())
        {
            var oversize = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/webhooks/other") { Content = new ByteArrayContent(new byte[Cap + 1]) };
            foreach (var route in new[] { "/api/v1/payments/webhooks/Fake-Test", "/api/v1/payments/webhooks/fake-test%20", "/api/v1/payments/webhooks/other", "/api/v1/payments/webhooks/" + new string('f', 33) })
            {
                var refused = await SendAsync(client, Post(body, headers, route));
                Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
                AssertNoStore(refused);
            }

            // An unknown provider is answered 404 even for a body over the cap: the provider is looked at before anything of the body.
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, oversize)).StatusCode);
        }

        using (var host = WebhookHost([gateway, twin], probe))
        using (var client = host.CreateClient())
        {
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, Post(body, headers))).StatusCode);
        }

        Assert.Equal((0L, 0, 0, 0), (await RowsAsync(), probe.Opened, gateway.Verified, twin.Verified));
    }

    [Fact]
    public async Task A_new_event_is_answered_200_only_after_its_row_is_committed_and_the_row_is_the_authenticated_one()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var probe = new InboxProbe { HoldInsert = true };
        using var host = WebhookHost([gateway], probe);
        using var client = host.CreateClient();

        var pending = SendAsync(client, Post(body, headers));
        await probe.InsertReached.Task.WaitAsync(Wait);

        // The write is held in front of the INSERT: the answer cannot exist yet, and an independent context sees no row.
        Assert.False(pending.IsCompleted);
        await using (var other = NewContext())
        {
            Assert.Equal(0, await other.PaymentProviderEvents.AsNoTracking().CountAsync());
        }

        probe.ReleaseInsert.SetResult();
        var response = await pending.WaitAsync(Wait);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertNoStore(response);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        await using var reader = NewContext();
        var row = await reader.PaymentProviderEvents.AsNoTracking().SingleAsync();
        Assert.Equal(("fake-test", "evt_one", "ref_synthetic", HashOf(body), true, TheBha.Domain.Payments.PaymentEventProcessingStatus.Received, FirstAt), (row.Provider, row.ProviderEventId, row.ProviderReference, row.PayloadHash, row.SignatureValid, row.ProcessingStatus, row.ReceivedAtUtc));
        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<PaymentInboxRecoveryWorker>());
        Assert.Equal(0, gateway.Queries);
    }

    [Fact]
    public async Task The_gateway_gets_the_exact_bytes_and_the_headers_case_insensitively_and_the_hash_is_over_those_bytes()
    {
        var shapes = new RequestShapes();
        var variants = new[]
        {
            // Whitespace, a CRLF, an escaped character, a number a parse would rewrite and a key order: re-serialising it would give other bytes.
            Encoding.UTF8.GetBytes("{ \"reference\" : \"ref_raw\",\r\n  \"eventId\":\"evt_raw\", \"text\":\"\\u00e9\\u0041\",  \"n\": 1.0 }  \n"),
            Encoding.UTF8.GetBytes("{\"note\":\"café ☕ \U0001F600\",\"reference\":\"ref_utf8\",\"eventId\":\"evt_utf8\"}")
        };
        foreach (var variant in variants)
        {
            await Factory.ResetDatabaseAsync();
            var gateway = new FakeNotificationGateway();
            using var parsed = JsonDocument.Parse(variant);
            Assert.NotEqual(variant, JsonSerializer.SerializeToUtf8Bytes(parsed.RootElement)); // the sample would be caught by a parse and serialise
            var signature = gateway.SignatureFor(variant)[FakeNotificationGateway.SignatureHeader];
            using var host = WebhookHost([gateway], shapes: shapes);
            using var client = host.CreateClient();

            var response = await SendAsync(client, Post(variant, new Dictionary<string, string> { ["x-fake-signature"] = signature, ["X-Probe"] = "a,b" }));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var (seenBody, seenHeaders) = gateway.LastSeen!.Value;
            Assert.Equal(variant, seenBody);
            Assert.Equal("a,b", seenHeaders["X-Probe"]); // one value that holds a comma is passed as it is
            Assert.Equal(signature, seenHeaders["X-FAKE-SIGNATURE"]); // names do not depend on case
            await using var reader = NewContext();
            Assert.Equal(HashOf(variant), (await reader.PaymentProviderEvents.AsNoTracking().SingleAsync()).PayloadHash);
        }
    }

    /// <summary>A request handed to the server with a body stream and no Content-Length (HttpClient would add one), as a chunked sender gives it.</summary>
    private static async Task<int> SendWithoutLengthAsync(WebApplicationFactory<Program> host, byte[] body, IReadOnlyDictionary<string, string> headers)
    {
        var context = await host.Server.SendAsync(http =>
        {
            http.Request.Method = HttpMethods.Post;
            http.Request.Path = Route;
            http.Request.Body = new MemoryStream(body);
            http.Request.Headers.TransferEncoding = "chunked";
            foreach (var (name, value) in headers)
            {
                http.Request.Headers[name] = value;
            }
        });
        return context.Response.StatusCode;
    }

    [Fact]
    public async Task The_body_cap_is_64_KiB_with_or_without_a_Content_Length_and_an_empty_body_is_400()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var shapes = new RequestShapes();
        using var host = WebhookHost([gateway], shapes: shapes);
        using var client = host.CreateClient();

        byte[] Sized(string eventId, int size)
        {
            var head = Encoding.UTF8.GetBytes($"{{\"eventId\":\"{eventId}\",\"reference\":\"ref_cap\"}}");
            var bytes = new byte[size];
            Array.Fill(bytes, (byte)' '); // trailing white space keeps the JSON valid at any size
            head.CopyTo(bytes, 0);
            return bytes;
        }

        // Exactly the cap is read whole and kept, in both shapes.
        var withLength = Sized("evt_cap_length", Cap);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, Post(withLength, gateway.SignatureFor(withLength)))).StatusCode);
        Assert.Equal(withLength, gateway.LastSeen!.Value.Body);
        var withoutLength = Sized("evt_cap_chunked", Cap);
        Assert.Equal(200, await SendWithoutLengthAsync(host, withoutLength, gateway.SignatureFor(withoutLength)));
        Assert.Equal(withoutLength, gateway.LastSeen!.Value.Body);

        // One byte more is 413 in both, and the gateway is never offered such a body.
        var verified = gateway.Verified;
        var overWithLength = Sized("evt_over_length", Cap + 1);
        var tooLarge = await SendAsync(client, Post(overWithLength, gateway.SignatureFor(overWithLength)));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        AssertNoStore(tooLarge);
        var overWithoutLength = Sized("evt_over_chunked", Cap + 1);
        Assert.Equal(413, await SendWithoutLengthAsync(host, overWithoutLength, gateway.SignatureFor(overWithoutLength)));

        // An empty body is 400 and is never offered either.
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, Post([], gateway.SignatureFor([])))).StatusCode);
        Assert.Equal(400, await SendWithoutLengthAsync(host, [], gateway.SignatureFor([])));
        Assert.Equal((verified, 2L), (gateway.Verified, await RowsAsync()));
        Assert.Equal([true, false, true, false, true, false], shapes.HadContentLength); // the requests sent without a length really had none
    }

    [Fact]
    public async Task A_header_name_sent_twice_is_400_and_the_gateway_is_not_asked()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        using var host = WebhookHost([gateway]);
        using var client = host.CreateClient();

        var twice = Post(body, headers);
        twice.Headers.TryAddWithoutValidation("X-Probe", ["one", "two"]);
        var signatureTwice = Post(body, new Dictionary<string, string>());
        signatureTwice.Headers.TryAddWithoutValidation(FakeNotificationGateway.SignatureHeader, [headers[FakeNotificationGateway.SignatureHeader], headers[FakeNotificationGateway.SignatureHeader]]);

        foreach (var request in new[] { twice, signatureTwice })
        {
            var response = await SendAsync(client, request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            AssertNoStore(response);
        }

        Assert.Equal((0, 0L), (gateway.Verified, await RowsAsync()));
    }

    [Fact]
    public async Task A_notification_that_is_not_authentic_is_one_sanitized_400_writes_nothing_and_opens_no_connection_even_for_a_committed_event_id()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var probe = new InboxProbe();
        using var host = WebhookHost([gateway], probe);
        using var client = host.CreateClient();
        var (body, headers) = gateway.Signed("evt_one");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, Post(body, headers))).StatusCode);
        var committed = await RowsTextAsync();
        var opened = probe.Opened;

        var altered = (byte[])body.Clone();
        altered[^2] ^= 1;
        var (foreignBody, foreignHeaders) = new FakeNotificationGateway().Signed("evt_one"); // the committed id, signed with another key
        var cases = new List<(byte[] Body, IReadOnlyDictionary<string, string> Headers)>
        {
            (altered, headers), // one bit of the committed id's bytes
            (foreignBody, foreignHeaders),
            (body, new Dictionary<string, string>()), // no signature
            gateway.Signed(null), // authentic but no event id
            gateway.Signed("evt_two", null), // authentic but no reference
            gateway.Signed(" evt_two"), // authentic but a padded id
            gateway.Signed("evt_two", "ref_synthetic ") // authentic but a padded reference
        };

        var answers = new List<(int Status, string? Title, string? Detail, string? Code)>();
        foreach (var (caseBody, caseHeaders) in cases)
        {
            var response = await SendAsync(client, Post(caseBody, caseHeaders));
            AssertNoStore(response);
            answers.Add(await ProblemAsync(response));
        }

        Assert.All(answers, answer => Assert.Equal(answers[0], answer));
        Assert.Equal(400, answers[0].Status);
        Assert.Equal((committed, 1L, opened), (await RowsTextAsync(), await RowsAsync(), probe.Opened)); // the committed row is untouched and no request opened a connection
    }

    [Fact]
    public async Task A_replay_in_sequence_is_authenticated_again_and_answered_like_a_new_event_with_one_row_and_the_first_time()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        using var host = WebhookHost([gateway]);
        using var client = host.CreateClient();

        var first = await SendAsync(client, Post(body, headers));
        var written = await RowsTextAsync();
        var verified = gateway.Verified;
        var again = await SendAsync(client, Post(body, headers), FirstAt.AddHours(5));

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (first.StatusCode, again.StatusCode));
        Assert.Equal((string.Empty, string.Empty), (await first.Content.ReadAsStringAsync(), await again.Content.ReadAsStringAsync()));
        Assert.Equal(first.Content.Headers.ContentLength, again.Content.Headers.ContentLength);
        Assert.Equal((verified + 1, written, 1L), (gateway.Verified, await RowsTextAsync(), await RowsAsync()));
    }

    [Fact]
    public async Task Two_requests_for_one_event_race_for_the_unique_index_and_both_are_200_with_one_row()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var probe = new InboxProbe { Participants = 2 };
        using var host = WebhookHost([gateway], probe);
        using var client = host.CreateClient();

        var responses = await Task.WhenAll(SendAsync(client, Post(body, headers)), SendAsync(client, Post(body, headers)));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal((2, 1), (probe.InsertsAttempted, probe.UniqueViolations)); // both INSERTs were in flight at once and PostgreSQL refused exactly one
        Assert.Equal(1L, await RowsAsync());
        Assert.StartsWith($"evt_one|{HashOf(body)}|", await RowsTextAsync());
    }

    [Fact]
    public async Task A_replay_that_differs_in_its_bytes_its_reference_or_both_is_the_same_200_and_leaves_the_first_row_whole_without_telling_the_sender()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var logs = new CapturingLoggerProvider();
        var (body, headers) = gateway.Signed("evt_one");
        var (otherBytes, otherHeaders) = gateway.Signed("evt_one", "ref_synthetic", note: "redelivery");
        using var host = WebhookHost([gateway], logs: logs);
        using var client = host.CreateClient();
        var first = await SendAsync(client, Post(body, headers));
        var original = await RowsTextAsync();

        var hashOnly = await SendAsync(client, Post(otherBytes, otherHeaders), FirstAt.AddHours(1));
        gateway.ReferenceOverride = "ref_other_only";
        var referenceOnly = await SendAsync(client, Post(body, headers), FirstAt.AddHours(2));
        var both = await SendAsync(client, Post(otherBytes, otherHeaders), FirstAt.AddHours(3));
        gateway.ReferenceOverride = null;
        var exact = await SendAsync(client, Post(body, headers), FirstAt.AddHours(4));

        var replies = new[] { first, hashOnly, referenceOnly, both, exact };
        Assert.All(replies, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        var shapes = new List<(string Text, long? Length, string Headers)>();
        foreach (var reply in replies)
        {
            shapes.Add((await reply.Content.ReadAsStringAsync(), reply.Content.Headers.ContentLength, string.Join(';', reply.Headers.Select(h => h.Key + "=" + string.Join(',', h.Value)).Order())));
        }

        Assert.All(shapes, shape => Assert.Equal(shapes[0], shape));
        Assert.Equal((original, 1L), (await RowsTextAsync(), await RowsAsync()));
        var seen = string.Join('\n', shapes.Select(shape => shape.Text + shape.Headers).Concat(logs.Lines));
        foreach (var secret in new[] { HashOf(body), HashOf(otherBytes), "ref_other_only", headers[FakeNotificationGateway.SignatureHeader], otherHeaders[FakeNotificationGateway.SignatureHeader], Encoding.UTF8.GetString(body), "redelivery" })
        {
            Assert.DoesNotContain(secret, seen);
        }
    }

    [Fact]
    public async Task Two_requests_with_one_event_id_and_different_content_at_once_are_both_200_and_keep_one_whole_row()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (bodyA, headersA) = gateway.Signed("evt_one", "ref_a");
        var (bodyB, headersB) = gateway.Signed("evt_one", "ref_b");
        var probe = new InboxProbe { Participants = 2 };
        using var host = WebhookHost([gateway], probe);
        using var client = host.CreateClient();

        var responses = await Task.WhenAll(SendAsync(client, Post(bodyA, headersA)), SendAsync(client, Post(bodyB, headersB)));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal((2, 1L), (probe.InsertsAttempted, await RowsAsync()));
        var row = (await RowsTextAsync()).Split('|');
        Assert.Contains((row[1], row[^1]), new[] { (HashOf(bodyA), "ref_a"), (HashOf(bodyB), "ref_b") }); // hash and reference come from the same request
    }

    [Fact]
    public async Task A_failure_before_the_write_is_a_500_that_leaves_no_row_and_the_senders_retry_is_authenticated_again_and_written()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var logs = new CapturingLoggerProvider();
        var (body, headers) = gateway.Signed("evt_one");
        var probe = new InboxProbe { FailBeforeInsert = true };
        using var host = WebhookHost([gateway], probe, logs);
        using var client = host.CreateClient();

        var failed = await SendAsync(client, Post(body, headers));

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        AssertNoStore(failed);
        var text = await failed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("injected", text);
        Assert.DoesNotContain(HashOf(body), text);
        Assert.Equal(0L, await RowsAsync());

        var verified = gateway.Verified;
        var retry = await SendAsync(client, Post(body, headers));

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal((verified + 1, 1L), (gateway.Verified, await RowsAsync()));
        Assert.DoesNotContain(logs.Lines, line => line.Contains(headers[FakeNotificationGateway.SignatureHeader]) || line.Contains(HashOf(body)));
    }

    [Fact]
    public async Task A_failure_after_the_write_is_a_500_although_the_row_is_committed_and_the_retry_is_a_200_on_that_row()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var probe = new InboxProbe { FailAfterInsert = true };
        using var host = WebhookHost([gateway], probe);
        using var client = host.CreateClient();

        var failed = await SendAsync(client, Post(body, headers));

        // The sender saw an error, and a context of its own finds the committed row: the answer was lost after the commit.
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        await using (var reader = NewContext())
        {
            Assert.Equal(HashOf(body), (await reader.PaymentProviderEvents.AsNoTracking().SingleAsync()).PayloadHash);
        }

        var committed = await RowsTextAsync();
        var retry = await SendAsync(client, Post(body, headers), FirstAt.AddHours(2));

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal((committed, 1L), (await RowsTextAsync(), await RowsAsync()));
    }

    [Fact]
    public async Task A_replay_is_not_answered_200_while_the_committed_row_cannot_be_read_back()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var probe = new InboxProbe();
        using var host = WebhookHost([gateway], probe);
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, Post(body, headers))).StatusCode);

        probe.FailReadBack = true;
        var unconfirmed = await SendAsync(client, Post(body, headers));

        Assert.Equal(HttpStatusCode.InternalServerError, unconfirmed.StatusCode);
        Assert.Equal(1, probe.UniqueViolations);
        probe.FailReadBack = false;
        var retry = await SendAsync(client, Post(body, headers));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(1L, await RowsAsync());
    }

    [Fact]
    public async Task The_route_grants_no_cors_and_needs_no_antiforgery_token_or_session()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        using var host = WebhookHost([gateway]);
        using var client = host.CreateClient();

        var withOrigin = Post(body, headers);
        withOrigin.Headers.TryAddWithoutValidation("Origin", CustomerOrigin);
        var response = await SendAsync(client, withOrigin);
        var preflight = new HttpRequestMessage(HttpMethod.Options, Route);
        preflight.Headers.TryAddWithoutValidation("Origin", CustomerOrigin);
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
        var preflightResponse = await client.SendAsync(preflight);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // no X-CSRF-TOKEN, no cookie
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(preflightResponse.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(preflightResponse.Headers.Contains("Access-Control-Allow-Methods"));
    }

    /// <summary>Records, for each request that reaches the webhook route, whether it carried a Content-Length (a start-up filter, so it sees the request before the app does).</summary>
    private sealed class RequestShapes : IStartupFilter
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<bool> _seen = new();

        public bool[] HadContentLength => [.. _seen];

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                if (context.Request.Path.StartsWithSegments("/api/v1/payments/webhooks"))
                {
                    _seen.Enqueue(context.Request.ContentLength.HasValue);
                }

                await continuation();
            });
            next(app);
        };
    }

    private sealed class ConnectionCounter : DbConnectionInterceptor
    {
        private int _opened;

        public int Opened => Volatile.Read(ref _opened);

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Interlocked.Increment(ref _opened);
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _opened);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>One interceptor for a whole host: counts connections, and holds, races or fails the inbox INSERT (or the read-back of its row) as a test asks.</summary>
    private sealed class InboxProbe : DbCommandInterceptor
    {
        private const string InboxInsert = "INSERT INTO \"PaymentProviderEvents\"";
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempted;
        private int _uniqueViolations;
        private int _failBefore;
        private int _failAfter;

        public bool HoldInsert { get; init; }

        public int Participants { get; init; }

        public bool FailBeforeInsert { init => _failBefore = value ? 1 : 0; }

        public bool FailAfterInsert { init => _failAfter = value ? 1 : 0; }

        public volatile bool FailReadBack;

        public TaskCompletionSource InsertReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseInsert { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int InsertsAttempted => Volatile.Read(ref _attempted);

        public ConnectionCounter Connections { get; } = new();

        public int Opened => Connections.Opened;

        public int UniqueViolations => Volatile.Read(ref _uniqueViolations);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith(InboxInsert, StringComparison.Ordinal))
            {
                var reached = Interlocked.Increment(ref _attempted);
                if (Participants > 0)
                {
                    if (reached == Participants)
                    {
                        _all.TrySetResult();
                    }

                    await _all.Task.WaitAsync(Wait, cancellationToken);
                }

                if (HoldInsert)
                {
                    InsertReached.TrySetResult();
                    await ReleaseInsert.Task.WaitAsync(Wait, cancellationToken);
                }

                if (Interlocked.Exchange(ref _failBefore, 0) == 1)
                {
                    throw new InvalidOperationException("injected: the write failed before it ran");
                }
            }
            else if (FailReadBack && command.CommandText.Contains("\"PaymentProviderEvents\"", StringComparison.Ordinal) && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("injected: the read-back failed");
            }

            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) =>
            command.CommandText.StartsWith(InboxInsert, StringComparison.Ordinal) && Interlocked.Exchange(ref _failAfter, 0) == 1
                ? throw new InvalidOperationException("injected: the answer was lost after the write")
                : ValueTask.FromResult(result);

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                Interlocked.Increment(ref _uniqueViolations);
            }

            return Task.CompletedTask;
        }
    }
}
