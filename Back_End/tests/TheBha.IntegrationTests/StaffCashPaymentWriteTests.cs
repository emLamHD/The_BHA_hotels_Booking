using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Api;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR13B: <c>POST …/reservations/{id}/folio/cash-payments</c>, a Manager's record of cash received at the desk (a partial of <see cref="ReservationCheckInTests"/>: its rig, logins, fingerprint and
/// Staff cancellation). Real PostgreSQL, real HTTP. Races are made deterministic: a request is held by an interceptor INSIDE its transaction (after its locks), the second is started, the test waits until PostgreSQL reports an
/// advisory-lock wait, and only then releases the first. The balance is read back through the PR13A route.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private static readonly string[] ReceiptFields = ["amount", "currencyCode", "paymentEntryId", "recordedAtUtc", "reservationId"];
    private const string CashBody = """{"amount":"100000"}""";

    private static string CashUrl(Guid property, Guid reservation) => $"/api/admin/v1/properties/{property}/reservations/{reservation}/folio/cash-payments";

    private (WebApplicationFactory<Program> Host, HttpClient Client) CashHost(
        AdminCalendarAccessMode mode = AdminCalendarAccessMode.Staff, Guid[]? read = null, Guid[]? write = null, Action<IServiceCollection>? services = null, params DelegatingHandler[] handlers)
    {
        var settings = new List<(string Key, string Value)> { (AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000") };
        settings.AddRange((read ?? [PropertyId]).Select((id, index) => ($"Booking:Folio:PropertyIds:{index}", id.ToString())));
        settings.AddRange((write ?? [PropertyId]).Select((id, index) => ($"Booking:Folio:CashPaymentPropertyIds:{index}", id.ToString())));
        var host = Host(false, builder => { SpyOnHints(builder); if (services is not null) builder.ConfigureServices(services); }, [.. settings]);
        return (host, host.CreateDefaultClient(new Uri("https://localhost"), handlers));
    }

    private static HttpRequestMessage CashReq(Guid property, Guid reservation, string? cookie, string? key, string? body = CashBody, Action<HttpRequestMessage>? tweak = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, CashUrl(property, reservation))
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body ?? string.Empty))
        };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        request.Headers.TryAddWithoutValidation("Origin", AdminOrigin);
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        tweak?.Invoke(request);
        return request;
    }

    private static Task<HttpResponseMessage> PayAsync(HttpClient client, string? cookie, Guid reservation, string amount, Guid? key = null, Guid? property = null) =>
        client.SendAsync(CashReq(property ?? PropertyId, reservation, cookie, (key ?? Guid.NewGuid()).ToString(), $$"""{"amount":"{{amount}}"}"""));

    private Task<long> PaymentsAsync(Guid reservation) => ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "ReservationId" = '{reservation}' AND "Kind" = 'Payment'""");

    private static string Without(string fingerprint, string table) => string.Join(", ", fingerprint.Split(", ").Where(part => !part.StartsWith($"{table}=", StringComparison.Ordinal)));

    private static async Task AssertBalanceAsync(HttpClient client, string cookie, Guid reservation, string receivable, string collected, string due) =>
        Assert.Equal((receivable, collected, due), Amounts(await BalanceOkAsync(client, cookie, reservation))!);

    private async Task WaitForAdvisoryWaiterAsync()
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted""") == 0)
        {
            await Task.Delay(20, timeout.Token); // a poll with a deadline, not evidence: the evidence is the lock wait PostgreSQL reports
        }
    }

    private Action<IServiceCollection> WithInterceptor(IInterceptor interceptor) => services => services.AddScoped(_ => new TheBhaDbContext(
        new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(interceptor).Options));

    /// <summary>Holds, once and only after it is armed, the first INSERT into the folio of a request that is inside its transaction: it then holds the transition lock and the folio lock and has not written.</summary>
    private sealed class FolioInsertGate : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _armed;
        private int _tripped;

        public Task Reached => _reached.Task;
        public void Arm() => _armed = true;
        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await HoldAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await HoldAsync(command, cancellationToken);
            return result;
        }

        private async Task HoldAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (_armed && command.CommandText.Contains("INSERT INTO \"FolioEntries\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _tripped, 1) == 0)
            {
                _reached.TrySetResult();
                await _released.Task.WaitAsync(Limit, cancellationToken);
            }
        }
    }

    /// <summary>Fails, once and only after it is armed, the COMMIT of the next transaction: the request has appended its entry by then, so the rollback is the whole proof that nothing stays.</summary>
    private sealed class CashCommitFailure : DbTransactionInterceptor
    {
        private volatile bool _armed;
        public void Arm() => _armed = true;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (_armed)
            {
                _armed = false;
                throw new InvalidOperationException("The COMMIT failed (test).");
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class LoseResponse : DelegatingHandler
    {
        public bool Lose { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            return Lose ? throw new HttpRequestException("The response was lost (test).") : response;
        }
    }

    // ---- who may record, on the Staff write boundary -----------------------------------------------------------------------------

    [Fact]
    public async Task Only_a_Manager_of_this_property_records_cash_on_the_Staff_write_boundary_and_every_refusal_writes_nothing()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "cp-auth");
        await WebsiteAccessAsync(rig, Outsider); // a global right alone is never a Property right
        await Cli(rig.Host, "--email", "other-manager@example.com", "--property-id", rig.OtherPropertyId.ToString(), "--role", StaffRole.Manager);
        await Cli(rig.Host, "--email", "gone@example.com", "--property-id", PropertyId.ToString(), "--role", StaffRole.Manager);
        var (host, client) = CashHost(read: [PropertyId, rig.OtherPropertyId], write: [PropertyId, rig.OtherPropertyId]);
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var desk = await LoginOnAsync(client, Desk);
        var outsider = await LoginOnAsync(client, Outsider);
        var otherManager = await LoginOnAsync(client, "other-manager@example.com");
        var gone = await LoginOnAsync(client, "gone@example.com");
        using var customer = Https(host);
        await CreateCustomerAsync(host, customer, "cp-customer@example.com");
        using var output = new StringWriter();
        Assert.Equal(0, await StaffBootstrapCommand.RunAsync(["--staff-disable", "--email", "gone@example.com"], rig.Host.Services, output, () => StaffPassword, CancellationToken.None));
        var before = await WrittenStateAsync();
        _hints.Clear();
        var key = Guid.NewGuid().ToString();

        Task<HttpResponseMessage> Send(string? cookie, Guid? property = null, Action<HttpRequestMessage>? tweak = null) => client.SendAsync(CashReq(property ?? PropertyId, id, cookie, key, CashBody, tweak));

        await AssertClosedAsync(await Send(null), HttpStatusCode.Unauthorized);
        await AssertClosedAsync(await Send(".TheBha.Staff=garbage"), HttpStatusCode.Unauthorized);
        await AssertClosedAsync(await customer.SendAsync(CashReq(PropertyId, id, null, key)), HttpStatusCode.Unauthorized); // a signed-in Customer is never a Staff session
        await AssertClosedAsync(await Send(gone), HttpStatusCode.Unauthorized); // disabled after sign-in
        await AssertClosedAsync(await Send(desk), HttpStatusCode.Forbidden); // FrontDesk at this very Property
        await AssertClosedAsync(await Send(outsider), HttpStatusCode.Forbidden); // a global right and a membership elsewhere
        await AssertClosedAsync(await Send(otherManager), HttpStatusCode.Forbidden); // a Manager of another Property
        await AssertClosedAsync(await Send(manager, rig.OtherPropertyId), HttpStatusCode.Forbidden); // this Manager has no membership at the other one
        await AssertClosedAsync(await Send(manager, Guid.NewGuid()), HttpStatusCode.Forbidden); // never a 404 that tells which ids exist
        await AssertClosedAsync(await Send(manager, tweak: request => request.Headers.Remove("Origin")), HttpStatusCode.Forbidden);
        await AssertClosedAsync(await Send(manager, tweak: request => { request.Headers.Remove("Origin"); request.Headers.TryAddWithoutValidation("Origin", "https://evil.example"); }), HttpStatusCode.Forbidden);
        await AssertClosedAsync(await Send(manager, tweak: request => request.Content!.Headers.ContentType = new("text/plain")), HttpStatusCode.UnsupportedMediaType);

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(0, await PaymentsAsync(id));
        Assert.Empty(_hints);

        var created = await Send(manager);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("no-store", Assert.Single(created.Headers.GetValues("Cache-Control")));
    }

    [Fact]
    public async Task The_route_is_closed_alike_in_LocalGate_outside_either_gate_for_an_inactive_property_and_for_a_reservation_out_of_scope_and_never_answers_400()
    {
        using var rig = await StartAsync();
        var (direct, _) = await BookAsync(rig, "cp-scope");
        var hold = await HoldReservationAsync(rig, "cp-hold");
        await PostFolioAsync(rig, hold, FolioEntryKind.RoomCharge, 1_500_000m, "charge:initial"); // a Hold-sourced reservation with a ledger stays closed here
        var usd = await LedgerlessDirectAsync("BHA-CP-USD", "USD");
        await Cli(rig.Host, "--email", "other-manager@example.com", "--property-id", rig.OtherPropertyId.ToString(), "--role", StaffRole.Manager);
        var before = await WrittenStateAsync();
        _hints.Clear();

        async Task Closed(HttpClient client, string? cookie, Guid reservation, Guid? property = null)
        {
            await AssertClosedAsync(await client.SendAsync(CashReq(property ?? PropertyId, reservation, cookie, Guid.NewGuid().ToString())), HttpStatusCode.NotFound);
            await AssertClosedAsync(await client.SendAsync(CashReq(property ?? PropertyId, reservation, cookie, "not-a-uuid", "not json")), HttpStatusCode.NotFound); // a closed route is never a 400
        }

        var (local, localClient) = CashHost(AdminCalendarAccessMode.LocalGate);
        using var _ = local;
        using var __ = localClient;
        await Closed(localClient, null, direct);

        foreach (var (read, write) in new (Guid[], Guid[])[] { ([], []), ([PropertyId], []), ([], [PropertyId]), ([rig.OtherPropertyId], [rig.OtherPropertyId]), ([PropertyId], [rig.OtherPropertyId]) })
        {
            var (gated, gatedClient) = CashHost(read: read, write: write);
            using var ___ = gated;
            using var ____ = gatedClient;
            await Closed(gatedClient, await LoginOnAsync(gatedClient, Manager), direct);
            // The permission filter is first: with both gates closed, no session is still 401 and FrontDesk still 403, never the gate's 404.
            await AssertClosedAsync(await gatedClient.SendAsync(CashReq(PropertyId, direct, null, Guid.NewGuid().ToString())), HttpStatusCode.Unauthorized);
            await AssertClosedAsync(await gatedClient.SendAsync(CashReq(PropertyId, direct, await LoginOnAsync(gatedClient, Desk), Guid.NewGuid().ToString())), HttpStatusCode.Forbidden);
        }

        var (host, client) = CashHost(read: [PropertyId, rig.OtherPropertyId], write: [PropertyId, rig.OtherPropertyId]);
        using var _____ = host;
        using var ______ = client;
        var manager = await LoginOnAsync(client, Manager);
        foreach (var closed in new[] { hold, usd, Guid.NewGuid() }) // Hold-sourced, not VND, no such reservation
        {
            await Closed(client, manager, closed);
        }

        await Closed(client, await LoginOnAsync(client, "other-manager@example.com"), direct, rig.OtherPropertyId); // this reservation is not in that Property: nothing crosses over

        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        try
        {
            await Closed(client, manager, direct);
        }
        finally
        {
            await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}'""");
        }

        Assert.Equal(Without(before, "StaffAccounts"), Without(await WrittenStateAsync(), "StaffAccounts")); // a sign-in writes the Staff row; nothing else moved, the folio included
        Assert.Empty(_hints);
        Assert.Equal(HttpStatusCode.Created, (await PayAsync(client, manager, direct, "100000")).StatusCode); // and it opens for the right Property and scope
    }

    [Fact]
    public async Task A_wrong_header_or_body_is_a_400_after_the_gates_and_writes_nothing()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "cp-400");
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var before = await WrittenStateAsync();
        _hints.Clear();
        var good = Guid.NewGuid().ToString();

        foreach (var key in new[] { null, "", "not-a-uuid", Guid.Empty.ToString(), $"{{{good}}}", good.Replace("-", string.Empty) })
        {
            await Bad(key, CashBody);
        }

        await Bad(good, CashBody, request => request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString())); // two headers
        foreach (var body in new[]
        {
            "{}", """{"amount":100000}""", """{"amount":null}""", """{"amount":""}""", """{"amount":"0"}""", """{"amount":"-5"}""", """{"amount":"+5"}""", """{"amount":"1.5"}""", """{"amount":"1,500"}""",
            """{"amount":" 5"}""", """{"amount":"5 "}""", """{"amount":"5\n"}""", """{"amount":"007"}""", """{"amount":"1e3"}""", """{"amount":"５００"}""", """{"amount":"9223372036854775808"}""",
            """{"amount":"500","currencyCode":"VND"}""", """{"amount":"500","actor":"x"}""", """{"amount":"500","reason":"x"}""", "[]", "null", "\"500\"", string.Empty
        })
        {
            await Bad(good, body);
        }

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(0, await PaymentsAsync(id));
        Assert.Empty(_hints);

        // The largest valid amount passes the contract: it is a 409 (more than is due), not a 400.
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, id, "9223372036854775807")).StatusCode);

        async Task Bad(string? key, string body, Action<HttpRequestMessage>? tweak = null)
        {
            var response = await client.SendAsync(CashReq(PropertyId, id, manager, key, body, tweak));
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"key={key} body={body}: {(int)response.StatusCode}");
            Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        }
    }

    private static readonly string[] Leaks = ["TheBha", "System.", "Path:", "LineNumber", "BytePosition", "could not be", "actor", "currencyCode", "007", "9223372036854775808"];

    /// <summary>What a 400 body must never say: parser, binder or CLR text, or anything the caller sent.</summary>
    private static string[] FindLeaks(string problemJson)
    {
        // Parsed, not string-matched: only the top-level traceId (runtime-generated) leaves the scan; every other member, "errors" and extensions included, is scanned as sent.
        var problem = JsonNode.Parse(problemJson)!.AsObject();
        problem.Remove("traceId");
        var scanned = problem.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return [.. Leaks.Where(scanned.Contains)];
    }

    private const string FixedMessage = "Send exactly one Idempotency-Key header with a canonical UUID and a JSON body {\"amount\":\"<whole dong as decimal digits>\"} with no other member.";

    /// <summary>A traceId is generated by the runtime (hex), so "007" can appear in it by chance; that is not a reflection of anything the caller sent. It is the only value the scan skips.</summary>
    [Fact]
    public void The_leak_scan_skips_only_the_generated_traceId_and_still_finds_reflected_text_anywhere_else()
    {
        static string Body(string traceId = "00-4bf92f3577b34da6a3ce929d0e0e4736-0ef14694007a9711-00", string message = FixedMessage, string extra = "") =>
            "{\"title\":\"One or more validation errors occurred.\",\"status\":400,\"errors\":{\"request\":[\"" + message.Replace("\"", "\\\"") + "\"]},\"traceId\":\"" + traceId + "\"" + extra + "}";

        // the same body that failed CI: the only "007" is inside the generated traceId
        Assert.Empty(FindLeaks(Body()));
        Assert.Empty(FindLeaks(Body(traceId: "007")));

        // reflected text is still found: in the error, in another top-level member, in a nested traceId, and for the other words too
        Assert.Equal(["007"], FindLeaks(Body(message: FixedMessage + " 007")));
        Assert.Equal(["007"], FindLeaks(Body(extra: ",\"detail\":\"amount 007\"")));
        Assert.Equal(["007"], FindLeaks(Body(extra: ",\"extensions\":{\"traceId\":\"007\"}")));
        Assert.Equal(["007"], FindLeaks("{\"errors\":{\"traceId\":[\"007\"],\"request\":[\"x\"]},\"traceId\":\"abc\"}"));
        Assert.Equal(["System."], FindLeaks(Body(traceId: "System.x", extra: ",\"detail\":\"System.FormatException\"")));
        Assert.Equal(["actor"], FindLeaks(Body(extra: ",\"actor\":\"x\"")));
    }

    [Fact]
    public async Task Every_400_is_one_fixed_public_message_never_parser_binder_or_CLR_text_and_writes_nothing()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "cp-400-text");
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var before = await WrittenStateAsync();
        _hints.Clear();
        var good = Guid.NewGuid().ToString();

        foreach (var (key, body) in new (string?, string)[]
        {
            (good, "{\"amount\":\"100000\""), (good, "not json"), (good, """{"amount":100000}"""), (good, """{"amount":"500","actor":"x"}"""), (good, """{"amount":"500","currencyCode":"VND"}"""),
            (good, "[]"), (good, "null"), (good, string.Empty), (good, """{"amount":"007"}"""), (good, """{"amount":"9223372036854775808"}"""), (null, CashBody), ("not-a-uuid", CashBody)
        })
        {
            var response = await client.SendAsync(CashReq(PropertyId, id, manager, key, body));
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"key={key} body={body}: {(int)response.StatusCode}");
            Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var problem = JsonDocument.Parse(text).RootElement;
            Assert.Equal(400, problem.GetProperty("status").GetInt32());
            var errors = Assert.Single(problem.GetProperty("errors").EnumerateObject()); // one fixed message, whatever was wrong
            Assert.Equal("request", errors.Name);
            Assert.Equal([TheBha.Api.Controllers.AdminReservationFolioPaymentController.InvalidRequestMessage], errors.Value.EnumerateArray().Select(value => value.GetString()).ToArray());
            Assert.Empty(FindLeaks(text));
        }

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(0, await PaymentsAsync(id));
        Assert.Empty(_hints);
    }

    [Fact]
    public async Task A_repeated_amount_member_is_a_400_whatever_its_value_escape_or_case_and_a_single_one_still_records()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "cp-dup");
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var before = await WrittenStateAsync();
        _hints.Clear();
        var wrong = new List<string>();

        // The first body is the one that mattered: two different amounts, both valid and both within the 1,500,000 due.
        foreach (var body in new[]
        {
            """{"amount":"100000","amount":"900000"}""", """{"amount":"100000","amount":"100000"}""", """{"amount":"100000","a\u006dount":"900000"}""", """{"\u0061mount":"100000","amount":"900000"}""",
            """{"amount":"100000","Amount":"900000"}""", """{"AMOUNT":"100000","amount":"900000"}""", """{"amount":null,"amount":"100000"}""", """{"amount":"100000","amount":null}""",
            """{"amount":"100000","amount":900000}""", """{"amount":"100000","amount":"900000","amount":"700000"}"""
        })
        {
            var response = await client.SendAsync(CashReq(PropertyId, id, manager, Guid.NewGuid().ToString(), body));
            var text = await response.Content.ReadAsStringAsync();
            var errors = JsonDocument.Parse(text).RootElement.TryGetProperty("errors", out var found) ? found.EnumerateObject().ToArray() : [];
            var fixedMessage = errors.Length == 1 && errors[0].Name == "request" &&
                               errors[0].Value.EnumerateArray().Select(value => value.GetString()).SequenceEqual([TheBha.Api.Controllers.AdminReservationFolioPaymentController.InvalidRequestMessage]);
            var clean = !new[] { "100000", "900000", "700000", "TheBha", "System.", "Path:", "LineNumber" }.Any(text.Contains);
            if (response.StatusCode != HttpStatusCode.BadRequest || response.Content.Headers.ContentType?.MediaType != "application/problem+json" ||
                !response.Headers.GetValues("Cache-Control").SequenceEqual(["no-store"]) || !fixedMessage || !clean)
            {
                wrong.Add($"{(int)response.StatusCode} <= {body} :: {text.Replace('\n', ' ')}");
            }
        }

        Assert.Empty(wrong);
        Assert.Equal(before, await WrittenStateAsync()); // no entry, and nothing else
        Assert.Equal(0, await PaymentsAsync(id));
        Assert.Empty(_hints);

        // One amount member is still fine, however the name is spelled.
        foreach (var (body, amount) in new[] { ("""{"amount":"100000"}""", "100000"), ("""{"Amount":"110000"}""", "110000"), ("""{"a\u006dount":"120000"}""", "120000") })
        {
            var created = await client.SendAsync(CashReq(PropertyId, id, manager, Guid.NewGuid().ToString(), body));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal(amount, (await JsonAsync(created)).GetProperty("amount").GetString());
        }

        Assert.Equal(3, await PaymentsAsync(id));
    }

    // ---- what it writes -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_cash_payment_appends_one_Payment_with_the_session_actor_and_the_ledger_decides_what_is_due()
    {
        using var rig = await StartAsync();
        var managerId = await StaffIdAsync(Manager);
        var (id, _) = await BookAsync(rig, "cp-ledger");
        var charge = await ChargeIdAsync(id);
        await ExecuteAsync($"""UPDATE "Reservations" SET "TotalAmount" = 9999999 WHERE "Id" = '{id}'"""); // the price snapshot says something else: it must not matter
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        Factory.Clock.UtcNow = FixedUtc.AddTicks(1234567); // sub-microsecond on purpose: the stored time is microseconds, and the answer must be what is stored
        var before = await WrittenStateAsync();
        _hints.Clear();
        var key = Guid.NewGuid();

        var response = await PayAsync(client, manager, id, "400000", key);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        var receipt = await JsonAsync(response);
        Assert.Equal(ReceiptFields, receipt.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray()); // the allowlist: no balance, key or actor
        Assert.Equal(("400000", "VND", id), (receipt.GetProperty("amount").GetString(), receipt.GetProperty("currencyCode").GetString(), receipt.GetProperty("reservationId").GetGuid()));
        var entry = receipt.GetProperty("paymentEntryId").GetGuid();
        var stored = await ScalarAsync<DateTimeOffset>($"""SELECT "RecordedAtUtc" AS "Value" FROM "FolioEntries" WHERE "Id" = '{entry}'""");
        Assert.Equal(stored, receipt.GetProperty("recordedAtUtc").GetDateTimeOffset());
        Assert.Equal(Factory.Clock.UtcNow.UtcTicks - Factory.Clock.UtcNow.UtcTicks % 10, stored.UtcTicks); // the clock cut to the stored precision
        Assert.Equal(
            ("Payment", 400000L, "VND", "Staff", managerId, $"staff:cash:{key:D}", null, null, stored),
            (await ScalarAsync<string>($"""SELECT "Kind" AS "Value" FROM "FolioEntries" WHERE "Id" = '{entry}'"""), await ScalarAsync<long>($"""SELECT "Amount" AS "Value" FROM "FolioEntries" WHERE "Id" = '{entry}'"""),
                await ScalarAsync<string>($"""SELECT "CurrencyCode" AS "Value" FROM "FolioEntries" WHERE "Id" = '{entry}'"""), await ScalarAsync<string>($"""SELECT "ActorKind" AS "Value" FROM "FolioEntries" WHERE "Id" = '{entry}'"""),
                await ScalarAsync<Guid>($"""SELECT "ActorStaffId" AS "Value" FROM "FolioEntries" WHERE "Id" = '{entry}'"""), await ScalarAsync<string>($"""SELECT "PostingKey" AS "Value" FROM "FolioEntries" WHERE "Id" = '{entry}'"""),
                (string?)null, (string?)null, await ScalarAsync<DateTimeOffset>($"""SELECT "OccurredAtUtc" AS "Value" FROM "FolioEntries" WHERE "Id" = '{entry}'""")));
        Assert.Equal(1, await PaymentsAsync(id));
        Assert.Equal(Without(before, "FolioEntries"), Without(await WrittenStateAsync(), "FolioEntries")); // no booking, night, assignment, activity or event moved: only the folio
        Assert.Empty(_hints);
        await AssertBalanceAsync(client, manager, id, "1500000", "400000", "1100000"); // the PR13A read shows the entry

        // The ledger decides what is due: a waived night lowers it, and the booking's own price never matters.
        await PostFolioAsync(rig, id, FolioEntryKind.RoomChargeReversal, 200_000m, "reversal:1", reference: charge, reason: "one night waived");
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, id, "900001")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PayAsync(client, manager, id, "900000")).StatusCode); // paid in full: exactly what is due
        await AssertBalanceAsync(client, manager, id, "1300000", "1300000", "0");
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, id, "1")).StatusCode); // nothing is due any more
        Assert.Equal(2, await PaymentsAsync(id));
    }

    [Fact]
    public async Task A_payment_is_refused_for_a_cancelled_or_no_show_booking_a_folio_without_charge_and_a_zero_or_negative_balance_and_still_works_after_check_in()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var (noShow, _) = await BookAsync(rig, "cp-noshow");
        var (cancelled, _) = await BookAsync(rig, "cp-cancelled");
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var rigManager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await StaffCancelAsync(rig.Staff, cancelled, await VersionAsync(rig, cancelled, rigManager), rigManager)).StatusCode);
        var (checkedIn, _) = await BookAsync(rig, "cp-in"); // the cancelled booking freed its room
        var ledgerless = await LedgerlessDirectAsync("BHA-CP-NOCHARGE", "VND");

        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, cancelled, "100000")).StatusCode); // something is due, but the booking is cancelled
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, ledgerless, "100000")).StatusCode); // no RoomCharge: nothing is known to be due
        Assert.Equal("NotRecorded", (await BalanceOkAsync(client, manager, ledgerless)).GetProperty("ledgerState").GetString());

        Factory.Clock.UtcNow = Local(CheckIn, "14:00"); // sessions last 8 hours: sign in again at the new time
        manager = await LoginOnAsync(client, Manager);
        rigManager = await Login(rig, Manager);
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PayAsync(client, manager, checkedIn, "500000")).StatusCode); // a checked-in booking is still Confirmed
        Assert.Equal(HttpStatusCode.Created, (await PayAsync(client, manager, checkedIn, "1000000")).StatusCode); // exactly what remains
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, checkedIn, "1")).StatusCode); // zero due
        await PostFolioAsync(rig, checkedIn, FolioEntryKind.Payment, 100_000m, "payment:extra"); // an overpayment: the balance is negative
        await AssertBalanceAsync(client, manager, checkedIn, "1500000", "1600000", "-100000");
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, checkedIn, "1")).StatusCode);

        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        manager = await LoginOnAsync(client, Manager);
        rigManager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, noShow, await VersionAsync(rig, noShow, rigManager), rigManager)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, noShow, "100000")).StatusCode); // a no-show is ended: the balance alone would allow it

        Assert.Equal((0L, 0L, 0L, 3L), (await PaymentsAsync(noShow), await PaymentsAsync(cancelled), await PaymentsAsync(ledgerless), await PaymentsAsync(checkedIn)));
    }

    [Fact]
    public async Task An_amount_above_what_a_JavaScript_number_holds_is_recorded_and_answered_exactly()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "cp-big");
        await PostFolioAsync(rig, id, FolioEntryKind.RoomCharge, 9_007_199_253_240_993m, "charge:extra"); // 1,500,000 + this = 9,007,199,254,740,993, above 2^53
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);

        var response = await PayAsync(client, manager, id, "9007199254740993");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("9007199254740993", (await JsonAsync(response)).GetProperty("amount").GetString());
        await AssertBalanceAsync(client, manager, id, "9007199254740993", "9007199254740993", "0");
    }

    // ---- replay -----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_same_key_staff_and_amount_replays_the_original_receipt_after_the_balance_is_gone_or_the_booking_is_cancelled_and_any_other_use_of_the_key_is_a_409()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        await Cli(rig.Host, "--email", "manager-two@example.com", "--property-id", PropertyId.ToString(), "--role", StaffRole.Manager);
        var (id, _) = await BookAsync(rig, "cp-replay");
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var managerTwo = await LoginOnAsync(client, "manager-two@example.com");
        var key = Guid.NewGuid();
        var first = await PayAsync(client, manager, id, "500000", key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstText = await first.Content.ReadAsStringAsync();
        Factory.Clock.UtcNow = FixedUtc.AddHours(1);
        var before = await WrittenStateAsync();
        _hints.Clear();

        async Task AssertReplayAsync(Guid replayKey, string text, string? spelling = null)
        {
            var again = await client.SendAsync(CashReq(PropertyId, id, manager, spelling ?? replayKey.ToString(), """{"amount":"500000"}"""));
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            Assert.Equal("no-store", Assert.Single(again.Headers.GetValues("Cache-Control")));
            Assert.Equal(text, await again.Content.ReadAsStringAsync()); // the original receipt, the original time
        }

        await AssertReplayAsync(key, firstText);
        await AssertReplayAsync(key, firstText, key.ToString().ToUpperInvariant()); // the same UUID, spelled differently
        Assert.Equal(before, await WrittenStateAsync()); // a replay writes nothing
        Assert.Empty(_hints);

        var other = await PayAsync(client, manager, id, "500001", key); // the same key for another amount: never the old receipt
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.DoesNotContain(JsonDocument.Parse(firstText).RootElement.GetProperty("paymentEntryId").GetString()!, await other.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, managerTwo, id, "500000", key)).StatusCode); // another Staff member
        Assert.Equal(before, await WrittenStateAsync());

        var rest = Guid.NewGuid();
        var second = await PayAsync(client, manager, id, "1000000", rest); // the whole balance is gone now
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var secondText = await second.Content.ReadAsStringAsync();
        await AssertReplayAsync(key, firstText);
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, id, "1")).StatusCode);

        var rigManager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await StaffCancelAsync(rig.Staff, id, await VersionAsync(rig, id, rigManager), rigManager)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, manager, id, "1")).StatusCode); // the cancelled booking takes no new payment...
        await AssertReplayAsync(key, firstText); // ...but a retry still gets its receipt
        var again2 = await client.SendAsync(CashReq(PropertyId, id, manager, rest.ToString(), """{"amount":"1000000"}"""));
        Assert.Equal((HttpStatusCode.OK, secondText), (again2.StatusCode, await again2.Content.ReadAsStringAsync()));
        Assert.Equal(2, await PaymentsAsync(id));
    }

    // ---- locks -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_requests_with_the_same_key_make_one_entry_and_two_keys_contending_for_the_balance_record_only_what_fits()
    {
        var gate = new FolioInsertGate();
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "cp-race");
        var (host, client) = CashHost(services: WithInterceptor(gate));
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);

        // The same key twice: the first holds both locks and has not appended; the second is waiting for the transition lock.
        var key = Guid.NewGuid();
        gate.Arm();
        var first = PayAsync(client, manager, id, "700000", key);
        await gate.Reached.WaitAsync(Limit);
        var second = PayAsync(client, manager, id, "700000", key);
        try
        {
            await WaitForAdvisoryWaiterAsync();
        }
        finally
        {
            gate.Release();
        }

        var results = await Task.WhenAll(first, second).WaitAsync(Limit);
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.OK], results.Select(response => response.StatusCode).ToArray());
        Assert.Equal(await results[0].Content.ReadAsStringAsync(), await results[1].Content.ReadAsStringAsync());
        Assert.Equal(1, await PaymentsAsync(id));

        // Two different keys for 700,000 each when 800,000 is due: one fits, one is refused.
        var gate2 = new FolioInsertGate();
        var (host2, client2) = CashHost(services: WithInterceptor(gate2));
        using var ___ = host2;
        using var ____ = client2;
        var manager2 = await LoginOnAsync(client2, Manager);
        gate2.Arm();
        var a = PayAsync(client2, manager2, id, "700000");
        await gate2.Reached.WaitAsync(Limit);
        var b = PayAsync(client2, manager2, id, "700000");
        try
        {
            await WaitForAdvisoryWaiterAsync();
        }
        finally
        {
            gate2.Release();
        }

        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], (await Task.WhenAll(a, b).WaitAsync(Limit)).Select(response => response.StatusCode).ToArray());
        Assert.Equal(2, await PaymentsAsync(id));
        await AssertBalanceAsync(client2, manager2, id, "1500000", "1400000", "100000");
    }

    [Fact]
    public async Task A_cancellation_in_progress_blocks_a_new_payment_and_a_payment_in_progress_keeps_its_entry_through_the_cancellation()
    {
        var zoneGate = new TimeZoneLookupGate();
        var insertGate = new FolioInsertGate();
        using var rig = await StartAsync(cancellationPilot: true, services: WithInterceptor(zoneGate));
        var (cancelFirst, _) = await BookAsync(rig, "cp-cancel-1");
        var (payFirst, _) = await BookAsync(rig, "cp-cancel-2");
        var (host, client) = CashHost(services: WithInterceptor(insertGate));
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var rigManager = await Login(rig, Manager);
        var cancelFirstVersion = await VersionAsync(rig, cancelFirst, rigManager);
        var payFirstVersion = await VersionAsync(rig, payFirst, rigManager);

        // Cancel first: it holds the transition lock inside its transaction, the payment waits behind it and then sees a cancelled booking.
        zoneGate.Arm();
        var cancel = StaffCancelAsync(rig.Staff, cancelFirst, cancelFirstVersion, rigManager);
        await zoneGate.Reached.WaitAsync(Limit);
        var blocked = PayAsync(client, manager, cancelFirst, "100000");
        try
        {
            await WaitForAdvisoryWaiterAsync();
        }
        finally
        {
            zoneGate.Release();
        }

        Assert.Equal(HttpStatusCode.OK, (await cancel.WaitAsync(Limit)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await blocked.WaitAsync(Limit)).StatusCode);
        Assert.Equal(0, await PaymentsAsync(cancelFirst));

        // Payment first: it holds both locks and has not appended; the cancellation waits, and the entry is still there after it.
        insertGate.Arm();
        var pay = PayAsync(client, manager, payFirst, "100000");
        await insertGate.Reached.WaitAsync(Limit);
        var late = StaffCancelAsync(rig.Staff, payFirst, payFirstVersion, rigManager);
        try
        {
            await WaitForAdvisoryWaiterAsync();
        }
        finally
        {
            insertGate.Release();
        }

        Assert.Equal(HttpStatusCode.Created, (await pay.WaitAsync(Limit)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await late.WaitAsync(Limit)).StatusCode);
        Assert.Equal((1L, "Cancelled"), (await PaymentsAsync(payFirst), await StatusAsync(payFirst)));
    }

    [Fact]
    public async Task The_folio_lock_is_taken_before_the_balance_is_read_so_a_posting_still_in_progress_is_counted()
    {
        using var rig = await StartAsync();
        var managerId = await StaffIdAsync(Manager);
        var (id, _) = await BookAsync(rig, "cp-folio-lock");
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);

        // Another folio writer (it does not take the transition lock) has appended 1,000,000 and not committed: it holds the folio lock.
        await using var scope = rig.Host.Services.CreateAsyncScope();
        await using var open = await scope.ServiceProvider.GetRequiredService<TheBhaDbContext>().Database.BeginTransactionAsync();
        var posted = await scope.ServiceProvider.GetRequiredService<IFolioPosting>().PostAsync(
            new FolioPostingRequest(PropertyId, id, FolioEntryKind.Payment, 1_000_000m, "VND", "payment:desk:open", null, FolioActor.Staff(managerId), null, FixedUtc), CancellationToken.None);
        Assert.True(posted.Succeeded, posted.Error);

        var cash = PayAsync(client, manager, id, "600000");
        await WaitForAdvisoryWaiterAsync(); // it waits for the folio lock before it reads the balance
        await open.CommitAsync();

        Assert.Equal(HttpStatusCode.Conflict, (await cash.WaitAsync(Limit)).StatusCode); // 1,000,000 is counted: 500,000 is due, 600,000 does not fit
        Assert.Equal(1, await PaymentsAsync(id));
    }

    // ---- rollback and a lost answer -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_failed_commit_leaves_no_entry_and_the_same_request_then_succeeds_and_a_lost_answer_is_answered_by_a_replay()
    {
        var failure = new CashCommitFailure();
        var lossy = new LoseResponse();
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "cp-rollback");
        var (host, client) = CashHost(services: WithInterceptor(failure), handlers: lossy);
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var before = await WrittenStateAsync();
        _hints.Clear();
        var key = Guid.NewGuid();

        failure.Arm();
        var failed = await PayAsync(client, manager, id, "300000", key); // the entry was appended, then the COMMIT failed
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Contains("no-store", string.Join(",", failed.Headers.GetValues("Cache-Control")));
        var failedText = await failed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("paymentEntryId", failedText); // no receipt, and nothing internal: not the exception text, the key or an entry id
        Assert.DoesNotContain("COMMIT", failedText);
        Assert.DoesNotContain(key.ToString(), failedText);
        Assert.Equal(0, await PaymentsAsync(id));
        Assert.Equal(before, await WrittenStateAsync());
        Assert.Empty(_hints);
        await AssertBalanceAsync(client, manager, id, "1500000", "0", "1500000");

        var retry = await PayAsync(client, manager, id, "300000", key); // the same request with the same key, as the runbook says
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var text = await retry.Content.ReadAsStringAsync();

        // The server committed but the client never saw the answer: the same request again returns the entry that was written.
        var lostKey = Guid.NewGuid();
        lossy.Lose = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => PayAsync(client, manager, id, "200000", lostKey));
        lossy.Lose = false;
        Assert.Equal(2, await PaymentsAsync(id));
        var again = await PayAsync(client, manager, id, "200000", lostKey);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "FolioEntries" WHERE "PostingKey" = 'staff:cash:{lostKey:D}'"""), (await JsonAsync(again)).GetProperty("paymentEntryId").GetGuid());
        Assert.Equal(2, await PaymentsAsync(id));
        Assert.Equal(HttpStatusCode.OK, (await PayAsync(client, manager, id, "300000", key)).StatusCode);
        Assert.Equal(text, await (await PayAsync(client, manager, id, "300000", key)).Content.ReadAsStringAsync());
    }

    // ---- contract ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task OpenApi_publishes_the_cash_payment_POST_with_its_header_body_responses_and_statuses()
    {
        using var rig = await StartAsync();
        var swagger = await rig.Staff.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var route = swagger.GetProperty("paths").GetProperty("/api/admin/v1/properties/{propertyId}/reservations/{reservationId}/folio/cash-payments");
        Assert.Equal(["post"], route.EnumerateObject().Select(operation => operation.Name).ToArray());
        var post = route.GetProperty("post");
        Assert.Equal(["200", "201", "400", "401", "403", "404", "409"], post.GetProperty("responses").EnumerateObject().Select(response => response.Name).Order(StringComparer.Ordinal).ToArray());
        var header = Assert.Single(post.GetProperty("parameters").EnumerateArray(), parameter => parameter.GetProperty("in").GetString() == "header");
        Assert.Equal(("Idempotency-Key", true), (header.GetProperty("name").GetString(), header.GetProperty("required").GetBoolean()));
        var schemas = swagger.GetProperty("components").GetProperty("schemas");
        var request = schemas.GetProperty("StaffCashPaymentApiRequest");
        Assert.Equal(["amount"], request.GetProperty("properties").EnumerateObject().Select(property => property.Name).ToArray()); // no actor, time, currency, kind, reason or reference
        Assert.Equal(["amount"], request.GetProperty("required").EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.Equal(("string", "^[1-9][0-9]*$"), (request.GetProperty("properties").GetProperty("amount").GetProperty("type").GetString(), request.GetProperty("properties").GetProperty("amount").GetProperty("pattern").GetString()));
        var receipt = schemas.GetProperty("StaffCashPaymentReceiptDto").GetProperty("properties");
        Assert.Equal(ReceiptFields, receipt.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("string", receipt.GetProperty("amount").GetProperty("type").GetString());
        Assert.Equal(("string", "uuid"), (receipt.GetProperty("paymentEntryId").GetProperty("type").GetString()!, receipt.GetProperty("paymentEntryId").GetProperty("format").GetString()!));
        Assert.Equal(("string", "date-time"), (receipt.GetProperty("recordedAtUtc").GetProperty("type").GetString()!, receipt.GetProperty("recordedAtUtc").GetProperty("format").GetString()!));
    }
}
