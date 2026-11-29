using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TheBha.Api;
using TheBha.Api.Realtime;
using TheBha.Application.Activity;
using TheBha.Infrastructure.Identity;
using TheBha.Domain.Bookings;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR10C: Staff (Manager) cancel a booking for the guest, under the booking's own cutoff, no override. A partial of <see cref="ReservationCheckInTests"/>, so it shares its rig, logins and lock helpers.
/// The rig's host has the cancellation pilot on, so a new Direct booking carries its 14:00 snapshot and a Hold-sourced one does not; independent hosts with their own clocks for the races.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private const string CancelWhy = "The guest phoned to cancel; identity confirmed";

    private static string CancelUrl(Guid property, Guid reservation) => $"/api/admin/v1/properties/{property}/reservations/{reservation}/cancel";

    private static Task<HttpResponseMessage> StaffCancelAsync(HttpClient client, Guid reservation, uint version, string? cookie, string reason = CancelWhy, Guid? property = null) =>
        client.SendAsync(Req(HttpMethod.Post, CancelUrl(property ?? PropertyId, reservation), new { expectedVersion = version, reason }, cookie));

    private HttpClient CancelClient(AdminCalendarAccessMode mode = AdminCalendarAccessMode.Staff, bool pilot = true)
    {
        var host = Host(false, null, [(AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"), .. pilot ? [(CancelPilotKey, PropertyId.ToString())] : Array.Empty<(string, string)>()]);
        return host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
    }

    private readonly ConcurrentQueue<(string Menu, Guid? Property)> _hints = [];

    /// <summary>The rig's host records every board hint it publishes, so a test can prove a hint goes out once, after COMMIT, and never for a replay, a refusal or a rollback.</summary>
    private void SpyOnHints(IWebHostBuilder builder) => builder.ConfigureServices(services =>
    {
        services.RemoveAll<IAdminActivityHint>();
        services.AddScoped<IAdminActivityHint>(provider => new HintSpy(ActivatorUtilities.CreateInstance<AdminActivityHint>(provider), _hints));
    });

    private sealed class HintSpy(IAdminActivityHint inner, ConcurrentQueue<(string, Guid?)> sent) : IAdminActivityHint
    {
        public Task PublishAsync(string menuKey, Guid? propertyId, CancellationToken cancellationToken)
        {
            sent.Enqueue((menuKey, propertyId));
            return inner.PublishAsync(menuKey, propertyId, cancellationToken);
        }
    }

    /// <summary>Holds, once and only after it is armed, the Property time-zone lookup of a request that is inside its transaction, before PostgreSQL runs it: the one statement between the last lock and the domain decision.</summary>
    private sealed class TimeZoneLookupGate : DbCommandInterceptor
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
            if (_armed && eventData.Context?.Database.CurrentTransaction is not null && command.CommandText.Contains("\"TimeZone\"", StringComparison.Ordinal) && command.CommandText.Contains("\"Properties\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _tripped, 1) == 0)
            {
                _reached.TrySetResult();
                await _released.Task.WaitAsync(Limit, cancellationToken);
            }

            return result;
        }
    }

    private Task<long> StaffCancelCountAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "Reservations" WHERE "CancelledByStaffId" IS NOT NULL""");

    private async Task<(Guid Id, string Token)> OpenBookingAsync(Rig rig, bool hold, string key)
    {
        var booking = await BookingAsync(rig, hold, key, hold ? 1 : 2); // a Hold-sourced one has no snapshot and no assignment; a Direct one has the snapshot and both rooms assigned
        if (!hold)
        {
            await AssignEveryUnitAsync(rig, booking.Id, 2);
        }

        return booking;
    }

    [Fact]
    public async Task OpenApi_publishes_the_Staff_cancel_POST_and_its_two_schemas()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var swagger = await rig.Staff.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var route = Assert.Single(swagger.GetProperty("paths").EnumerateObject(), path => path.Name.EndsWith("/reservations/{reservationId}/cancel", StringComparison.Ordinal) && path.Name.Contains("/admin/"));
        Assert.Equal(["post"], route.Value.EnumerateObject().Select(operation => operation.Name).ToArray());
        var schemas = swagger.GetProperty("components").GetProperty("schemas");
        string[] Fields(string schema) => schemas.GetProperty(schema).GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["expectedVersion", "reason"], Fields("CancelReservationByStaffRequest")); // no actor, no time
        Assert.Equal(["cancelledAtUtc", "outcome", "replayed", "reservationId", "version"], Fields("AdminReservationCancelResponse"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_manager_cancels_for_the_guest_freeing_the_rooms_with_the_actor_stored_even_without_an_assignment_and_a_retry_changes_nothing(bool hold)
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var rooms = hold ? 1 : 2;
        var (id, token) = await OpenBookingAsync(rig, hold, "sc-1");
        var nights = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "ReservationUnitNights" """);
        var folio = await CountAsync("FolioEntries");
        var availableBefore = await AvailableRoomsAsync(rig.Guest, "DLX-KING");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00").AddTicks(1234567); // sub-microsecond on purpose
        var manager = await Login(rig, Manager);
        var managerId = await StaffIdAsync(Manager);
        var version = await VersionAsync(rig, id, manager);
        _hints.Clear();

        var response = await StaffCancelAsync(rig.Staff, id, version, manager, $"  {CancelWhy}  ");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        var body = await JsonAsync(response);
        Assert.Equal("Cancelled", body.GetProperty("outcome").GetString());
        Assert.False(body.GetProperty("replayed").GetBoolean());
        var stored = await ScalarAsync<DateTimeOffset>($"""SELECT "CancelledAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""");
        Assert.Equal(stored, body.GetProperty("cancelledAtUtc").GetDateTimeOffset()); // the DB value, microsecond precision
        Assert.Equal(Factory.Clock.UtcNow.UtcTicks - Factory.Clock.UtcNow.UtcTicks % 10, stored.UtcTicks);
        Assert.Equal(await XminAsync(id), body.GetProperty("version").GetUInt32());
        // The actor and the internal reason are on the Reservation itself, so they exist for a booking that had no assignment too.
        Assert.Equal((managerId, CancelWhy, Reservation.StaffCancellationPublicReason), (
            await ScalarAsync<Guid>($"""SELECT "CancelledByStaffId" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""),
            await ScalarAsync<string>($"""SELECT "StaffCancellationReason" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""),
            await ScalarAsync<string>($"""SELECT "CancellationReason" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")));
        Assert.Equal("Cancelled", await StatusAsync(id));
        Assert.Equal(0, await CommittedNightsAsync(id));
        Assert.Equal(nights, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "ReservationUnitNights" """)); // nights, prices and the folio are kept
        Assert.Equal(folio, await CountAsync("FolioEntries"));
        Assert.Equal(0, await EffectiveSegmentsAsync());
        Assert.Equal(hold ? 0 : rooms, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' AND "ActorReference" = 'staff:{managerId:D}' AND "Reason" = 'Staff cancellation'"""));
        Assert.Equal(rooms, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' AND "Action" = 'Cancelled' AND "ActorKind" = 'Staff' AND "ActorStaffId" = '{managerId}'"""));
        Assert.DoesNotContain("phoned", await ScalarAsync<string>("""SELECT string_agg("TitleSnapshot", '|') AS "Value" FROM "AdminActivities" """));
        Assert.Equal([("calendar", (Guid?)PropertyId)], _hints.ToArray()); // one hint for the Property, after COMMIT, not one per unit

        // The guest-facing contract: cancelled, with the fixed text, never the internal reason; the guest's own cancel is the existing replay with no second cleanup.
        var guestRead = await rig.Guest.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/api/v1/reservations/{id}") { Headers = { { "X-Booking-Access-Token", token } } });
        var guestText = await guestRead.Content.ReadAsStringAsync();
        Assert.Contains(Reservation.StaffCancellationPublicReason, guestText);
        Assert.DoesNotContain("phoned", guestText);
        Assert.DoesNotContain(managerId.ToString(), guestText);
        var cleanup = (await CountAsync("RoomOccupancySegmentAudits"), await CountAsync("AdminActivities"));
        var guestCancel = await GuestCancelAsync(rig.Guest, id, token);
        Assert.Equal(HttpStatusCode.OK, guestCancel.StatusCode);
        Assert.Equal(Reservation.StaffCancellationPublicReason, (await JsonAsync(guestCancel)).GetProperty("cancellationReason").GetString());
        Assert.Equal(cleanup, (await CountAsync("RoomOccupancySegmentAudits"), await CountAsync("AdminActivities")));
        Assert.Equal(availableBefore + rooms, await AvailableRoomsAsync(rig.Guest, "DLX-KING")); // the rooms can be sold again

        // A retry (same version, a stale one, another reason), days later: 200 and replayed, the original time and version; nothing is written.
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(3), "09:00");
        manager = await Login(rig, Manager);
        var before = await WrittenStateAsync();
        foreach (var (sent, reason) in new[] { (version, CancelWhy), (version - 1, "another reason"), (uint.MaxValue, CancelWhy) })
        {
            var retry = await JsonAsync(await StaffCancelAsync(rig.Staff, id, sent, manager, reason));
            Assert.True(retry.GetProperty("replayed").GetBoolean());
            Assert.Equal(stored, retry.GetProperty("cancelledAtUtc").GetDateTimeOffset());
            Assert.Equal(body.GetProperty("version").GetUInt32(), retry.GetProperty("version").GetUInt32());
        }

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Single(_hints); // no replay published another
        Assert.Equal(CancelWhy, await ScalarAsync<string>($"""SELECT "StaffCancellationReason" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")); // the audit was not rewritten
        Assert.Equal(1, await StaffCancelCountAsync());
    }

    [Fact]
    public async Task A_Staff_cancel_is_refused_for_every_wrong_actor_place_input_and_state_and_writes_nothing()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var (guestCancelled, cancelToken) = await BookAsync(rig, "sr-3");
        var (id, _) = await BookAsync(rig, "sr-1");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, guestCancelled, cancelToken)).StatusCode);
        var (checkedIn, _) = await BookAsync(rig, "sr-2");
        var (noShow, _) = await FamilyBookAsync(rig.Guest, "sr-4"); // the other room type: the first one has only two rooms
        var (desk, manager, outsider, aging) = (await Login(rig, Desk), await Login(rig, Manager), await Login(rig, Outsider), await Login(rig, Manager));
        var version = await VersionAsync(rig, id, manager);
        using var closed = CancelClient(pilot: false);
        var closedManager = await LoginOnAsync(closed, Manager);
        using var gate = CancelClient(AdminCalendarAccessMode.LocalGate);
        await Cli(rig.Host, "--email", "manager2@example.com", "--property-id", rig.OtherPropertyId.ToString(), "--role", StaffRole.Manager);
        using var both = ManageHost(SpyOnHints, (AdminCalendarAccess.ModeKey, nameof(AdminCalendarAccessMode.Staff)), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"), (CancelPilotKey, PropertyId.ToString()), ("Booking:Cancellation:PropertyIds:1", rig.OtherPropertyId.ToString()));
        using var bothClient = both.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var elsewhere = await LoginOnAsync(bothClient, "manager2@example.com");
        _hints.Clear();
        var before = await WrittenStateAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await StaffCancelAsync(rig.Staff, id, version, desk)).StatusCode); // FrontDesk checks in, and is refused this
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffCancelAsync(rig.Staff, id, version, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await StaffCancelAsync(rig.Staff, id, version, outsider)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await StaffCancelAsync(rig.Staff, id, version, manager, property: rig.OtherPropertyId)).StatusCode); // a Manager here has no role there
        Assert.Equal(HttpStatusCode.NotFound, (await StaffCancelAsync(rig.Staff, Guid.NewGuid(), version, manager)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await StaffCancelAsync(closed, id, version, closedManager)).StatusCode); // a Property outside the pilot
        Assert.Equal(HttpStatusCode.NotFound, (await StaffCancelAsync(gate, id, version, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await StaffCancelAsync(bothClient, id, version, elsewhere, property: rig.OtherPropertyId)).StatusCode); // a Manager of a pilot Property, but the Reservation is not in it
        Assert.Equal(HttpStatusCode.Conflict, (await StaffCancelAsync(rig.Staff, id, version + 1, manager)).StatusCode); // stale
        Assert.Equal(HttpStatusCode.Conflict, (await StaffCancelAsync(rig.Staff, guestCancelled, await VersionAsync(rig, guestCancelled, manager), manager)).StatusCode); // cancelled by the guest, not by Staff

        using (var foreign = Req(HttpMethod.Post, CancelUrl(PropertyId, id), new { expectedVersion = version, reason = CancelWhy }, manager))
        {
            foreign.Headers.Remove("Origin");
            foreign.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
            Assert.Equal(HttpStatusCode.Forbidden, (await rig.Staff.SendAsync(foreign)).StatusCode);
        }

        foreach (var body in new object[] { new { reason = CancelWhy }, new { expectedVersion = version }, new { expectedVersion = version, reason = "   " }, new { expectedVersion = version, reason = new string('x', 501) }, new { expectedVersion = "x", reason = CancelWhy }, new { expectedVersion = -1, reason = CancelWhy } })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await rig.Staff.SendAsync(Req(HttpMethod.Post, CancelUrl(PropertyId, id), body, manager))).StatusCode);
        }

        using (var text = Req(HttpMethod.Post, CancelUrl(PropertyId, id), null, manager))
        {
            text.Content = new StringContent("expectedVersion=1", Encoding.UTF8, "text/plain");
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await rig.Staff.SendAsync(text)).StatusCode);
        }

        Factory.Clock.UtcNow = Factory.Clock.UtcNow.AddDays(400);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffCancelAsync(rig.Staff, id, version, aging)).StatusCode); // a Staff session lasts 8 hours
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(0, await StaffCancelCountAsync());
        Assert.Empty(_hints);

        // A guest who has checked in, and a no-show, are never Staff-cancelled.
        Factory.Clock.UtcNow = Local(CheckIn, "14:30");
        desk = await Login(rig, Desk); // the earlier session has expired
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "22:30");
        manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, noShow, await VersionAsync(rig, noShow, manager), manager)).StatusCode);
        var state = await WrittenStateAsync();
        var inResponse = await StaffCancelAsync(rig.Staff, checkedIn, await VersionAsync(rig, checkedIn, manager), manager);
        Assert.Equal(HttpStatusCode.Conflict, inResponse.StatusCode);
        Assert.Contains("checked in", await inResponse.Content.ReadAsStringAsync());
        var noShowResponse = await StaffCancelAsync(rig.Staff, noShow, await VersionAsync(rig, noShow, manager), manager);
        Assert.Equal(HttpStatusCode.Conflict, noShowResponse.StatusCode);
        Assert.Contains("no-show", await noShowResponse.Content.ReadAsStringAsync());
        Assert.Equal(state, await WrittenStateAsync());
    }

    [Theory]
    [InlineData(false, -1, "20:00:00", HttpStatusCode.OK)] // a snapshotted Direct, the evening before
    [InlineData(false, 0, "13:59:59", HttpStatusCode.OK)] // on the check-in day, before the cutoff
    [InlineData(false, 0, "14:00:00", HttpStatusCode.Conflict)] // exactly the cutoff: Staff have no override
    [InlineData(false, 0, "18:00:00", HttpStatusCode.Conflict)]
    [InlineData(true, 0, "10:00:00", HttpStatusCode.Conflict)] // a Hold-sourced one has no snapshot: the check-in date rule
    [InlineData(true, -1, "20:00:00", HttpStatusCode.OK)]
    [InlineData(false, 0, "10:00:00", HttpStatusCode.Conflict, true)] // a Direct made while the pilot was off has no snapshot either: the check-in date rule, on a host where it is ON
    [InlineData(false, -1, "20:00:00", HttpStatusCode.OK, true)]
    public async Task A_Staff_cancel_follows_the_bookings_own_cutoff_and_has_no_override(bool hold, int day, string time, HttpStatusCode expected, bool outsidePilot = false)
    {
        using var rig = await StartAsync(cancellationPilot: true);
        using var off = outsidePilot ? Host() : null;
        var (id, _) = outsidePilot ? await FamilyBookAsync(Https(off!), "sw-1") : await BookingAsync(rig, hold, "sw-1");
        await ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = timestamptz '{Local(CheckIn.AddDays(1), "01:00"):O}' WHERE "Id" = '{id}'"""); // an approved no-show extension buys no cancellation time
        var sold = await SoldStateAsync();
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(day), time);
        var manager = await Login(rig, Manager);

        var response = await StaffCancelAsync(rig.Staff, id, await VersionAsync(rig, id, manager), manager);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, await StaffCancelCountAsync());
        if (expected != HttpStatusCode.OK)
        {
            Assert.Equal("Confirmed", await StatusAsync(id));
            Assert.Equal(sold, await SoldStateAsync());
        }
    }

    [Fact]
    public async Task A_Staff_cancel_that_waits_for_a_lock_across_14_00_uses_the_clock_read_after_the_wait()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var (id, _) = await BookAsync(rig, "sx-1");
        var unit = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{id}'""");
        var key = BookingAdvisoryLockKeys.ForReservationUnit(unit); // taken after the transition lock and the row lock, before the clock is read
        Factory.Clock.UtcNow = Local(CheckIn, "13:59:59");
        var manager = await Login(rig, Manager);
        var version = await VersionAsync(rig, id, manager);
        var before = await WrittenStateAsync();
        _hints.Clear();

        await using var blocker = await HoldAdvisoryAsync(key);
        try
        {
            var cancel = StaffCancelAsync(rig.Staff, id, version, manager);
            await WaitForWaitersAsync(key, 1);
            Factory.Clock.UtcNow = Local(CheckIn, "14:00:00");
            await ReleaseAsync(blocker, key);

            var response = await cancel.WaitAsync(Limit);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode); // the time it started is not the time it is judged at
            Assert.Contains("cut-off", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            await ReleaseAsync(blocker, key);
        }

        Assert.Equal("Confirmed", await StatusAsync(id));
        Assert.Equal(0, await StaffCancelCountAsync());
        Assert.Equal(before, await WrittenStateAsync()); // no actor, audit, activity or demand change
        Assert.Empty(_hints);
    }

    [Fact]
    public async Task A_Staff_cancel_whose_time_zone_lookup_is_held_across_14_00_is_judged_at_the_clock_read_after_it()
    {
        var gate = new TimeZoneLookupGate();
        using var rig = await StartAsync(cancellationPilot: true, services: services => services.AddScoped(_ => new TheBhaDbContext(
            new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(gate).Options)));
        var (id, _) = await OpenBookingAsync(rig, false, "tz-1"); // Direct: the 14:00 snapshot and both rooms assigned (Effective)
        Factory.Clock.UtcNow = Local(CheckIn, "13:59:59");
        var manager = await Login(rig, Manager);
        var version = await VersionAsync(rig, id, manager);
        var before = await WrittenStateAsync();
        _hints.Clear();
        gate.Arm();

        var cancel = StaffCancelAsync(rig.Staff, id, version, manager);
        try
        {
            await gate.Reached.WaitAsync(Limit); // the request holds every lock and has not read the clock yet
            Factory.Clock.UtcNow = Local(CheckIn, "14:00:00");
        }
        finally
        {
            gate.Release();
        }

        var response = await cancel.WaitAsync(Limit);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode); // judged at 14:00, not at the 13:59:59 it started
        Assert.Contains("cut-off", await response.Content.ReadAsStringAsync());
        Assert.Equal("Confirmed", await StatusAsync(id));
        Assert.Equal(before, await WrittenStateAsync()); // version, demand, assignments, audits and activity are as they were
        Assert.Equal(2, await EffectiveSegmentsAsync());
        Assert.Empty(_hints);
    }

    [Theory]
    [InlineData(true, false)] // the Staff cancellation takes the lock first, Direct (two rooms, both assigned)
    [InlineData(false, false)] // the check-in takes the lock first, Direct
    [InlineData(true, true)] // the same for a Hold-sourced reservation, whose lock is the Hold's
    [InlineData(false, true)]
    public async Task A_Staff_cancel_and_a_check_in_racing_for_one_reservation_exclude_each_other(bool cancelFirst, bool hold)
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var rooms = hold ? 1 : 2;
        // Two clocks (with one the windows never overlap): Staff cancel the evening before; the check-in is on the check-in day.
        using var cancelHost = ManageHost(
            builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FixedTime(Local(CheckIn.AddDays(-1), "20:00")))),
            (AdminCalendarAccess.ModeKey, nameof(AdminCalendarAccessMode.Staff)), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000"), (CancelPilotKey, PropertyId.ToString()));
        using var cancelClient = cancelHost.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var (id, _) = await OpenBookingAsync(rig, hold, "race-ci");
        var sold = await SoldStateAsync();
        var availableBefore = await AvailableRoomsAsync(rig.Guest, "DLX-KING");
        var manager = await LoginOnAsync(cancelClient, Manager);
        Factory.Clock.UtcNow = Local(CheckIn, "14:30");
        var desk = await Login(rig, Desk);
        var version = await VersionAsync(rig, id, desk);
        var key = hold ? BookingAdvisoryLockKeys.ForHoldTransition(await ScalarAsync<Guid>($"""SELECT "SourceHoldId" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")) : BookingAdvisoryLockKeys.ForReservationTransition(id);

        await using var blocker = await HoldAdvisoryAsync(key);
        Task<HttpResponseMessage> CancelTask() => StaffCancelAsync(cancelClient, id, version, manager);
        Task<HttpResponseMessage> CheckInTask() => CheckInAsync(rig, id, version, desk);
        var first = cancelFirst ? CancelTask() : CheckInTask();
        await WaitForWaitersAsync(key, 1);
        var second = cancelFirst ? CheckInTask() : CancelTask();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);
        var responses = await Task.WhenAll(first, second);
        var (cancel, checkIn) = cancelFirst ? (responses[0], responses[1]) : (responses[1], responses[0]);

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-2), "10:00"); // availability only reads future nights
        if (cancelFirst)
        {
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, checkIn.StatusCode);
            Assert.Contains("cancelled", await checkIn.Content.ReadAsStringAsync());
            Assert.Equal((1, 0), (await StaffCancelCountAsync(), await CheckedInCountAsync()));
            Assert.Equal(0, await EffectiveSegmentsAsync());
            Assert.Equal(availableBefore + rooms, await AvailableRoomsAsync(rig.Guest, "DLX-KING"));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, cancel.StatusCode);
            Assert.Contains("checked in", await cancel.Content.ReadAsStringAsync());
            Assert.Equal((0, 1), (await StaffCancelCountAsync(), await CheckedInCountAsync()));
            Assert.Equal(sold, await SoldStateAsync()); // the demand and every assignment segment stay as sold
            Assert.Equal(hold ? 0 : rooms, await EffectiveSegmentsAsync());
            Assert.Equal(availableBefore, await AvailableRoomsAsync(rig.Guest, "DLX-KING"));
        }
    }

    [Theory]
    [InlineData(true, false)] // the Staff cancellation takes the lock first, Direct
    [InlineData(false, false)] // the guest's cancellation takes the lock first, Direct
    [InlineData(true, true)] // Hold-sourced
    [InlineData(false, true)]
    public async Task A_Staff_cancel_and_the_guests_cancel_racing_for_one_reservation_write_once(bool staffFirst, bool hold)
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var rooms = hold ? 1 : 2;
        var (id, token) = await OpenBookingAsync(rig, hold, "race-sg");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00"); // both are inside the window
        var manager = await Login(rig, Manager);
        var version = await VersionAsync(rig, id, manager);
        var key = hold ? BookingAdvisoryLockKeys.ForHoldTransition(await ScalarAsync<Guid>($"""SELECT "SourceHoldId" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")) : BookingAdvisoryLockKeys.ForReservationTransition(id);

        await using var blocker = await HoldAdvisoryAsync(key);
        Task<HttpResponseMessage> StaffTask() => StaffCancelAsync(rig.Staff, id, version, manager);
        Task<HttpResponseMessage> GuestTask() => GuestCancelAsync(rig.Guest, id, token);
        var first = staffFirst ? StaffTask() : GuestTask();
        await WaitForWaitersAsync(key, 1);
        var second = staffFirst ? GuestTask() : StaffTask();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);
        var responses = await Task.WhenAll(first, second);
        var (staff, guest) = staffFirst ? (responses[0], responses[1]) : (responses[1], responses[0]);

        Assert.Equal(HttpStatusCode.OK, guest.StatusCode); // the guest's cancel is OK either way: done, or the existing replay
        Assert.Equal(0, await EffectiveSegmentsAsync());
        Assert.Equal(hold ? 0 : rooms, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' """)); // each assignment released exactly once
        Assert.Equal(rooms, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' AND "Action" = 'Cancelled' """)); // and announced exactly once
        if (staffFirst)
        {
            Assert.Equal(HttpStatusCode.OK, staff.StatusCode);
            Assert.Equal(Reservation.StaffCancellationPublicReason, (await JsonAsync(guest)).GetProperty("cancellationReason").GetString());
            Assert.Equal(1, await StaffCancelCountAsync());
            Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "ActorReference" = 'system:reservation-cancellation' """));
        }
        else
        {
            Assert.Equal(HttpStatusCode.Conflict, staff.StatusCode);
            Assert.Contains("already cancelled", await staff.Content.ReadAsStringAsync());
            Assert.Equal(0, await StaffCancelCountAsync()); // the cleanup was the guest's alone
            Assert.Equal(hold ? 0 : rooms, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "ActorReference" = 'system:reservation-cancellation' """));
        }
    }

    [Fact]
    public async Task A_Staff_cancel_of_a_booking_with_a_cross_type_assignment_frees_the_type_it_was_committed_in_with_a_Staff_audit_once()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var (id, _) = await BookingAsync(rig, false, "sc-x", 1, 2);
        var unit = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{id}'""");
        var manager = await Login(rig, Manager);
        var family = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PhysicalRooms" WHERE "RoomTypeId" = '{FamilyId}' AND "PropertyId" = '{PropertyId}' LIMIT 1""");
        Assert.Equal(HttpStatusCode.Created, (await rig.Staff.SendAsync(Req(HttpMethod.Post, $"/api/admin/v1/properties/{PropertyId}/reservation-assignments",
            new { reservationUnitId = unit, physicalRoomId = family, startDate = CheckIn, endDate = CheckIn.AddDays(1), confirmCrossRoomType = true, reason = "upgrade" }, manager))).StatusCode); // night 1 in a Family room, night 2 in no room
        async Task<int[]> AvailabilityAsync() => [await AvailableRoomsAsync(rig.Guest, "DLX-KING", 3), await AvailableRoomsAsync(rig.Guest, "FAMILY", 3), await AvailableRoomsAsync(rig.Guest, "DLX-KING", 4), await AvailableRoomsAsync(rig.Guest, "FAMILY", 4)];
        var before = await AvailabilityAsync();
        var segment = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "RoomOccupancySegments" WHERE "ReservationUnitId" = '{unit}' AND "Status" = 'Effective'""");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        manager = await Login(rig, Manager);
        var managerId = await StaffIdAsync(Manager);

        Assert.Equal(HttpStatusCode.OK, (await StaffCancelAsync(rig.Staff, id, await VersionAsync(rig, id, manager), manager)).StatusCode);

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-2), "10:00");
        Assert.Equal([before[0], before[1] + 1, before[2] + 1, before[3]], await AvailabilityAsync()); // night 1 left the Family bucket it was committed in, night 2 the Deluxe bucket
        Assert.Equal("Cancelled", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "RoomOccupancySegments" WHERE "Id" = '{segment}'"""));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "SegmentId" = '{segment}' AND "EventType" = 'Cancelled' AND "ActorReference" = 'staff:{managerId:D}' AND "Reason" = 'Staff cancellation'"""));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "Action" = 'Cancelled' AND "ActorKind" = 'Staff' AND "ActorStaffId" = '{managerId}' AND "EntityKey" = '{unit}'"""));
    }

    [Theory]
    [InlineData("RoomOccupancySegments", "UPDATE")] // the release of an assignment fails
    [InlineData("AdminActivities", "INSERT")] // the Calendar event fails, the very last statement before COMMIT
    public async Task A_failure_in_the_cleanup_or_the_audit_of_a_Staff_cancel_rolls_everything_back_and_a_retry_applies_it_exactly_once(string table, string operation)
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var (id, _) = await OpenBookingAsync(rig, false, "rb-sc");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        var manager = await Login(rig, Manager);
        var version = await VersionAsync(rig, id, manager);
        var before = await WrittenStateAsync();
        _hints.Clear();

        await ExecuteAsync("""CREATE FUNCTION sc_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected failure'; END $$""");
        await ExecuteAsync($"""CREATE TRIGGER sc_fail_trg BEFORE {operation} ON "{table}" FOR EACH ROW EXECUTE FUNCTION sc_fail()""");
        try
        {
            var failed = false;
            try
            {
                failed = (await StaffCancelAsync(rig.Staff, id, version, manager)).StatusCode == HttpStatusCode.InternalServerError;
            }
            catch (Exception)
            {
                failed = true; // the test server hands an unhandled exception to the caller
            }

            Assert.True(failed);
        }
        finally
        {
            await ExecuteAsync($"""DROP TRIGGER IF EXISTS sc_fail_trg ON "{table}"; DROP FUNCTION IF EXISTS sc_fail()""");
        }

        Assert.Equal(before, await WrittenStateAsync()); // the reservation, units, segments, audits, activities and counter: nothing half-done
        Assert.Equal(0, await StaffCancelCountAsync());
        Assert.Empty(_hints);

        var retry = await StaffCancelAsync(rig.Staff, id, version, manager);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.False((await JsonAsync(retry)).GetProperty("replayed").GetBoolean());
        Assert.Equal((2, 2, 1), (await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "Action" = 'Cancelled' """), await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' """), await StaffCancelCountAsync()));
        Assert.Single(_hints);
    }
}
