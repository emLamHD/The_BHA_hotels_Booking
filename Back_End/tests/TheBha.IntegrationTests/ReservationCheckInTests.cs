using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TheBha.Api;
using TheBha.Api.Authentication;
using TheBha.Domain.Properties;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR10A: Staff record a check-in on a Hold-sourced and a Direct Reservation. Real PostgreSQL, the real Staff login and membership checks, a controllable clock, and two independent hosts for the
/// race with the public cancellation. The Property is the seeded Asia/Ho_Chi_Minh one (check-in 14:00, check-out 12:00); the stay is one night starting <see cref="DirectReservationTestSupport.CheckIn"/>.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class ReservationCheckInTests(PostgreSqlWebApplicationFactory factory) : ReservationManagementTestSupport(factory), IAsyncLifetime
{
    private DateTimeOffset _clockAtStart;

    // The factory's clock is shared by every test class: put it back, or a later class that logs in at this clock and then jumps it (a Staff session is short-lived) is refused with 401.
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

    private const string Desk = "desk@example.com";
    private const string Manager = "manager@example.com";
    private const string Outsider = "outsider@example.com";
    private static readonly string StaffPassword = $"A!a1{Guid.NewGuid():N}";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>The Property-local wall time <paramref name="local"/> (UTC+7, no DST) as the UTC instant the clock must show.</summary>
    private static DateTimeOffset Local(DateOnly day, string time) => new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(time)), TimeSpan.FromHours(7)).ToUniversalTime();

    private sealed record Rig(WebApplicationFactory<Program> Host, HttpClient Staff, HttpClient Guest, Guid OtherPropertyId) : IDisposable
    {
        public void Dispose()
        {
            Staff.Dispose();
            Guest.Dispose();
            Host.Dispose();
        }
    }

    private async Task<Rig> StartAsync(AdminCalendarAccessMode mode = AdminCalendarAccessMode.Staff, Action<IWebHostBuilder>? configure = null)
    {
        await SeedAsync();
        var host = ManageHost(configure, (AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"));
        var other = new Property(Guid.NewGuid(), "Other Hotel", "other-hotel-pr10a", null, "2 Street", "Hue", "Vietnam", "Asia/Ho_Chi_Minh", new TimeOnly(14, 0), new TimeOnly(12, 0), true, FixedUtc);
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

    /// <summary>A fresh Staff session at the clock's current time (a session is short-lived and the tests move the clock by days).</summary>
    private static Task<string> Login(Rig rig, string email) => LoginAsync(rig.Staff, email);

    private static async Task<string> LoginAsync(HttpClient client, string email)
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

    private async Task<(Guid Id, string Token)> DirectAsync(Rig rig, string key, int rooms = 1) =>
        await BookAsync(rig, key, rooms);

    private async Task<(Guid Id, string Token)> BookAsync(Rig rig, string key, int rooms)
    {
        var token = NewToken();
        var response = await PostAsync(rig.Guest, key, Body(rooms: rooms, total: 1_500_000m * rooms), token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await JsonAsync(response)).GetProperty("reservationId").GetGuid(), token);
    }

    private async Task<(Guid Id, string Token)> HoldReservationAsync(Rig rig, string key)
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

    /// <summary>Everything a check-in must leave exactly as it was: the sold nights, units, assignments, inventory, folio, holds and board events.</summary>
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

    // ---- 1. who may check in, and exactly one result -------------------------------------------------------------------------

    [Fact]
    public async Task FrontDesk_and_Manager_check_in_a_Direct_and_a_Hold_reservation_once_and_a_retry_changes_nothing()
    {
        using var rig = await StartAsync();
        var direct = await DirectAsync(rig, "direct-1");
        var hold = await HoldReservationAsync(rig, "hold-1");
        var sold = await SoldStateAsync();
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        var deskId = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "StaffAccounts" WHERE "NormalizedEmail" = '{Desk.ToUpperInvariant()}'""");
        var managerId = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "StaffAccounts" WHERE "NormalizedEmail" = '{Manager.ToUpperInvariant()}'""");

        var directVersion = await VersionAsync(rig, direct.Id, await Login(rig, Desk));
        var first = await CheckInAsync(rig, direct.Id, directVersion, await Login(rig, Desk));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = await JsonAsync(first);
        Assert.False(firstBody.GetProperty("replayed").GetBoolean());
        Assert.Equal(Factory.Clock.UtcNow, firstBody.GetProperty("checkedInAtUtc").GetDateTimeOffset());
        Assert.Equal(deskId, await ScalarAsync<Guid>($"""SELECT "CheckedInByStaffId" AS "Value" FROM "Reservations" WHERE "Id" = '{direct.Id}'"""));

        // A retry (same version, a stale one, a made-up one) is a 200 that says it is a replay, with the original time; nothing is written, and the clock having moved changes nothing.
        Factory.Clock.UtcNow = Local(CheckIn, "18:00");
        foreach (var version in new[] { directVersion, directVersion + 1, 0u })
        {
            var retry = await CheckInAsync(rig, direct.Id, version, await Login(rig, Manager));
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            var retryBody = await JsonAsync(retry);
            Assert.True(retryBody.GetProperty("replayed").GetBoolean());
            Assert.Equal(firstBody.GetProperty("checkedInAtUtc").GetDateTimeOffset(), retryBody.GetProperty("checkedInAtUtc").GetDateTimeOffset());
        }

        Assert.Equal(deskId, await ScalarAsync<Guid>($"""SELECT "CheckedInByStaffId" AS "Value" FROM "Reservations" WHERE "Id" = '{direct.Id}'""")); // the Manager's retries did not take over the audit
        Assert.Equal(1, await CheckedInCountAsync());

        // The same for a Hold-sourced Reservation, by a Manager.
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        var holdChecked = await CheckInAsync(rig, hold.Id, await VersionAsync(rig, hold.Id, await Login(rig, Manager)), await Login(rig, Manager));
        Assert.Equal(HttpStatusCode.OK, holdChecked.StatusCode);
        Assert.Equal(managerId, await ScalarAsync<Guid>($"""SELECT "CheckedInByStaffId" AS "Value" FROM "Reservations" WHERE "Id" = '{hold.Id}'"""));
        Assert.Equal(2, await CheckedInCountAsync());

        var state = await JsonAsync(await ReadAsync(rig, hold.Id, await Login(rig, Desk)));
        Assert.Equal("Confirmed", state.GetProperty("status").GetString()); // the public status contract is unchanged
        Assert.Equal("Hold", state.GetProperty("source").GetString());
        Assert.NotEqual(JsonValueKind.Null, state.GetProperty("checkedInAtUtc").ValueKind);
        Assert.Equal(sold, await SoldStateAsync()); // no night, unit, inventory, folio, event or activity moved
    }

    [Fact]
    public async Task A_refusal_creates_no_check_in_and_leaves_the_reservation_as_it_was()
    {
        using var rig = await StartAsync();
        var (id, _) = await DirectAsync(rig, "refuse-1");
        var (otherId, otherToken) = await DirectAsync(rig, "refuse-2");
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");
        var version = await VersionAsync(rig, id, await Login(rig, Desk));

        // Stale version (a version the Reservation never had).
        Assert.Equal(HttpStatusCode.Conflict, (await CheckInAsync(rig, id, version + 1, await Login(rig, Desk))).StatusCode);
        // No session, a staff member with no membership at this Property, and a Property the staff member belongs to but this Reservation does not.
        Assert.Equal(HttpStatusCode.Unauthorized, (await CheckInAsync(rig, id, version, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await CheckInAsync(rig, id, version, await Login(rig, Outsider))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await CheckInAsync(rig, id, version, await Login(rig, Outsider), rig.OtherPropertyId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await CheckInAsync(rig, Guid.NewGuid(), version, await Login(rig, Desk))).StatusCode);
        // A session that has expired.
        var aging = await Login(rig, Desk);
        Factory.Clock.UtcNow = Factory.Clock.UtcNow.AddDays(400);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CheckInAsync(rig, id, version, aging)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");
        // Reading is refused the same way.
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadAsync(rig, id, await Login(rig, Outsider))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReadAsync(rig, id, await Login(rig, Outsider), rig.OtherPropertyId)).StatusCode);
        // The body is the Staff write boundary's: a foreign Origin and a missing expectedVersion are refused before the store.
        using (var foreign = Req(HttpMethod.Post, Url(PropertyId, id), new { expectedVersion = version }, await Login(rig, Desk)))
        {
            foreign.Headers.Remove("Origin");
            foreign.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
            Assert.Equal(HttpStatusCode.Forbidden, (await rig.Staff.SendAsync(foreign)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await rig.Staff.SendAsync(Req(HttpMethod.Post, Url(PropertyId, id), new { }, await Login(rig, Desk)))).StatusCode);

        // A cancelled Reservation cannot be checked in.
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "10:00");
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, otherId, otherToken)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");
        var cancelled = await CheckInAsync(rig, otherId, await VersionAsync(rig, otherId, await Login(rig, Desk)), await Login(rig, Desk));
        Assert.Equal(HttpStatusCode.Conflict, cancelled.StatusCode);
        Assert.Contains("cancelled", await cancelled.Content.ReadAsStringAsync());

        Assert.Equal(0, await CheckedInCountAsync());
        Assert.Equal(version, await VersionAsync(rig, id, await Login(rig, Desk)));
    }

    [Fact]
    public async Task The_route_does_not_exist_in_LocalGate_and_creates_nothing()
    {
        using var rig = await StartAsync(AdminCalendarAccessMode.LocalGate, builder => builder.UseSetting(AdminCalendarAccess.ModeKey, nameof(AdminCalendarAccessMode.LocalGate)));
        var (id, _) = await DirectAsync(rig, "gate-1");
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");

        Assert.Equal(HttpStatusCode.NotFound, (await CheckInAsync(rig, id, 1, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReadAsync(rig, id, null)).StatusCode);
        Assert.Equal(0, await CheckedInCountAsync());
    }

    // ---- 2. the time window ---------------------------------------------------------------------------------------------------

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
        var (id, _) = await DirectAsync(rig, "window-1");
        var version = await VersionAsync(rig, id, await Login(rig, Desk));
        var sold = await SoldStateAsync();
        var nights = await ScalarAsync<string>($"""SELECT string_agg("StayDate"::text, ',' ORDER BY "StayDate") AS "Value" FROM "ReservationUnitNights" """);
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(dayOffset), time);

        var response = await CheckInAsync(rig, id, version, await Login(rig, Desk));

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, await CheckedInCountAsync());
        Assert.Equal(sold, await SoldStateAsync());
        Assert.Equal(nights, await ScalarAsync<string>($"""SELECT string_agg("StayDate"::text, ',' ORDER BY "StayDate") AS "Value" FROM "ReservationUnitNights" """));
        Assert.Equal(CheckIn.ToString("yyyy-MM-dd"), nights);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal(Factory.Clock.UtcNow, (await JsonAsync(response)).GetProperty("checkedInAtUtc").GetDateTimeOffset());
        }
    }

    // ---- 3. cancellation: the guard, and the race -------------------------------------------------------------------------------

    [Fact]
    public async Task A_checked_in_reservation_is_refused_by_the_public_cancel_by_the_check_in_guard_and_not_by_the_date_rule()
    {
        using var rig = await StartAsync();
        var (id, token) = await DirectAsync(rig, "guard-1");
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, id, await VersionAsync(rig, id, await Login(rig, Desk)), await Login(rig, Desk))).StatusCode);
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
    public async Task Public_reads_legacy_rows_and_a_guest_cancel_with_its_replay_behave_as_before_for_a_reservation_that_is_not_checked_in()
    {
        using var rig = await StartAsync();
        var (id, token) = await DirectAsync(rig, "legacy-1");
        // A legacy row is exactly a row with both columns NULL; it reads as not checked in and cancels as before.
        Assert.Equal(0, await CheckedInCountAsync());
        Assert.Equal("null", (await JsonAsync(await ReadAsync(rig, id, await Login(rig, Desk)))).GetProperty("checkedInAtUtc").ValueKind.ToString().ToLowerInvariant());
        var read = await rig.Guest.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/api/v1/reservations/{id}") { Headers = { { "X-Booking-Access-Token", token } } });
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("Confirmed", (await JsonAsync(read)).GetProperty("status").GetString());

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "10:00");
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, id, token)).StatusCode);
        var replay = await GuestCancelAsync(rig.Guest, id, token);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("Cancelled", (await JsonAsync(replay)).GetProperty("status").GetString());
        Assert.Equal(0, await CheckedInCountAsync());
    }

    [Theory]
    [InlineData(true, false)] // the check-in takes the lock first, Direct (two rooms)
    [InlineData(false, false)] // the cancellation takes the lock first, Direct (two rooms)
    [InlineData(true, true)] // the same for a Hold-sourced Reservation, whose lock is the Hold's
    [InlineData(false, true)]
    public async Task A_check_in_and_a_public_cancel_racing_for_one_reservation_change_it_once_and_the_loser_is_refused(bool checkInFirst, bool hold)
    {
        using var rig = await StartAsync();
        // The two requests run on two hosts with their own clocks: the guest cancels the evening before, the desk checks in at 14:00 (with one clock they are never both eligible).
        var cancelClock = new FixedTime(Local(CheckIn.AddDays(-1), "20:00"));
        var checkInClock = new FixedTime(Local(CheckIn, "14:00"));
        using var cancelHost = ManageHost(builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(cancelClock)));
        using var checkInHost = ManageHost(
            builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(checkInClock)),
            (AdminCalendarAccess.ModeKey, nameof(AdminCalendarAccessMode.Staff)));
        using var cancelClient = Https(cancelHost);
        using var staffClient = checkInHost.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });

        var rooms = hold ? 1 : 2;
        var (id, token) = hold ? await HoldReservationAsync(rig, "race-1") : await DirectAsync(rig, "race-1", rooms: 2);
        var assigned = await AssignAsync(rig, id);
        var version = await VersionAsync(rig, id, await Login(rig, Desk));
        var deskCookie = await LoginAsync(staffClient, Desk);
        var sold = await SoldStateAsync();
        var availableBefore = await AvailableRoomsAsync(rig.Guest, "DLX-KING");

        await using var blocker = new NpgsqlConnection(Factory.ConnectionString);
        await blocker.OpenAsync();
        var holdId = hold ? await ScalarAsync<Guid>($"""SELECT "SourceHoldId" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""") : Guid.Empty;
        var key = hold ? BookingAdvisoryLockKeys.ForHoldTransition(holdId) : BookingAdvisoryLockKeys.ForReservationTransition(id);
        await using (var lockCommand = new NpgsqlCommand($"SELECT pg_advisory_lock({key})", blocker))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }

        Task<HttpResponseMessage> CancelTask() => GuestCancelAsync(cancelClient, id, token);
        Task<HttpResponseMessage> CheckInTask() => staffClient.SendAsync(Req(HttpMethod.Post, Url(PropertyId, id), new { expectedVersion = version }, deskCookie));

        var first = checkInFirst ? CheckInTask() : CancelTask();
        await WaitForWaitersAsync(1);
        var second = checkInFirst ? CancelTask() : CheckInTask();
        await WaitForWaitersAsync(2);
        await using (var unlock = new NpgsqlCommand($"SELECT pg_advisory_unlock({key})", blocker))
        {
            await unlock.ExecuteNonQueryAsync();
        }

        var responses = await Task.WhenAll(first, second);
        var checkInResponse = checkInFirst ? responses[0] : responses[1];
        var cancelResponse = checkInFirst ? responses[1] : responses[0];

        if (checkInFirst)
        {
            Assert.Equal(HttpStatusCode.OK, checkInResponse.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, cancelResponse.StatusCode);
            Assert.Equal(1, await CheckedInCountAsync());
            Assert.Equal("Confirmed", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
            Assert.Equal(sold, await SoldStateAsync()); // demand, nights and the assignment segment (two rooms) stay as sold
            Assert.Equal(availableBefore, await AvailableRoomsAsync(rig.Guest, "DLX-KING"));
            Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegments" WHERE "Status" = 'Effective' """));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, checkInResponse.StatusCode);
            Assert.Equal(0, await CheckedInCountAsync());
            Assert.Equal("Cancelled", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
            Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegments" WHERE "Status" = 'Effective' """)); // the existing cleanup released the assignment
            Assert.Equal(availableBefore + rooms, await AvailableRoomsAsync(rig.Guest, "DLX-KING")); // and the sold rooms are free again
        }

        Assert.NotEqual(Guid.Empty, assigned);
    }

    private async Task<Guid> AssignAsync(Rig rig, Guid reservationId)
    {
        var unit = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{reservationId}' ORDER BY "Id" LIMIT 1""");
        var room = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PhysicalRooms" WHERE "RoomTypeId" = '{DeluxeId}' AND "PropertyId" = '{PropertyId}' ORDER BY "RoomNumber" LIMIT 1""");
        var response = await rig.Staff.SendAsync(Req(
            HttpMethod.Post, $"/api/admin/v1/properties/{PropertyId}/reservation-assignments",
            new { reservationUnitId = unit, physicalRoomId = room, startDate = CheckIn, endDate = CheckIn.AddDays(1) }, await Login(rig, Desk)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("id").GetGuid();
    }

    private async Task WaitForWaitersAsync(int count)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted""") < count)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed class FixedTime(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }

    // ---- 4. the guest's arrival estimate ---------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Direct_arrival_estimate_is_writable_before_check_in_and_a_conflict_with_the_existing_contract_after()
    {
        using var rig = await StartAsync();
        var (id, _) = await DirectAsync(rig, "eta-1");
        Factory.Clock.UtcNow = Local(CheckIn, "13:00"); // the link and the session are short-lived: issue them near the stay
        var link = await IssueLinkAsync(rig.Host, id);
        var exchange = await ExchangeAsync(rig.Guest, id, link);
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
        var cookie = CookieHeader(CookieValue(exchange)!);
        var arrival = new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "10:00" };

        Assert.Equal(HttpStatusCode.OK, (await SetArrivalAsync(rig.Guest, id, arrival, cookie: cookie)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, id, await VersionAsync(rig, id, await Login(rig, Desk)), await Login(rig, Desk))).StatusCode);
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
        var (id, _) = await DirectAsync(rig, "eta-race");
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        var exchange = await ExchangeAsync(rig.Guest, id, await IssueLinkAsync(rig.Host, id));
        var cookie = CookieHeader(CookieValue(exchange)!);
        var version = await VersionAsync(rig, id, await Login(rig, Desk));

        await using var blocker = new NpgsqlConnection(Factory.ConnectionString);
        await blocker.OpenAsync();
        var key = BookingAdvisoryLockKeys.ForReservationTransition(id);
        await using (var lockCommand = new NpgsqlCommand($"SELECT pg_advisory_lock({key})", blocker))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }

        using var guest2 = Https(rig.Host);
        Task<HttpResponseMessage> Arrival() => SetArrivalAsync(guest2, id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "20:00" }, cookie: cookie);
        var desk = await Login(rig, Desk);
        Task<HttpResponseMessage> Check() => CheckInAsync(rig, id, version, desk);
        var first = checkInFirst ? Check() : Arrival();
        await WaitForWaitersAsync(1);
        var second = checkInFirst ? Arrival() : Check();
        await WaitForWaitersAsync(2);
        await using (var unlock = new NpgsqlCommand($"SELECT pg_advisory_unlock({key})", blocker))
        {
            await unlock.ExecuteNonQueryAsync();
        }

        var responses = await Task.WhenAll(first, second);
        var checkIn = checkInFirst ? responses[0] : responses[1];
        var arrival = checkInFirst ? responses[1] : responses[0];
        Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode); // the arrival update never blocks a check-in (it does not move the version)
        Assert.Equal(checkInFirst ? HttpStatusCode.Conflict : HttpStatusCode.OK, arrival.StatusCode);
        Assert.Equal(1, await CheckedInCountAsync());
        Assert.Equal(checkInFirst ? 0 : 1, await CountAsync("ReservationArrivalEstimates"));
    }
}
