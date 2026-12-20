using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TheBha.Api;
using TheBha.Api.Authentication;
using TheBha.Api.Controllers;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Identity;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17 HTTP: <c>GET /api/admin/v1/properties/{id}/payment-exceptions</c> (a partial of the P1A reader tests, so it reuses their two-Property seed and snapshot). Real PostgreSQL, real HTTP, real Staff
/// sessions. The right is three things together: a Manager membership at the route's Property (the role grants the permission, ADR 0007: no stored grant) and the Property in its own list
/// <c>Booking:PaymentExceptionQueue:PropertyIds</c> (off by default). "A Manager of the right Property whose right is not switched on" is a real, tested state; "a grant without a Manager membership" is a Manager demoted after sign-in; the folio and online-payment lists never stand in for the queue's own.
/// </summary>
public sealed partial class PaymentExceptionQueueReaderTests
{
    private const string ManagerA = "pq-manager-a@example.com";
    private const string ManagerBEmail = "pq-manager-b@example.com";
    private const string DeskA = "pq-desk-a@example.com";
    private const string Demoted = "pq-demoted@example.com";
    private const string Gone = "pq-gone@example.com";
    private static readonly string StaffPassword = $"A!a1{Guid.NewGuid():N}";
    private static readonly string[] ItemFields = ["attemptId", "chargeId", "disposition", "evidenceConflictMarked", "reviewReason"];

    private static string QueueUrl(Guid property, string query = "") => $"/api/admin/v1/properties/{property}/payment-exceptions{query}";

    /// <summary>Records every call the route makes, and answers with an empty page.</summary>
    private sealed class SpyReader : IPaymentExceptionQueueReader
    {
        public List<(Guid PropertyId, int Limit, bool Cancelable)> Calls { get; } = [];

        public Task<PaymentExceptionPage> ReadFirstPageAsync(Guid propertyId, int limit, CancellationToken cancellationToken)
        {
            Calls.Add((propertyId, limit, cancellationToken.CanBeCanceled));
            return Task.FromResult(new PaymentExceptionPage([], false));
        }
    }

    private const string QueueListKey = "Booking:PaymentExceptionQueue:PropertyIds";

    private static (string Key, string Value)[] Enabled(params Guid[] properties) => [.. properties.Select((id, index) => ($"{QueueListKey}:{index}", id.ToString()))];

