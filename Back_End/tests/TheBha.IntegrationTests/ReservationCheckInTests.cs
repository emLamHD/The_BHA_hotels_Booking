using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TheBha.Api;
using TheBha.Api.Authentication;
using TheBha.Domain.Properties;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR10A.1/.2: Staff read the check-in state of a Hold-sourced and a Direct Reservation and record the check-in. Real PostgreSQL, the real Staff login and membership checks, a controllable clock, and
/// independent hosts for the races with the public cancellation and the guest's arrival update. The Property is the seeded Asia/Ho_Chi_Minh one (check-in 14:00, check-out 12:00, UTC+7 without DST); the stay is one night
/// starting <see cref="DirectReservationTestSupport.CheckIn"/>. A read writes nothing; the first group of tests is the 10A.1 read, unchanged.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed partial class ReservationCheckInTests(PostgreSqlWebApplicationFactory factory) : ReservationManagementTestSupport(factory), IAsyncLifetime
{
    private const string Desk = "desk@example.com";
    private const string Manager = "manager@example.com";
    private const string Outsider = "outsider@example.com";
    private static readonly string StaffPassword = $"A!a1{Guid.NewGuid():N}";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly string[] PayloadFields = ["checkIn", "checkOut", "checkedInAtUtc", "reservationId", "source", "status", "version"];
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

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

    private async Task<Rig> StartAsync(AdminCalendarAccessMode mode = AdminCalendarAccessMode.Staff, bool cancellationPilot = false, Action<IServiceCollection>? services = null, bool selfCancelPilot = false, bool arrivalPilot = false)
    {
        await SeedAsync();
        var settings = new List<(string Key, string Value)> { (AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"), (NoShowPilotKey, PropertyId.ToString()) };
        if (cancellationPilot)
        {
            settings.Add((CancelPilotKey, PropertyId.ToString()));
        }

        if (selfCancelPilot)
        {
            settings.Add((SelfCancelPilotKey, PropertyId.ToString()));
        }

        if (arrivalPilot)
        {
            settings.Add((ArrivalPilotKey, PropertyId.ToString()));
        }

        var host = ManageHost(builder => { SpyOnHints(builder); if (services is not null) builder.ConfigureServices(services); }, [.. settings]);
        var other = new Property(Guid.NewGuid(), "Other Hotel", "other-hotel-pr10a2", null, "2 Street", "Hue", "Vietnam", "Asia/Ho_Chi_Minh", new TimeOnly(14, 0), new TimeOnly(12, 0), true, FixedUtc);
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
    private static Task<string> Login(Rig rig, string email) => LoginOnAsync(rig.Staff, email);

    private static async Task<string> LoginOnAsync(HttpClient client, string email)
    {
        var login = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/v1/auth/login", new { email, password = StaffPassword }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"), value => value.StartsWith(".TheBha.Staff=", StringComparison.Ordinal));
        return cookie[..cookie.IndexOf(';')];
    }

    private static string Url(Guid property, Guid reservation) => $"/api/admin/v1/properties/{property}/reservations/{reservation}/check-in";

    private static Task<HttpResponseMessage> ReadAsync(Rig rig, Guid reservation, string? cookie, Guid? property = null) =>
        rig.Staff.SendAsync(Req(HttpMethod.Get, Url(property ?? PropertyId, reservation), null, cookie));

    private static Task<HttpResponseMessage> CheckInAsync(Rig rig, Guid reservation, uint version, string? cookie, Guid? property = null) =>
        rig.Staff.SendAsync(Req(HttpMethod.Post, Url(property ?? PropertyId, reservation), new { expectedVersion = version }, cookie));

    private static async Task<uint> VersionAsync(Rig rig, Guid reservation, string cookie)
    {
        var read = await ReadAsync(rig, reservation, cookie);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        return (await JsonAsync(read)).GetProperty("version").GetUInt32();
    }

    /// <summary>The Property-local wall time (UTC+7, no DST) as the UTC instant the clock must show.</summary>
    private static DateTimeOffset Local(DateOnly day, string time) => new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(time)), TimeSpan.FromHours(7)).ToUniversalTime();

    private Task<Guid> StaffIdAsync(string email) => ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "StaffAccounts" WHERE "NormalizedEmail" = '{email.ToUpperInvariant()}'""");

    private Task<Guid> CheckedInByAsync(Guid reservation) => ScalarAsync<Guid>($"""SELECT "CheckedInByStaffId" AS "Value" FROM "Reservations" WHERE "Id" = '{reservation}'""");

    private async Task<(Guid Id, string Token)> BookAsync(Rig rig, string key, int rooms = 1)
    {
        var token = NewToken();
        var response = await PostAsync(rig.Guest, key, Body(rooms: rooms, total: 1_500_000m * rooms), token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await JsonAsync(response)).GetProperty("reservationId").GetGuid(), token);
    }

    private async Task<(Guid Id, string Token)> HoldWithTokenAsync(Rig rig, string key)
    {
        var held = await PostHoldAsync(rig.Guest, key, HoldBody());
        Assert.Equal(HttpStatusCode.Created, held.StatusCode);
        var body = await JsonAsync(held);
        var token = body.GetProperty("guestAccessToken").GetString()!;
        var confirmed = await ConfirmAsync(rig.Guest, body.GetProperty("holdId").GetGuid(), token);
        Assert.Equal(HttpStatusCode.Created, confirmed.StatusCode);
        return ((await JsonAsync(confirmed)).GetProperty("reservationId").GetGuid(), token);
    }

    private static async Task<HttpResponseMessage> GuestCancelAsync(HttpClient client, Guid reservation, string token)
    {
        var csrf = (await (await client.GetAsync("/api/v1/auth/csrf")).Content.ReadFromJsonAsync<Csrf>())!;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/reservations/{reservation}/cancel") { Content = JsonContent.Create(new { reason = "changed plans" }) };
        request.Headers.Add("X-Booking-Access-Token", token);
        request.Headers.Add(csrf.HeaderName, csrf.Token);
        return await client.SendAsync(request);
    }

    private async Task<long> CheckedInCountAsync() => await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "Reservations" WHERE "CheckedInAtUtc" IS NOT NULL OR "CheckedInByStaffId" IS NOT NULL""");

    private Task<long> EffectiveSegmentsAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegments" WHERE "Status" = 'Effective' """);

    /// <summary>Everything a check-in must leave exactly as it was: the sold nights, units, assignments, inventory, folio, holds and board events (the Reservation row itself minus what a check-in or cancellation sets).</summary>
    private async Task<string> SoldStateAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[] { "ReservationUnits", "ReservationUnitNights", "RoomOccupancySegments", "RoomOccupancySegmentAudits", "DailyInventoryControls", "FolioEntries", "InventoryHolds", "AdminActivities", "EmailOutboxEvents" })
        {
            parts.Add($"{table}={await ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t""")}");
        }

        parts.Add("Reservation=" + await ScalarAsync<string>("""SELECT coalesce(string_agg(md5((to_jsonb(t) - 'CheckedInAtUtc' - 'CheckedInByStaffId' - 'Status' - 'CancelledAtUtc' - 'CancellationReason')::text), '|' ORDER BY "Id"), '') AS "Value" FROM "Reservations" t"""));
        return string.Join(", ", parts);
    }

    /// <summary>The number of sessions waiting for (<paramref name="granted"/> false) or holding (true) this advisory key, as PostgreSQL reports it: the key is the bigint split into classid (high word) and objid (low word).</summary>
    private Task<long> AdvisoryAsync(long key, bool granted) => ScalarAsync<long>(
        $"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND objsubid = 1 AND granted = {(granted ? "true" : "false")} AND classid::bigint = ((({key})::bigint >> 32) & 4294967295) AND objid::bigint = (({key})::bigint & 4294967295)""");

    private async Task WaitForWaitersAsync(long key, int count)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (await AdvisoryAsync(key, granted: false) < count)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private async Task<NpgsqlConnection> HoldAdvisoryAsync(long key)
    {
        var blocker = new NpgsqlConnection(Factory.ConnectionString);
        await blocker.OpenAsync();
        await using (var command = new NpgsqlCommand($"SELECT pg_advisory_lock({key})", blocker))
        {
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(1, await AdvisoryAsync(key, granted: true)); // the predicate sees the blocker's own lock, so a later "0 waiting" means nobody is waiting
        Assert.Equal(0, await AdvisoryAsync(key, granted: false));
        return blocker;
    }

    private static async Task ReleaseAsync(NpgsqlConnection blocker, long key)
    {
        await using var command = new NpgsqlCommand($"SELECT pg_advisory_unlock({key})", blocker);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FixedTime(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }

    private async Task<Guid> DirectAsync(Rig rig, string key) => (await BookAsync(rig, key)).Id;

    private async Task<Guid> HoldReservationAsync(Rig rig, string key) => (await HoldWithTokenAsync(rig, key)).Id;

    private Task<uint> XminAsync(Guid reservation) => ScalarAsync<long>($"""SELECT xmin::text::bigint AS "Value" FROM "Reservations" WHERE "Id" = '{reservation}'""").ContinueWith(task => (uint)task.Result);

    /// <summary>Every table a read could touch, rows and system version (xmin) included: equal before and after means nothing was written.</summary>
    private async Task<string> WrittenStateAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[] { "Reservations", "ReservationUnits", "ReservationUnitNights", "RoomOccupancySegments", "RoomOccupancySegmentAudits", "DailyInventoryControls", "FolioEntries", "InventoryHolds", "AdminActivities", "MenuActivityStreams", "EmailOutboxEvents", "StaffAccounts" })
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

        // Fixture data (the command has its own tests below): the columns are written directly.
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
    public async Task OpenApi_publishes_exactly_a_GET_and_a_POST_on_the_route()
    {
        using var rig = await StartAsync();
        var swagger = await rig.Staff.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var routes = swagger.GetProperty("paths").EnumerateObject().Where(path => path.Name.EndsWith("/check-in", StringComparison.Ordinal)).ToArray();

        var route = Assert.Single(routes);
        Assert.Equal("/api/admin/v1/properties/{propertyId}/reservations/{reservationId}/check-in", route.Name);
        Assert.Equal(["get", "post"], route.Value.EnumerateObject().Select(operation => operation.Name).Order(StringComparer.Ordinal).ToArray());
        var schemas = swagger.GetProperty("components").GetProperty("schemas");
        string[] Fields(string schema) => schemas.GetProperty(schema).GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(PayloadFields, Fields("AdminReservationCheckInStateResponse"));
        Assert.Equal(["expectedVersion"], Fields("CheckInReservationRequest")); // no actor, no time, no room
        Assert.Equal(["expectedVersion"], schemas.GetProperty("CheckInReservationRequest").GetProperty("required").EnumerateArray().Select(name => name.GetString()!).ToArray());
        Assert.Equal(["checkedInAtUtc", "replayed", "reservationId", "version"], Fields("AdminReservationCheckInResponse"));
    }

    // ---- the command: who may check in, and exactly one result ------------------------------------------------------------------

    [Theory]
    [InlineData(false, false)] // FrontDesk, Direct
    [InlineData(true, false)] // Manager, Direct
    [InlineData(false, true)] // FrontDesk, Hold-sourced
    [InlineData(true, true)] // Manager, Hold-sourced
    public async Task A_member_checks_in_once_with_the_actor_and_time_of_that_write_and_every_retry_changes_nothing(bool manager, bool hold)
    {
        using var rig = await StartAsync();
        var (id, _) = hold ? await HoldWithTokenAsync(rig, "in-1") : await BookAsync(rig, "in-1");
        var sold = await SoldStateAsync();
        // Sub-microsecond ticks on purpose: the stored time is microseconds, and the answer must be what is stored.
        Factory.Clock.UtcNow = Local(CheckIn, "14:00").AddTicks(1234567);
        var actor = manager ? Manager : Desk;
        var other = manager ? Desk : Manager;
        var actorCookie = await Login(rig, actor);
        var otherCookie = await Login(rig, other);
        var actorId = await StaffIdAsync(actor);
        var version = await VersionAsync(rig, id, actorCookie);

        var first = await CheckInAsync(rig, id, version, actorCookie);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("no-store", Assert.Single(first.Headers.GetValues("Cache-Control")));
        var firstBody = await JsonAsync(first);
        Assert.False(firstBody.GetProperty("replayed").GetBoolean());
        var stored = await ScalarAsync<DateTimeOffset>($"""SELECT "CheckedInAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""");
        Assert.Equal(stored, firstBody.GetProperty("checkedInAtUtc").GetDateTimeOffset()); // the DB value, not the clock's finer reading
        Assert.Equal(Factory.Clock.UtcNow.UtcTicks - Factory.Clock.UtcNow.UtcTicks % 10, stored.UtcTicks);
        Assert.Equal(actorId, await CheckedInByAsync(id));
        Assert.Equal(await XminAsync(id), firstBody.GetProperty("version").GetUInt32()); // the version of the row just written...
        var read = await JsonAsync(await ReadAsync(rig, id, actorCookie));
        Assert.Equal(firstBody.GetProperty("version").GetUInt32(), read.GetProperty("version").GetUInt32()); // ...is the one the next read shows
        Assert.Equal("Confirmed", read.GetProperty("status").GetString()); // the public status contract is unchanged
        Assert.Equal(stored, read.GetProperty("checkedInAtUtc").GetDateTimeOffset());
        Assert.Equal(sold, await SoldStateAsync()); // no night, unit, inventory, folio, event or activity moved

        // A retry by either member, with the same version, a stale one or a made-up one, long after the window: 200 and replayed, the original time and audit, the current version, nothing written.
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(5), "18:00");
        actorCookie = await Login(rig, actor); // a Staff session lasts 8 hours: sign in again at the new time, before the fingerprint (a login writes the Staff row)
        otherCookie = await Login(rig, other);
        var before = await WrittenStateAsync();
        foreach (var (cookie, sent) in new[] { (actorCookie, version), (otherCookie, version), (otherCookie, version + 1), (actorCookie, 0u), (otherCookie, uint.MaxValue) })
        {
            var retry = await CheckInAsync(rig, id, sent, cookie);
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            var retryBody = await JsonAsync(retry);
            Assert.True(retryBody.GetProperty("replayed").GetBoolean());
            Assert.Equal(stored, retryBody.GetProperty("checkedInAtUtc").GetDateTimeOffset());
            Assert.Equal(firstBody.GetProperty("version").GetUInt32(), retryBody.GetProperty("version").GetUInt32());
        }

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(actorId, await CheckedInByAsync(id)); // the other member's retries did not take over the audit
        Assert.Equal(1, await CheckedInCountAsync());
    }

    [Fact]
    public async Task A_refusal_writes_nothing_whatever_the_reason()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "refuse-1");
        var (cancelledId, cancelledToken) = await BookAsync(rig, "refuse-2");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "10:00");
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, cancelledId, cancelledToken)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");
        var desk = await Login(rig, Desk);
        var outsider = await Login(rig, Outsider);
        var aging = await Login(rig, Desk);
        var version = await VersionAsync(rig, id, desk);
        var before = await WrittenStateAsync(); // every login is done: a refusal below writes nothing, xmin of every touched table included

        Assert.Equal(HttpStatusCode.Conflict, (await CheckInAsync(rig, id, version + 1, desk)).StatusCode); // a version the row never had
        Assert.Equal(HttpStatusCode.Unauthorized, (await CheckInAsync(rig, id, version, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await CheckInAsync(rig, id, version, outsider)).StatusCode); // no membership at this Property
        Assert.Equal(HttpStatusCode.Forbidden, (await CheckInAsync(rig, id, version, desk, rig.OtherPropertyId)).StatusCode); // and the desk has none at the other one
        Assert.Equal(HttpStatusCode.NotFound, (await CheckInAsync(rig, id, version, outsider, rig.OtherPropertyId)).StatusCode); // a member of that Property, but the Reservation is not in it
        Assert.Equal(HttpStatusCode.NotFound, (await CheckInAsync(rig, Guid.NewGuid(), version, desk)).StatusCode);
        var cancelled = await CheckInAsync(rig, cancelledId, await VersionAsync(rig, cancelledId, desk), desk);
        Assert.Equal(HttpStatusCode.Conflict, cancelled.StatusCode);
        Assert.Equal("no-store", Assert.Single(cancelled.Headers.GetValues("Cache-Control")));
        Assert.Contains("cancelled", await cancelled.Content.ReadAsStringAsync());

        // The Staff write boundary and the body: a foreign Origin, and a missing, mistyped, negative or too large expectedVersion, and a non-JSON body.
        using (var foreign = Req(HttpMethod.Post, Url(PropertyId, id), new { expectedVersion = version }, desk))
        {
            foreign.Headers.Remove("Origin");
            foreign.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
            Assert.Equal(HttpStatusCode.Forbidden, (await rig.Staff.SendAsync(foreign)).StatusCode);
        }

        foreach (var body in new object[] { new { }, new { expectedVersion = "x" }, new { expectedVersion = -1 }, new { expectedVersion = 4294967296L }, new { expectedVersion = (string?)null } })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await rig.Staff.SendAsync(Req(HttpMethod.Post, Url(PropertyId, id), body, desk))).StatusCode);
        }

        using (var text = Req(HttpMethod.Post, Url(PropertyId, id), null, desk))
        {
            text.Content = new StringContent($"expectedVersion={version}", Encoding.UTF8, "text/plain");
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await rig.Staff.SendAsync(text)).StatusCode);
        }

        // A session that has expired (a Staff session lasts 8 hours).
        Factory.Clock.UtcNow = Factory.Clock.UtcNow.AddDays(400);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CheckInAsync(rig, id, version, aging)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(0, await CheckedInCountAsync());
    }

    [Fact]
    public async Task The_command_does_not_exist_in_LocalGate_and_creates_nothing()
    {
        using var rig = await StartAsync(AdminCalendarAccessMode.LocalGate);
        var id = await DirectAsync(rig, "gate-write");
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");

        Assert.Equal(HttpStatusCode.NotFound, (await CheckInAsync(rig, id, 1, null)).StatusCode);
        Assert.Equal(0, await CheckedInCountAsync());
    }

    // ---- the time window ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(-1, "23:59", HttpStatusCode.Conflict)] // the day before
    [InlineData(0, "13:59", HttpStatusCode.Conflict)] // one minute before the standard time
    [InlineData(0, "14:00", HttpStatusCode.OK)] // exactly the standard time
    [InlineData(1, "00:30", HttpStatusCode.OK)] // after midnight: still the original date and nights, even for a one-night stay
    [InlineData(1, "11:59", HttpStatusCode.OK)]
    [InlineData(1, "12:00", HttpStatusCode.Conflict)] // the check-out time of the check-out date has passed
    [InlineData(2, "10:00", HttpStatusCode.Conflict)]
    public async Task Check_in_follows_the_property_clock_and_keeps_the_nights_that_were_sold(int dayOffset, string time, HttpStatusCode expected)
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "window-1");
        var baseClock = Factory.Clock.UtcNow;
        var availableBefore = await AvailableRoomsAsync(rig.Guest, "DLX-KING"); // the public answer is for future nights only: read it at the base clock
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(dayOffset), time);
        var desk = await Login(rig, Desk);
        var version = await VersionAsync(rig, id, desk);
        var sold = await SoldStateAsync();
        var nights = await ScalarAsync<string>("""SELECT string_agg("StayDate"::text, ',' ORDER BY "StayDate") AS "Value" FROM "ReservationUnitNights" """);

        var response = await CheckInAsync(rig, id, version, desk);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, await CheckedInCountAsync());
        Assert.Equal(sold, await SoldStateAsync());
        Assert.Equal(nights, await ScalarAsync<string>("""SELECT string_agg("StayDate"::text, ',' ORDER BY "StayDate") AS "Value" FROM "ReservationUnitNights" """));
        Assert.Equal(CheckIn.ToString("yyyy-MM-dd"), nights); // the booked night, whatever hour the guest arrived
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal(Factory.Clock.UtcNow, (await JsonAsync(response)).GetProperty("checkedInAtUtc").GetDateTimeOffset());
        }

        Factory.Clock.UtcNow = baseClock;
        Assert.Equal(availableBefore, await AvailableRoomsAsync(rig.Guest, "DLX-KING")); // a check-in neither takes nor frees a room
    }

    // ---- cancellation: the guard, and the race ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_checked_in_reservation_is_refused_by_the_public_cancel_by_the_check_in_guard_and_not_by_the_date_rule()
    {
        using var rig = await StartAsync();
        var (id, token) = await BookAsync(rig, "guard-1");
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, id, await VersionAsync(rig, id, desk), desk)).StatusCode);
        var sold = await SoldStateAsync();

        // With the clock back before the check-in date the date rule would allow a cancellation; only the guard stops it.
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "10:00");
        var cancel = await GuestCancelAsync(rig.Guest, id, token);

        Assert.Equal(HttpStatusCode.Conflict, cancel.StatusCode);
        Assert.Contains("already checked in", await cancel.Content.ReadAsStringAsync());
        Assert.Equal("Confirmed", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        Assert.Equal(sold, await SoldStateAsync());
    }

    [Fact]
    public async Task A_guest_cancel_and_its_replay_behave_as_before_for_a_reservation_that_is_not_checked_in()
    {
        using var rig = await StartAsync();
        var (id, token) = await BookAsync(rig, "legacy-1");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "10:00");

        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, id, token)).StatusCode);
        var replay = await GuestCancelAsync(rig.Guest, id, token);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("Cancelled", (await JsonAsync(replay)).GetProperty("status").GetString());
        Assert.Equal(0, await CheckedInCountAsync());
    }

    [Theory]
    [InlineData(true, false)] // the check-in takes the lock first, Direct (two rooms, both assigned)
    [InlineData(false, false)] // the cancellation takes the lock first, Direct (two rooms, both assigned)
    [InlineData(true, true)] // the same for a Hold-sourced Reservation, whose lock is the Hold's
    [InlineData(false, true)]
    public async Task A_check_in_and_a_public_cancel_racing_for_one_reservation_change_it_once_and_the_loser_is_refused(bool checkInFirst, bool hold)
    {
        using var rig = await StartAsync();
        // Two hosts with their own clocks: the guest cancels the evening before, the desk checks in at 14:00 (with one clock the two are never both eligible, so the loser could only lose on the date rule).
        using var cancelHost = ManageHost(builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FixedTime(Local(CheckIn.AddDays(-1), "20:00")))));
        using var checkInHost = ManageHost(
            builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FixedTime(Local(CheckIn, "14:00")))),
            (AdminCalendarAccess.ModeKey, nameof(AdminCalendarAccessMode.Staff)),
            ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"));
        using var cancelClient = Https(cancelHost);
        using var staffClient = checkInHost.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });

        var rooms = hold ? 1 : 2;
        var (id, token) = hold ? await HoldWithTokenAsync(rig, "race-1") : await BookAsync(rig, "race-1", rooms);
        await AssignEveryUnitAsync(rig, id, rooms);
        var version = await VersionAsync(rig, id, await Login(rig, Desk));
        var deskCookie = await LoginOnAsync(staffClient, Desk);
        var sold = await SoldStateAsync();
        var availableBefore = await AvailableRoomsAsync(rig.Guest, "DLX-KING");
        Assert.Equal(rooms, await EffectiveSegmentsAsync());
        var key = hold
            ? BookingAdvisoryLockKeys.ForHoldTransition(await ScalarAsync<Guid>($"""SELECT "SourceHoldId" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""))
            : BookingAdvisoryLockKeys.ForReservationTransition(id);

        await using var blocker = await HoldAdvisoryAsync(key);
        Task<HttpResponseMessage> CancelTask() => GuestCancelAsync(cancelClient, id, token);
        Task<HttpResponseMessage> CheckInTask() => staffClient.SendAsync(Req(HttpMethod.Post, Url(PropertyId, id), new { expectedVersion = version }, deskCookie));

        var first = checkInFirst ? CheckInTask() : CancelTask();
        await WaitForWaitersAsync(key, 1); // PostgreSQL reports the first request waiting on this very key, so it is first in the queue
        var second = checkInFirst ? CancelTask() : CheckInTask();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);

        var responses = await Task.WhenAll(first, second);
        var checkInResponse = checkInFirst ? responses[0] : responses[1];
        var cancelResponse = checkInFirst ? responses[1] : responses[0];

        if (checkInFirst)
        {
            Assert.Equal(HttpStatusCode.OK, checkInResponse.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, cancelResponse.StatusCode);
            Assert.Contains("already checked in", await cancelResponse.Content.ReadAsStringAsync()); // refused by the state under the lock, not by the clock
            Assert.Equal(1, await CheckedInCountAsync());
            Assert.Equal("Confirmed", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
            Assert.Equal(sold, await SoldStateAsync()); // demand, nights and every assignment segment stay as sold
            Assert.Equal(availableBefore, await AvailableRoomsAsync(rig.Guest, "DLX-KING"));
            Assert.Equal(rooms, await EffectiveSegmentsAsync());
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, checkInResponse.StatusCode);
            Assert.Contains("cancelled", await checkInResponse.Content.ReadAsStringAsync());
            Assert.Equal(0, await CheckedInCountAsync());
            Assert.Equal("Cancelled", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
            Assert.Equal(0, await EffectiveSegmentsAsync()); // the existing cleanup released every assignment
            Assert.Equal(availableBefore + rooms, await AvailableRoomsAsync(rig.Guest, "DLX-KING")); // and the sold rooms are free again
        }
    }

    /// <summary>The version of a row written by someone who does NOT hold the transition lock (a maintenance edit, say): the check-in locks the row in its read, so it waits for that writer and then refuses its now-stale version.</summary>
    [Fact]
    public async Task A_writer_outside_the_transition_lock_cannot_slip_between_the_version_test_and_the_write()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "rowlock-1");
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        var desk = await Login(rig, Desk);
        var version = await VersionAsync(rig, id, desk);

        await using var writer = new NpgsqlConnection(Factory.ConnectionString);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var update = new NpgsqlCommand($"""UPDATE "Reservations" SET "Email" = "Email" WHERE "Id" = '{id}'""", writer, transaction))
        {
            await update.ExecuteNonQueryAsync();
        }

        var attempt = CheckInAsync(rig, id, version, desk);
        using (var timeout = new CancellationTokenSource(Limit))
        {
            while (await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'transactionid' AND NOT granted""") == 0)
            {
                await Task.Delay(50, timeout.Token);
            }
        }

        Assert.False(attempt.IsCompleted); // waiting on the row, not on the advisory lock nobody holds
        await transaction.CommitAsync();
        var response = await attempt;

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("changed since it was read", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await CheckedInCountAsync());
        var current = await VersionAsync(rig, id, desk);
        Assert.NotEqual(version, current);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, id, current, desk)).StatusCode); // the re-read version goes through
    }

    private async Task AssignEveryUnitAsync(Rig rig, Guid reservationId, int rooms)
    {
        var units = (await ScalarAsync<string>($"""SELECT string_agg("Id"::text, ',' ORDER BY "Id") AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{reservationId}'""")).Split(',');
        Assert.Equal(rooms, units.Length);
        var desk = await Login(rig, Desk);
        for (var index = 0; index < units.Length; index++)
        {
            var room = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PhysicalRooms" WHERE "RoomTypeId" = '{DeluxeId}' AND "PropertyId" = '{PropertyId}' ORDER BY "RoomNumber" OFFSET {index} LIMIT 1""");
            var response = await rig.Staff.SendAsync(Req(
                HttpMethod.Post, $"/api/admin/v1/properties/{PropertyId}/reservation-assignments",
                new { reservationUnitId = Guid.Parse(units[index]), physicalRoomId = room, startDate = CheckIn, endDate = CheckIn.AddDays(1) }, desk));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
    }

    // ---- the guest's arrival estimate -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Direct_arrival_estimate_is_writable_before_check_in_and_a_conflict_with_the_existing_contract_after()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "eta-1");
        Factory.Clock.UtcNow = Local(CheckIn, "13:00"); // the link and the session are short-lived: issue them near the stay
        var link = await IssueLinkAsync(rig.Host, id);
        var exchange = await ExchangeAsync(rig.Guest, id, link);
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
        var cookie = CookieHeader(CookieValue(exchange)!);

        Assert.Equal(HttpStatusCode.OK, (await SetArrivalAsync(rig.Guest, id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "10:00" }, cookie: cookie)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, id, await VersionAsync(rig, id, desk), desk)).StatusCode);
        var untouched = await UntouchedStateAsync();

        var write = await SetArrivalAsync(rig.Guest, id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "20:00" }, cookie: cookie);

        Assert.Equal(HttpStatusCode.Conflict, write.StatusCode);
        Assert.Equal("reservation.arrival-not-changeable", Code(await JsonAsync(write)));
        Assert.Equal("10:00", Time(await JsonAsync(await GetManageAsync(rig.Guest, id, cookie)))); // still readable, and unchanged
        Assert.Equal(untouched, await UntouchedStateAsync());
    }

    [Theory]
    [InlineData(true)] // the check-in wins the transition lock: the waiting arrival update must see it
    [InlineData(false)] // the arrival update wins: the check-in then goes through
    public async Task An_arrival_update_and_a_check_in_serialize_on_the_reservation_lock(bool checkInFirst)
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "eta-race");
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        var exchange = await ExchangeAsync(rig.Guest, id, await IssueLinkAsync(rig.Host, id));
        var cookie = CookieHeader(CookieValue(exchange)!);
        var desk = await Login(rig, Desk);
        var version = await VersionAsync(rig, id, desk);
        var key = BookingAdvisoryLockKeys.ForReservationTransition(id);

        await using var blocker = await HoldAdvisoryAsync(key);
        using var guest2 = Https(rig.Host);
        Task<HttpResponseMessage> Arrival() => SetArrivalAsync(guest2, id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "20:00" }, cookie: cookie);
        Task<HttpResponseMessage> Check() => CheckInAsync(rig, id, version, desk);
        var first = checkInFirst ? Check() : Arrival();
        await WaitForWaitersAsync(key, 1);
        var second = checkInFirst ? Arrival() : Check();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);

        var responses = await Task.WhenAll(first, second);
        var checkIn = checkInFirst ? responses[0] : responses[1];
        var arrival = checkInFirst ? responses[1] : responses[0];
        Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode); // the arrival update never blocks a check-in: it writes ReservationArrivalEstimates, not the Reservation row, so the version holds
        Assert.Equal(checkInFirst ? HttpStatusCode.Conflict : HttpStatusCode.OK, arrival.StatusCode);
        Assert.Equal(1, await CheckedInCountAsync());
        Assert.Equal(checkInFirst ? 0 : 1, await CountAsync("ReservationArrivalEstimates"));
    }
}
