using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Data.Common;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR12C Phase B: <c>POST /api/v1/reservations/{id}/manage/arrival-requests</c> (a partial of <see cref="ReservationCheckInTests"/>, sharing its rig, Staff logins, hint spy and lock helpers). Real PostgreSQL,
/// the Property's wall clock (Asia/Ho_Chi_Minh, UTC+7; check-in 14:00, check-out 12:00), an arrival-request gate naming the seeded Property on the rig's host and a second host without it. A request is stored Pending
/// (received, not approved) and nothing else is written.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private const string ArrivalPilotKey = "Booking:ReservationManagement:ArrivalRequests:PropertyIds:0";
    private const string ArrivalTable = "ReservationArrivalRequests";

    private object After(string time = "00:30", int day = 1) => new { kind = "AfterHoursArrival", arrivalDate = $"{CheckIn.AddDays(day):yyyy-MM-dd}", arrivalTime = time };

    private object Early(string time = "09:00", int day = 0) => new { kind = "EarlyCheckIn", arrivalDate = $"{CheckIn.AddDays(day):yyyy-MM-dd}", arrivalTime = time };

    private static Task<HttpResponseMessage> ArrivalAsync(HttpClient client, Guid id, string? cookie, object? body, bool csrf = true) =>
        SendAsync(client, HttpMethod.Post, $"/api/v1/reservations/{id}/manage/arrival-requests", body ?? new { }, csrf, cookie: cookie);

    private Task<long> ArrivalRowsAsync() => CountAsync(ArrivalTable);

    /// <summary>The rows themselves, so a test can say a refusal changed none of them.</summary>
    private Task<string> ArrivalDumpAsync() => ScalarAsync<string>($"""SELECT coalesce(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id"), '') AS "Value" FROM "{ArrivalTable}" t""");

    /// <summary>What an intake must leave alone beyond <see cref="WrittenStateAsync"/>: the estimate, and the stored cutoff and extended deadline of every reservation (the whole row's system version is in the other).</summary>
    private Task<string> UntouchedAsync() => ScalarAsync<string>(
        """SELECT (SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(e)::text || e.xmin::text, '|' ORDER BY "ReservationId")), '') FROM "ReservationArrivalEstimates" e) || '/' || (SELECT coalesce(string_agg(coalesce("CancellationCutoffUtc"::text, '-') || ',' || coalesce("ArrivalDeadlineExtendedUntilUtc"::text, '-'), '|' ORDER BY "Id"), '') FROM "Reservations") AS "Value" """);

    private async Task<JsonElement> CreatedAsync(HttpResponseMessage response, string kind)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        AssertNoStore(response);
        var body = await JsonAsync(response);
        Assert.Equal(["arrivalDate", "arrivalTime", "kind", "propertyTimeZoneId", "requestId", "status", "submittedAtUtc"], body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal((kind, "Pending", "Asia/Ho_Chi_Minh"), (body.GetProperty("kind").GetString(), body.GetProperty("status").GetString(), body.GetProperty("propertyTimeZoneId").GetString()));
        return body;
    }

    private async Task<(Guid Id, string Cookie)> GuestBookingAsync(Rig rig, string key)
    {
        var (id, _) = await BookAsync(rig, key);
        return (id, await ScSessionAsync(rig.Host, id));
    }

    // ---- who may write ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_guest_needs_exactly_this_reservations_live_session_and_only_the_signed_in_owner_acts_alone()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (a, cookieA) = await GuestBookingAsync(rig, "ar-a");
        var (b, cookieB) = await GuestBookingAsync(rig, "ar-b");
        using var owner = Https(rig.Host);
        await CreateCustomerAsync(rig.Host, owner, "ar-owner@example.com");
        var booked = await PostAsync(owner, "ar-acct", Body(startOffset: 5)); // the stay starts CheckIn + 2: the rooms of CheckIn are taken by the two guests
        var own = (await JsonAsync(booked)).GetProperty("reservationId").GetGuid();
        using var stranger = Https(rig.Host);
        await CreateCustomerAsync(rig.Host, stranger, "ar-stranger@example.com");
        using var anonymous = Https(rig.Host);
        var hold = await PostHoldAsync(owner, "ar-hold", HoldBody(startOffset: 8));
        var holdSourced = (await JsonAsync(await ConfirmAsync(owner, (await JsonAsync(hold)).GetProperty("holdId").GetGuid(), string.Empty))).GetProperty("reservationId").GetGuid();
        var spare = await IssueLinkAsync(rig.Host, a);
        var before = (await WrittenStateAsync(), await UntouchedAsync());
        _hints.Clear();

        await ScRefusedAsync(await ArrivalAsync(anonymous, a, null, After()), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await ArrivalAsync(anonymous, a, CookieHeader(new string('A', 43)), After()), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await ArrivalAsync(anonymous, a, cookieB, After()), HttpStatusCode.Unauthorized, NoSession); // another reservation's session
        await ScRefusedAsync(await ArrivalAsync(anonymous, Guid.NewGuid(), cookieA, After()), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await ArrivalAsync(anonymous, a, null, new { kind = "AfterHoursArrival", arrivalDate = $"{CheckIn.AddDays(1):yyyy-MM-dd}", arrivalTime = "00:30", token = spare }), HttpStatusCode.BadRequest, "request.invalid"); // no link secret in a body
        await ScRefusedAsync(await ArrivalAsync(anonymous, holdSourced, cookieA, After()), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await ArrivalAsync(anonymous, a, $".TheBha.Customer=garbage; {cookieA}", After()), HttpStatusCode.Unauthorized, "auth.session-invalid");
        await ScRefusedAsync(await ArrivalAsync(anonymous, a, cookieA, After(), csrf: false), HttpStatusCode.BadRequest, "auth.csrf-invalid");
        await ScRefusedAsync(await ArrivalAsync(stranger, own, null, After()), HttpStatusCode.NotFound, "reservation.not-found");
        await ScRefusedAsync(await ArrivalAsync(stranger, a, cookieA, After()), HttpStatusCode.NotFound, "reservation.not-found"); // MIXED: the stranger acts as the stranger only
        await ScRefusedAsync(await ArrivalAsync(owner, a, cookieA, After()), HttpStatusCode.NotFound, "reservation.not-found"); // and so does the owner of another booking
        await ScRefusedAsync(await ArrivalAsync(owner, holdSourced, null, After()), HttpStatusCode.NotFound, "reservation.not-found"); // a Hold-sourced reservation is outside this resource, even for its own account
        await ScRefusedAsync(await ArrivalAsync(anonymous, own, null, After()), HttpStatusCode.Unauthorized, NoSession);

        Assert.Equal(before, (await WrittenStateAsync(), await UntouchedAsync()));
        Assert.Equal(0, await ArrivalRowsAsync());
        Assert.Empty(_hints);

        var guest = await CreatedAsync(await ArrivalAsync(anonymous, a, cookieA, After()), "AfterHoursArrival");
        Assert.Equal(("00:30", $"{CheckIn.AddDays(1):yyyy-MM-dd}"), (guest.GetProperty("arrivalTime").GetString(), guest.GetProperty("arrivalDate").GetString()));
        await CreatedAsync(await ArrivalAsync(owner, own, cookieB, Early(day: 2)), "EarlyCheckIn"); // the account is the credential, whatever cookie rides along
        Assert.Equal(2, await ArrivalRowsAsync());
        Assert.Equal(("Confirmed", "Confirmed", "Confirmed"), (await StatusAsync(a), await StatusAsync(own), await StatusAsync(holdSourced)));
        Assert.Equal(before.Item2, await UntouchedAsync());
        Assert.Empty(_hints);
    }

    [Fact]
    public async Task A_booking_outside_the_gate_or_at_an_inactive_Property_is_a_404_only_after_access_is_proven_and_the_gate_is_off_by_default()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        using var off = ManageHost(SpyOnHints); // the same database, the arrival-request list empty (the default)
        using var offClient = Https(off);
        var (id, cookie) = await GuestBookingAsync(rig, "ar-off");
        var before = await WrittenStateAsync();
        _hints.Clear();

        await ScRefusedAsync(await ArrivalAsync(offClient, id, cookie, After()), HttpStatusCode.NotFound, "reservation.not-found"); // proven access, gate off
        await ScRefusedAsync(await ArrivalAsync(offClient, Guid.NewGuid(), cookie, After()), HttpStatusCode.Unauthorized, NoSession); // no proof: the same 401, so the gate is not revealed
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        try
        {
            await ScRefusedAsync(await ArrivalAsync(Https(rig.Host), id, cookie, After()), HttpStatusCode.NotFound, "reservation.not-found");
            await ScRefusedAsync(await ArrivalAsync(Https(rig.Host), id, null, After()), HttpStatusCode.Unauthorized, NoSession);
        }
        finally
        {
            await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}'""");
        }

        Factory.Clock.UtcNow = Factory.Clock.UtcNow.AddHours(25); // the session is over: access is no longer proven, so even the gate answer gives way to the 401
        await ScRefusedAsync(await ArrivalAsync(offClient, id, cookie, After()), HttpStatusCode.Unauthorized, NoSession);
        Assert.Equal((before, 0L), (await WrittenStateAsync(), await ArrivalRowsAsync()));
        Assert.Empty(_hints);
    }

    // ---- the window ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("EarlyCheckIn", 0, "00:00", 201, null)]
    [InlineData("EarlyCheckIn", 0, "13:59", 201, null)]
    [InlineData("EarlyCheckIn", 0, "14:00", 400, "validation.arrival-request-time-out-of-window")]
    [InlineData("EarlyCheckIn", 0, "14:01", 400, "validation.arrival-request-time-out-of-window")]
    [InlineData("EarlyCheckIn", 1, "08:00", 400, "validation.arrival-request-date-out-of-window")]
    [InlineData("EarlyCheckIn", -1, "08:00", 400, "validation.arrival-request-date-out-of-window")]
    [InlineData("AfterHoursArrival", 0, "21:59", 400, "validation.arrival-request-time-out-of-window")]
    [InlineData("AfterHoursArrival", 0, "22:00", 400, "validation.arrival-request-time-out-of-window")] // at exactly 22:00 the no-show cut-off applies
    [InlineData("AfterHoursArrival", 0, "22:01", 201, null)]
    [InlineData("AfterHoursArrival", 0, "23:59", 201, null)]
    [InlineData("AfterHoursArrival", 1, "00:00", 201, null)]
    [InlineData("AfterHoursArrival", 1, "00:30", 201, null)] // the booking keeps its own dates
    [InlineData("AfterHoursArrival", 1, "11:59", 201, null)]
    [InlineData("AfterHoursArrival", 1, "12:00", 400, "validation.arrival-request-time-out-of-window")] // the check-out time
    [InlineData("AfterHoursArrival", 2, "00:30", 400, "validation.arrival-request-date-out-of-window")]
    [InlineData("AfterHoursArrival", -1, "23:00", 400, "validation.arrival-request-date-out-of-window")]
    public async Task The_window_is_the_one_the_rule_states_at_every_edge_and_a_new_request_stores_the_property_wall_clock_and_leaves_the_booking_alone(string kind, int day, string time, int status, string? code)
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, cookie) = await GuestBookingAsync(rig, "ar-win");
        var before = (await WrittenStateAsync(), await UntouchedAsync(), await XminAsync(id));
        _hints.Clear();

        var response = await ArrivalAsync(Https(rig.Host), id, cookie, new { kind, arrivalDate = $"{CheckIn.AddDays(day):yyyy-MM-dd}", arrivalTime = time });

        if (status == 201)
        {
            var body = await CreatedAsync(response, kind);
            Assert.Equal(time, body.GetProperty("arrivalTime").GetString());
            var wall = CheckIn.AddDays(day).ToDateTime(TimeOnly.Parse(time));
            Assert.Equal(new DateTimeOffset(wall, TimeSpan.FromHours(7)).ToUniversalTime(), await ScalarAsync<DateTimeOffset>($"""SELECT "ArrivalAtUtc" AS "Value" FROM "{ArrivalTable}" WHERE "ReservationId" = '{id}'"""));
            Assert.Equal(body.GetProperty("requestId").GetGuid(), await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "{ArrivalTable}" WHERE "ReservationId" = '{id}'"""));
            Assert.Equal(1, await ArrivalRowsAsync());
        }
        else
        {
            await ScRefusedAsync(response, HttpStatusCode.BadRequest, code!);
            Assert.Equal(0, await ArrivalRowsAsync());
        }

        Assert.Equal(before, (await WrittenStateAsync(), await UntouchedAsync(), await XminAsync(id))); // dates, status, deadline, estimate, stock, folio and version are as they were
        Assert.Equal((CheckIn, CheckIn.AddDays(1)), (await ScalarAsync<DateOnly>($"""SELECT "CheckIn" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""), await ScalarAsync<DateOnly>($"""SELECT "CheckOut" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""")));
        Assert.Empty(_hints);
    }

    [Fact]
    public async Task A_malformed_body_is_a_400_before_anything_is_written_and_nothing_beyond_the_three_fields_is_accepted()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, cookie) = await GuestBookingAsync(rig, "ar-bad");
        using var client = Https(rig.Host);
        var date = $"{CheckIn:yyyy-MM-dd}";
        var next = $"{CheckIn.AddDays(1):yyyy-MM-dd}";
        var before = await WrittenStateAsync();

        foreach (var (body, code) in new (object, string)[]
        {
            (new { arrivalDate = date, arrivalTime = "09:00" }, "validation.arrival-request-kind-invalid"),
            (new { kind = (string?)null, arrivalDate = date, arrivalTime = "09:00" }, "validation.arrival-request-kind-invalid"),
            (new { kind = "earlycheckin", arrivalDate = date, arrivalTime = "09:00" }, "validation.arrival-request-kind-invalid"),
            (new { kind = "EARLYCHECKIN", arrivalDate = date, arrivalTime = "09:00" }, "validation.arrival-request-kind-invalid"),
            (new { kind = 0, arrivalDate = date, arrivalTime = "09:00" }, "request.invalid"), // a number is not a name (and not even a string)
            (new { kind = "LateCheckOut", arrivalDate = date, arrivalTime = "09:00" }, "validation.arrival-request-kind-invalid"),
            (new { kind = "EarlyCheckIn", arrivalTime = "09:00" }, "validation.arrival-date-invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = $"{date}T00:00:00+07:00", arrivalTime = "09:00" }, "validation.arrival-date-invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = date }, "validation.arrival-time-invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = date, arrivalTime = "9:00" }, "validation.arrival-time-invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = date, arrivalTime = "09:00:00" }, "validation.arrival-time-invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = date, arrivalTime = "09:00+07:00" }, "validation.arrival-time-invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = date, arrivalTime = "09:00", timeZoneId = "UTC" }, "request.invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = date, arrivalTime = "09:00", propertyId = PropertyId }, "request.invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = date, arrivalTime = "09:00", note = "please" }, "request.invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = date, arrivalTime = "09:00", fee = 100000 }, "request.invalid"),
            (new { kind = "EarlyCheckIn", arrivalDate = date, arrivalTime = "09:00", extendedUntilUtc = next }, "request.invalid")
        })
        {
            await ScRefusedAsync(await ArrivalAsync(client, id, cookie, body), HttpStatusCode.BadRequest, code);
        }

        Assert.Equal((before, 0L), (await WrittenStateAsync(), await ArrivalRowsAsync()));
    }

    [Fact]
    public async Task A_new_request_must_be_in_the_future_at_the_property_and_a_proposed_time_that_does_not_exist_or_happens_twice_is_refused()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, _) = await BookAsync(rig, "ar-fut");
        Factory.Clock.UtcNow = Local(CheckIn, "10:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        using var client = Https(rig.Host);

        await ScRefusedAsync(await ArrivalAsync(client, id, cookie, Early("09:00")), HttpStatusCode.BadRequest, "validation.arrival-request-not-in-future");
        await ScRefusedAsync(await ArrivalAsync(client, id, cookie, Early("10:00")), HttpStatusCode.BadRequest, "validation.arrival-request-not-in-future"); // exactly now is not ahead
        Assert.Equal(0, await ArrivalRowsAsync());
        await CreatedAsync(await ArrivalAsync(client, id, cookie, Early("10:01")), "EarlyCheckIn");
        await CreatedAsync(await ArrivalAsync(client, id, cookie, After("23:00", day: 0)), "AfterHoursArrival"); // one Pending per kind: the two kinds sit side by side
        Assert.Equal(2, await ArrivalRowsAsync());

        // The zone is the Property's own, never the host's: a Property whose zone has a skipped and a repeated hour. 2026-03-08 02:30 and 2026-11-01 01:30 in New York.
        await ExecuteAsync("""UPDATE "Properties" SET "TimeZone" = 'America/New_York' WHERE "Id" = '""" + PropertyId + "'");
        try
        {
            var (spring, springCookie) = (id, cookie);
            await ExecuteAsync($"""UPDATE "Reservations" SET "CheckIn" = '2026-03-08', "CheckOut" = '2026-03-10' WHERE "Id" = '{spring}'""");
            await ExecuteAsync($"""DELETE FROM "{ArrivalTable}" """);
            await ScRefusedAsync(await ArrivalAsync(client, spring, springCookie, new { kind = "EarlyCheckIn", arrivalDate = "2026-03-08", arrivalTime = "02:30" }), HttpStatusCode.BadRequest, "validation.arrival-time-nonexistent");
            await ExecuteAsync($"""UPDATE "Reservations" SET "CheckIn" = '2026-11-01', "CheckOut" = '2026-11-03' WHERE "Id" = '{spring}'""");
            await ScRefusedAsync(await ArrivalAsync(client, spring, springCookie, new { kind = "EarlyCheckIn", arrivalDate = "2026-11-01", arrivalTime = "01:30" }), HttpStatusCode.BadRequest, "validation.arrival-time-ambiguous");
            Assert.Equal(0, await ArrivalRowsAsync());
        }
        finally
        {
            await ExecuteAsync("""UPDATE "Properties" SET "TimeZone" = 'Asia/Ho_Chi_Minh' WHERE "Id" = '""" + PropertyId + "'");
        }

        // A zone the host cannot resolve: nothing is decided and nothing is written (fail closed, a 409, never a guess and never the server's zone).
        await ExecuteAsync("""UPDATE "Properties" SET "TimeZone" = 'Mars/Olympus_Mons' WHERE "Id" = '""" + PropertyId + "'");
        try
        {
            await ExecuteAsync($"""UPDATE "Reservations" SET "CheckIn" = '{CheckIn:yyyy-MM-dd}', "CheckOut" = '{CheckIn.AddDays(1):yyyy-MM-dd}' WHERE "Id" = '{id}'""");
            await ScRefusedAsync(await ArrivalAsync(client, id, cookie, Early("10:30")), HttpStatusCode.Conflict, "reservation.arrival-request-unavailable");
            Assert.Equal(0, await ArrivalRowsAsync());
        }
        finally
        {
            await ExecuteAsync("""UPDATE "Properties" SET "TimeZone" = 'Asia/Ho_Chi_Minh' WHERE "Id" = '""" + PropertyId + "'");
        }
    }

    // ---- replay and conflict ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_same_request_again_answers_the_stored_one_even_after_its_time_has_passed_and_a_different_time_of_the_same_kind_is_a_conflict()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, _) = await BookAsync(rig, "ar-replay");
        Factory.Clock.UtcNow = Local(CheckIn, "21:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        using var client = Https(rig.Host);

        var first = await CreatedAsync(await ArrivalAsync(client, id, cookie, After("00:30")), "AfterHoursArrival");
        Assert.Equal(1, await ArrivalRowsAsync());
        var stored = await ArrivalDumpAsync();

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "01:00"); // the requested 00:30 has passed; the session (24 h) still lives
        var replay = await ArrivalAsync(client, id, cookie, After("00:30"));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        AssertNoStore(replay);
        Assert.Equal(first.ToString(), (await JsonAsync(replay)).ToString()); // the original id, submittedAtUtc and payload
        Assert.Equal(stored, await ArrivalDumpAsync());

        await ScRefusedAsync(await ArrivalAsync(client, id, cookie, After("02:00")), HttpStatusCode.Conflict, "reservation.arrival-request-exists"); // no edit, replace or withdraw
        await ScRefusedAsync(await ArrivalAsync(client, id, cookie, After("00:45")), HttpStatusCode.BadRequest, "validation.arrival-request-not-in-future"); // a different time that is itself in the past is a plain 400
        Assert.Equal(stored, await ArrivalDumpAsync());

        // Access, the gate and the booking's state are judged before a replay: a replay is never a way around them.
        await ScRefusedAsync(await ArrivalAsync(client, id, null, After("00:30")), HttpStatusCode.Unauthorized, NoSession);
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, id, await VersionAsync(rig, id, desk), desk)).StatusCode); // the guest has arrived
        await ScRefusedAsync(await ArrivalAsync(client, id, cookie, After("00:30")), HttpStatusCode.Conflict, "reservation.arrival-request-not-allowed");
        Assert.Equal(stored, await ArrivalDumpAsync());
    }

    private async Task<(HttpResponseMessage First, HttpResponseMessage Second)> QueuedPairAsync(Rig rig, Guid id, Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second)
    {
        var key = BookingAdvisoryLockKeys.ForReservationTransition(id);
        _hints.Clear();
        await using var blocker = await HoldAdvisoryAsync(key);
        var one = first();
        await WaitForWaitersAsync(key, 1);
        var two = second();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);
        return (await one.WaitAsync(Limit), await two.WaitAsync(Limit));
    }

    [Fact]
    public async Task Two_identical_requests_racing_create_exactly_one_row_and_two_different_times_of_a_kind_create_one_and_a_conflict()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, cookie) = await GuestBookingAsync(rig, "ar-race");
        using var c1 = Https(rig.Host);
        using var c2 = Https(rig.Host);

        var (one, two) = await QueuedPairAsync(rig, id, () => ArrivalAsync(c1, id, cookie, After("00:30")), () => ArrivalAsync(c2, id, cookie, After("00:30")));

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.OK), (one.StatusCode, two.StatusCode));
        Assert.Equal((await JsonAsync(one)).ToString(), (await JsonAsync(two)).ToString());
        Assert.Equal(1, await ArrivalRowsAsync());

        await ExecuteAsync($"""DELETE FROM "{ArrivalTable}" """);
        var (a, b) = await QueuedPairAsync(rig, id, () => ArrivalAsync(c1, id, cookie, After("00:30")), () => ArrivalAsync(c2, id, cookie, After("00:45")));
        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        await ScRefusedAsync(b, HttpStatusCode.Conflict, "reservation.arrival-request-exists");
        Assert.Equal(("00:30:00", 1L), (await ScalarAsync<string>($"""SELECT "ArrivalTime"::text AS "Value" FROM "{ArrivalTable}" """), await ArrivalRowsAsync()));
        Assert.Empty(_hints);
    }

    // ---- the lock: what changes while a request waits -----------------------------------------------------------------------

    [Fact]
    public async Task A_proposed_time_that_passes_or_a_session_that_expires_while_the_request_waits_for_the_lock_is_judged_at_the_clock_after_the_wait()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, _) = await BookAsync(rig, "ar-wait");
        Factory.Clock.UtcNow = Local(CheckIn, "09:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        using var client = Https(rig.Host);
        var key = BookingAdvisoryLockKeys.ForReservationTransition(id);

        await using (var blocker = await HoldAdvisoryAsync(key))
        {
            var waiting = ArrivalAsync(client, id, cookie, Early("09:30"));
            await WaitForWaitersAsync(key, 1);
            Factory.Clock.UtcNow = Local(CheckIn, "09:31"); // the proposed time passes while the request waits
            await ReleaseAsync(blocker, key);
            await ScRefusedAsync(await waiting.WaitAsync(Limit), HttpStatusCode.BadRequest, "validation.arrival-request-not-in-future");
        }

        Assert.Equal(0, await ArrivalRowsAsync());

        Factory.Clock.UtcNow = Local(CheckIn, "09:00");
        await using (var blocker = await HoldAdvisoryAsync(key))
        {
            var waiting = ArrivalAsync(client, id, cookie, Early("13:00"));
            await WaitForWaitersAsync(key, 1);
            Factory.Clock.UtcNow = Local(CheckIn, "09:00").AddHours(24); // the 24-hour session ends while the request waits
            await ReleaseAsync(blocker, key);
            await ScRefusedAsync(await waiting.WaitAsync(Limit), HttpStatusCode.Unauthorized, NoSession);
        }

        Assert.Equal(0, await ArrivalRowsAsync());
        Factory.Clock.UtcNow = Local(CheckIn, "09:00");
        await CreatedAsync(await ArrivalAsync(client, id, cookie, Early("13:00")), "EarlyCheckIn"); // the very same request, with a live session and a future time
        Assert.Equal(1, await ArrivalRowsAsync());
    }

    [Fact]
    public async Task An_intake_leaves_real_assignments_an_existing_estimate_the_stored_cutoff_and_an_extended_deadline_exactly_as_they_were()
    {
        using var rig = await StartAsync(cancellationPilot: true, arrivalPilot: true);
        var (id, _) = await OpenBookingAsync(rig, false, "ar-real"); // a snapshotted booking (stored cutoff) with both rooms assigned
        await ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = timestamptz '{Local(CheckIn.AddDays(1), "01:00"):O}' WHERE "Id" = '{id}'""");
        var cookie = await ScSessionAsync(rig.Host, id);
        using var client = Https(rig.Host);
        var estimate = await SetArrivalAsync(client, id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "23:30" }, cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, estimate.StatusCode);

        // The state the intake must not touch is real, not empty.
        Assert.True(await EffectiveSegmentsAsync() > 0);
        Assert.Equal(1, await CountAsync("ReservationArrivalEstimates"));
        Assert.NotEqual(string.Empty, await CutoffAsync(id));
        Assert.NotEqual("-", await ScalarAsync<string>($"""SELECT coalesce("ArrivalDeadlineExtendedUntilUtc"::text, '-') AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        Assert.True(await CountAsync("DailyInventoryControls") > 0 || await CountAsync("ReservationUnitNights") > 0);
        var before = (await WrittenStateAsync(), await UntouchedAsync(), await SoldStateAsync(), await XminAsync(id), await StatusAsync(id));
        _hints.Clear();

        await CreatedAsync(await ArrivalAsync(client, id, cookie, Early("09:00")), "EarlyCheckIn");
        await CreatedAsync(await ArrivalAsync(client, id, cookie, After("00:30")), "AfterHoursArrival");
        Assert.Equal(HttpStatusCode.OK, (await ArrivalAsync(client, id, cookie, After("00:30"))).StatusCode);
        await ScRefusedAsync(await ArrivalAsync(client, id, cookie, After("00:45")), HttpStatusCode.Conflict, "reservation.arrival-request-exists");

        Assert.Equal(2, await ArrivalRowsAsync());
        Assert.Equal(before, (await WrittenStateAsync(), await UntouchedAsync(), await SoldStateAsync(), await XminAsync(id), await StatusAsync(id)));
        Assert.Empty(_hints);
    }

    /// <summary>Once armed, deletes the guest's session rows through another connection just before the read of the session's expiry that follows the lock and the ownership re-read: the session was there for every earlier read and is gone for this one.</summary>
    private sealed class SessionVanishesBeforeExpiryRead(string connectionString) : DbCommandInterceptor
    {
        private volatile bool _armed;
        private int _tripped;
        public int Trips => Volatile.Read(ref _tripped);

        public void Arm() => _armed = true;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (_armed && eventData.Context?.Database.CurrentTransaction is not null
                && command.CommandText.Contains("FROM \"ReservationManagementSessions\"", StringComparison.Ordinal) && !command.CommandText.Contains("FROM \"Reservations\"", StringComparison.Ordinal))
            {
                _armed = false;
                Interlocked.Increment(ref _tripped);
                await using var other = new NpgsqlConnection(connectionString);
                await other.OpenAsync(cancellationToken);
                await using var delete = new NpgsqlCommand("""DELETE FROM "ReservationManagementSessions" """, other);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task A_guest_session_that_is_gone_when_it_is_read_again_after_the_lock_is_a_401_and_neither_inserts_nor_replays()
    {
        var vanish = new SessionVanishesBeforeExpiryRead(Factory.ConnectionString);
        using var rig = await StartAsync(arrivalPilot: true, services: services => services.AddScoped(_ => new TheBhaDbContext(
            new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(vanish).Options)));
        var (id, cookie) = await GuestBookingAsync(rig, "ar-gone-1");
        using var client = Https(rig.Host);
        var created = await CreatedAsync(await ArrivalAsync(client, id, cookie, After("00:30")), "AfterHoursArrival"); // a stored request that a replay would answer
        var stored = await ArrivalDumpAsync();
        var before = (await WrittenStateAsync(), await UntouchedAsync());
        _hints.Clear();

        // A replay of the stored request: the session vanishes after the pre-lock access check and the ownership re-read, so there is no 200 and no payload.
        vanish.Arm();
        var replay = await ArrivalAsync(client, id, cookie, After("00:30"));
        var body = await replay.Content.ReadAsStringAsync();

        Assert.Equal(1, vanish.Trips);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(NoSession, Code(JsonDocument.Parse(body).RootElement));
        Assert.DoesNotContain(created.GetProperty("requestId").GetString()!, body);
        AssertNoStore(replay);
        Assert.Equal(stored, await ArrivalDumpAsync());
        Assert.Equal(before, (await WrittenStateAsync(), await UntouchedAsync()));
        Assert.Empty(_hints);
    }

    [Fact]
    public async Task A_new_request_whose_guest_session_vanishes_after_the_lock_is_a_401_with_no_row()
    {
        var vanish = new SessionVanishesBeforeExpiryRead(Factory.ConnectionString);
        using var rig = await StartAsync(arrivalPilot: true, services: services => services.AddScoped(_ => new TheBhaDbContext(
            new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(vanish).Options)));
        var (id, cookie) = await GuestBookingAsync(rig, "ar-gone-3");
        using var client = Https(rig.Host);
        var before = (await WrittenStateAsync(), await UntouchedAsync());
        _hints.Clear();
        vanish.Arm();

        var response = await ArrivalAsync(client, id, cookie, After("00:30"));

        Assert.Equal(1, vanish.Trips);
        await ScRefusedAsync(response, HttpStatusCode.Unauthorized, NoSession);
        Assert.Equal(0, await ArrivalRowsAsync());
        Assert.Equal(before, (await WrittenStateAsync(), await UntouchedAsync()));
        Assert.Empty(_hints);
        Assert.Equal(0, await AdvisoryAsync(BookingAdvisoryLockKeys.ForReservationTransition(id), granted: true));
    }

    [Fact]
    public async Task A_failure_while_storing_the_request_rolls_back_and_a_retry_creates_it_exactly_once()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, cookie) = await GuestBookingAsync(rig, "ar-rb");
        var before = (await WrittenStateAsync(), await UntouchedAsync());
        _hints.Clear();
        using var client = Https(rig.Host);

        await ExecuteAsync("""CREATE FUNCTION ar_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected failure'; END $$""");
        await ExecuteAsync($"""CREATE TRIGGER ar_fail_trg BEFORE INSERT ON "{ArrivalTable}" FOR EACH ROW EXECUTE FUNCTION ar_fail()""");
        try
        {
            var failed = false;
            try
            {
                failed = (await ArrivalAsync(client, id, cookie, After())).StatusCode == HttpStatusCode.InternalServerError;
            }
            catch (Exception)
            {
                failed = true; // the test server hands an unhandled exception to the caller
            }

            Assert.True(failed);
        }
        finally
        {
            await ExecuteAsync($"""DROP TRIGGER IF EXISTS ar_fail_trg ON "{ArrivalTable}"; DROP FUNCTION IF EXISTS ar_fail()""");
        }

        Assert.Equal((before, 0L), ((await WrittenStateAsync(), await UntouchedAsync()), await ArrivalRowsAsync()));
        Assert.Equal(0, await AdvisoryAsync(BookingAdvisoryLockKeys.ForReservationTransition(id), granted: true)); // the lock went with the transaction

        await CreatedAsync(await ArrivalAsync(client, id, cookie, After()), "AfterHoursArrival");
        Assert.Equal(1, await ArrivalRowsAsync());
        Assert.Equal(HttpStatusCode.OK, (await ArrivalAsync(client, id, cookie, After())).StatusCode);
        Assert.Equal(1, await ArrivalRowsAsync());
        Assert.Empty(_hints);
    }

    // ---- against the operational commands -----------------------------------------------------------------------------------

    private async Task<(Guid Id, string Cookie)> BookingAtAsync(Rig rig, string key, string at)
    {
        var (id, _) = await BookAsync(rig, key);
        // SYNTHETIC FIXTURE (as PR12A's): the stored cutoff is moved past the events so that it is not what ends the booking.
        await ExecuteAsync($"""UPDATE "Reservations" SET "CancellationCutoffUtc" = timestamptz '{Local(CheckIn.AddDays(1), "12:00"):O}' WHERE "Id" = '{id}'""");
        Factory.Clock.UtcNow = Local(CheckIn, at);
        return (id, await ScSessionAsync(rig.Host, id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_check_in_and_an_arrival_request_racing_have_one_order_and_the_check_in_keeps_its_own_guards(bool intakeFirst)
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, cookie) = await BookingAtAsync(rig, "ar-ci", "14:30");
        var desk = await Login(rig, Desk);
        var version = await VersionAsync(rig, id, desk);
        using var client = Https(rig.Host);

        Func<Task<HttpResponseMessage>> intake = () => ArrivalAsync(client, id, cookie, After("23:00", day: 0));
        Func<Task<HttpResponseMessage>> checkIn = () => CheckInAsync(rig, id, version, desk);
        var (first, second) = intakeFirst ? await QueuedPairAsync(rig, id, intake, checkIn) : await QueuedPairAsync(rig, id, checkIn, intake);

        if (intakeFirst)
        {
            await CreatedAsync(first, "AfterHoursArrival");
            Assert.Equal(HttpStatusCode.OK, second.StatusCode); // the check-in is judged by its own rules and is untouched by the Pending request
            Assert.Equal((1L, 1L), (await ArrivalRowsAsync(), await CheckedInCountAsync()));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            await ScRefusedAsync(second, HttpStatusCode.Conflict, "reservation.arrival-request-not-allowed");
            Assert.Equal((0L, 1L), (await ArrivalRowsAsync(), await CheckedInCountAsync()));
        }

    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_no_show_and_an_arrival_request_racing_have_one_order_and_a_pending_request_never_moves_the_deadline(bool intakeFirst)
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, cookie) = await BookingAtAsync(rig, "ar-ns", "22:00");
        var manager = await Login(rig, Manager);
        var version = await VersionAsync(rig, id, manager);
        var deadline = await ScalarAsync<string>($"""SELECT coalesce("ArrivalDeadlineExtendedUntilUtc"::text, '-') AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""");
        using var client = Https(rig.Host);

        Func<Task<HttpResponseMessage>> intake = () => ArrivalAsync(client, id, cookie, After("00:30"));
        Func<Task<HttpResponseMessage>> noShow = () => NoShowAsync(rig.Staff, id, version, manager);
        var (first, second) = intakeFirst ? await QueuedPairAsync(rig, id, intake, noShow) : await QueuedPairAsync(rig, id, noShow, intake);

        if (intakeFirst)
        {
            await CreatedAsync(first, "AfterHoursArrival");
            Assert.Equal(HttpStatusCode.OK, second.StatusCode); // 00:30 is requested, yet the no-show at 22:00 applies as it always did
            Assert.Equal((1L, 1L), (await ArrivalRowsAsync(), await NoShowCountAsync()));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            await ScRefusedAsync(second, HttpStatusCode.Conflict, "reservation.arrival-request-not-allowed");
            Assert.Equal((0L, 1L), (await ArrivalRowsAsync(), await NoShowCountAsync()));
        }

        Assert.Equal(deadline, await ScalarAsync<string>($"""SELECT coalesce("ArrivalDeadlineExtendedUntilUtc"::text, '-') AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_self_cancel_and_an_arrival_request_racing_have_one_order_and_the_cancel_keeps_its_own_guards(bool intakeFirst)
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true, arrivalPilot: true);
        var (id, _) = await BookAsync(rig, "ar-cx");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        using var client = Https(rig.Host);

        Func<Task<HttpResponseMessage>> intake = () => ArrivalAsync(client, id, cookie, After("23:00", day: 0));
        Func<Task<HttpResponseMessage>> cancel = () => SelfCancelAsync(Https(rig.Host), id, cookie);
        var (first, second) = intakeFirst ? await QueuedPairAsync(rig, id, intake, cancel) : await QueuedPairAsync(rig, id, cancel, intake);

        if (intakeFirst)
        {
            await CreatedAsync(first, "AfterHoursArrival");
            Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
            Assert.Equal((1L, "Cancelled"), (await ArrivalRowsAsync(), await StatusAsync(id)));
        }
        else
        {
            Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
            await ScRefusedAsync(second, HttpStatusCode.Conflict, "reservation.arrival-request-not-allowed");
            Assert.Equal((0L, "Cancelled"), (await ArrivalRowsAsync(), await StatusAsync(id)));
        }
    }

    [Fact]
    public async Task A_pending_early_check_in_opens_nothing_the_check_in_is_still_not_open_and_the_stock_is_unchanged()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, cookie) = await BookingAtAsync(rig, "ar-early", "10:00");
        var desk = await Login(rig, Desk);
        var version = await VersionAsync(rig, id, desk);
        var sold = await SoldStateAsync();
        using var client = Https(rig.Host);

        await CreatedAsync(await ArrivalAsync(client, id, cookie, Early("11:00")), "EarlyCheckIn");

        Assert.Equal(HttpStatusCode.Conflict, (await CheckInAsync(rig, id, version, desk)).StatusCode); // the window opens at 14:00, request or not
        Assert.Equal((0L, 1L), (await CheckedInCountAsync(), await ArrivalRowsAsync()));
        Assert.Equal(sold, await SoldStateAsync());
    }

    // ---- the published contract ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task OpenApi_publishes_the_arrival_request_POST_with_its_body_its_answers_and_the_antiforgery_header()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var swagger = await rig.Guest.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var route = Assert.Single(swagger.GetProperty("paths").EnumerateObject(), path => path.Name == "/api/v1/reservations/{reservationId}/manage/arrival-requests");
        var post = Assert.Single(route.Value.EnumerateObject()).Value;

        Assert.Equal(["200", "201", "400", "401", "404", "409"], post.GetProperty("responses").EnumerateObject().Select(response => response.Name).Order().ToArray());
        Assert.True(post.TryGetProperty("requestBody", out _));
        Assert.Contains(post.GetProperty("parameters").EnumerateArray(), parameter => parameter.GetProperty("name").GetString() == "X-CSRF-TOKEN" && parameter.GetProperty("required").GetBoolean());
        var description = post.GetProperty("description").GetString()!;
        Assert.Contains("Booking:ReservationManagement:ArrivalRequests:PropertyIds", description);
        Assert.Contains("received, not approved", description);
        var schema = swagger.GetProperty("components").GetProperty("schemas").GetProperty("ArrivalRequestApiRequest").GetProperty("properties");
        Assert.Equal(["arrivalDate", "arrivalTime", "kind"], schema.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
    }
}
