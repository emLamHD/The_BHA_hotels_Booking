using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Api;
using TheBha.Domain.Bookings;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR10B: Staff (Manager) confirm a no-show. A partial of <see cref="ReservationCheckInTests"/>, so it shares its rig, logins and lock helpers. Real PostgreSQL, the Property's wall clock (UTC+7: the
/// 22:00 cut-off of the check-in date is 15:00Z), a pilot list that names the seeded Property, and independent hosts for every race. The public cancellation only runs the evening before; the no-show only from 22:00.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private const string NoShowPilotKey = "Booking:NoShow:PropertyIds:0";
    private const string Why = "Called twice and left a message; the guest did not come";

    private static string NoShowUrl(Guid property, Guid reservation) => $"/api/admin/v1/properties/{property}/reservations/{reservation}/no-show";

    private static Task<HttpResponseMessage> NoShowAsync(HttpClient client, Guid reservation, uint version, string? cookie, string reason = Why, Guid? property = null) =>
        client.SendAsync(Req(HttpMethod.Post, NoShowUrl(property ?? PropertyId, reservation), new { expectedVersion = version, reason }, cookie));

    /// <summary>A host with the Direct sale switch OFF (a no-show ends an existing booking; it must not depend on whether new ones are taken) and the pilot on, unless <paramref name="pilot"/> is false.</summary>
    private HttpClient SaleOffClient(AdminCalendarAccessMode mode = AdminCalendarAccessMode.Staff, bool pilot = true)
    {
        var host = Host(false, null, [(AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"), .. pilot ? [(NoShowPilotKey, PropertyId.ToString())] : Array.Empty<(string, string)>()]);
        return host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
    }

    private async Task<(Guid Id, string Token)> BookingAsync(Rig rig, bool hold, string key, int rooms = 1, int nights = 1, int startOffset = 3)
    {
        if (hold)
        {
            return await HoldWithTokenAsync(rig, key);
        }

        var token = NewToken();
        var response = await PostAsync(rig.Guest, key, Body(rooms: rooms, nights: nights, startOffset: startOffset, total: 1_500_000m * rooms * nights), token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await JsonAsync(response)).GetProperty("reservationId").GetGuid(), token);
    }

    private async Task<string> StatusAsync(Guid id) => await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""");

    private Task<long> NoShowCountAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "Reservations" WHERE "NoShowAtUtc" IS NOT NULL""");

    private Task<long> CommittedNightsAsync(Guid id) => ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "ReservationUnitNights" n JOIN "ReservationUnits" u ON u."Id" = n."ReservationUnitId" WHERE u."ReservationId" = '{id}' AND u."CommitmentStatus" = 'Committed'""");

    // ---- the command: who, when, and what it writes -----------------------------------------------------------------------------

    [Fact]
    public async Task OpenApi_publishes_the_no_show_POST_and_its_two_schemas()
    {
        using var rig = await StartAsync();
        var swagger = await rig.Staff.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var route = Assert.Single(swagger.GetProperty("paths").EnumerateObject(), path => path.Name.EndsWith("/no-show", StringComparison.Ordinal));
        Assert.Equal(["post"], route.Value.EnumerateObject().Select(operation => operation.Name).ToArray());
        var schemas = swagger.GetProperty("components").GetProperty("schemas");
        string[] Fields(string schema) => schemas.GetProperty(schema).GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["expectedVersion", "reason"], Fields("NoShowReservationRequest")); // no actor, no time, no deadline
        Assert.Equal(["deadlineUtc", "noShowAtUtc", "outcome", "replayed", "reservationId", "version"], Fields("AdminReservationNoShowResponse"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_manager_confirms_a_no_show_it_ends_the_commitment_and_frees_the_rooms_and_a_retry_changes_nothing(bool hold)
    {
        using var rig = await StartAsync();
        var rooms = hold ? 1 : 2;
        var (id, token) = await BookingAsync(rig, hold, "ns-1", rooms);
        await AssignEveryUnitAsync(rig, id, rooms);
        var nights = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "ReservationUnitNights" """);
        var folio = await CountAsync("FolioEntries");
        var availableBefore = await AvailableRoomsAsync(rig.Guest, "DLX-KING");
        Factory.Clock.UtcNow = Local(CheckIn, "22:00").AddTicks(1234567); // sub-microsecond on purpose; "exactly 22:00" is due
        using var sale = SaleOffClient();
        var manager = await LoginOnAsync(sale, Manager);
        var managerId = await StaffIdAsync(Manager);
        var version = (await JsonAsync(await sale.SendAsync(Req(HttpMethod.Get, Url(PropertyId, id), null, manager)))).GetProperty("version").GetUInt32();

        var response = await NoShowAsync(sale, id, version, manager, $"  {Why}  ");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        var body = await JsonAsync(response);
        Assert.Equal("NoShow", body.GetProperty("outcome").GetString());
        Assert.False(body.GetProperty("replayed").GetBoolean());
        var stored = await ScalarAsync<DateTimeOffset>($"""SELECT "NoShowAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""");
        Assert.Equal(stored, body.GetProperty("noShowAtUtc").GetDateTimeOffset()); // the DB value, microsecond precision
        Assert.Equal(Factory.Clock.UtcNow.UtcTicks - Factory.Clock.UtcNow.UtcTicks % 10, stored.UtcTicks);
        Assert.Equal(Local(CheckIn, "22:00"), body.GetProperty("deadlineUtc").GetDateTimeOffset());
        Assert.Equal(stored, await ScalarAsync<DateTimeOffset>($"""SELECT "CancelledAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        Assert.Equal("Cancelled", await StatusAsync(id)); // the commercial status set is unchanged: a no-show is a cancelled booking...
        Assert.Equal(managerId, await ScalarAsync<Guid>($"""SELECT "NoShowByStaffId" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        Assert.Equal(Why, await ScalarAsync<string>($"""SELECT "NoShowReason" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")); // trimmed
        Assert.Equal(Reservation.NoShowPublicReason, await ScalarAsync<string>($"""SELECT "CancellationReason" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        Assert.Equal(await XminAsync(id), body.GetProperty("version").GetUInt32());
        // ...whose units left Committed, every night, price and the folio kept, and every assignment released by the existing cleanup, in the Staff member's name.
        Assert.Equal(0, await CommittedNightsAsync(id));
        Assert.Equal(nights, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "ReservationUnitNights" """));
        Assert.Equal(folio, await CountAsync("FolioEntries"));
        Assert.Equal(0, await EffectiveSegmentsAsync());
        Assert.Equal(rooms, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' AND "ActorReference" = 'staff:{managerId:D}' AND "Reason" = 'No-show'"""));
        Assert.Equal(rooms, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' AND "Action" = 'Cancelled' AND "ActorStaffId" = '{managerId}'""")); // one board event per unit, by a Staff actor
        Assert.DoesNotContain(Why, await ScalarAsync<string>("""SELECT string_agg("TitleSnapshot", '|') AS "Value" FROM "AdminActivities" """));

        // The guest-facing contracts: cancelled, with the fixed text, never the Staff reason; and the guest's own cancel is the existing replay, with no second cleanup.
        var guestRead = await rig.Guest.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/api/v1/reservations/{id}") { Headers = { { "X-Booking-Access-Token", token } } });
        var guestText = await guestRead.Content.ReadAsStringAsync();
        Assert.Contains("Cancelled", guestText);
        Assert.Contains(Reservation.NoShowPublicReason, guestText);
        Assert.DoesNotContain("Called twice", guestText);
        var cleanup = (await CountAsync("RoomOccupancySegmentAudits"), await CountAsync("AdminActivities"));
        var guestCancel = await GuestCancelAsync(rig.Guest, id, token);
        Assert.Equal(HttpStatusCode.OK, guestCancel.StatusCode);
        Assert.Equal(Reservation.NoShowPublicReason, (await JsonAsync(guestCancel)).GetProperty("cancellationReason").GetString());
        Assert.Equal(cleanup, (await CountAsync("RoomOccupancySegmentAudits"), await CountAsync("AdminActivities")));

        // The rooms can be sold again.
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-2), "10:00");
        Assert.Equal(availableBefore + rooms, await AvailableRoomsAsync(rig.Guest, "DLX-KING"));

        // A retry (same version, a stale one, another reason), days later: 200 and replayed, the original time, deadline and version; nothing is written.
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(3), "09:00");
        manager = await LoginOnAsync(sale, Manager);
        var before = await WrittenStateAsync();
        foreach (var (sent, reason) in new[] { (version, Why), (version - 1, "another reason"), (uint.MaxValue, Why) })
        {
            var retry = await JsonAsync(await NoShowAsync(sale, id, sent, manager, reason));
            Assert.True(retry.GetProperty("replayed").GetBoolean());
            Assert.Equal(stored, retry.GetProperty("noShowAtUtc").GetDateTimeOffset());
            Assert.Equal(body.GetProperty("deadlineUtc").GetDateTimeOffset(), retry.GetProperty("deadlineUtc").GetDateTimeOffset());
            Assert.Equal(body.GetProperty("version").GetUInt32(), retry.GetProperty("version").GetUInt32());
        }

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(Why, await ScalarAsync<string>($"""SELECT "NoShowReason" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")); // the audit was not rewritten
        // The check-in cannot take it back.
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.Conflict, (await CheckInAsync(rig, id, await VersionAsync(rig, id, desk), desk)).StatusCode);
        Assert.Equal(1, await NoShowCountAsync());
    }

    [Fact]
    public async Task A_no_show_is_refused_for_every_wrong_actor_place_input_and_state_and_writes_nothing()
    {
        using var rig = await StartAsync();
        var (cancelled, cancelToken) = await BookAsync(rig, "ref-3");
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, cancelled, cancelToken)).StatusCode); // before the check-in date, as the guest may; it frees the room for the two below
        var (id, _) = await BookAsync(rig, "ref-1");
        var (checkedIn, _) = await BookAsync(rig, "ref-2");
        Factory.Clock.UtcNow = Local(CheckIn, "22:00").AddSeconds(-1); // 21:59:59
        var desk = await Login(rig, Desk);
        var manager = await Login(rig, Manager);
        var outsider = await Login(rig, Outsider);
        var aging = await Login(rig, Manager);
        var version = await VersionAsync(rig, id, manager);
        using var closed = SaleOffClient(pilot: false);
        var closedManager = await LoginOnAsync(closed, Manager);
        using var gate = SaleOffClient(AdminCalendarAccessMode.LocalGate);
        var before = await WrittenStateAsync();

        Assert.Equal(HttpStatusCode.Conflict, (await NoShowAsync(rig.Staff, id, version, manager)).StatusCode); // one second before 22:00
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        Assert.Equal(HttpStatusCode.Forbidden, (await NoShowAsync(rig.Staff, id, version, desk)).StatusCode); // FrontDesk checks in, and is refused this
        Assert.Equal(HttpStatusCode.Unauthorized, (await NoShowAsync(rig.Staff, id, version, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await NoShowAsync(rig.Staff, id, version, outsider)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await NoShowAsync(rig.Staff, id, version, manager, property: rig.OtherPropertyId)).StatusCode); // a Manager here has no role there
        Assert.Equal(HttpStatusCode.NotFound, (await NoShowAsync(rig.Staff, Guid.NewGuid(), version, manager)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await NoShowAsync(closed, id, version, closedManager)).StatusCode); // a Property outside the pilot
        Assert.Equal(HttpStatusCode.NotFound, (await NoShowAsync(gate, id, version, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await NoShowAsync(rig.Staff, id, version + 1, manager)).StatusCode); // stale
        Assert.Equal(HttpStatusCode.Conflict, (await NoShowAsync(rig.Staff, cancelled, await VersionAsync(rig, cancelled, manager), manager)).StatusCode); // cancelled by the guest, not a no-show

        using (var foreign = Req(HttpMethod.Post, NoShowUrl(PropertyId, id), new { expectedVersion = version, reason = Why }, manager))
        {
            foreign.Headers.Remove("Origin");
            foreign.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
            Assert.Equal(HttpStatusCode.Forbidden, (await rig.Staff.SendAsync(foreign)).StatusCode);
        }

        foreach (var body in new object[] { new { reason = Why }, new { expectedVersion = version }, new { expectedVersion = version, reason = "   " }, new { expectedVersion = version, reason = new string('x', 501) }, new { expectedVersion = "x", reason = Why }, new { expectedVersion = -1, reason = Why }, new { expectedVersion = version, reason = 5 } })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await rig.Staff.SendAsync(Req(HttpMethod.Post, NoShowUrl(PropertyId, id), body, manager))).StatusCode);
        }

        using (var text = Req(HttpMethod.Post, NoShowUrl(PropertyId, id), null, manager))
        {
            text.Content = new StringContent("expectedVersion=1", Encoding.UTF8, "text/plain");
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await rig.Staff.SendAsync(text)).StatusCode);
        }

        Factory.Clock.UtcNow = Factory.Clock.UtcNow.AddDays(400);
        Assert.Equal(HttpStatusCode.Unauthorized, (await NoShowAsync(rig.Staff, id, version, aging)).StatusCode); // a Staff session lasts 8 hours
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(0, await NoShowCountAsync());

        // A guest who has checked in is never a no-show, whatever the clock says.
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        var inState = await WrittenStateAsync();
        var checkedInResponse = await NoShowAsync(rig.Staff, checkedIn, await VersionAsync(rig, checkedIn, manager), manager);
        Assert.Equal(HttpStatusCode.Conflict, checkedInResponse.StatusCode);
        Assert.Contains("checked in", await checkedInResponse.Content.ReadAsStringAsync());
        Assert.Equal(inState, await WrittenStateAsync());
    }

    // ---- the deadline --------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0, "21:59:59", null, HttpStatusCode.Conflict)]
    [InlineData(0, "22:00:00", null, HttpStatusCode.OK)] // exactly the cut-off
    [InlineData(1, "00:30:00", null, HttpStatusCode.OK)] // a later no-show is still due
    [InlineData(0, "23:59:59", "1 01:00", HttpStatusCode.Conflict)] // an approved deadline past midnight has not come
    [InlineData(1, "00:59:59", "1 01:00", HttpStatusCode.Conflict)]
    [InlineData(1, "01:00:00", "1 01:00", HttpStatusCode.OK)] // exactly the approved time, the next calendar day
    [InlineData(0, "22:00:00", "0 21:00", HttpStatusCode.OK)] // an earlier approval never shortens the standard cut-off
    public async Task The_deadline_is_the_later_of_22_00_and_the_approved_time_and_the_guests_own_estimate_never_moves_it(int day, string time, string? approved, HttpStatusCode expected)
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "dl-1");
        // The guest says they will arrive at 00:30 after midnight: information only.
        Factory.Clock.UtcNow = Local(CheckIn, "21:50");
        var exchange = await ExchangeAsync(rig.Guest, id, await IssueLinkAsync(rig.Host, id));
        Assert.Equal(HttpStatusCode.OK, (await SetArrivalAsync(rig.Guest, id, new { arrivalDate = $"{CheckIn.AddDays(1):yyyy-MM-dd}", arrivalTime = "00:30" }, cookie: CookieHeader(CookieValue(exchange)!))).StatusCode);
        string? extended = null;
        if (approved is not null)
        {
            var parts = approved.Split(' ');
            extended = Local(CheckIn.AddDays(int.Parse(parts[0])), parts[1]).ToString("O");
            await ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = timestamptz '{extended}' WHERE "Id" = '{id}'""");
        }

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(day), time);
        var manager = await Login(rig, Manager);
        var version = await VersionAsync(rig, id, manager);
        var response = await NoShowAsync(rig.Staff, id, version, manager);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, await NoShowCountAsync());
        if (expected == HttpStatusCode.OK)
        {
            var expectedDeadline = extended is not null && DateTimeOffset.Parse(extended) > Local(CheckIn, "22:00") ? DateTimeOffset.Parse(extended) : Local(CheckIn, "22:00");
            Assert.Equal(expectedDeadline, (await JsonAsync(response)).GetProperty("deadlineUtc").GetDateTimeOffset());
        }

        // The stay is the one that was booked, whatever hour the no-show was confirmed.
        Assert.Equal((CheckIn, CheckIn.AddDays(1)), (await ScalarAsync<DateOnly>($"""SELECT "CheckIn" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""), await ScalarAsync<DateOnly>($"""SELECT "CheckOut" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")));
    }

    [Fact]
    public async Task After_a_no_show_the_guests_arrival_estimate_is_refused_with_the_existing_contract()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "eta-ns");
        Factory.Clock.UtcNow = Local(CheckIn, "21:55");
        var cookie = CookieHeader(CookieValue(await ExchangeAsync(rig.Guest, id, await IssueLinkAsync(rig.Host, id)))!);
        var manager = await Login(rig, Manager);
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, id, await VersionAsync(rig, id, manager), manager)).StatusCode);
        var untouched = await UntouchedStateAsync();

        var write = await SetArrivalAsync(rig.Guest, id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "23:00" }, cookie: cookie);

        Assert.Equal(HttpStatusCode.Conflict, write.StatusCode);
        Assert.Equal("reservation.arrival-not-changeable", Code(await JsonAsync(write)));
        Assert.Equal(untouched, await UntouchedStateAsync());
    }

    // ---- the races: no-show against check-in and against the public cancel ---------------------------------------------------------------

    [Theory]
    [InlineData(true, false)] // the no-show takes the lock first, Direct (two rooms, both assigned)
    [InlineData(false, false)] // the check-in takes the lock first, Direct
    [InlineData(true, true)] // the same for a Hold-sourced reservation, whose lock is the Hold's
    [InlineData(false, true)]
    public async Task A_no_show_and_a_check_in_racing_for_one_reservation_exclude_each_other(bool noShowFirst, bool hold)
    {
        using var rig = await StartAsync();
        var rooms = hold ? 1 : 2;
        var (id, _) = await BookingAsync(rig, hold, "race-ni", rooms);
        await AssignEveryUnitAsync(rig, id, rooms);
        var sold = await SoldStateAsync();
        var availableBefore = await AvailableRoomsAsync(rig.Guest, "DLX-KING");
        Factory.Clock.UtcNow = Local(CheckIn, "22:30"); // one clock: both the check-in window and the no-show deadline are open
        var (manager, desk) = (await Login(rig, Manager), await Login(rig, Desk));
        var version = await VersionAsync(rig, id, desk);
        var key = hold ? BookingAdvisoryLockKeys.ForHoldTransition(await ScalarAsync<Guid>($"""SELECT "SourceHoldId" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")) : BookingAdvisoryLockKeys.ForReservationTransition(id);

        await using var blocker = await HoldAdvisoryAsync(key);
        Task<HttpResponseMessage> NoShowTask() => NoShowAsync(rig.Staff, id, version, manager);
        Task<HttpResponseMessage> CheckInTask() => CheckInAsync(rig, id, version, desk);
        var first = noShowFirst ? NoShowTask() : CheckInTask();
        await WaitForWaitersAsync(key, 1);
        var second = noShowFirst ? CheckInTask() : NoShowTask();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);
        var responses = await Task.WhenAll(first, second);
        var (noShow, checkIn) = noShowFirst ? (responses[0], responses[1]) : (responses[1], responses[0]);

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-2), "10:00"); // availability only reads future nights
        if (noShowFirst)
        {
            Assert.Equal(HttpStatusCode.OK, noShow.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, checkIn.StatusCode);
            Assert.Contains("cancelled", await checkIn.Content.ReadAsStringAsync());
            Assert.Equal((1, 0), (await NoShowCountAsync(), await CheckedInCountAsync()));
            Assert.Equal(0, await EffectiveSegmentsAsync());
            Assert.Equal(availableBefore + rooms, await AvailableRoomsAsync(rig.Guest, "DLX-KING"));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, noShow.StatusCode);
            Assert.Contains("checked in", await noShow.Content.ReadAsStringAsync());
            Assert.Equal((0, 1), (await NoShowCountAsync(), await CheckedInCountAsync()));
            Assert.Equal(sold, await SoldStateAsync()); // the demand and every assignment segment stay as sold
            Assert.Equal(rooms, await EffectiveSegmentsAsync());
            Assert.Equal(availableBefore, await AvailableRoomsAsync(rig.Guest, "DLX-KING"));
        }
    }

    [Theory]
    [InlineData(true, false)] // the no-show takes the lock first, Direct
    [InlineData(false, false)] // the guest's cancellation takes the lock first, Direct
    [InlineData(true, true)] // Hold-sourced
    [InlineData(false, true)]
    public async Task A_no_show_and_the_guests_cancel_racing_for_one_reservation_clean_up_once(bool noShowFirst, bool hold)
    {
        using var rig = await StartAsync();
        var rooms = hold ? 1 : 2;
        // Two hosts with their own clocks (with one the two are never both eligible): the guest cancels the evening before; Staff confirm the no-show at 22:30 on the check-in date.
        using var cancelHost = ManageHost(builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FixedTime(Local(CheckIn.AddDays(-1), "20:00")))));
        using var noShowHost = ManageHost(
            builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FixedTime(Local(CheckIn, "22:30")))),
            (AdminCalendarAccess.ModeKey, nameof(AdminCalendarAccessMode.Staff)), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"), (NoShowPilotKey, PropertyId.ToString()));
        using var cancelClient = Https(cancelHost);
        using var staffClient = noShowHost.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var (id, token) = await BookingAsync(rig, hold, "race-nc", rooms);
        await AssignEveryUnitAsync(rig, id, rooms);
        var manager = await LoginOnAsync(staffClient, Manager);
        var version = await VersionAsync(rig, id, await Login(rig, Desk));
        var key = hold ? BookingAdvisoryLockKeys.ForHoldTransition(await ScalarAsync<Guid>($"""SELECT "SourceHoldId" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")) : BookingAdvisoryLockKeys.ForReservationTransition(id);

        await using var blocker = await HoldAdvisoryAsync(key);
        Task<HttpResponseMessage> NoShowTask() => NoShowAsync(staffClient, id, version, manager);
        Task<HttpResponseMessage> CancelTask() => GuestCancelAsync(cancelClient, id, token);
        var first = noShowFirst ? NoShowTask() : CancelTask();
        await WaitForWaitersAsync(key, 1);
        var second = noShowFirst ? CancelTask() : NoShowTask();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);
        var responses = await Task.WhenAll(first, second);
        var (noShow, cancel) = noShowFirst ? (responses[0], responses[1]) : (responses[1], responses[0]);

        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode); // the guest's cancel is OK either way: done, or the existing replay
        Assert.Equal(0, await EffectiveSegmentsAsync());
        Assert.Equal(rooms, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' """)); // each assignment released exactly once
        Assert.Equal(rooms, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' AND "Action" = 'Cancelled' """)); // and announced exactly once
        if (noShowFirst)
        {
            Assert.Equal(HttpStatusCode.OK, noShow.StatusCode);
            Assert.Equal(Reservation.NoShowPublicReason, (await JsonAsync(cancel)).GetProperty("cancellationReason").GetString());
            Assert.Equal(1, await NoShowCountAsync());
            Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "ActorReference" = 'system:reservation-cancellation' """)); // only the no-show's own cleanup
        }
        else
        {
            Assert.Equal(HttpStatusCode.Conflict, noShow.StatusCode);
            Assert.Contains("already cancelled", await noShow.Content.ReadAsStringAsync());
            Assert.Equal(0, await NoShowCountAsync()); // the cleanup was the existing cancellation's alone
            Assert.Equal(rooms, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "ActorReference" = 'system:reservation-cancellation' """));
        }
    }

    [Fact]
    public async Task A_no_show_holding_the_actual_RoomType_scope_makes_a_Direct_booking_for_that_type_wait_and_the_booking_then_takes_the_room_exactly_once()
    {
        using var rig = await StartAsync();
        // The only FAMILY room is held by a DELUXE booking's cross-type assignment: FAMILY shows 0 while the booking was sold as DELUXE.
        var (id, _) = await BookingAsync(rig, false, "inv-1");
        var unit = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{id}'""");
        var manager = await Login(rig, Manager);
        var family = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PhysicalRooms" WHERE "RoomTypeId" = '{FamilyId}' AND "PropertyId" = '{PropertyId}'""");
        Assert.Equal(HttpStatusCode.Created, (await rig.Staff.SendAsync(Req(HttpMethod.Post, $"/api/admin/v1/properties/{PropertyId}/reservation-assignments",
            new { reservationUnitId = unit, physicalRoomId = family, startDate = CheckIn, endDate = CheckIn.AddDays(1), confirmCrossRoomType = true, reason = "upgrade" }, manager))).StatusCode);
        var version = await VersionAsync(rig, id, await Login(rig, Desk));
        Assert.Equal(0, await AvailableRoomsAsync(rig.Guest, "FAMILY"));
        using var noShowHost = ManageHost(
            builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FixedTime(Local(CheckIn, "22:30")))),
            (AdminCalendarAccess.ModeKey, nameof(AdminCalendarAccessMode.Staff)), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"), (NoShowPilotKey, PropertyId.ToString()));
        using var staffClient = noShowHost.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var noShowManager = await LoginOnAsync(staffClient, Manager);
        var scope = BookingAdvisoryLockKeys.ForRoomTypeInventoryScope(PropertyId, FamilyId); // taken before every inventory key, by the booking and by the release
        var inventory = BookingAdvisoryLockKeys.ForInventory(PropertyId, FamilyId, CheckIn); // the actual RoomType and the night the assignment holds

        await using var blocker = await HoldAdvisoryAsync(inventory); // a test connection holds exactly that inventory key
        try
        {
            var noShow = NoShowAsync(staffClient, id, version, noShowManager);
            await WaitForWaitersAsync(inventory, 1); // PostgreSQL reports the no-show waiting on the FAMILY inventory key of that night: it locks the actual type, not only the sold one
            Assert.Equal(1, await AdvisoryAsync(scope, granted: true)); // and by then it holds the FAMILY scope, which the booking needs first
            var booking = PostAsync(rig.Guest, "inv-2", Body(FamilyId, total: 2_200_000m), NewToken());
            await WaitForWaitersAsync(scope, 1); // the booking waits for the FAMILY scope held by the no-show
            Assert.False(noShow.IsCompleted);
            Assert.False(booking.IsCompleted);
            Assert.Equal(1, await AdvisoryAsync(inventory, granted: false)); // only the no-show waits on the inventory key
            Assert.Equal(1, await EffectiveSegmentsAsync()); // nothing has been released or sold yet
            Assert.Equal(1, await CountAsync("Reservations"));

            await ReleaseAsync(blocker, inventory);
            var responses = await Task.WhenAll(noShow, booking).WaitAsync(Limit);

            Assert.Equal(HttpStatusCode.OK, responses[0].StatusCode);
            Assert.Equal(HttpStatusCode.Created, responses[1].StatusCode); // it read FAMILY after the release: the room was free
        }
        finally
        {
            await ReleaseAsync(blocker, inventory); // idempotent: a failed assertion must not leave the key held
        }

        // Exactly one booking took the freed room, within capacity; the old assignment ended with one audit.
        Assert.Equal(2, await CountAsync("Reservations"));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "ReservationUnitNights" n JOIN "ReservationUnits" u ON u."Id" = n."ReservationUnitId" WHERE u."CommitmentStatus" = 'Committed' AND n."StayDate" = '{CheckIn:yyyy-MM-dd}' AND u."ReservationId" <> '{id}'"""));
        Assert.Equal(0, await AvailableRoomsAsync(rig.Guest, "FAMILY"));
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(rig.Guest, "inv-3", Body(FamilyId, total: 2_200_000m), NewToken())).StatusCode); // no second one fits
        Assert.Equal(0, await EffectiveSegmentsAsync());
        Assert.Equal("Cancelled", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "RoomOccupancySegments" WHERE "ReservationUnitId" = '{unit}'"""));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' AND "ActorReference" LIKE 'staff:%' AND "Reason" = 'No-show'"""));
        Assert.Equal(1, await NoShowCountAsync());
        Assert.Equal("Cancelled", await StatusAsync(id));
    }

    // ---- availability, the Calendar, what stays, and atomicity ------------------------------------------------------------------------------

    [Fact]
    public async Task A_two_room_two_night_no_show_with_an_unassigned_unit_and_a_cross_type_assignment_frees_what_it_held_and_keeps_everything_else()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookingAsync(rig, false, "cal-1", 2, 2);
        var twoNights = await BookingAsync(rig, false, "cal-2", 1, 2, startOffset: 10); // a second booking, two nights, later: it stays untouched
        var units = (await ScalarAsync<string>($"""SELECT string_agg("Id"::text, ',' ORDER BY "Id") AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{id}'""")).Split(',');
        var manager = await Login(rig, Manager);
        var family = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PhysicalRooms" WHERE "RoomTypeId" = '{FamilyId}' AND "PropertyId" = '{PropertyId}' LIMIT 1""");
        var cross = await rig.Staff.SendAsync(Req(HttpMethod.Post, $"/api/admin/v1/properties/{PropertyId}/reservation-assignments",
            new { reservationUnitId = Guid.Parse(units[0]), physicalRoomId = family, startDate = CheckIn, endDate = CheckIn.AddDays(1), confirmCrossRoomType = true, reason = "upgrade" }, manager));
        Assert.Equal(HttpStatusCode.Created, cross.StatusCode); // unit 1 sits in a Family room; unit 2 is not assigned at all
        await StopSellAsync(DeluxeId, CheckIn.AddDays(5));
        var controls = await CountAsync("DailyInventoryControls");
        var blockRoom = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PhysicalRooms" WHERE "RoomTypeId" = '{DeluxeId}' AND "PropertyId" = '{PropertyId}' ORDER BY "RoomNumber" LIMIT 1""");
        Assert.Equal(HttpStatusCode.Created, (await rig.Staff.SendAsync(Req(HttpMethod.Post, $"/api/admin/v1/properties/{PropertyId}/operational-blocks",
            new { physicalRoomId = blockRoom, startDate = CheckIn.AddDays(6), endDate = CheckIn.AddDays(7), reason = "paint" }, manager))).StatusCode);
        var board = $"/api/admin/v1/properties/{PropertyId}/reservation-board?from={CheckIn.AddDays(-1):yyyy-MM-dd}&to={CheckIn.AddDays(8):yyyy-MM-dd}";
        var boardBefore = await (await rig.Staff.SendAsync(Req(HttpMethod.Get, board, null, manager))).Content.ReadAsStringAsync();
        Assert.Contains(units[0], boardBefore);
        Assert.Contains(units[1], boardBefore);
        async Task<int[]> AvailabilityAsync() => [await AvailableRoomsAsync(rig.Guest, "DLX-KING", 3), await AvailableRoomsAsync(rig.Guest, "FAMILY", 3), await AvailableRoomsAsync(rig.Guest, "DLX-KING", 4), await AvailableRoomsAsync(rig.Guest, "FAMILY", 4), await AvailableRoomsAsync(rig.Guest, "DLX-KING", 8)];
        var availableBefore = await AvailabilityAsync(); // night 1, night 2 (the cross assignment covers night 1 only) and the stop-sold night
        var kept = await ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY to_jsonb(t)::text)), '') AS "Value" FROM "RoomOccupancySegments" t WHERE t."Type" <> 'ReservationAssignment'""");
        var folio = await CountAsync("FolioEntries");
        var otherBooking = await ScalarAsync<string>($"""SELECT md5(to_jsonb(t)::text) AS "Value" FROM "Reservations" t WHERE "Id" = '{twoNights.Id}'""");

        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, id, await VersionAsync(rig, id, manager), manager)).StatusCode);

        Assert.Equal(0, await CommittedNightsAsync(id));
        var managerId = await StaffIdAsync(Manager);
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' AND "ActorReference" = 'staff:{managerId:D}' AND "Reason" = 'No-show'""")); // the Family-room segment, once
        Assert.Equal(2, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "Action" = 'Cancelled' AND "ActorKind" = 'Staff' AND "ActorStaffId" = '{managerId}'""")); // one per unit, assigned or not, by the Staff member
        var boardAfter = await (await rig.Staff.SendAsync(Req(HttpMethod.Get, board, null, manager))).Content.ReadAsStringAsync();
        Assert.DoesNotContain(units[0], boardAfter); // both bars left the board
        Assert.DoesNotContain(units[1], boardAfter);
        Assert.Equal(kept, await ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY to_jsonb(t)::text)), '') AS "Value" FROM "RoomOccupancySegments" t WHERE t."Type" <> 'ReservationAssignment'""")); // the block
        Assert.Equal(controls, await CountAsync("DailyInventoryControls")); // the stop-sell
        Assert.Equal(folio, await CountAsync("FolioEntries"));
        Assert.Equal(otherBooking, await ScalarAsync<string>($"""SELECT md5(to_jsonb(t)::text) AS "Value" FROM "Reservations" t WHERE "Id" = '{twoNights.Id}'"""));
        Assert.Equal(2, await CommittedNightsAsync(twoNights.Id)); // the other booking keeps both nights

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-2), "10:00");
        // Night 1: unit 1 left a Family room and unit 2 left the Deluxe bucket; night 2: both left the Deluxe bucket; the stop-sold night is still sold out.
        Assert.Equal([availableBefore[0] + 1, availableBefore[1] + 1, availableBefore[2] + 2, availableBefore[3], availableBefore[4]], await AvailabilityAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Hold-sourced: the lock is the Hold's
    public async Task A_guests_cancel_of_a_booking_with_a_cross_type_assignment_frees_the_type_it_was_committed_in_and_audits_the_system_once(bool hold)
    {
        using var rig = await StartAsync();
        var (id, token) = await BookingAsync(rig, hold, "pc-1", 1, 2);
        var unit = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{id}'""");
        var first = await ScalarAsync<DateOnly>($"""SELECT min("StayDate") AS "Value" FROM "ReservationUnitNights" WHERE "ReservationUnitId" = '{unit}'""");
        var manager = await Login(rig, Manager);
        var family = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PhysicalRooms" WHERE "RoomTypeId" = '{FamilyId}' AND "PropertyId" = '{PropertyId}' LIMIT 1""");
        Assert.Equal(HttpStatusCode.Created, (await rig.Staff.SendAsync(Req(HttpMethod.Post, $"/api/admin/v1/properties/{PropertyId}/reservation-assignments",
            new { reservationUnitId = unit, physicalRoomId = family, startDate = first, endDate = first.AddDays(1), confirmCrossRoomType = true, reason = "upgrade" }, manager))).StatusCode); // night 1 sits in a Family room, the rest (if any) in no room
        async Task<int[]> AvailabilityAsync() => [await AvailableRoomsAsync(rig.Guest, "DLX-KING", 3), await AvailableRoomsAsync(rig.Guest, "FAMILY", 3), await AvailableRoomsAsync(rig.Guest, "DLX-KING", 4), await AvailableRoomsAsync(rig.Guest, "FAMILY", 4)];
        var before = await AvailabilityAsync();
        var nights = await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "ReservationUnitNights" WHERE "ReservationUnitId" = '{unit}'""");
        var segment = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "RoomOccupancySegments" WHERE "ReservationUnitId" = '{unit}' AND "Status" = 'Effective'""");
        var folio = await CountAsync("FolioEntries");
        var activities = await CountAsync("AdminActivities");

        var cancel = await GuestCancelAsync(rig.Guest, id, token);

        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        var cancelledAt = await ScalarAsync<DateTimeOffset>($"""SELECT "CancelledAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""");
        // Night 1 left the Family bucket (where it was committed), not the Deluxe bucket it was sold in; night 2 (Direct only) was never assigned and leaves the Deluxe bucket.
        var after = await AvailabilityAsync();
        Assert.Equal([before[0], before[1] + 1, before[2] + (nights == 2 ? 1 : 0), before[3]], after);
        Assert.Equal("Cancelled", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "RoomOccupancySegments" WHERE "Id" = '{segment}'"""));
        Assert.Equal(0, await EffectiveSegmentsAsync());
        // The cleanup audit is written once, for the system, with the guest's reason and the cancellation time.
        var audit = await ScalarAsync<string>($"""SELECT string_agg("EventType" || '|' || "ActorReference" || '|' || coalesce("Reason", '') || '|' || ("OccurredAtUtc" = '{cancelledAt:O}'::timestamptz)::text || '|' || ("AuthorizationEvidence" IS NULL)::text, ';') AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "SegmentId" = '{segment}' AND "EventType" = 'Cancelled'""");
        Assert.Equal("Cancelled|system:reservation-cancellation|changed plans|true|true", audit);
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "Action" = 'Cancelled' AND "ActorKind" = 'Public' AND "ActorStaffId" IS NULL AND "EntityKey" = '{unit}'"""));
        Assert.Equal(activities + 1, await CountAsync("AdminActivities"));
        Assert.Equal(folio, await CountAsync("FolioEntries"));
        // The same cancel again is the existing replay: no second cleanup, audit or board event.
        var written = (await CountAsync("RoomOccupancySegmentAudits"), await CountAsync("AdminActivities"));
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, id, token)).StatusCode);
        Assert.Equal(written, (await CountAsync("RoomOccupancySegmentAudits"), await CountAsync("AdminActivities")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the night that is still open is stop-sold: it stays unsellable
    public async Task A_two_night_no_show_confirmed_after_midnight_keeps_the_old_night_unsellable_resells_only_the_open_night_and_keeps_the_booking_and_its_history(bool stopSellTonight)
    {
        using var rig = await StartAsync();
        var (id, _) = await BookingAsync(rig, false, "mid-1", 1, 2); // nights CheckIn and CheckIn+1
        var unit = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{id}'""");
        var room = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PhysicalRooms" WHERE "RoomTypeId" = '{DeluxeId}' AND "PropertyId" = '{PropertyId}' ORDER BY "RoomNumber" LIMIT 1""");
        var manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.Created, (await rig.Staff.SendAsync(Req(HttpMethod.Post, $"/api/admin/v1/properties/{PropertyId}/reservation-assignments",
            new { reservationUnitId = unit, physicalRoomId = room, startDate = CheckIn, endDate = CheckIn.AddDays(2), confirmCrossRoomType = false, reason = (string?)null }, manager))).StatusCode);
        if (stopSellTonight)
        {
            await StopSellAsync(DeluxeId, CheckIn.AddDays(1));
        }

        // An approved deadline of 01:00 on the next calendar day (the PR12 column, by fixture): the no-show is confirmed after midnight, when the first night is already past.
        await ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = timestamptz '{Local(CheckIn.AddDays(1), "01:00"):O}' WHERE "Id" = '{id}'""");
        var folio = await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "ReservationId" = '{id}'""");
        var board = $"/api/admin/v1/properties/{PropertyId}/reservation-board?from={CheckIn:yyyy-MM-dd}&to={CheckIn.AddDays(2):yyyy-MM-dd}";
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "00:30");
        manager = await Login(rig, Manager);
        Assert.Contains(unit.ToString(), await (await rig.Staff.SendAsync(Req(HttpMethod.Get, board, null, manager))).Content.ReadAsStringAsync()); // before: the bar is on the board
        var tonight = $"/api/v1/properties/{PropertyId}/availability?checkIn={CheckIn.AddDays(1):yyyy-MM-dd}&checkOut={CheckIn.AddDays(2):yyyy-MM-dd}&adults=1&children=0&rooms=1";
        var oldNight = $"/api/v1/properties/{PropertyId}/availability?checkIn={CheckIn:yyyy-MM-dd}&checkOut={CheckIn.AddDays(1):yyyy-MM-dd}&adults=1&children=0&rooms=1";
        var openBefore = await AvailableRoomsAsync(rig.Guest, "DLX-KING", 4);
        Assert.Equal(HttpStatusCode.BadRequest, (await rig.Guest.GetAsync(oldNight)).StatusCode); // the past night cannot be searched, with or without the no-show
        Assert.Equal(HttpStatusCode.Conflict, (await NoShowAsync(rig.Staff, id, await VersionAsync(rig, id, manager), manager)).StatusCode); // 00:30 is before the approved 01:00

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "01:00");
        manager = await Login(rig, Manager);
        var response = await NoShowAsync(rig.Staff, id, await VersionAsync(rig, id, manager), manager);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Local(CheckIn.AddDays(1), "01:00"), (await JsonAsync(response)).GetProperty("deadlineUtc").GetDateTimeOffset()); // the later of 22:00 and the approved time
        // Search and booking: the old night is still refused, the open night is sold again only when nothing else stops it.
        Assert.Equal(HttpStatusCode.BadRequest, (await rig.Guest.GetAsync(oldNight)).StatusCode);
        var oldBooking = await PostAsync(rig.Guest, "mid-old", Body(startOffset: 3), NewToken());
        Assert.InRange((int)oldBooking.StatusCode, 400, 499);
        Assert.Equal(stopSellTonight ? 0 : openBefore + 1, await AvailableRoomsAsync(rig.Guest, "DLX-KING", 4));
        var tonightBooking = await PostAsync(rig.Guest, "mid-tonight", Body(startOffset: 4), NewToken());
        Assert.Equal(stopSellTonight ? HttpStatusCode.Conflict : HttpStatusCode.Created, tonightBooking.StatusCode);

        // The booking and its history stay readable: both nights and their prices, the units, the assignment segment and its audit trail, the folio, the guest and Staff reads.
        Assert.Equal(2, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "ReservationUnitNights" n JOIN "ReservationUnits" u ON u."Id" = n."ReservationUnitId" WHERE u."ReservationId" = '{id}'"""));
        Assert.Equal(3_000_000m, await ScalarAsync<decimal>($"""SELECT "TotalAmount" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        Assert.Equal(("Cancelled", CheckIn, CheckIn.AddDays(2)), (await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "RoomOccupancySegments" WHERE "ReservationUnitId" = '{unit}'"""), await ScalarAsync<DateOnly>($"""SELECT "StartDate" AS "Value" FROM "RoomOccupancySegments" WHERE "ReservationUnitId" = '{unit}'"""), await ScalarAsync<DateOnly>($"""SELECT "EndDate" AS "Value" FROM "RoomOccupancySegments" WHERE "ReservationUnitId" = '{unit}'""")));
        Assert.Equal("Created,Cancelled", await ScalarAsync<string>($"""SELECT string_agg(a."EventType", ',' ORDER BY a."OccurredAtUtc", a."EventType" DESC) AS "Value" FROM "RoomOccupancySegmentAudits" a JOIN "RoomOccupancySegments" s ON s."Id" = a."SegmentId" WHERE s."ReservationUnitId" = '{unit}'"""));
        Assert.Equal(folio, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "ReservationId" = '{id}'""")); // (the resale below has its own)
        var staffRead = await JsonAsync(await ReadAsync(rig, id, manager));
        Assert.Equal(("Cancelled", CheckIn.ToString("yyyy-MM-dd"), CheckIn.AddDays(2).ToString("yyyy-MM-dd")), (staffRead.GetProperty("status").GetString(), staffRead.GetProperty("checkIn").GetString(), staffRead.GetProperty("checkOut").GetString()));
        // The one history read that answers differently: the Calendar board shows Committed units only, so the bar is gone (as after a cancellation), also for the night that has already passed.
        Assert.DoesNotContain(unit.ToString(), await (await rig.Staff.SendAsync(Req(HttpMethod.Get, board, null, manager))).Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("RoomOccupancySegments", "UPDATE")] // the release of an assignment fails
    [InlineData("AdminActivities", "INSERT")] // the Calendar event fails, the very last statement before COMMIT
    public async Task A_failure_in_the_cleanup_or_the_audit_rolls_everything_back_and_a_retry_applies_it_exactly_once(string table, string operation)
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "rb-1", 2);
        await AssignEveryUnitAsync(rig, id, 2);
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        var manager = await Login(rig, Manager);
        var version = await VersionAsync(rig, id, manager);
        var before = await WrittenStateAsync(); // rows and xmin of every table the no-show touches, the activity counter included

        await ExecuteAsync("""CREATE FUNCTION ns_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected failure'; END $$""");
        await ExecuteAsync($"""CREATE TRIGGER ns_fail_trg BEFORE {operation} ON "{table}" FOR EACH ROW EXECUTE FUNCTION ns_fail()""");
        try
        {
            var failed = false;
            try
            {
                failed = (await NoShowAsync(rig.Staff, id, version, manager)).StatusCode == HttpStatusCode.InternalServerError;
            }
            catch (Exception)
            {
                failed = true; // the test server hands an unhandled exception to the caller
            }

            Assert.True(failed);
        }
        finally
        {
            await ExecuteAsync($"""DROP TRIGGER IF EXISTS ns_fail_trg ON "{table}"; DROP FUNCTION IF EXISTS ns_fail()""");
        }

        Assert.Equal(before, await WrittenStateAsync()); // the reservation, units, segments, audits, activities and counter: nothing half-done
        Assert.Equal(0, await NoShowCountAsync());

        var retry = await NoShowAsync(rig.Staff, id, version, manager);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.False((await JsonAsync(retry)).GetProperty("replayed").GetBoolean());
        Assert.Equal((2, 2, 1), (await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "Action" = 'Cancelled' """), await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' """), await NoShowCountAsync()));
    }
}
