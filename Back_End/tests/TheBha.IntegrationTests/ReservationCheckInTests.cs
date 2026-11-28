using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using TheBha.Api;
using TheBha.Api.Authentication;
using TheBha.Domain.Properties;
using TheBha.Infrastructure.Identity;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR10A.1: Staff read the check-in state of a Hold-sourced and a Direct Reservation. Real PostgreSQL, the real Staff login and membership checks, a controllable clock. The route is read-only: nothing
/// is written by a read, and no check-in command exists yet (PR10A.2), so check-in data is created here by the fixture.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class ReservationCheckInTests(PostgreSqlWebApplicationFactory factory) : ReservationManagementTestSupport(factory), IAsyncLifetime
{
    private const string Desk = "desk@example.com";
    private const string Manager = "manager@example.com";
    private const string Outsider = "outsider@example.com";
    private static readonly string StaffPassword = $"A!a1{Guid.NewGuid():N}";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly string[] PayloadFields = ["checkIn", "checkOut", "checkedInAtUtc", "reservationId", "source", "status", "version"];

    private DateTimeOffset _clockAtStart;

    // The factory's clock is shared by every test class: put it back after the one case that moves it.
    public Task InitializeAsync()
    {
        _clockAtStart = Factory.Clock.UtcNow;
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Factory.Clock.UtcNow = _clockAtStart;
        return Task.CompletedTask;
    }

    private sealed record Rig(WebApplicationFactory<Program> Host, HttpClient Staff, HttpClient Guest, Guid OtherPropertyId) : IDisposable
    {
        public void Dispose()
        {
            Staff.Dispose();
            Guest.Dispose();
            Host.Dispose();
        }
    }

    private async Task<Rig> StartAsync(AdminCalendarAccessMode mode = AdminCalendarAccessMode.Staff)
    {
        await SeedAsync();
        var host = ManageHost(null, (AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"));
        var other = new Property(Guid.NewGuid(), "Other Hotel", "other-hotel-pr10a1", null, "2 Street", "Hue", "Vietnam", "Asia/Ho_Chi_Minh", new TimeOnly(14, 0), new TimeOnly(12, 0), true, FixedUtc);
        await using (var context = Factory.CreateDbContext())
        {
            context.Add(other);
            await context.SaveChangesAsync();
        }

        await Cli(host, "--email", Desk, "--property-id", PropertyId.ToString(), "--role", StaffRole.FrontDesk);
        await Cli(host, "--email", Manager, "--property-id", PropertyId.ToString(), "--role", StaffRole.Manager);
        await Cli(host, "--email", Outsider, "--property-id", other.Id.ToString(), "--role", StaffRole.FrontDesk);
        var staff = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        return new Rig(host, staff, Https(host), other.Id);
    }

    private static async Task Cli(WebApplicationFactory<Program> host, params string[] args)
    {
        using var output = new StringWriter();
        var exit = await StaffBootstrapCommand.RunAsync(["--staff-create", .. args], host.Services, output, () => StaffPassword, CancellationToken.None);
        Assert.True(exit == 0, output.ToString());
    }

    private static HttpRequestMessage Req(HttpMethod method, string path, object? body = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body, Web)));
            request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        }

        if (method != HttpMethod.Get)
        {
            request.Headers.TryAddWithoutValidation("Origin", AdminOrigin);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return request;
    }

    /// <summary>A fresh Staff session at the clock's current time.</summary>
    private static async Task<string> Login(Rig rig, string email)
    {
        var login = await rig.Staff.SendAsync(Req(HttpMethod.Post, "/api/admin/v1/auth/login", new { email, password = StaffPassword }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"), value => value.StartsWith(".TheBha.Staff=", StringComparison.Ordinal));
        return cookie[..cookie.IndexOf(';')];
    }

    private static string Url(Guid property, Guid reservation) => $"/api/admin/v1/properties/{property}/reservations/{reservation}/check-in";

    private static Task<HttpResponseMessage> ReadAsync(Rig rig, Guid reservation, string? cookie, Guid? property = null) =>
        rig.Staff.SendAsync(Req(HttpMethod.Get, Url(property ?? PropertyId, reservation), null, cookie));

    private async Task<Guid> DirectAsync(Rig rig, string key)
    {
        var response = await PostAsync(rig.Guest, key, Body(), NewToken());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("reservationId").GetGuid();
    }

    private async Task<Guid> HoldReservationAsync(Rig rig, string key)
    {
        var held = await PostHoldAsync(rig.Guest, key, HoldBody());
        Assert.Equal(HttpStatusCode.Created, held.StatusCode);
        var body = await JsonAsync(held);
        var confirmed = await ConfirmAsync(rig.Guest, body.GetProperty("holdId").GetGuid(), body.GetProperty("guestAccessToken").GetString()!);
        Assert.Equal(HttpStatusCode.Created, confirmed.StatusCode);
        return (await JsonAsync(confirmed)).GetProperty("reservationId").GetGuid();
    }

    private Task<uint> XminAsync(Guid reservation) => ScalarAsync<long>($"""SELECT xmin::text::bigint AS "Value" FROM "Reservations" WHERE "Id" = '{reservation}'""").ContinueWith(task => (uint)task.Result);

    /// <summary>Every table a read could touch, rows and system version (xmin) included: equal before and after means nothing was written.</summary>
    private async Task<string> WrittenStateAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[] { "Reservations", "ReservationUnits", "ReservationUnitNights", "RoomOccupancySegments", "FolioEntries", "InventoryHolds", "AdminActivities", "EmailOutboxEvents", "StaffAccounts" })
        {
            parts.Add($"{table}={await ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text || t.xmin::text, '|' ORDER BY to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t""")}");
        }

        return string.Join(", ", parts);
    }

    // ---- the read ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task FrontDesk_and_Manager_read_a_Direct_and_a_Hold_reservation_with_exactly_the_published_fields_and_a_read_writes_nothing()
    {
        using var rig = await StartAsync();
        var direct = await DirectAsync(rig, "read-direct");
        var hold = await HoldReservationAsync(rig, "read-hold");
        var cookies = new[] { await Login(rig, Desk), await Login(rig, Manager) }; // signing in writes the Staff row, so it is done before the fingerprint
        var before = await WrittenStateAsync();

        foreach (var cookie in cookies)
        {
            foreach (var (id, source) in new[] { (direct, "Direct"), (hold, "Hold") })
            {
                var response = await ReadAsync(rig, id, cookie);

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
                var text = await response.Content.ReadAsStringAsync();
                var body = JsonDocument.Parse(text).RootElement;
                Assert.Equal(PayloadFields, body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
                Assert.Equal(id, body.GetProperty("reservationId").GetGuid());
                Assert.Equal(source, body.GetProperty("source").GetString());
                Assert.Equal("Confirmed", body.GetProperty("status").GetString());
                Assert.Equal(CheckIn.ToString("yyyy-MM-dd"), body.GetProperty("checkIn").GetString());
                Assert.Equal(CheckIn.AddDays(1).ToString("yyyy-MM-dd"), body.GetProperty("checkOut").GetString());
                Assert.Equal(JsonValueKind.Null, body.GetProperty("checkedInAtUtc").ValueKind); // a legacy row (both columns NULL) reads as not checked in
                Assert.Equal(await XminAsync(id), body.GetProperty("version").GetUInt32());
                Assert.DoesNotContain("guest@example.com", text); // no guest data, and no Staff id
                Assert.DoesNotContain("Guest Name", text);
                Assert.DoesNotContain("+84", text);
            }
        }

        Assert.Equal(before, await WrittenStateAsync());
    }

    [Fact]
    public async Task A_checked_in_row_shows_its_time_and_a_new_version_and_a_cancelled_one_shows_its_status()
    {
        using var rig = await StartAsync();
        var direct = await DirectAsync(rig, "state-direct");
        var hold = await HoldReservationAsync(rig, "state-hold");
        var cookie = await Login(rig, Desk);
        var versionBefore = (await JsonAsync(await ReadAsync(rig, direct, cookie))).GetProperty("version").GetUInt32();
        var staff = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "StaffAccounts" WHERE "NormalizedEmail" = '{Desk.ToUpperInvariant()}'""");

        // Fixture data: the check-in command does not exist yet, so the columns are written directly.
        await ExecuteAsync($"""UPDATE "Reservations" SET "CheckedInAtUtc" = timestamptz '2026-07-26 07:00:00+00', "CheckedInByStaffId" = '{staff}' WHERE "Id" = '{direct}'""");
        var text = await (await ReadAsync(rig, direct, cookie)).Content.ReadAsStringAsync();
        var checkedIn = JsonDocument.Parse(text).RootElement;

        Assert.Equal(DateTimeOffset.Parse("2026-07-26T07:00:00Z"), checkedIn.GetProperty("checkedInAtUtc").GetDateTimeOffset());
        Assert.Equal("Confirmed", checkedIn.GetProperty("status").GetString()); // the public status contract is unchanged
        var versionAfter = checkedIn.GetProperty("version").GetUInt32();
        Assert.NotEqual(versionBefore, versionAfter); // the version moves with the row
        Assert.Equal(await XminAsync(direct), versionAfter);
        Assert.DoesNotContain(staff.ToString(), text); // the audit actor is stored, never published

        await ExecuteAsync($"""UPDATE "Reservations" SET "Status" = 'Cancelled', "CancelledAtUtc" = "ConfirmedAtUtc" + interval '1 minute', "CancellationReason" = 'x' WHERE "Id" = '{hold}'; UPDATE "ReservationUnits" SET "CommitmentStatus" = 'Cancelled' WHERE "ReservationId" = '{hold}'""");
        var cancelled = await JsonAsync(await ReadAsync(rig, hold, cookie));
        Assert.Equal("Cancelled", cancelled.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, cancelled.GetProperty("checkedInAtUtc").ValueKind);
    }

    [Fact]
    public async Task A_read_is_refused_without_a_session_with_an_expired_one_without_a_membership_and_for_another_propertys_reservation()
    {
        using var rig = await StartAsync();
        var id = await DirectAsync(rig, "refuse-direct");
        var desk = await Login(rig, Desk);
        var outsider = await Login(rig, Outsider);
        var before = await WrittenStateAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await ReadAsync(rig, id, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadAsync(rig, id, outsider)).StatusCode); // a Staff member with no membership at this Property
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadAsync(rig, id, desk, rig.OtherPropertyId)).StatusCode); // and the desk has none at the other one
        Assert.Equal(HttpStatusCode.NotFound, (await ReadAsync(rig, id, outsider, rig.OtherPropertyId)).StatusCode); // a member of that Property, but the Reservation is not in it
        Assert.Equal(HttpStatusCode.NotFound, (await ReadAsync(rig, Guid.NewGuid(), desk)).StatusCode);

        Factory.Clock.UtcNow = Factory.Clock.UtcNow.AddDays(400); // a Staff session lasts 8 hours
        Assert.Equal(HttpStatusCode.Unauthorized, (await ReadAsync(rig, id, desk)).StatusCode);
        Factory.Clock.UtcNow = _clockAtStart;

        Assert.Equal(before, await WrittenStateAsync());
    }

    [Fact]
    public async Task The_route_does_not_exist_in_LocalGate()
    {
        using var rig = await StartAsync(AdminCalendarAccessMode.LocalGate);
        var id = await DirectAsync(rig, "gate-direct");
        var desk = await Login(rig, Desk);

        Assert.Equal(HttpStatusCode.NotFound, (await ReadAsync(rig, id, desk)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReadAsync(rig, id, null)).StatusCode);
    }

    [Fact]
    public async Task OpenApi_publishes_only_a_GET_on_the_route_and_a_POST_is_refused_without_writing()
    {
        using var rig = await StartAsync();
        var id = await DirectAsync(rig, "openapi-direct");
        var desk = await Login(rig, Desk);
        var swagger = await rig.Staff.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var routes = swagger.GetProperty("paths").EnumerateObject().Where(path => path.Name.EndsWith("/check-in", StringComparison.Ordinal)).ToArray();

        var route = Assert.Single(routes);
        Assert.Equal("/api/admin/v1/properties/{propertyId}/reservations/{reservationId}/check-in", route.Name);
        Assert.Equal(["get"], route.Value.EnumerateObject().Select(operation => operation.Name).ToArray());
        var schema = swagger.GetProperty("components").GetProperty("schemas").GetProperty("AdminReservationCheckInStateResponse").GetProperty("properties");
        Assert.Equal(PayloadFields, schema.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());

        var before = await WrittenStateAsync();
        var post = await rig.Staff.SendAsync(Req(HttpMethod.Post, Url(PropertyId, id), new { expectedVersion = 1 }, desk));
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode); // no such operation: the Staff-mode guard closes any Admin action without a permission attribute
        Assert.Equal(before, await WrittenStateAsync());
    }
}
