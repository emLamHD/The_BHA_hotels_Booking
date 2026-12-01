using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR12A: <c>POST /api/v1/reservations/{id}/manage/cancel</c> (a partial of <see cref="ReservationCheckInTests"/>, so it shares its rig, Staff logins, hint spy and lock helpers). Real PostgreSQL, the Property's
/// wall clock (UTC+7: the 14:00 cutoff of the check-in date is 07:00Z), a self-cancel pilot naming the seeded Property on the rig's host and a second host without it.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private const string SelfCancelPilotKey = "Booking:ReservationManagement:SelfCancel:PropertyIds:0";
    private const string FixedReason = "The booking was cancelled by the customer.";
    private const string NoSession = "reservation.manage-session-invalid";

    private static async Task<HttpResponseMessage> SelfCancelAsync(
        HttpClient client, Guid id, string? cookie, bool csrf = true, string query = "", string? bookingToken = null, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/reservations/{id}/manage/cancel{query}");
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (csrf)
        {
            var pair = (await (await client.GetAsync("/api/v1/auth/csrf")).Content.ReadFromJsonAsync<Csrf>())!;
            request.Headers.Add(pair.HeaderName, pair.Token);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (bookingToken is not null)
        {
            request.Headers.Add("X-Booking-Access-Token", bookingToken);
        }

        return await client.SendAsync(request);
    }

    /// <summary>A management session for this reservation, issued and exchanged at the clock's current time (24 hours from now).</summary>
    private async Task<string> ScSessionAsync(WebApplicationFactory<Program> host, Guid id)
    {
        using var client = Https(host);
        var exchange = await ExchangeAsync(client, id, await IssueLinkAsync(host, id));
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
        return CookieHeader(CookieValue(exchange)!);
    }

    private static async Task<JsonElement> ScRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var problem = await JsonAsync(response);
        Assert.Equal(code, Code(problem));
        AssertNoStore(response);
        return problem;
    }

    private Task<long> ScCancelledActivitiesAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "Action" = 'Cancelled' AND "ActorKind" = 'Public' """);

    private Task<long> ScCancelledAuditsAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' """);

    // ---- Phase A: who may write ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_guest_without_exactly_this_reservations_live_session_is_refused_the_same_way_and_nothing_is_written()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (a, tokenA) = await BookAsync(rig, "sc-a");
        var (b, _) = await BookAsync(rig, "sc-b");
        var cookieA = await ScSessionAsync(rig.Host, a);
        var cookieB = await ScSessionAsync(rig.Host, b);
        var spare = await IssueLinkAsync(rig.Host, a);
        var before = await WrittenStateAsync();
        _hints.Clear();
        using var anonymous = Https(rig.Host);

        await ScRefusedAsync(await SelfCancelAsync(anonymous, a, null), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await SelfCancelAsync(anonymous, a, CookieHeader(new string('A', 43))), HttpStatusCode.Unauthorized, NoSession); // well-formed, unknown
        await ScRefusedAsync(await SelfCancelAsync(anonymous, a, cookieB), HttpStatusCode.Unauthorized, NoSession); // another reservation's session
        await ScRefusedAsync(await SelfCancelAsync(anonymous, Guid.NewGuid(), cookieA), HttpStatusCode.Unauthorized, NoSession); // an id that does not exist: the guest learns nothing more
        // The booking token header, the link secret and anything in a query or body are no credential here.
        await ScRefusedAsync(await SelfCancelAsync(anonymous, a, null, bookingToken: tokenA), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await SelfCancelAsync(anonymous, a, null, query: $"?token={spare}&sessionSecret={spare}", body: new { token = spare, reservationId = a, guestAccessToken = tokenA }), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await SelfCancelAsync(anonymous, a, $".TheBha.Customer=garbage; {cookieA}"), HttpStatusCode.Unauthorized, "auth.session-invalid"); // a bad customer cookie never falls back to the guest session
        var noCsrf = await SelfCancelAsync(anonymous, a, cookieA, csrf: false);
        await ScRefusedAsync(noCsrf, HttpStatusCode.BadRequest, "auth.csrf-invalid");

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Empty(_hints);

        var cancelled = await SelfCancelAsync(anonymous, a, cookieA);
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        AssertNoStore(cancelled);
        Assert.Equal(string.Empty, await cancelled.Content.ReadAsStringAsync());
        Assert.Equal("Cancelled", await StatusAsync(a));
        Assert.Equal(FixedReason, await ScalarAsync<string>($"""SELECT "CancellationReason" AS "Value" FROM "Reservations" WHERE "Id" = '{a}'"""));
        Assert.Equal("Confirmed", await StatusAsync(b));
        var read = await GetManageAsync(anonymous, a, cookieA); // GET /manage is how the page reads the new state back
        Assert.Equal("Cancelled", (await JsonAsync(read)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Only_the_signed_in_owner_cancels_and_a_guest_cookie_never_lets_another_account_write_to_a_reservation()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        using var owner = Https(rig.Host);
        await CreateCustomerAsync(rig.Host, owner, "sc-owner@example.com");
        var booked = await PostAsync(owner, "sc-acct", Body());
        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);
        var own = (await JsonAsync(booked)).GetProperty("reservationId").GetGuid();
        var (guest, _) = await BookAsync(rig, "sc-guest");
        var guestCookie = await ScSessionAsync(rig.Host, guest);
        using var stranger = Https(rig.Host);
        await CreateCustomerAsync(rig.Host, stranger, "sc-stranger@example.com");
        using var anonymous = Https(rig.Host);
        var hold = await PostHoldAsync(owner, "sc-hold", HoldBody(startOffset: 8));
        var confirmed = await ConfirmAsync(owner, (await JsonAsync(hold)).GetProperty("holdId").GetGuid(), string.Empty);
        var holdSourced = (await JsonAsync(confirmed)).GetProperty("reservationId").GetGuid();
        var before = await WrittenStateAsync();
        _hints.Clear();

        await ScRefusedAsync(await SelfCancelAsync(stranger, own, null), HttpStatusCode.NotFound, "reservation.not-found");
        await ScRefusedAsync(await SelfCancelAsync(anonymous, own, null), HttpStatusCode.Unauthorized, NoSession);
        // MIXED: a signed-in stranger who also sends the guest's valid cookie acts as the stranger only.
        await ScRefusedAsync(await SelfCancelAsync(stranger, guest, guestCookie), HttpStatusCode.NotFound, "reservation.not-found");
        // A Hold-sourced reservation is outside this resource, even for its own account (and the guest's cookie is no key to it).
        await ScRefusedAsync(await SelfCancelAsync(owner, holdSourced, null), HttpStatusCode.NotFound, "reservation.not-found");
        await ScRefusedAsync(await SelfCancelAsync(anonymous, holdSourced, guestCookie), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await SelfCancelAsync(owner, guest, guestCookie), HttpStatusCode.NotFound, "reservation.not-found"); // the owner of another reservation can not use a guest cookie either
        var badCustomer = await SelfCancelAsync(anonymous, own, ".TheBha.Customer=garbage");
        await ScRefusedAsync(badCustomer, HttpStatusCode.Unauthorized, "auth.session-invalid");

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Empty(_hints);
        var cancelled = await SelfCancelAsync(owner, own, guestCookie); // the owner's own reservation: the account is the credential, whatever cookie rides along
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        AssertNoStore(cancelled);
        Assert.Equal(("Cancelled", "Confirmed", "Confirmed"), (await StatusAsync(own), await StatusAsync(guest), await StatusAsync(holdSourced)));
    }

    [Fact]
    public async Task A_booking_outside_the_self_cancel_pilot_or_at_an_inactive_Property_is_a_404_only_after_access_is_proven()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        using var off = ManageHost(SpyOnHints); // the same database, the self-cancel list empty
        using var offClient = Https(off);
        var (id, _) = await BookAsync(rig, "sc-off");
        var cookie = await ScSessionAsync(rig.Host, id);
        var other = Guid.NewGuid();
        var before = await WrittenStateAsync();
        _hints.Clear();

        await ScRefusedAsync(await SelfCancelAsync(offClient, id, cookie), HttpStatusCode.NotFound, "reservation.not-found"); // proven access, pilot off
        await ScRefusedAsync(await SelfCancelAsync(offClient, other, cookie), HttpStatusCode.Unauthorized, NoSession); // no proof: the same 401 as everywhere, so the pilot is not revealed
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        try
        {
            await ScRefusedAsync(await SelfCancelAsync(Https(rig.Host), id, cookie), HttpStatusCode.NotFound, "reservation.not-found");
            await ScRefusedAsync(await SelfCancelAsync(Https(rig.Host), id, null), HttpStatusCode.Unauthorized, NoSession);
        }
        finally
        {
            await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}'""");
        }

        Factory.Clock.UtcNow = Factory.Clock.UtcNow.AddHours(25); // the session is over: access is no longer proven, so even the pilot answer gives way to the 401
        await ScRefusedAsync(await SelfCancelAsync(offClient, id, cookie), HttpStatusCode.Unauthorized, NoSession);
        Assert.Equal(before, await WrittenStateAsync());
        Assert.Empty(_hints);
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-2), "10:00");
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(Https(rig.Host), id, await ScSessionAsync(rig.Host, id))).StatusCode);
    }

    [Fact]
    public async Task OpenApi_publishes_the_self_cancel_POST_with_its_four_answers_and_the_antiforgery_header()
    {
        using var rig = await StartAsync(selfCancelPilot: true);
        var swagger = await rig.Guest.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var route = Assert.Single(swagger.GetProperty("paths").EnumerateObject(), path => path.Name == "/api/v1/reservations/{reservationId}/manage/cancel");
        var post = Assert.Single(route.Value.EnumerateObject()).Value;

        Assert.Equal(["204", "401", "404", "409"], post.GetProperty("responses").EnumerateObject().Select(response => response.Name).Order().ToArray());
        Assert.False(post.TryGetProperty("requestBody", out _));
        Assert.Contains(post.GetProperty("parameters").EnumerateArray(), parameter => parameter.GetProperty("name").GetString() == "X-CSRF-TOKEN" && parameter.GetProperty("required").GetBoolean());
        Assert.Contains("Booking:ReservationManagement:SelfCancel:PropertyIds", post.GetProperty("description").GetString());
    }

    // ---- Phase B: the decision ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(-1, "20:00:00", true)] // the evening before
    [InlineData(0, "10:00:00", true)] // the check-in day, before the cutoff
    [InlineData(0, "13:59:59", true)]
    [InlineData(0, "14:00:00", false)] // exactly the cutoff
    [InlineData(0, "18:00:00", false)]
    public async Task A_snapshotted_booking_is_cancellable_strictly_before_its_14_00_cutoff(int day, string time, bool allowed)
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await BookAsync(rig, "sc-cut");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(day), time);
        var cookie = await ScSessionAsync(rig.Host, id);
        var before = await WrittenStateAsync();
        _hints.Clear();

        var response = await SelfCancelAsync(Https(rig.Host), id, cookie);

        if (allowed)
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(Factory.Clock.UtcNow, await ScalarAsync<DateTimeOffset>($"""SELECT "CancelledAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        }
        else
        {
            await ScRefusedAsync(response, HttpStatusCode.Conflict, "reservation.not-cancellable");
            Assert.Equal("Confirmed", await StatusAsync(id));
            Assert.Equal(before, await WrittenStateAsync());
            Assert.Empty(_hints);
        }
    }

    [Theory]
    [InlineData(-1, "20:00:00", true)]
    [InlineData(0, "00:00:00", false)] // legacy: the Property-local check-in date has begun
    [InlineData(0, "10:00:00", false)]
    public async Task A_booking_with_no_stored_cutoff_keeps_the_check_in_date_rule(int day, string time, bool allowed)
    {
        using var rig = await StartAsync(selfCancelPilot: true); // the cancellation pilot is off, so the booking carries no snapshot
        var (id, _) = await BookAsync(rig, "sc-leg");
        Assert.Equal(string.Empty, await CutoffAsync(id));
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(day), time);
        var cookie = await ScSessionAsync(rig.Host, id);

        var response = await SelfCancelAsync(Https(rig.Host), id, cookie);

        if (allowed)
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        else
        {
            await ScRefusedAsync(response, HttpStatusCode.Conflict, "reservation.not-cancellable");
            Assert.Equal("Confirmed", await StatusAsync(id));
        }
    }

    [Fact]
    public async Task Neither_an_estimated_arrival_nor_an_approved_no_show_extension_moves_the_self_cancel_cutoff()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await BookAsync(rig, "sc-eta");
        await ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = timestamptz '{Local(CheckIn.AddDays(1), "01:00"):O}' WHERE "Id" = '{id}'""");
        Factory.Clock.UtcNow = Local(CheckIn, "13:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        Assert.Equal(HttpStatusCode.OK, (await SetArrivalAsync(Https(rig.Host), id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "23:30" }, cookie: cookie)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "14:00");

        await ScRefusedAsync(await SelfCancelAsync(Https(rig.Host), id, cookie), HttpStatusCode.Conflict, "reservation.not-cancellable");
        Assert.Equal("Confirmed", await StatusAsync(id));
    }

    [Fact]
    public async Task A_replay_changes_nothing_even_past_the_cutoff_and_is_still_judged_for_access_and_pilot()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        using var off = ManageHost(SpyOnHints);
        var (id, _) = await OpenBookingAsync(rig, false, "sc-rep");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        _hints.Clear();
        using var client = Https(rig.Host);
        Assert.Equal(2, await EffectiveSegmentsAsync());

        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(client, id, cookie)).StatusCode);
        var written = await WrittenStateAsync();
        Assert.Equal((2L, 2L, 0), (await ScCancelledActivitiesAsync(), await ScCancelledAuditsAsync(), (int)await EffectiveSegmentsAsync()));
        Assert.Single(_hints);

        Factory.Clock.UtcNow = Local(CheckIn, "18:00"); // past the cutoff, the session (24 hours) still live
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(client, id, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(client, id, cookie)).StatusCode);
        Assert.Equal(written, await WrittenStateAsync()); // the first cancellation's time, reason, audit and activity are exactly as they were
        Assert.Single(_hints);

        await ScRefusedAsync(await SelfCancelAsync(Https(off), id, cookie), HttpStatusCode.NotFound, "reservation.not-found"); // a replay is not an exemption from the pilot
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "20:30"); // the session is over
        await ScRefusedAsync(await SelfCancelAsync(client, id, cookie), HttpStatusCode.Unauthorized, NoSession);
        Assert.Equal(written, await WrittenStateAsync());
    }

    [Fact]
    public async Task A_booking_already_cancelled_by_Staff_answers_204_and_keeps_the_Staff_record()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await OpenBookingAsync(rig, false, "sc-staff");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        var manager = await Login(rig, Manager);
        var cookie = await ScSessionAsync(rig.Host, id);
        Assert.Equal(HttpStatusCode.OK, (await StaffCancelAsync(rig.Staff, id, await VersionAsync(rig, id, manager), manager)).StatusCode);
        var written = await WrittenStateAsync();
        _hints.Clear();

        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(Https(rig.Host), id, cookie)).StatusCode);

        Assert.Equal(written, await WrittenStateAsync());
        Assert.Equal(TheBha.Domain.Bookings.Reservation.StaffCancellationPublicReason, await ScalarAsync<string>($"""SELECT "CancellationReason" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        Assert.Equal(1, await StaffCancelCountAsync());
        Assert.Empty(_hints);
    }

    [Fact]
    public async Task A_checked_in_booking_and_a_no_show_are_refused_with_409_for_that_reason_and_left_exactly_as_they_were()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (checkedIn, _) = await BookAsync(rig, "sc-ci");
        var (noShow, _) = await BookAsync(rig, "sc-ns");
        // Arrangement: the stored cutoff is moved past both events, so the cutoff is not what refuses them (normally check-in opens at the very 14:00 the cutoff falls).
        await ExecuteAsync($"""UPDATE "Reservations" SET "CancellationCutoffUtc" = timestamptz '{Local(CheckIn.AddDays(1), "12:00"):O}' WHERE "Id" IN ('{checkedIn}', '{noShow}')""");
        Factory.Clock.UtcNow = Local(CheckIn, "14:30");
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        var cookieCheckedIn = await ScSessionAsync(rig.Host, checkedIn);
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        var manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, noShow, await VersionAsync(rig, noShow, manager), manager)).StatusCode);
        var cookieNoShow = await ScSessionAsync(rig.Host, noShow);
        var before = await WrittenStateAsync();
        _hints.Clear();

        var first = await ScRefusedAsync(await SelfCancelAsync(Https(rig.Host), checkedIn, cookieCheckedIn), HttpStatusCode.Conflict, "reservation.not-cancellable");
        Assert.Contains("checked in", first.GetProperty("detail").GetString());
        // A no-show is stored as Cancelled but is never answered as a replay.
        var second = await ScRefusedAsync(await SelfCancelAsync(Https(rig.Host), noShow, cookieNoShow), HttpStatusCode.Conflict, "reservation.not-cancellable");
        Assert.Contains("no-show", second.GetProperty("detail").GetString());

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(TheBha.Domain.Bookings.Reservation.NoShowPublicReason, await ScalarAsync<string>($"""SELECT "CancellationReason" AS "Value" FROM "Reservations" WHERE "Id" = '{noShow}'"""));
        Assert.Empty(_hints);
    }

    // ---- Phase B: the races -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_self_cancel_that_waits_for_a_lock_across_14_00_is_judged_at_the_clock_read_after_the_wait()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await BookAsync(rig, "sc-wait");
        var unit = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{id}'""");
        var key = BookingAdvisoryLockKeys.ForReservationUnit(unit); // taken after the transition lock and the ownership read, before the clock is read
        Factory.Clock.UtcNow = Local(CheckIn, "13:59:59");
        var cookie = await ScSessionAsync(rig.Host, id);
        var before = await WrittenStateAsync();
        _hints.Clear();

        await using var blocker = await HoldAdvisoryAsync(key);
        try
        {
            var cancel = SelfCancelAsync(Https(rig.Host), id, cookie);
            await WaitForWaitersAsync(key, 1);
            Factory.Clock.UtcNow = Local(CheckIn, "14:00:00");
            await ReleaseAsync(blocker, key);

            await ScRefusedAsync(await cancel.WaitAsync(Limit), HttpStatusCode.Conflict, "reservation.not-cancellable");
        }
        finally
        {
            await ReleaseAsync(blocker, key);
        }

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Empty(_hints);
    }

    [Fact]
    public async Task A_guest_session_that_expires_while_the_cancel_waits_is_refused_with_401_and_nothing_is_written()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await BookAsync(rig, "sc-exp");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-2), "10:00");
        var cookie = await ScSessionAsync(rig.Host, id); // valid for 24 hours: until CheckIn-1 10:00, well before the cutoff
        var unit = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{id}'""");
        var key = BookingAdvisoryLockKeys.ForReservationUnit(unit);
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "09:59:59");
        var before = await WrittenStateAsync();
        _hints.Clear();

        await using var blocker = await HoldAdvisoryAsync(key);
        try
        {
            var cancel = SelfCancelAsync(Https(rig.Host), id, cookie);
            await WaitForWaitersAsync(key, 1); // it passed the pre-lock access check on a live session
            Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "10:00:00");
            await ReleaseAsync(blocker, key);

            await ScRefusedAsync(await cancel.WaitAsync(Limit), HttpStatusCode.Unauthorized, NoSession);
        }
        finally
        {
            await ReleaseAsync(blocker, key);
        }

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Empty(_hints);
    }

    private Task<long> ScActivitiesByAsync(string actorKind) =>
        ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "Action" = 'Cancelled' AND "ActorKind" = '{actorKind}' """);

    private Task<long> ScStaffAuditsAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "RoomOccupancySegmentAudits" WHERE "EventType" = 'Cancelled' AND "ActorReference" LIKE 'staff:%' """);

    [Theory]
    [InlineData(true)] // the Staff cancel is first in the queue and wins; the guest-side commands are replays
    [InlineData(false)] // a guest-side command wins; the Staff cancel (queued last, stale version) is refused with 409
    public async Task Two_self_cancels_the_public_cancel_and_a_Staff_cancel_racing_release_and_record_exactly_once_and_only_the_winner_does(bool staffFirst)
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, token) = await OpenBookingAsync(rig, false, "sc-race");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        var manager = await Login(rig, Manager);
        var version = await VersionAsync(rig, id, manager);
        using var second = Https(rig.Host);
        using var third = Https(rig.Host);
        var key = BookingAdvisoryLockKeys.ForReservationTransition(id);
        _hints.Clear();
        Assert.Equal(2, await EffectiveSegmentsAsync());

        await using var blocker = await HoldAdvisoryAsync(key);
        Func<Task<HttpResponseMessage>>[] queue = staffFirst
            ? [() => StaffCancelAsync(rig.Staff, id, version, manager), () => SelfCancelAsync(rig.Guest, id, cookie), () => SelfCancelAsync(second, id, cookie), () => GuestCancelAsync(third, id, token)]
            : [() => SelfCancelAsync(rig.Guest, id, cookie), () => SelfCancelAsync(second, id, cookie), () => GuestCancelAsync(third, id, token), () => StaffCancelAsync(rig.Staff, id, version, manager)];
        var tasks = new List<Task<HttpResponseMessage>>();
        for (var index = 0; index < queue.Length; index++)
        {
            tasks.Add(queue[index]());
            await WaitForWaitersAsync(key, index + 1); // PostgreSQL reports each request waiting on this very key, so the order is the queue order
        }

        await ReleaseAsync(blocker, key);
        var statuses = (await Task.WhenAll(tasks).WaitAsync(Limit)).Select(response => response.StatusCode).ToArray();

        // The Staff cancel is no replay of a non-Staff cancellation: with a version that is stale by then it is 409, as Staff cancel already answers.
        Assert.Equal(
            staffFirst
                ? [HttpStatusCode.OK, HttpStatusCode.NoContent, HttpStatusCode.NoContent, HttpStatusCode.OK]
                : [HttpStatusCode.NoContent, HttpStatusCode.NoContent, HttpStatusCode.OK, HttpStatusCode.Conflict],
            statuses);
        Assert.Equal("Cancelled", await StatusAsync(id));
        Assert.Equal(0, await EffectiveSegmentsAsync());
        // Only the winner released the commitment and wrote the Calendar activity: two units, once, all by the winner's actor.
        Assert.Equal(2, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "Action" = 'Cancelled' """));
        Assert.Equal(staffFirst ? (2L, 0L) : (0L, 2L), (await ScActivitiesByAsync("Staff"), await ScActivitiesByAsync("Public")));
        Assert.Equal(2, await ScCancelledAuditsAsync());
        Assert.Equal(staffFirst ? 2L : 0L, await ScStaffAuditsAsync());
        Assert.Equal(staffFirst ? 1L : 0L, await StaffCancelCountAsync()); // no Staff cancellation is recorded when the Staff command lost
        Assert.Single(_hints);
    }

    /// <summary>Queues a check-in and a self-cancel behind the reservation's transition lock in the given order and releases them together.</summary>
    private async Task<(HttpResponseMessage CheckIn, HttpResponseMessage Cancel)> ScCheckInRaceAsync(Rig rig, Guid id, string cookie, bool checkInFirst)
    {
        var desk = await Login(rig, Desk);
        var version = await VersionAsync(rig, id, desk);
        using var cancelClient = Https(rig.Host);
        var key = BookingAdvisoryLockKeys.ForReservationTransition(id);
        _hints.Clear();

        await using var blocker = await HoldAdvisoryAsync(key);
        Task<HttpResponseMessage> CancelTask() => SelfCancelAsync(cancelClient, id, cookie);
        Task<HttpResponseMessage> CheckInTask() => CheckInAsync(rig, id, version, desk);
        var first = checkInFirst ? CheckInTask() : CancelTask();
        await WaitForWaitersAsync(key, 1);
        var other = checkInFirst ? CancelTask() : CheckInTask();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);
        return checkInFirst ? (await first.WaitAsync(Limit), await other.WaitAsync(Limit)) : (await other.WaitAsync(Limit), await first.WaitAsync(Limit));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_check_in_and_a_self_cancel_racing_have_one_winner_and_the_other_is_refused_with_a_synthetic_late_cutoff(bool checkInFirst)
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await OpenBookingAsync(rig, false, "sc-ci-race");
        // SYNTHETIC FIXTURE: the stored cutoff is moved from the real 14:00 of the check-in date to check-in+1 12:00 (check-out time), so that both commands are eligible on one clock at 14:30 and the race decides.
        await ExecuteAsync($"""UPDATE "Reservations" SET "CancellationCutoffUtc" = timestamptz '{Local(CheckIn.AddDays(1), "12:00"):O}' WHERE "Id" = '{id}'""");
        Factory.Clock.UtcNow = Local(CheckIn, "14:30");
        var cookie = await ScSessionAsync(rig.Host, id);

        var (checkIn, cancel) = await ScCheckInRaceAsync(rig, id, cookie, checkInFirst);

        if (checkInFirst)
        {
            Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode);
            await ScRefusedAsync(cancel, HttpStatusCode.Conflict, "reservation.not-cancellable");
            Assert.Equal(("Confirmed", 1L, 2L), (await StatusAsync(id), await CheckedInCountAsync(), await EffectiveSegmentsAsync()));
            Assert.Empty(_hints);
        }
        else
        {
            Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, checkIn.StatusCode);
            Assert.Equal(("Cancelled", 0L, 0L), (await StatusAsync(id), await CheckedInCountAsync(), await EffectiveSegmentsAsync()));
            Assert.Single(_hints);
        }
    }

    [Theory]
    [InlineData(true, "13:59:59")]
    [InlineData(false, "13:59:59")]
    [InlineData(true, "14:00:00")]
    [InlineData(false, "14:00:00")]
    public async Task At_the_real_Riverside_14_00_cutoff_the_stored_cutoff_is_untouched_and_the_second_decides_whichever_command_is_first(bool checkInFirst, string time)
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await OpenBookingAsync(rig, false, "sc-real-cut");
        Assert.Equal(Stamp(Local(CheckIn, "14:00")), await CutoffAsync(id)); // the real stored cutoff (14:00 Property time = 07:00Z), no fixture change
        Factory.Clock.UtcNow = Local(CheckIn, time);
        var cookie = await ScSessionAsync(rig.Host, id);

        var (checkIn, cancel) = await ScCheckInRaceAsync(rig, id, cookie, checkInFirst);

        if (time == "13:59:59")
        {
            // One second before: check-in is not open yet (its own 409) and the cancel is allowed, in either order.
            Assert.Equal(HttpStatusCode.Conflict, checkIn.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
            Assert.Equal(("Cancelled", 0L, 0L), (await StatusAsync(id), await CheckedInCountAsync(), await EffectiveSegmentsAsync()));
            Assert.Single(_hints);
        }
        else
        {
            // Exactly 14:00:00: check-in opens as the cancel closes, so the check-in wins in either order and the cancel is refused (`utcNow >= cutoff`).
            Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode);
            await ScRefusedAsync(cancel, HttpStatusCode.Conflict, "reservation.not-cancellable");
            Assert.Equal(("Confirmed", 1L, 2L), (await StatusAsync(id), await CheckedInCountAsync(), await EffectiveSegmentsAsync()));
            Assert.Empty(_hints);
        }
    }

    [Theory]
    [InlineData("RoomOccupancySegments", "UPDATE")] // the release of an assignment fails
    [InlineData("AdminActivities", "INSERT")] // the Calendar event fails, the very last statement before COMMIT
    public async Task A_failure_in_the_cleanup_or_the_audit_of_a_self_cancel_rolls_everything_back_and_a_retry_applies_it_exactly_once(string table, string operation)
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await OpenBookingAsync(rig, false, "sc-rb");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        var before = await WrittenStateAsync();
        _hints.Clear();
        using var client = Https(rig.Host);

        await ExecuteAsync("""CREATE FUNCTION sc_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected failure'; END $$""");
        await ExecuteAsync($"""CREATE TRIGGER sc_fail_trg BEFORE {operation} ON "{table}" FOR EACH ROW EXECUTE FUNCTION sc_fail()""");
        try
        {
            var failed = false;
            try
            {
                failed = (await SelfCancelAsync(client, id, cookie)).StatusCode == HttpStatusCode.InternalServerError;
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

        Assert.Equal(before, await WrittenStateAsync()); // nothing half-done
        Assert.Empty(_hints);

        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(client, id, cookie)).StatusCode);
        Assert.Equal((2L, 2L, 0L), (await ScCancelledActivitiesAsync(), await ScCancelledAuditsAsync(), await EffectiveSegmentsAsync()));
        Assert.Single(_hints);
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(client, id, cookie)).StatusCode); // and the replay adds nothing
        Assert.Equal((2L, 2L), (await ScCancelledActivitiesAsync(), await ScCancelledAuditsAsync()));
        Assert.Single(_hints);
    }
}