    private (WebApplicationFactory<Program> Host, HttpClient Client) QueueHost(SpyReader? spy, AdminCalendarAccessMode mode, params (string Key, string Value)[] settings)
    {
        var host = Host(
            false,
            builder => builder.ConfigureTestServices(services =>
            {
                if (spy is not null)
                {
                    services.RemoveAll<IPaymentExceptionQueueReader>();
                    services.AddSingleton<IPaymentExceptionQueueReader>(spy);
                }
            }),
            [(AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"), .. settings]);
        return (host, host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false }));
    }

    private static async Task StaffCommandAsync(WebApplicationFactory<Program> host, params string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(0, await StaffBootstrapCommand.RunAsync(args, host.Services, output, () => StaffPassword, CancellationToken.None));
    }

    private static Task GrantAsync(WebApplicationFactory<Program> host, string email, Guid property, string role) =>
        StaffCommandAsync(host, "--staff-create", "--email", email, "--property-id", property.ToString(), "--role", role);

    private static async Task<string> StaffLoginAsync(HttpClient client, string email)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/v1/auth/login")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { email, password = StaffPassword })))
        };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        request.Headers.TryAddWithoutValidation("Origin", AdminOrigin);
        var login = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"), value => value.StartsWith(".TheBha.Staff=", StringComparison.Ordinal));
        return cookie[..cookie.IndexOf(';')];
    }

    private static Task<HttpResponseMessage> QueueGetAsync(HttpClient client, string? cookie, string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return client.SendAsync(request);
    }

    private static async Task<string> RefusedAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        var body = (await response.Content.ReadAsStringAsync()).ToLowerInvariant();
        Assert.DoesNotContain("items", body); // a refusal never carries an item, a flag or an id of a Charge
        Assert.DoesNotContain("hasmore", body);
        Assert.DoesNotContain("chargeid", body);
        return System.Text.RegularExpressions.Regex.Replace(body, "\"traceid\":\"[^\"]*\"", string.Empty); // the trace id differs on every request
    }

    private static async Task<JsonElement> QueueOkAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        var body = await JsonAsync(response);
        Assert.Equal(["hasMore", "items"], body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray()); // no count, no total, nothing about excluded rows
        return body;
    }

    private static Guid[] ChargeIds(JsonElement body) => [.. body.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("chargeId").GetGuid())];

    private Task<Guid> StaffIdAsync(string email) => ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "StaffAccounts" WHERE "NormalizedEmail" = '{email.ToUpperInvariant()}' """);

    // ---- A1: the check comes before the reader ----------------------------------------------------------------------------------

    [Fact]
    public async Task Only_a_Manager_of_the_requested_Property_reaches_the_reader_once_and_every_other_caller_is_refused_with_no_reader_call()
    {
        await TwoPropertiesAsync();
        var spy = new SpyReader();
        var (host, client) = QueueHost(spy, AdminCalendarAccessMode.Staff, Enabled(PropertyId, PropertyB)); // the target is enabled: every refusal below is for another reason
        using var _ = host;
        using var __ = client;
        await GrantAsync(host, ManagerA, PropertyId, StaffRole.Manager);
        await GrantAsync(host, DeskA, PropertyId, StaffRole.FrontDesk);
        await GrantAsync(host, ManagerBEmail, PropertyB, StaffRole.Manager);
        await GrantAsync(host, Demoted, PropertyId, StaffRole.Manager);
        await GrantAsync(host, Gone, PropertyId, StaffRole.Manager);
        var manager = await StaffLoginAsync(client, ManagerA);
        var desk = await StaffLoginAsync(client, DeskA);
        var managerB = await StaffLoginAsync(client, ManagerBEmail);
        var demoted = await StaffLoginAsync(client, Demoted);
        var gone = await StaffLoginAsync(client, Gone);
        var customerCookie = await CustomerCookieAsync(host, client);
        await ExecuteAsync($"""UPDATE "StaffPropertyMemberships" SET "Role" = 'FrontDesk' WHERE "StaffAccountId" = '{await StaffIdAsync(Demoted)}' AND "PropertyId" = '{PropertyId}'"""); // a Manager session whose membership is no longer a Manager's
        await StaffCommandAsync(host, "--staff-disable", "--email", Gone);
        var before = await SnapshotAsync();

        // The one way in: a Manager of this Property, with the limit as sent (and the default when absent), and a token that can be cancelled.
        var ok = await QueueOkAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId, "?limit=7")));
        Assert.Empty(ok.GetProperty("items").EnumerateArray());
        await QueueOkAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId)));
        Assert.Equal([(PropertyId, 7, true), (PropertyId, 50, true)], spy.Calls);

        var random = Guid.NewGuid();
        var refusals = new (string Case, string? Cookie, string Url, HttpStatusCode Status)[]
        {
            ("no session", null, QueueUrl(PropertyId), HttpStatusCode.Unauthorized),
            ("a garbage cookie", ".TheBha.Staff=garbage", QueueUrl(PropertyId), HttpStatusCode.Unauthorized),
            ("a signed-in Customer", customerCookie, QueueUrl(PropertyId), HttpStatusCode.Unauthorized),
            ("a Manager disabled after sign-in", gone, QueueUrl(PropertyId), HttpStatusCode.Unauthorized),
            ("FrontDesk at this Property", desk, QueueUrl(PropertyId), HttpStatusCode.Forbidden),
            ("a Manager of another Property", managerB, QueueUrl(PropertyId), HttpStatusCode.Forbidden),
            ("the Manager of A asking for B", manager, QueueUrl(PropertyB), HttpStatusCode.Forbidden),
            ("the Manager of A asking for an id that does not exist", manager, QueueUrl(random), HttpStatusCode.Forbidden),
            ("the empty Property id", manager, QueueUrl(Guid.Empty), HttpStatusCode.Forbidden),
            ("a Manager demoted after sign-in", demoted, QueueUrl(PropertyId), HttpStatusCode.Forbidden),
            ("an id that is not a GUID", manager, "/api/admin/v1/properties/not-a-guid/payment-exceptions", HttpStatusCode.NotFound),
            ("FrontDesk with a limit that is out of range", desk, QueueUrl(PropertyId, "?limit=0"), HttpStatusCode.Forbidden),
            ("no session with a limit that is not a number", null, QueueUrl(PropertyId, "?limit=abc"), HttpStatusCode.Unauthorized)
        };
        foreach (var (name, cookie, url, status) in refusals)
        {
            await RefusedAsync(await QueueGetAsync(client, cookie, url), status);
            Assert.True(spy.Calls.Count == 2, $"'{name}' must be refused before the reader");
        }

        // A Property that exists and one that does not look the same to a caller without membership: no existence leak.
        Assert.Equal(
            await RefusedAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyB)), HttpStatusCode.Forbidden),
            await RefusedAsync(await QueueGetAsync(client, manager, QueueUrl(random)), HttpStatusCode.Forbidden));

        // Only the authorized Manager can see a limit refused, and that is a 400 with no reader call either.
        foreach (var bad in new[] { "?limit=0", "?limit=101", "?limit=abc", "?limit=", "?limit=-1", "?limit=1.5", "?limit=+5", "?limit=1&limit=2" })
        {
            await RefusedAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId, bad)), HttpStatusCode.BadRequest);
        }

        Assert.Equal(2, spy.Calls.Count);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task The_route_does_not_exist_in_LocalGate_mode_and_never_reaches_the_reader()
    {
        await TwoPropertiesAsync();
        var spy = new SpyReader();
        var (host, client) = QueueHost(spy, AdminCalendarAccessMode.LocalGate, Enabled(PropertyId));
        using var _ = host;
        using var __ = client;

        await RefusedAsync(await QueueGetAsync(client, null, QueueUrl(PropertyId)), HttpStatusCode.NotFound);
        await RefusedAsync(await QueueGetAsync(client, null, QueueUrl(PropertyId, "?limit=0")), HttpStatusCode.NotFound);
        Assert.Empty(spy.Calls);
    }

    private static async Task<string> CustomerCookieAsync(WebApplicationFactory<Program> host, HttpClient client)
    {
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var customers = scope.ServiceProvider.GetRequiredService<UserManager<CustomerAccount>>();
            Assert.True((await customers.CreateAsync(new CustomerAccount { Id = Guid.NewGuid(), Email = "pq-guest@example.com", UserName = "pq-guest@example.com" }, StaffPassword)).Succeeded);
        }

        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { Email = "pq-guest@example.com", Password = StaffPassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"), value => value.StartsWith(".TheBha.Customer=", StringComparison.Ordinal));
        return cookie[..cookie.IndexOf(';')];
    }

    private sealed record Scenario(string Name, (string Key, string Value)[] Settings, bool AEnabled, bool BEnabled = false);

    [Fact]
    public async Task The_right_needs_the_Property_in_its_own_list_and_every_other_state_is_closed_with_no_reader_call()
    {
        await TwoPropertiesAsync();
        var scenarios = new Scenario[]
        {
            new("the list is missing", [], false),
            new("the list is empty", [(QueueListKey, string.Empty)], false),
            new("only the other Property is listed", Enabled(PropertyB), false, BEnabled: true),
            new("only the folio list names this Property", [("Booking:Folio:PropertyIds:0", PropertyId.ToString())], false),
            new("only the online-payment list names this Property", [("Booking:OnlinePayment:PropertyIds:0", PropertyId.ToString())], false),
            new("only this Property is listed", Enabled(PropertyId), true)
        };
        var seeded = false;
        foreach (var scenario in scenarios)
        {
            var spy = new SpyReader();
            var (host, client) = QueueHost(spy, AdminCalendarAccessMode.Staff, scenario.Settings);
            using var _ = host;
            using var __ = client;
            if (!seeded)
            {
                await GrantAsync(host, ManagerA, PropertyId, StaffRole.Manager);
                await GrantAsync(host, DeskA, PropertyId, StaffRole.FrontDesk);
                await GrantAsync(host, ManagerBEmail, PropertyB, StaffRole.Manager);
                seeded = true;
            }

            var manager = await StaffLoginAsync(client, ManagerA);
            var desk = await StaffLoginAsync(client, DeskA);
            var managerB = await StaffLoginAsync(client, ManagerBEmail);
            var before = await SnapshotAsync();

            // Unauthorized callers never learn the state of the list: the same answers as with the list on.
            await RefusedAsync(await QueueGetAsync(client, null, QueueUrl(PropertyId)), HttpStatusCode.Unauthorized);
            await RefusedAsync(await QueueGetAsync(client, desk, QueueUrl(PropertyId)), HttpStatusCode.Forbidden);
            await RefusedAsync(await QueueGetAsync(client, managerB, QueueUrl(PropertyId)), HttpStatusCode.Forbidden);
            Assert.True(spy.Calls.Count == 0, $"'{scenario.Name}': an unauthorized caller reached the reader");

            if (scenario.AEnabled)
            {
                await QueueOkAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId, "?limit=3")));
                Assert.Equal([(PropertyId, 3, true)], spy.Calls);
                await RefusedAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId, "?limit=0")), HttpStatusCode.BadRequest);
                await RefusedAsync(await QueueGetAsync(client, managerB, QueueUrl(PropertyB)), HttpStatusCode.NotFound); // B's own Manager, B not listed
                Assert.Single(spy.Calls);
            }
            else
            {
                // The Manager of the right Property, with the permission, is still closed: 404, before the limit is looked at and before the reader.
                await RefusedAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId)), HttpStatusCode.NotFound);
                await RefusedAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId, "?limit=0")), HttpStatusCode.NotFound);
                await RefusedAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId, "?limit=7")), HttpStatusCode.NotFound);
                Assert.True(spy.Calls.Count == 0, $"'{scenario.Name}': the reader was reached");
                if (scenario.BEnabled)
                {
                    // B is listed: its own Manager gets the one allowed call, and A is still closed afterwards.
                    await QueueOkAsync(await QueueGetAsync(client, managerB, QueueUrl(PropertyB, "?limit=4")));
                    Assert.Equal([(PropertyB, 4, true)], spy.Calls);
                    await RefusedAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId)), HttpStatusCode.NotFound);
                    Assert.Single(spy.Calls);
                }
            }

            Assert.Equal(before, await SnapshotAsync());
        }
    }

    [Fact]
    public async Task A_list_that_cannot_work_stops_the_host_before_it_listens_and_never_opens_the_route()
    {
        await TwoPropertiesAsync();
        var a = PropertyId.ToString();
        var cases = new (string Name, (string Key, string Value)[] Settings)[]
        {
            ("not a GUID", [($"{QueueListKey}:0", "not-a-guid")]),
            ("the empty GUID", [($"{QueueListKey}:0", Guid.Empty.ToString())]),
            ("the same Property twice", [($"{QueueListKey}:0", a), ($"{QueueListKey}:1", a.ToUpperInvariant())]),
            ("one good Property and one typo", [($"{QueueListKey}:0", a), ($"{QueueListKey}:1", "typo")])
        };
        // The same builder with one valid entry starts: so it is the list, and nothing else, that stops it.
        using (var healthy = Host(false, null, [(AdminCalendarAccess.ModeKey, nameof(AdminCalendarAccessMode.Staff)), ($"{QueueListKey}:0", a)]))
        {
            healthy.CreateClient().Dispose();
        }

        foreach (var (name, settings) in cases)
        {
            using var host = Host(false, null, [(AdminCalendarAccess.ModeKey, nameof(AdminCalendarAccessMode.Staff)), .. settings]);
            var failure = Assert.ThrowsAny<Exception>(() => host.CreateClient());
            var chain = new List<string>();
            for (var inner = failure; inner is not null; inner = inner.InnerException)
            {
                chain.Add(inner.Message);
            }

            Assert.True(chain.Any(message => message.Contains(QueueListKey, StringComparison.Ordinal)), $"'{name}' must stop the host because of {QueueListKey}, not for another reason: {string.Join(" | ", chain)}");
        }
    }

    // ---- A2: the answer is the Property's own -----------------------------------------------------------------------------------

    [Fact]
    public async Task The_real_reader_answers_each_Manager_with_the_Charges_of_that_Property_only_and_nothing_about_the_rest()
    {
        var (attemptA, attemptB) = await TwoPropertiesAsync();
        var unlinked = await WithEvidenceAsync(null, T(1), conflict: true, PaymentReviewReason.UnknownReference); // sorts first and has no Property
        var b1 = await WithEvidenceAsync(attemptB, T(2), conflict: false, PaymentReviewReason.OutsideWindow);
        var b2 = await WithEvidenceAsync(attemptB, T(3), conflict: true);
        var a1 = await WithEvidenceAsync(attemptA, T(10), conflict: false, PaymentReviewReason.NoStockLate);
        var a2 = await WithEvidenceAsync(attemptA, T(11), conflict: true);
        var (host, client) = QueueHost(null, AdminCalendarAccessMode.Staff, Enabled(PropertyId, PropertyB));
        using var _ = host;
        using var __ = client;
        await GrantAsync(host, ManagerA, PropertyId, StaffRole.Manager);
        await GrantAsync(host, ManagerBEmail, PropertyB, StaffRole.Manager);
        var manager = await StaffLoginAsync(client, ManagerA);
        var managerB = await StaffLoginAsync(client, ManagerBEmail);
        var before = await SnapshotAsync();

        var a = await QueueOkAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId, "?limit=2")));
        Assert.Equal([a1, a2], ChargeIds(a));
        Assert.False(a.GetProperty("hasMore").GetBoolean()); // B's two rows and the one with no attempt come first and change nothing
        var first = a.GetProperty("items")[0];
        Assert.Equal(ItemFields, first.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal((attemptA, "UnderReview", "NoStockLate", false), (first.GetProperty("attemptId").GetGuid(), first.GetProperty("disposition").GetString(), first.GetProperty("reviewReason").GetString(), first.GetProperty("evidenceConflictMarked").GetBoolean()));
        var second = a.GetProperty("items")[1];
        Assert.Equal(("Pending", JsonValueKind.Null, true), (second.GetProperty("disposition").GetString(), second.GetProperty("reviewReason").ValueKind, second.GetProperty("evidenceConflictMarked").GetBoolean()));

        var b = await QueueOkAsync(await QueueGetAsync(client, managerB, QueueUrl(PropertyB)));
        Assert.Equal([b1, b2], ChargeIds(b));
        Assert.DoesNotContain(unlinked, ChargeIds(a).Concat(ChargeIds(b)));

        var narrow = await QueueOkAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId, "?limit=1")));
        Assert.Equal([a1], ChargeIds(narrow));
        Assert.True(narrow.GetProperty("hasMore").GetBoolean());

        // A refusal for the other Property's Manager shows nothing of A.
        await RefusedAsync(await QueueGetAsync(client, managerB, QueueUrl(PropertyId)), HttpStatusCode.Forbidden);
        Assert.Equal(before, await SnapshotAsync());

        // A valid Property with nothing waiting: exactly an empty page. Only A's Charges go; B's rows, the Charge with no attempt and every evidence row stay, so any leak or count of them would show.
        await ExecuteAsync($"""DELETE FROM "PaymentTransactions" WHERE "AttemptId" = '{attemptA}' """);
        var empty = await QueueOkAsync(await QueueGetAsync(client, manager, QueueUrl(PropertyId)));
        Assert.Equal("""{"items":[],"hasMore":false}""", empty.GetRawText().Replace(" ", string.Empty).Replace("\n", string.Empty).Replace("\r", string.Empty));
    }

    // ---- A3: the permission is its own, and the route only reads ----------------------------------------------------------------

    [Fact]
    public void The_permission_is_its_own_the_role_map_gives_it_to_the_Manager_alone_and_the_one_action_is_a_plain_GET()
    {
        var actions = typeof(Program).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => method.GetCustomAttribute<StaffCalendarPermissionAttribute>()?.Permission == StaffPermission.PaymentExceptionQueueRead)
            .ToArray();
        var action = Assert.Single(actions);
        Assert.Equal(typeof(AdminPaymentExceptionQueueController), action.DeclaringType);
        Assert.Single(action.GetCustomAttributes<HttpMethodAttribute>(), attribute => attribute is HttpGetAttribute);
        Assert.Single(action.GetCustomAttributes<HttpMethodAttribute>());
        Assert.Single(typeof(AdminPaymentExceptionQueueController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)); // no second action: no write, no approval

        Assert.True(StaffPermissions.RoleGrants(StaffRole.Manager, StaffPermission.PaymentExceptionQueueRead));
        Assert.False(StaffPermissions.RoleGrants(StaffRole.FrontDesk, StaffPermission.PaymentExceptionQueueRead));
        foreach (var role in new[] { "Viewer", "manager", "", null })
        {
            Assert.False(StaffPermissions.RoleGrants(role, StaffPermission.PaymentExceptionQueueRead));
        }
    }
}
