using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Api;
using TheBha.Application.Notifications;
using TheBha.Domain.Bookings;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR12E: <c>POST /api/admin/v1/properties/{id}/arrival-requests/{requestId}/decision</c>, a Manager's approval or refusal of an after-hours arrival request (a partial of
/// <see cref="ReservationCheckInTests"/>: its rig, logins, clock, advisory-lock and state-fingerprint helpers). Real PostgreSQL, the Property's wall clock (UTC+7, so the 22:00 cut-off of the check-in date is 15:00Z).
/// Requests are inserted with the domain constructor at chosen wall-clock times; the bookings they belong to are real. The gate is <c>Booking:ReservationManagement:ArrivalRequests:PropertyIds</c> only.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private const string Manager2 = "manager2@example.com";
    private static readonly string[] DecisionFields = ["decidedAtUtc", "noShowDeadlineUtc", "replayed", "requestId", "reservationId", "status"];
    private static readonly object ApproveBody = new { decision = "Approve" };
    private static readonly object DeclineBody = new { decision = "Decline" };

    private static string DecisionUrl(Guid property, Guid request) => $"/api/admin/v1/properties/{property}/arrival-requests/{request}/decision";

    private static Task<HttpResponseMessage> DecideAsync(HttpClient client, string? cookie, Guid request, object? body, Guid? property = null) =>
        client.SendAsync(Req(HttpMethod.Post, DecisionUrl(property ?? PropertyId, request), body, cookie));

    private static Task<HttpResponseMessage> RawDecideAsync(HttpClient client, string? cookie, Guid request, string json, string? origin = AdminOrigin, string contentType = "application/json")
    {
        var message = new HttpRequestMessage(HttpMethod.Post, DecisionUrl(PropertyId, request)) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json)) };
        message.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        if (origin is not null)
        {
            message.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (cookie is not null)
        {
            message.Headers.Add("Cookie", cookie);
        }

        return client.SendAsync(message);
    }

    /// <summary>An after-hours request at the Property's wall-clock <paramref name="day"/> and <paramref name="time"/>, submitted at <see cref="FixedUtc"/>.</summary>
    private async Task<Guid> AddAfterHoursAsync(Guid reservation, DateOnly day, string time)
    {
        var request = new ReservationArrivalRequest(Guid.NewGuid(), PropertyId, reservation, ArrivalRequestKind.AfterHoursArrival, day, TimeOnly.Parse(time), "Asia/Ho_Chi_Minh", Local(day, time), FixedUtc);
        await using var context = Factory.CreateDbContext();
        context.Add(request);
        await context.SaveChangesAsync();
        return request.Id;
    }

    private async Task<ReservationArrivalRequest> RequestRowAsync(Guid id)
    {
        await using var context = Factory.CreateDbContext();
        return await context.ReservationArrivalRequests.AsNoTracking().SingleAsync(request => request.Id == id);
    }

    private async Task<DateTimeOffset?> ExtensionAsync(Guid reservation)
    {
        await using var context = Factory.CreateDbContext();
        return await context.Reservations.AsNoTracking().Where(item => item.Id == reservation).Select(item => item.ArrivalDeadlineExtendedUntilUtc).SingleAsync();
    }

    private Task SetExtensionAsync(Guid reservation, DateTimeOffset until) =>
        ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = '{until.UtcDateTime:yyyy-MM-dd HH:mm:ss.ffffff}+00' WHERE "Id" = '{reservation}'""");

    /// <summary>The Reservation row without the one column an approval may move: everything else on it must stay as it was.</summary>
    private Task<string> RowSansExtensionAsync(Guid reservation) =>
        ScalarAsync<string>($"""SELECT (to_jsonb(r) - 'ArrivalDeadlineExtendedUntilUtc')::text AS "Value" FROM "Reservations" r WHERE "Id" = '{reservation}'""");

    /// <summary>Every table a decision must leave alone: the whole of <see cref="WrittenStateAsync"/> except the Reservations table (an approval may move one column of one row, checked on its own), and the estimates.</summary>
    private async Task<string> OtherStateAsync() =>
        string.Join(", ", (await WrittenStateAsync()).Split(", ").Where(part => !part.StartsWith("Reservations=", StringComparison.Ordinal)))
        + await ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(e)::text || e.xmin::text, '|' ORDER BY "ReservationId")), '') AS "Value" FROM "ReservationArrivalEstimates" e""");

    private static async Task<JsonElement> DecisionOkAsync(HttpResponseMessage response, string status)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        var body = await JsonAsync(response);
        Assert.Equal(DecisionFields, body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(status, body.GetProperty("status").GetString());
        return body;
    }

    private static void AssertNoStore(HttpResponseMessage response) => Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));

    /// <summary>One open Direct booking (check-in <c>CheckIn + startOffset - 3</c>) and an after-hours request on it, <paramref name="day"/> days after that check-in at <paramref name="time"/>. Moves no clock: bookings are made first.</summary>
    private async Task<(Guid Reservation, Guid Request)> NewAfterHoursAsync(Rig rig, string key, string time = "23:30", int day = 0, int startOffset = 3)
    {
        var (reservation, _) = await BookingAsync(rig, false, key, startOffset: startOffset);
        return (reservation, await AddAfterHoursAsync(reservation, CheckIn.AddDays(startOffset - 3 + day), time));
    }

    /// <summary>Moves the clock and signs in again: a Staff session older than 8 hours of the moved clock is gone.</summary>
    private async Task<string> AtAsync(Rig rig, DateTimeOffset instant, string who)
    {
        Factory.Clock.UtcNow = instant;
        return await Login(rig, who);
    }

    // ---- who may decide, and where ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_a_Manager_with_a_membership_at_this_property_decides_and_the_answers_come_in_the_published_order()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-auth");
        var now = Local(CheckIn, "22:30");
        var (manager, desk, outsider) = (await AtAsync(rig, now, Manager), await Login(rig, Desk), await Login(rig, Outsider));
        using var customer = Https(rig.Host);
        await CreateCustomerAsync(rig.Host, customer, "dd-customer@example.com");
        var before = await QueueWrittenAsync();
        var hints = _hints.Count;

        Assert.Equal(HttpStatusCode.Unauthorized, (await DecideAsync(rig.Staff, null, request, ApproveBody)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DecideAsync(rig.Staff, ".TheBha.Staff=garbage", request, ApproveBody)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DecideAsync(customer, null, request, ApproveBody)).StatusCode); // a signed-in Customer is never a Staff session
        Assert.Equal(HttpStatusCode.Unauthorized, (await RawDecideAsync(rig.Staff, null, request, "{")).StatusCode); // auth before the body
        foreach (var (cookie, property) in new[] { (desk, PropertyId), (outsider, PropertyId), (desk, rig.OtherPropertyId), (manager, rig.OtherPropertyId), (manager, Guid.NewGuid()) })
        {
            // FrontDesk is refused (check-in is theirs, this is not), as is a member of another Property, and a Property of which there is no membership is 403 and never a 404 that names ids.
            var denied = await DecideAsync(rig.Staff, cookie, request, ApproveBody, property);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            AssertNoStore(denied);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await RawDecideAsync(rig.Staff, desk, request, "{")).StatusCode); // 403 before the body is read

        // The Staff write boundary: exactly one approved Origin, and a JSON body.
        Assert.Equal(HttpStatusCode.Forbidden, (await RawDecideAsync(rig.Staff, manager, request, """{"decision":"Approve"}""", origin: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await RawDecideAsync(rig.Staff, manager, request, """{"decision":"Approve"}""", origin: "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await RawDecideAsync(rig.Staff, manager, request, """{"decision":"Approve"}""", contentType: "text/plain")).StatusCode);

        Assert.Equal(before, await QueueWrittenAsync());
        Assert.Equal(hints, _hints.Count);
        Assert.Equal(ArrivalRequestState.Pending, (await RequestRowAsync(request)).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rig.Staff, manager, request, DeclineBody)).StatusCode); // the Manager of this Property decides
        Assert.Equal(reservation, (await RequestRowAsync(request)).ReservationId);
    }

    [Fact]
    public async Task The_route_is_closed_in_LocalGate_outside_its_own_list_and_for_an_inactive_property_and_a_closed_route_never_answers_400()
    {
        using var rig = await StartAsync(); // no arrival gate; the no-show pilot is on
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-closed");
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        async Task<string> RowsAsync() => await ArrivalDumpAsync() + await UntouchedAsync() + await XminAsync(reservation); // not the Staff rows: every sign-in below writes one
        var before = await RowsAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(rig.Staff, manager, request, ApproveBody)).StatusCode); // the default: no Property listed, even for a Manager
        Assert.Equal(HttpStatusCode.NotFound, (await RawDecideAsync(rig.Staff, manager, request, "{")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DecideAsync(rig.Staff, null, request, ApproveBody)).StatusCode); // the session is checked before the gate

        var (local, localClient) = QueueHost(AdminCalendarAccessMode.LocalGate, null, PropertyId);
        using var _1 = local;
        using var _2 = localClient;
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(localClient, null, request, ApproveBody)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await RawDecideAsync(localClient, null, request, "{")).StatusCode);

        var (elsewhere, elsewhereClient) = QueueHost(AdminCalendarAccessMode.Staff, null, rig.OtherPropertyId);
        using var _3 = elsewhere;
        using var _4 = elsewhereClient;
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(elsewhereClient, await LoginOnAsync(elsewhereClient, Manager), request, ApproveBody)).StatusCode);

        // The Arrivals list's own gate and the cancellation and read lists never open it.
        using var arrivals = ArrivalsClient(true, AdminCalendarAccessMode.Staff, PropertyId);
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(arrivals, await LoginOnAsync(arrivals, Manager), request, ApproveBody)).StatusCode);

        // Listed: it is open; then inactive: 404, also before the body is read.
        var (on, onClient) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId);
        using var _5 = on;
        using var _6 = onClient;
        var open = await LoginOnAsync(onClient, Manager);
        Assert.Equal(HttpStatusCode.BadRequest, (await RawDecideAsync(onClient, open, request, "{")).StatusCode);
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        var inactive = await DecideAsync(onClient, open, request, ApproveBody);
        Assert.Equal(HttpStatusCode.NotFound, inactive.StatusCode);
        AssertNoStore(inactive);
        Assert.Equal(HttpStatusCode.NotFound, (await RawDecideAsync(onClient, open, request, "{")).StatusCode);
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}'""");

        Assert.Equal(before, await RowsAsync());
    }

    [Fact]
    public async Task Anything_but_exactly_the_decision_is_a_400_and_writes_nothing()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (_, request) = await NewAfterHoursAsync(rig, "dd-body");
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        var before = await QueueWrittenAsync();

        foreach (var json in new[]
        {
            "{}", """{"decision":"approve"}""", """{"decision":"APPROVE"}""", """{"decision":" Approve"}""", """{"decision":"Approve "}""", """{"decision":"Declined"}""", """{"decision":0}""", """{"decision":1}""",
            """{"decision":null}""", """{"decision":""}""", """{"decision":true}""", """{"decision":["Approve"]}""", """{"decision":"Approve","actor":"staff:1"}""", """{"decision":"Approve","deadline":"2026-12-31T00:00:00Z"}""",
            """{"decision":"Approve","reason":"free text"}""", """{"decision":"Approve","fee":1}""", """{"decision":"Approve","arrivalTime":"23:45"}""", "null", "[]", "\"Approve\"", "0", "{", "", "   "
        })
        {
            var response = await RawDecideAsync(rig.Staff, manager, request, json);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{json} -> {(int)response.StatusCode}");
            AssertNoStore(response);
        }

        Assert.Equal(before, await QueueWrittenAsync());
        Assert.Equal(ArrivalRequestState.Pending, (await RequestRowAsync(request)).Status);
    }

    [Fact]
    public async Task Only_an_after_hours_request_of_a_Direct_booking_at_this_property_is_found_and_everything_else_is_one_alike_404()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (direct, afterHours) = await NewAfterHoursAsync(rig, "dd-scope");
        var early = await AddRequestAsync(direct, ArrivalRequestKind.EarlyCheckIn, Local(CheckIn, "23:00"), time: "09:00");
        var (held, _) = await BookingAsync(rig, true, "dd-scope-hold");
        var heldRequest = await AddAfterHoursAsync(held, CheckIn, "23:30"); // a Hold-sourced booking never had the intake
        Factory.Clock.UtcNow = Local(CheckIn, "22:30");
        await Cli(rig.Host, "--email", Manager2, "--property-id", rig.OtherPropertyId.ToString(), "--role", StaffRole.Manager);
        var (host, client) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId, rig.OtherPropertyId);
        using var _ = host;
        using var __ = client;
        var other = await LoginOnAsync(client, Manager2); // a Manager of the other Property
        var mine = await LoginOnAsync(client, Manager);
        var before = await QueueWrittenAsync();

        var answers = new List<string>();
        foreach (var (cookie, property, id) in new[]
        {
            (mine, PropertyId, early), (mine, PropertyId, heldRequest), (mine, PropertyId, Guid.NewGuid()), (mine, PropertyId, Guid.Empty), (other, rig.OtherPropertyId, afterHours) // another Property's Manager, this Property's request
        })
        {
            var response = await DecideAsync(client, cookie, id, ApproveBody, property);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            AssertNoStore(response);
            answers.Add(System.Text.RegularExpressions.Regex.Replace(await response.Content.ReadAsStringAsync(), "\"traceId\":\"[^\"]*\"", string.Empty));
        }

        Assert.Single(answers.Distinct()); // nothing tells the cases apart
        Assert.DoesNotContain("Approve", answers[0], StringComparison.Ordinal);
        Assert.Equal(before, await QueueWrittenAsync());
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(client, mine, afterHours, ApproveBody)).StatusCode);
    }

    // ---- what a decision writes -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Approving_past_midnight_after_22_00_sets_the_deadline_to_the_requested_time_with_the_Staff_actor_and_leaves_everything_else_and_reads_the_new_deadline()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-approve", "00:30", day: 1);
        var arrival = Local(CheckIn.AddDays(1), "00:30");
        var (manager, desk) = (await AtAsync(rig, Local(CheckIn, "22:30"), Manager), await Login(rig, Desk));
        var version = await VersionAsync(rig, reservation, desk);
        var staffId = await StaffIdAsync(Manager);
        var (queueHost, queueClient) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId);
        using var _1 = queueHost;
        using var _2 = queueClient;
        var queueCookie = await LoginOnAsync(queueClient, Desk);
        Assert.Equal([request], QueueIds(await QueueOkAsync(queueClient, queueCookie)));
        var rowBefore = await RowSansExtensionAsync(reservation);
        var other = await OtherStateAsync();
        var hints = _hints.Count;
        var requestBefore = await RequestRowAsync(request);

        var body = await DecisionOkAsync(await DecideAsync(rig.Staff, manager, request, ApproveBody), "Approved");

        var decidedAt = Local(CheckIn, "22:30");
        Assert.Equal((request, reservation, decidedAt, arrival, false), (body.GetProperty("requestId").GetGuid(), body.GetProperty("reservationId").GetGuid(), body.GetProperty("decidedAtUtc").GetDateTimeOffset(), body.GetProperty("noShowDeadlineUtc").GetDateTimeOffset(), body.GetProperty("replayed").GetBoolean()));
        var row = await RequestRowAsync(request);
        Assert.Equal((ArrivalRequestState.Approved, staffId, decidedAt, arrival), (row.Status, row.DecidedByStaffId, row.DecidedAtUtc, row.ApprovedNoShowDeadlineUtc)); // the audit: actor from the session, server time, the deadline that applied
        Assert.Equal((requestBefore.Kind, requestBefore.ArrivalDate, requestBefore.ArrivalTime, requestBefore.TimeZoneId, requestBefore.ArrivalAtUtc, requestBefore.SubmittedAtUtc), (row.Kind, row.ArrivalDate, row.ArrivalTime, row.TimeZoneId, row.ArrivalAtUtc, row.SubmittedAtUtc));
        Assert.Equal(arrival, await ExtensionAsync(reservation));
        Assert.Equal(rowBefore, await RowSansExtensionAsync(reservation)); // no check-in time, cut-off, status, price or version column but the one
        Assert.Equal(other, await OtherStateAsync()); // no unit, night, assignment, inventory, folio, Calendar activity, estimate or outbox row
        Assert.Equal(hints, _hints.Count);
        Assert.NotEqual(version, await VersionAsync(rig, reservation, desk)); // the extension is a write to the booking's row, so its version moves
        Assert.Empty(QueueIds(await QueueOkAsync(queueClient, queueCookie))); // decided: it leaves the Staff queue

        // The Arrivals list and the reminder read the new deadline through the code they already have.
        using var arrivals = ArrivalsClient(true, AdminCalendarAccessMode.Staff, PropertyId);
        var item = Assert.Single((await ArrivalsOkAsync(arrivals, await LoginOnAsync(arrivals, Manager))).GetProperty("items").EnumerateArray());
        Assert.Equal((arrival, false), (item.GetProperty("noShowDeadlineUtc").GetDateTimeOffset(), item.GetProperty("isNoShowDue").GetBoolean()));
        using var reminders = ReminderHost();
        Factory.Clock.UtcNow = Local(CheckIn, "23:00"); // past the standard deadline, before the approved one
        Assert.Equal(0, (await ScanAsync(reminders)).Enqueued);
        Assert.Equal(0, await EventCountAsync());
        Factory.Clock.UtcNow = arrival;
        Assert.Equal(1, (await ScanAsync(reminders)).Enqueued);
        Assert.Equal(arrival, DateTimeOffset.Parse(DeadlineOf(Assert.Single(await EventsAsync()).Payload)));

        // No-show: refused before the new deadline, and from exactly the new one it is the existing rule again.
        (manager, desk) = (await AtAsync(rig, arrival.AddTicks(-10), Manager), await Login(rig, Desk));
        var fresh = await VersionAsync(rig, reservation, desk);
        var early = await NoShowAsync(rig.Staff, reservation, fresh, manager);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Contains("deadline", await early.Content.ReadAsStringAsync());
        (manager, desk) = (await AtAsync(rig, arrival, Manager), await Login(rig, Desk));
        var done = await JsonAsync(await NoShowAsync(rig.Staff, reservation, fresh, manager));
        Assert.Equal(arrival, done.GetProperty("deadlineUtc").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_later_existing_deadline_is_kept_and_an_approval_that_does_not_lengthen_it_writes_no_booking_row()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (later, laterRequest) = await NewAfterHoursAsync(rig, "dd-later");
        var (equal, equalRequest) = await NewAfterHoursAsync(rig, "dd-equal", startOffset: 4); // checks in a day later; its request is that day's 23:30
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        var laterThan = Local(CheckIn.AddDays(1), "06:00");
        var exactly = Local(CheckIn.AddDays(1), "23:30"); // exactly the requested instant
        await SetExtensionAsync(later, laterThan);
        await SetExtensionAsync(equal, exactly);
        var (laterBefore, equalBefore) = (await XminAsync(later), await XminAsync(equal));
        var other = await OtherStateAsync();

        var first = await DecisionOkAsync(await DecideAsync(rig.Staff, manager, laterRequest, ApproveBody), "Approved");
        var second = await DecisionOkAsync(await DecideAsync(rig.Staff, manager, equalRequest, ApproveBody), "Approved");

        Assert.Equal(laterThan, first.GetProperty("noShowDeadlineUtc").GetDateTimeOffset()); // never shortened, and the recorded deadline is the one that applies
        Assert.Equal(exactly, second.GetProperty("noShowDeadlineUtc").GetDateTimeOffset());
        Assert.Equal((laterThan, exactly), (await ExtensionAsync(later), await ExtensionAsync(equal)));
        Assert.Equal((laterBefore, equalBefore), (await XminAsync(later), await XminAsync(equal))); // the Reservations rows were not written
        Assert.Equal(laterThan, (await RequestRowAsync(laterRequest)).ApprovedNoShowDeadlineUtc);
        Assert.Equal(other, await OtherStateAsync());
    }

    [Fact]
    public async Task Declining_changes_only_the_request_and_keeps_an_earlier_extension()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-decline");
        var (plain, plainRequest) = await NewAfterHoursAsync(rig, "dd-decline-plain", startOffset: 4);
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        var earlier = Local(CheckIn, "23:00");
        await SetExtensionAsync(reservation, earlier);
        var (xmin, plainXmin) = (await XminAsync(reservation), await XminAsync(plain));
        var other = await OtherStateAsync();
        var hints = _hints.Count;
        var staffId = await StaffIdAsync(Manager);

        var body = await DecisionOkAsync(await DecideAsync(rig.Staff, manager, request, DeclineBody), "Declined");
        await DecisionOkAsync(await DecideAsync(rig.Staff, manager, plainRequest, DeclineBody), "Declined");

        Assert.Equal(JsonValueKind.Null, body.GetProperty("noShowDeadlineUtc").ValueKind); // present, and null
        var row = await RequestRowAsync(request);
        Assert.Equal((ArrivalRequestState.Declined, staffId, Local(CheckIn, "22:30"), (DateTimeOffset?)null), (row.Status, row.DecidedByStaffId, row.DecidedAtUtc, row.ApprovedNoShowDeadlineUtc));
        Assert.Equal((earlier, (DateTimeOffset?)null), (await ExtensionAsync(reservation), await ExtensionAsync(plain)));
        Assert.Equal((xmin, plainXmin), (await XminAsync(reservation), await XminAsync(plain))); // no Reservations row written
        Assert.Equal(other, await OtherStateAsync());
        Assert.Equal(hints, _hints.Count);

        // The standard rule still stands for the booking that never had an extension.
        var standard = Local(CheckIn.AddDays(1), "22:00");
        manager = await AtAsync(rig, standard, Manager);
        var version = await VersionAsync(rig, plain, await Login(rig, Desk));
        Assert.Equal(standard, (await JsonAsync(await NoShowAsync(rig.Staff, plain, version, manager))).GetProperty("deadlineUtc").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_replay_answers_with_what_was_stored_after_the_booking_and_the_clock_moved_and_the_other_decision_is_a_409()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-replay");
        var (_, declined) = await NewAfterHoursAsync(rig, "dd-replay-d", startOffset: 4);
        var arrival = Local(CheckIn, "23:30");
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        var manager2 = await ManagerTwoAsync(rig);
        var first = await DecisionOkAsync(await DecideAsync(rig.Staff, manager, request, ApproveBody), "Approved");
        await DecisionOkAsync(await DecideAsync(rig.Staff, manager, declined, DeclineBody), "Declined");

        manager = await AtAsync(rig, Local(CheckIn, "23:00"), Manager);
        manager2 = await Login(rig, Manager2);
        var written = await QueueWrittenAsync();
        var hints = _hints.Count;
        var replay = await DecisionOkAsync(await DecideAsync(rig.Staff, manager2, request, ApproveBody), "Approved"); // a different Manager, a later time
        Assert.Equal((true, first.GetProperty("decidedAtUtc").GetDateTimeOffset(), arrival), (replay.GetProperty("replayed").GetBoolean(), replay.GetProperty("decidedAtUtc").GetDateTimeOffset(), replay.GetProperty("noShowDeadlineUtc").GetDateTimeOffset()));
        Assert.Equal(await StaffIdAsync(Manager), (await RequestRowAsync(request)).DecidedByStaffId); // the original actor, not the retrying one
        Assert.True((await DecisionOkAsync(await DecideAsync(rig.Staff, manager2, declined, DeclineBody), "Declined")).GetProperty("replayed").GetBoolean());
        foreach (var (id, body) in new[] { (request, DeclineBody), (declined, ApproveBody) })
        {
            var conflict = await DecideAsync(rig.Staff, manager, id, body);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            AssertNoStore(conflict);
        }

        Assert.Equal(written, await QueueWrittenAsync()); // nothing was written by a replay or a refusal
        Assert.Equal(hints, _hints.Count);

        // A replay is no shortcut past the guards: no session, FrontDesk, a closed gate and an inactive Property answer as for a new decision.
        Assert.Equal(HttpStatusCode.Unauthorized, (await DecideAsync(rig.Staff, null, request, ApproveBody)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(rig.Staff, await Login(rig, Desk), request, ApproveBody)).StatusCode);
        var (closed, closedClient) = QueueHost(AdminCalendarAccessMode.Staff, null, rig.OtherPropertyId); // the gate lists another Property only
        using (closed)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(closedClient, await LoginOnAsync(closedClient, Manager), request, ApproveBody)).StatusCode);
            closedClient.Dispose();
        }

        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(rig.Staff, manager, request, ApproveBody)).StatusCode);
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}'""");
        Assert.Equal(true, (await DecisionOkAsync(await DecideAsync(rig.Staff, manager, request, ApproveBody), "Approved")).GetProperty("replayed").GetBoolean()); // and open again it still replays

        // The booking ends as a no-show at the approved deadline; the request still answers from its own record, and so does the clock past its time.
        manager = await AtAsync(rig, arrival, Manager);
        var version = await VersionAsync(rig, reservation, await Login(rig, Desk));
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, reservation, version, manager)).StatusCode);
        manager = await AtAsync(rig, arrival.AddDays(3), Manager);
        written = await QueueWrittenAsync();
        var late = await DecisionOkAsync(await DecideAsync(rig.Staff, manager, request, ApproveBody), "Approved");
        Assert.Equal(first.GetProperty("decidedAtUtc").GetDateTimeOffset(), late.GetProperty("decidedAtUtc").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.Conflict, (await DecideAsync(rig.Staff, manager, request, DeclineBody)).StatusCode);
        Assert.Equal(written, await QueueWrittenAsync());
    }

    private async Task<string> ManagerTwoAsync(Rig rig)
    {
        await Cli(rig.Host, "--email", Manager2, "--property-id", PropertyId.ToString(), "--role", StaffRole.Manager);
        return await Login(rig, Manager2);
    }

    // ---- when it cannot be decided ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_request_cannot_be_decided_at_or_after_its_time_but_can_just_before_it_and_after_the_standard_deadline_has_passed()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-time");
        var (_, secondRequest) = await NewAfterHoursAsync(rig, "dd-time2", startOffset: 4);
        var arrival = Local(CheckIn, "23:30");
        var manager = await AtAsync(rig, arrival, Manager); // exactly the requested time
        var before = await QueueWrittenAsync();

        var atTime = await DecideAsync(rig.Staff, manager, request, ApproveBody);
        Assert.Equal(HttpStatusCode.Conflict, atTime.StatusCode);
        AssertNoStore(atTime);
        Assert.Equal(before, await QueueWrittenAsync());
        manager = await AtAsync(rig, arrival.AddMinutes(1), Manager); // a sign-in writes the Staff row, so the fingerprint is taken again after it
        before = await QueueWrittenAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await DecideAsync(rig.Staff, manager, request, DeclineBody)).StatusCode);
        Assert.Equal(before, await QueueWrittenAsync());
        Assert.Equal(ArrivalRequestState.Pending, (await RequestRowAsync(request)).Status);

        // One microsecond before: still decidable, with the clock long past the 22:00 standard deadline, and the new deadline is exactly the requested time.
        var next = Local(CheckIn.AddDays(1), "23:30");
        manager = await AtAsync(rig, next.AddTicks(-10), Manager);
        var body = await DecisionOkAsync(await DecideAsync(rig.Staff, manager, secondRequest, ApproveBody), "Approved");
        Assert.Equal(next, body.GetProperty("noShowDeadlineUtc").GetDateTimeOffset());
        Assert.Equal(reservation, (await RequestRowAsync(request)).ReservationId);
    }

    [Fact]
    public async Task A_booking_that_is_cancelled_checked_in_or_a_no_show_cannot_have_its_request_decided_and_nothing_is_reopened()
    {
        using var rig = await StartAsync(arrivalPilot: true, cancellationPilot: true);
        var (noShow, noShowRequest) = await NewAfterHoursAsync(rig, "dd-ns");
        var (checkedIn, checkedInRequest) = await NewAfterHoursAsync(rig, "dd-ci");
        var (cancelled, cancelledRequest) = await NewAfterHoursAsync(rig, "dd-cx", startOffset: 5);
        await AssignEveryUnitAsync(rig, checkedIn, 1);

        var desk = await AtAsync(rig, Local(CheckIn, "15:00"), Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        var manager = await AtAsync(rig, Local(CheckIn.AddDays(-1), "10:00"), Manager);
        Assert.Equal(HttpStatusCode.OK, (await StaffCancelAsync(rig.Staff, cancelled, await VersionAsync(rig, cancelled, await Login(rig, Desk)), manager)).StatusCode);
        manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, noShow, await VersionAsync(rig, noShow, await Login(rig, Desk)), manager)).StatusCode);
        var before = await QueueWrittenAsync();

        foreach (var request in new[] { noShowRequest, checkedInRequest, cancelledRequest })
        {
            foreach (var body in new[] { ApproveBody, DeclineBody })
            {
                var response = await DecideAsync(rig.Staff, manager, request, body);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                AssertNoStore(response);
            }

            Assert.Equal(ArrivalRequestState.Pending, (await RequestRowAsync(request)).Status);
        }

        Assert.Equal(before, await QueueWrittenAsync());
        Assert.Equal(["Cancelled", "Confirmed", "Cancelled"], new[] { await StatusAsync(noShow), await StatusAsync(checkedIn), await StatusAsync(cancelled) }); // a no-show is stored as Cancelled; none is reopened
        Assert.Null(await ExtensionAsync(noShow));
    }

    [Fact]
    public async Task An_approval_is_refused_when_the_stored_time_no_longer_means_the_same_instant_in_the_properties_zone_and_nothing_is_written()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-zone");
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        var before = await QueueWrittenAsync();

        foreach (var zone in new[] { "Asia/Tokyo", "Not/AZone" })
        {
            await ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = '{zone}' WHERE "Id" = '{PropertyId}'""");
            before = await QueueWrittenAsync();
            var response = await DecideAsync(rig.Staff, manager, request, ApproveBody);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            AssertNoStore(response);
            Assert.Equal(before, await QueueWrittenAsync());
            Assert.Equal(ArrivalRequestState.Pending, (await RequestRowAsync(request)).Status);
            Assert.Null(await ExtensionAsync(reservation));
        }

        await ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = 'Asia/Ho_Chi_Minh' WHERE "Id" = '{PropertyId}'""");
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rig.Staff, manager, request, ApproveBody)).StatusCode); // the same request is fine once the zone is back
    }

    // ---- races and failure ------------------------------------------------------------------------------------------------------

    private async Task<HttpResponseMessage[]> RaceAsync(Guid reservation, Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second)
    {
        var key = BookingAdvisoryLockKeys.ForReservationTransition(reservation);
        await using var blocker = await HoldAdvisoryAsync(key);
        var a = first();
        await WaitForWaitersAsync(key, 1);
        var b = second();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);
        return await Task.WhenAll(a, b);
    }

    [Theory]
    [InlineData(true)] // the no-show takes the reservation's lock first
    [InlineData(false)] // the decision takes it first
    public async Task A_decision_and_a_no_show_racing_for_one_booking_have_one_winner_and_the_booking_is_never_reopened(bool noShowFirst)
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-race-ns");
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        var version = await VersionAsync(rig, reservation, await Login(rig, Desk));

        Task<HttpResponseMessage> NoShowTask() => NoShowAsync(rig.Staff, reservation, version, manager);
        Task<HttpResponseMessage> DecisionTask() => DecideAsync(rig.Staff, manager, request, ApproveBody);
        var responses = noShowFirst ? await RaceAsync(reservation, NoShowTask, DecisionTask) : await RaceAsync(reservation, DecisionTask, NoShowTask);
        var (noShow, decision) = noShowFirst ? (responses[0], responses[1]) : (responses[1], responses[0]);

        if (noShowFirst)
        {
            Assert.Equal(HttpStatusCode.OK, noShow.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, decision.StatusCode);
            Assert.Equal("Cancelled", await StatusAsync(reservation));
            Assert.Equal(ArrivalRequestState.Pending, (await RequestRowAsync(request)).Status);
            Assert.Null(await ExtensionAsync(reservation)); // no deadline extended on a booking that is already over
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, noShow.StatusCode); // the deadline moved under it (and so did the version)
            Assert.Equal("Confirmed", await StatusAsync(reservation));
            Assert.Equal(ArrivalRequestState.Approved, (await RequestRowAsync(request)).Status);
            Assert.Equal(Local(CheckIn, "23:30"), await ExtensionAsync(reservation));
        }

        Assert.Equal(0, await AdvisoryAsync(BookingAdvisoryLockKeys.ForReservationTransition(reservation), granted: true));
    }

    [Theory]
    [InlineData(true)] // the cancellation takes the lock first
    [InlineData(false)]
    public async Task A_decision_and_a_Staff_cancellation_racing_for_one_booking_have_one_winner(bool cancelFirst)
    {
        using var rig = await StartAsync(arrivalPilot: true, cancellationPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-race-cx");
        var manager = await AtAsync(rig, Local(CheckIn.AddDays(-1), "10:00"), Manager);
        var version = await VersionAsync(rig, reservation, await Login(rig, Desk));

        Task<HttpResponseMessage> CancelTask() => StaffCancelAsync(rig.Staff, reservation, version, manager);
        Task<HttpResponseMessage> DecisionTask() => DecideAsync(rig.Staff, manager, request, DeclineBody);
        var responses = cancelFirst ? await RaceAsync(reservation, CancelTask, DecisionTask) : await RaceAsync(reservation, DecisionTask, CancelTask);
        var (cancel, decision) = cancelFirst ? (responses[0], responses[1]) : (responses[1], responses[0]);

        if (cancelFirst)
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Conflict), (cancel.StatusCode, decision.StatusCode));
            Assert.Equal((ArrivalRequestState.Pending, "Cancelled"), ((await RequestRowAsync(request)).Status, await StatusAsync(reservation)));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, decision.StatusCode); // a decline does not write the booking row, so the cancellation (same version) still goes through
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            Assert.Equal((ArrivalRequestState.Declined, "Cancelled"), ((await RequestRowAsync(request)).Status, await StatusAsync(reservation)));
        }
    }

    [Theory]
    [InlineData(true)] // the check-in takes the lock first
    [InlineData(false)]
    public async Task A_decision_and_a_check_in_racing_for_one_booking_have_one_winner(bool checkInFirst)
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-race-ci");
        await AssignEveryUnitAsync(rig, reservation, 1);
        var manager = await AtAsync(rig, Local(CheckIn, "15:00"), Manager);
        var desk = await Login(rig, Desk);
        var version = await VersionAsync(rig, reservation, desk);

        Task<HttpResponseMessage> CheckInTask() => CheckInAsync(rig, reservation, version, desk);
        Task<HttpResponseMessage> DecisionTask() => DecideAsync(rig.Staff, manager, request, ApproveBody);
        var responses = checkInFirst ? await RaceAsync(reservation, CheckInTask, DecisionTask) : await RaceAsync(reservation, DecisionTask, CheckInTask);
        var (checkIn, decision) = checkInFirst ? (responses[0], responses[1]) : (responses[1], responses[0]);

        if (checkInFirst)
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Conflict), (checkIn.StatusCode, decision.StatusCode));
            Assert.Equal(ArrivalRequestState.Pending, (await RequestRowAsync(request)).Status);
            Assert.Null(await ExtensionAsync(reservation));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, checkIn.StatusCode); // the approval moved the booking's version under the check-in that carried the old one
            Assert.Equal(0, await CheckedInCountAsync());
            Assert.Equal(Local(CheckIn, "23:30"), await ExtensionAsync(reservation));
        }
    }

    [Theory]
    [InlineData("Approve", "Approve")] // the second finds it decided the same way: a replay
    [InlineData("Approve", "Decline")] // the second finds it decided the other way: a conflict
    [InlineData("Decline", "Approve")]
    public async Task Two_Managers_deciding_one_request_leave_one_result_and_one_audit_from_the_first(string first, string second)
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-race-mm");
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        var manager2 = await ManagerTwoAsync(rig);
        var winner = await StaffIdAsync(Manager);

        var responses = await RaceAsync(
            reservation,
            () => DecideAsync(rig.Staff, manager, request, new { decision = first }),
            () => DecideAsync(rig.Staff, manager2, request, new { decision = second }));

        var row = await RequestRowAsync(request);
        Assert.Equal(HttpStatusCode.OK, responses[0].StatusCode);
        Assert.False((await JsonAsync(responses[0])).GetProperty("replayed").GetBoolean());
        Assert.Equal((first == second ? HttpStatusCode.OK : HttpStatusCode.Conflict), responses[1].StatusCode);
        if (first == second)
        {
            Assert.True((await JsonAsync(responses[1])).GetProperty("replayed").GetBoolean());
        }

        Assert.Equal((winner, first == "Approve" ? ArrivalRequestState.Approved : ArrivalRequestState.Declined, Local(CheckIn, "22:30")), (row.DecidedByStaffId, row.Status, row.DecidedAtUtc));
        Assert.Equal(first == "Approve" ? Local(CheckIn, "23:30") : null, await ExtensionAsync(reservation));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "ReservationArrivalRequests" WHERE "Status" <> 'Pending' """));
    }

    private async Task<HttpResponseMessage[]> RaceScanAsync(Guid reservation, Func<Task<HttpResponseMessage>> decision, Func<Task<int>> scan)
    {
        var key = BookingAdvisoryLockKeys.ForReservationTransition(reservation);
        await using var blocker = await HoldAdvisoryAsync(key);
        var first = decision();
        await WaitForWaitersAsync(key, 1);
        var second = scan();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);
        var responses = await first;
        Assert.Equal(0, await second); // the scan read its candidate before the lock, found it due at the standard deadline, and the revalidation under the lock saw the new one: nothing queued
        return [responses];
    }

    [Fact]
    public async Task A_reminder_scan_that_reads_a_booking_as_due_just_before_an_approval_commits_queues_nothing_and_queues_one_event_at_the_new_deadline()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-scan-race");
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager); // past the standard deadline: the booking is due for a reminder
        using var reminders = ReminderHost();

        var responses = await RaceScanAsync(reservation, () => DecideAsync(rig.Staff, manager, request, ApproveBody), async () => (await ScanAsync(reminders)).Enqueued);
        await DecisionOkAsync(responses[0], "Approved");

        Assert.Equal(0, await EventCountAsync());
        var arrival = Local(CheckIn, "23:30");
        Factory.Clock.UtcNow = arrival.AddTicks(-10);
        Assert.Equal(0, (await ScanAsync(reminders)).Enqueued); // the pre-filter reads the new deadline too
        Factory.Clock.UtcNow = arrival;
        Assert.Equal(1, (await ScanAsync(reminders)).Enqueued);
        var queued = Assert.Single(await EventsAsync());
        Assert.Equal(arrival, DateTimeOffset.Parse(DeadlineOf(queued.Payload)));
        Assert.Equal(BookingEmailEvents.NoShowReviewDueEventId(PropertyId, reservation, arrival), queued.Id);
    }

    [Fact]
    public async Task A_reminder_already_queued_at_the_standard_deadline_keeps_its_id_and_an_approval_makes_the_next_one_a_new_event_at_the_new_deadline()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-queued");
        using var reminders = ReminderHost();
        var standard = Local(CheckIn, "22:00");
        Factory.Clock.UtcNow = standard;
        Assert.Equal(1, (await ScanAsync(reminders)).Enqueued);
        var old = Assert.Single(await EventsAsync());
        Assert.Equal(standard, DateTimeOffset.Parse(DeadlineOf(old.Payload)));

        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        await DecisionOkAsync(await DecideAsync(rig.Staff, manager, request, ApproveBody), "Approved");
        Assert.Equal(0, (await ScanAsync(reminders)).Enqueued); // not due again before the new deadline
        Assert.Equal([old.Id], (await EventsAsync()).Select(item => item.Id).ToArray()); // the queued event is left exactly as it was: the producer never rewrites one

        var arrival = Local(CheckIn, "23:30");
        Factory.Clock.UtcNow = arrival;
        Assert.Equal(1, (await ScanAsync(reminders)).Enqueued);
        var events = await EventsAsync();
        Assert.Equal(2, events.Length);
        Assert.Equal(BookingEmailEvents.NoShowReviewDueEventId(PropertyId, reservation, arrival), events.Single(item => item.Id != old.Id).Id); // the id carries the deadline: a new event, not a duplicate
        // The old event's fate when it is consumed is the digest's existing revalidation ("deadline-changed"), driven by the same column in NoShowReminderDigestTests with a real approval.
    }

    private sealed class CommitFailure : DbTransactionInterceptor
    {
        public volatile bool Armed;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!Armed)
            {
                return ValueTask.FromResult(result);
            }

            Armed = false;
            throw new InvalidOperationException("COMMIT refused (test)");
        }
    }

    [Fact]
    public async Task A_failed_commit_leaves_no_decision_audit_or_deadline_behind_and_the_retry_is_decided_once()
    {
        var commit = new CommitFailure();
        using var rig = await StartAsync(
            arrivalPilot: true,
            services: services => services.AddScoped(_ => new TheBhaDbContext(new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(commit).Options)));
        var (reservation, request) = await NewAfterHoursAsync(rig, "dd-rollback");
        var manager = await AtAsync(rig, Local(CheckIn, "22:30"), Manager);
        var written = await QueueWrittenAsync();
        var hints = _hints.Count;

        commit.Armed = true; // fails the one COMMIT of the decision: its request update and its extension have both been sent by then
        var failed = await DecideAsync(rig.Staff, manager, request, ApproveBody);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.False(commit.Armed);
        Assert.Equal(written, await QueueWrittenAsync()); // nothing half-way: still Pending, no actor, no time, no deadline
        Assert.Equal(ArrivalRequestState.Pending, (await RequestRowAsync(request)).Status);
        Assert.Null(await ExtensionAsync(reservation));
        Assert.Equal(0, await AdvisoryAsync(BookingAdvisoryLockKeys.ForReservationTransition(reservation), granted: true)); // the lock went with the transaction
        Assert.Equal(hints, _hints.Count);

        var retry = await DecisionOkAsync(await DecideAsync(rig.Staff, manager, request, ApproveBody), "Approved");
        Assert.False(retry.GetProperty("replayed").GetBoolean());
        Assert.Equal(Local(CheckIn, "23:30"), await ExtensionAsync(reservation));
        Assert.True((await JsonAsync(await DecideAsync(rig.Staff, manager, request, ApproveBody))).GetProperty("replayed").GetBoolean());
    }

    // ---- the published contract -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task OpenApi_publishes_the_decision_POST_with_its_two_schemas_and_leaves_the_intake_and_queue_status_enum_as_it_was()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var swagger = await rig.Staff.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var route = swagger.GetProperty("paths").GetProperty("/api/admin/v1/properties/{propertyId}/arrival-requests/{requestId}/decision");
        Assert.Equal(["post"], route.EnumerateObject().Select(operation => operation.Name).ToArray());
        Assert.Equal(["200", "400", "401", "403", "404", "409"], route.GetProperty("post").GetProperty("responses").EnumerateObject().Select(response => response.Name).Order(StringComparer.Ordinal).ToArray());
        var schemas = swagger.GetProperty("components").GetProperty("schemas");
        string[] Fields(string schema) => schemas.GetProperty(schema).GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["decision"], Fields("ArrivalRequestDecisionApiRequest")); // no actor, deadline, time, fee or reason
        Assert.Equal(DecisionFields, Fields("StaffArrivalRequestDecisionDto"));
        Assert.Equal(["Pending"], schemas.GetProperty("ArrivalRequestStatus").GetProperty("enum").EnumerateArray().Select(value => value.GetString()).ToArray()); // the frozen guest and queue contracts
    }
}
