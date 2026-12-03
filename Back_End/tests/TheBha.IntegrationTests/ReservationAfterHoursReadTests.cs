using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Domain.Bookings;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR12G: <c>GET /api/v1/reservations/{id}/manage/arrival-requests/after-hours</c>, the guest's read of their own after-hours request (a partial of <see cref="ReservationCheckInTests"/>, sharing its rig,
/// guest sessions and fingerprints). Real PostgreSQL, the Property's wall clock (UTC+7). Request rows are inserted with the domain constructor (the intake needs a clock inside the window; the read does not care); the
/// bookings are real, and the terminal states (check-in, self-cancel, no-show) are made by the real commands.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private static readonly string[] AfterHoursReadFields = ["canStartAfterHoursRequest", "request", "reservationId"];
    private static readonly string[] AfterHoursRequestFields = ["approvedNoShowDeadlineUtc", "arrivalDate", "arrivalTime", "decidedAtUtc", "requestId", "status", "submittedAtUtc", "timeZoneId"];

    private static Task<HttpResponseMessage> AfterHoursReadAsync(HttpClient client, Guid id, string? cookie, string query = "", string? bookingToken = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/reservations/{id}/manage/arrival-requests/after-hours{query}");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (bookingToken is not null)
        {
            request.Headers.Add("X-Booking-Access-Token", bookingToken);
        }

        return client.SendAsync(request);
    }

    /// <summary>A 200 with exactly the published members (and, when there is one, exactly the published request members) and <c>no-store</c>.</summary>
    private static async Task<JsonElement> AfterHoursOkAsync(HttpResponseMessage response, Guid id)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        AssertNoStore(response);
        var body = await JsonAsync(response);
        Assert.Equal(AfterHoursReadFields, body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(id, body.GetProperty("reservationId").GetGuid());
        var request = body.GetProperty("request");
        if (request.ValueKind != JsonValueKind.Null)
        {
            Assert.Equal(AfterHoursRequestFields, request.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        }

        return body;
    }

    private async Task<Guid> AddAfterHoursAsync(Guid reservation, ArrivalRequestKind kind, DateOnly day, string time, DateTimeOffset submittedAt, string? decision = null, DateTimeOffset? decidedAt = null, Guid? id = null)
    {
        var request = new ReservationArrivalRequest(id ?? Guid.NewGuid(), PropertyId, reservation, kind, day, TimeOnly.Parse(time), "Asia/Ho_Chi_Minh", Local(day, time), submittedAt);
        var staff = await ScalarAsync<Guid>("""SELECT "Id" AS "Value" FROM "StaffAccounts" ORDER BY "Id" LIMIT 1""");
        if (decision == "Approved")
        {
            request.Approve(staff, decidedAt ?? submittedAt.AddHours(1), Local(day, time)); // the deadline that applied at the decision
        }
        else if (decision == "Declined")
        {
            request.Decline(staff, decidedAt ?? submittedAt.AddHours(1));
        }

        await using var context = Factory.CreateDbContext();
        context.Add(request);
        await context.SaveChangesAsync();
        return request.Id;
    }

    private Task ClearRequestsAsync(Guid reservation) => ExecuteAsync($"""DELETE FROM "ReservationArrivalRequests" WHERE "ReservationId" = '{reservation}'""");

    /// <summary>Everything a read must leave alone: the fingerprint of every table a command could touch, the estimates and cut-offs, and the request rows themselves.</summary>
    private async Task<string> ReadFingerprintAsync() => $"{await WrittenStateAsync()} | {await UntouchedAsync()} | {await ArrivalDumpAsync()}";

    /// <summary>Records every command (text and whether a transaction was open) so a test can say what a read did and did not do at PostgreSQL.</summary>
    private sealed class ReadCommandSpy : DbCommandInterceptor
    {
        private readonly List<(string Text, bool InTransaction)> _commands = [];

        public (string Text, bool InTransaction)[] Commands
        {
            get
            {
                lock (_commands)
                {
                    return [.. _commands];
                }
            }
        }

        public void Clear()
        {
            lock (_commands)
            {
                _commands.Clear();
            }
        }

        private void Record(DbCommand command, CommandEventData eventData)
        {
            lock (_commands)
            {
                _commands.Add((command.CommandText, eventData.Context?.Database.CurrentTransaction is not null));
            }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command, eventData);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command, eventData);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command, eventData);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // ---- who may read ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_guest_needs_exactly_this_reservations_live_session_and_the_signed_in_owner_reads_alone_and_nothing_is_written()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (a, cookieA) = await GuestBookingAsync(rig, "ah-a");
        var (b, cookieB) = await GuestBookingAsync(rig, "ah-b");
        using var owner = Https(rig.Host);
        await CreateCustomerAsync(rig.Host, owner, "ah-owner@example.com");
        var own = (await JsonAsync(await PostAsync(owner, "ah-acct", Body(startOffset: 5)))).GetProperty("reservationId").GetGuid();
        using var stranger = Https(rig.Host);
        await CreateCustomerAsync(rig.Host, stranger, "ah-stranger@example.com");
        using var anonymous = Https(rig.Host);
        var hold = await PostHoldAsync(owner, "ah-hold", HoldBody(startOffset: 8));
        var holdSourced = (await JsonAsync(await ConfirmAsync(owner, (await JsonAsync(hold)).GetProperty("holdId").GetGuid(), string.Empty))).GetProperty("reservationId").GetGuid();
        var spare = await IssueLinkAsync(rig.Host, a);
        var idA = await AddAfterHoursAsync(a, ArrivalRequestKind.AfterHoursArrival, CheckIn, "23:30", FixedUtc.AddHours(-3));
        var idB = await AddAfterHoursAsync(b, ArrivalRequestKind.AfterHoursArrival, CheckIn, "23:45", FixedUtc.AddHours(-2));
        var idOwn = await AddAfterHoursAsync(own, ArrivalRequestKind.AfterHoursArrival, CheckIn.AddDays(2), "23:15", FixedUtc.AddHours(-1));
        var before = await ReadFingerprintAsync();
        _hints.Clear();

        // Nothing is said to a caller who has not proven access: a guest's one 401, an account's one 404, whatever the reservation is.
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, a, null), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, a, CookieHeader(new string('A', 43))), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, a, "garbage"), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, a, cookieB), HttpStatusCode.Unauthorized, NoSession); // another reservation's session
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, Guid.NewGuid(), cookieA), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, holdSourced, cookieA), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, a, $".TheBha.Customer=garbage; {cookieA}"), HttpStatusCode.Unauthorized, "auth.session-invalid"); // a bad account cookie is never quietly a guest
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, a, null, query: $"?token={spare}&bookingToken={spare}&sessionSecret={spare}"), HttpStatusCode.Unauthorized, NoSession); // no credential from a query
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, a, null, bookingToken: NewToken()), HttpStatusCode.Unauthorized, NoSession); // nor from the booking-token header
        await ScRefusedAsync(await AfterHoursReadAsync(anonymous, own, null), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await AfterHoursReadAsync(stranger, own, null), HttpStatusCode.NotFound, "reservation.not-found");
        await ScRefusedAsync(await AfterHoursReadAsync(stranger, a, cookieA), HttpStatusCode.NotFound, "reservation.not-found"); // MIXED: signed in, the stranger reads as the stranger only
        await ScRefusedAsync(await AfterHoursReadAsync(owner, a, cookieA), HttpStatusCode.NotFound, "reservation.not-found"); // and so does the owner of another booking
        await ScRefusedAsync(await AfterHoursReadAsync(owner, holdSourced, null), HttpStatusCode.NotFound, "reservation.not-found"); // a Hold-sourced reservation is outside this resource, even for its own account

        Assert.Equal(before, await ReadFingerprintAsync());
        Assert.Empty(_hints);

        var guest = await AfterHoursOkAsync(await AfterHoursReadAsync(anonymous, a, cookieA), a);
        Assert.Equal(idA, guest.GetProperty("request").GetProperty("requestId").GetGuid());
        var viaAccount = await AfterHoursOkAsync(await AfterHoursReadAsync(owner, own, cookieB), own); // the account is the credential, whatever cookie rides along
        Assert.Equal(idOwn, viaAccount.GetProperty("request").GetProperty("requestId").GetGuid());
        var viaSession = await AfterHoursOkAsync(await AfterHoursReadAsync(anonymous, b, cookieB), b);
        Assert.Equal(idB, viaSession.GetProperty("request").GetProperty("requestId").GetGuid());
        Assert.Equal(before, await ReadFingerprintAsync()); // nothing was written by reading, including the request rows and every version
        Assert.Empty(_hints);
    }

    [Fact]
    public async Task A_booking_outside_the_gate_or_at_an_inactive_Property_is_a_404_only_after_access_is_proven_and_an_ended_session_is_a_401_first()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        using var off = ManageHost(SpyOnHints); // the same database, the arrival-request list empty (the default)
        using var offClient = Https(off);
        var (id, cookie) = await GuestBookingAsync(rig, "ah-off");
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, CheckIn, "23:30", FixedUtc.AddHours(-1));
        var before = await ReadFingerprintAsync();
        _hints.Clear();

        await ScRefusedAsync(await AfterHoursReadAsync(offClient, id, cookie), HttpStatusCode.NotFound, "reservation.not-found"); // proven access, gate off
        await ScRefusedAsync(await AfterHoursReadAsync(offClient, Guid.NewGuid(), cookie), HttpStatusCode.Unauthorized, NoSession); // no proof: the same 401, so the gate is not revealed
        await ScRefusedAsync(await AfterHoursReadAsync(offClient, id, null), HttpStatusCode.Unauthorized, NoSession);
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        try
        {
            await ScRefusedAsync(await AfterHoursReadAsync(Https(rig.Host), id, cookie), HttpStatusCode.NotFound, "reservation.not-found");
            await ScRefusedAsync(await AfterHoursReadAsync(Https(rig.Host), id, null), HttpStatusCode.Unauthorized, NoSession);
        }
        finally
        {
            await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}'""");
        }

        await AfterHoursOkAsync(await AfterHoursReadAsync(Https(rig.Host), id, cookie), id); // open again for the same caller

        Factory.Clock.UtcNow = Factory.Clock.UtcNow.AddHours(25); // the session is over: access is no longer proven, so even the gate answer gives way to the 401
        await ScRefusedAsync(await AfterHoursReadAsync(offClient, id, cookie), HttpStatusCode.Unauthorized, NoSession);
        await ScRefusedAsync(await AfterHoursReadAsync(Https(rig.Host), id, cookie), HttpStatusCode.Unauthorized, NoSession);
        Assert.Equal(before, await ReadFingerprintAsync());
        Assert.Empty(_hints);
    }

    // ---- which request, and what it says ----------------------------------------------------------------------------------------

    [Fact]
    public async Task The_answer_tells_none_Pending_Approved_and_Declined_apart_and_picks_the_Pending_one_else_the_latest_decided_one_with_a_stable_tie_break()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, cookie) = await GuestBookingAsync(rig, "ah-sel");
        var (other, _) = await GuestBookingAsync(rig, "ah-sel-other");
        var otherRow = await AddAfterHoursAsync(other, ArrivalRequestKind.AfterHoursArrival, CheckIn, "23:50", FixedUtc.AddHours(-9), "Approved"); // never shown on `id`
        using var client = Https(rig.Host);
        var t0 = FixedUtc.AddHours(-10);
        var day = CheckIn;

        async Task<JsonElement> ReadAsync()
        {
            var body = await AfterHoursOkAsync(await AfterHoursReadAsync(client, id, cookie), id);
            var request = body.GetProperty("request");
            Assert.True(request.ValueKind == JsonValueKind.Null || request.GetProperty("requestId").GetGuid() != otherRow);
            return body;
        }

        // 1. no request at all, and an early check-in request only: nothing is returned, and a form may be offered.
        var none = await ReadAsync();
        Assert.Equal((JsonValueKind.Null, true), (none.GetProperty("request").ValueKind, none.GetProperty("canStartAfterHoursRequest").GetBoolean()));
        await AddAfterHoursAsync(id, ArrivalRequestKind.EarlyCheckIn, day, "09:00", t0);
        var early = await ReadAsync();
        Assert.Equal((JsonValueKind.Null, true), (early.GetProperty("request").ValueKind, early.GetProperty("canStartAfterHoursRequest").GetBoolean()));
        await ClearRequestsAsync(id);

        // 2. Pending: as stored, no decision members filled, and no new request may be started.
        var pending = await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:30", t0);
        var p = await ReadAsync();
        var pr = p.GetProperty("request");
        Assert.Equal((pending, "Pending", false), (pr.GetProperty("requestId").GetGuid(), pr.GetProperty("status").GetString(), p.GetProperty("canStartAfterHoursRequest").GetBoolean()));
        Assert.Equal(($"{day:yyyy-MM-dd}", "23:30", "Asia/Ho_Chi_Minh", JsonValueKind.Null, JsonValueKind.Null),
            (pr.GetProperty("arrivalDate").GetString(), pr.GetProperty("arrivalTime").GetString(), pr.GetProperty("timeZoneId").GetString(), pr.GetProperty("decidedAtUtc").ValueKind, pr.GetProperty("approvedNoShowDeadlineUtc").ValueKind));
        Assert.Equal(t0, pr.GetProperty("submittedAtUtc").GetDateTimeOffset());
        await ClearRequestsAsync(id);

        // 3. Approved carries the stored decision time and deadline; Declined carries the time and no deadline. Both reopen the hint.
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:30", t0, "Approved", t0.AddHours(2));
        var approved = (await ReadAsync());
        var ar = approved.GetProperty("request");
        Assert.Equal(("Approved", true), (ar.GetProperty("status").GetString(), approved.GetProperty("canStartAfterHoursRequest").GetBoolean()));
        Assert.Equal((t0.AddHours(2), Local(day, "23:30")), (ar.GetProperty("decidedAtUtc").GetDateTimeOffset(), ar.GetProperty("approvedNoShowDeadlineUtc").GetDateTimeOffset()));
        await ClearRequestsAsync(id);
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:30", t0, "Declined", t0.AddHours(2));
        var declined = await ReadAsync();
        var dr = declined.GetProperty("request");
        Assert.Equal(("Declined", true, JsonValueKind.Null), (dr.GetProperty("status").GetString(), declined.GetProperty("canStartAfterHoursRequest").GetBoolean(), dr.GetProperty("approvedNoShowDeadlineUtc").ValueKind));
        Assert.Equal(t0.AddHours(2), dr.GetProperty("decidedAtUtc").GetDateTimeOffset());
        await ClearRequestsAsync(id);

        // 4. Several decided: the latest by submittedAtUtc, whatever its state.
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:10", t0, "Approved");
        var newer = await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:20", t0.AddHours(3), "Declined");
        Assert.Equal(newer, (await ReadAsync()).GetProperty("request").GetProperty("requestId").GetGuid());
        await ClearRequestsAsync(id);

        // 5. A tie on submittedAtUtc is broken by requestId, descending, whichever state each has (and the insertion order plays no part).
        var low = Guid.Parse("00000000-0000-0000-0000-000000000a01");
        var high = Guid.Parse("00000000-0000-0000-0000-000000000a02");
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:10", t0, "Approved", id: high);
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:20", t0, "Declined", id: low);
        var tieA = (await ReadAsync()).GetProperty("request");
        Assert.Equal((high, "Approved"), (tieA.GetProperty("requestId").GetGuid(), tieA.GetProperty("status").GetString()));
        await ClearRequestsAsync(id);
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:10", t0, "Declined", id: low);
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:20", t0, "Approved", id: high);
        var tieB = (await ReadAsync()).GetProperty("request");
        Assert.Equal((high, "Approved"), (tieB.GetProperty("requestId").GetGuid(), tieB.GetProperty("status").GetString()));
        await ClearRequestsAsync(id);

        // 6. A new Pending request after an old decision wins over it; so does a Pending request that is OLDER than a decided one; an early request never shows.
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:10", t0, "Declined");
        var fresh = await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:40", t0.AddHours(4));
        var afterDeclined = await ReadAsync();
        Assert.Equal((fresh, "Pending", false), (afterDeclined.GetProperty("request").GetProperty("requestId").GetGuid(), afterDeclined.GetProperty("request").GetProperty("status").GetString(), afterDeclined.GetProperty("canStartAfterHoursRequest").GetBoolean()));
        await ClearRequestsAsync(id);
        var olderPending = await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:40", t0);
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:10", t0.AddHours(5), "Approved");
        await AddAfterHoursAsync(id, ArrivalRequestKind.EarlyCheckIn, day, "09:00", t0.AddHours(6));
        var pendingFirst = await ReadAsync();
        Assert.Equal((olderPending, "Pending"), (pendingFirst.GetProperty("request").GetProperty("requestId").GetGuid(), pendingFirst.GetProperty("request").GetProperty("status").GetString()));
        await ClearRequestsAsync(id);

        // 7. A decided after-hours request next to a Pending early request: the decided one is returned, the hint stays open (nothing after-hours is Pending).
        var decided = await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, day, "23:10", t0, "Declined");
        await AddAfterHoursAsync(id, ArrivalRequestKind.EarlyCheckIn, day, "09:00", t0.AddHours(1));
        var mixed = await ReadAsync();
        Assert.Equal((decided, true), (mixed.GetProperty("request").GetProperty("requestId").GetGuid(), mixed.GetProperty("canStartAfterHoursRequest").GetBoolean()));
    }

    [Fact]
    public async Task The_approved_deadline_is_the_one_stored_at_the_decision_even_when_the_bookings_current_deadline_has_moved()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, cookie) = await GuestBookingAsync(rig, "ah-snap");
        using var client = Https(rig.Host);
        var stored = Local(CheckIn, "23:30"); // what applied at the decision
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, CheckIn, "23:30", FixedUtc.AddHours(-5), "Approved", FixedUtc.AddHours(-4));
        var extended = Local(CheckIn.AddDays(1), "03:00"); // a later extension of the booking (as another approval or a Manager would make)
        await SetExtensionAsync(id, extended);
        var before = await ReadFingerprintAsync();

        var response = await AfterHoursReadAsync(client, id, cookie);
        var text = await response.Content.ReadAsStringAsync();
        var request = (await AfterHoursOkAsync(response, id)).GetProperty("request");

        Assert.Equal(stored, request.GetProperty("approvedNoShowDeadlineUtc").GetDateTimeOffset());
        Assert.NotEqual(extended, request.GetProperty("approvedNoShowDeadlineUtc").GetDateTimeOffset());
        Assert.DoesNotContain(extended.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss"), text); // the booking's current deadline is nowhere in the answer
        Assert.Equal(extended, await ScalarAsync<DateTimeOffset>($"""SELECT "ArrivalDeadlineExtendedUntilUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        Assert.Equal(before, await ReadFingerprintAsync());
    }

    [Fact]
    public async Task A_checked_in_cancelled_or_no_show_booking_still_shows_its_stored_request_and_offers_no_new_one()
    {
        using var rig = await StartAsync(arrivalPilot: true, selfCancelPilot: true);
        var (checkedIn, _) = await BookingAsync(rig, false, "ah-in");
        var (noShow, _) = await BookingAsync(rig, false, "ah-ns");
        var (cancelled, _) = await BookingAsync(rig, false, "ah-cx", startOffset: 5);
        var submitted = FixedUtc.AddHours(-1);
        // Decided rows (nothing Pending), so only the booking's own state can close the hint; the no-show booking has no row at all.
        var declined = await AddAfterHoursAsync(checkedIn, ArrivalRequestKind.AfterHoursArrival, CheckIn, "23:30", submitted, "Declined");
        var approved = await AddAfterHoursAsync(cancelled, ArrivalRequestKind.AfterHoursArrival, CheckIn.AddDays(2), "23:15", submitted, "Approved");
        Factory.Clock.UtcNow = Local(CheckIn, "22:30"); // past the 22:00 cut-off of the check-in date
        var ids = new[] { checkedIn, noShow, cancelled };
        var cookies = new Dictionary<Guid, string>();
        foreach (var id in ids)
        {
            cookies[id] = await ScSessionAsync(rig.Host, id);
        }

        using var guest = Https(rig.Host);
        var open = await AfterHoursOkAsync(await AfterHoursReadAsync(guest, checkedIn, cookies[checkedIn]), checkedIn);
        Assert.True(open.GetProperty("canStartAfterHoursRequest").GetBoolean()); // a Confirmed booking, not checked in, nothing Pending: the hint is open before the booking ends

        var desk = await Login(rig, Desk);
        var manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, noShow, await VersionAsync(rig, noShow, manager), manager)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(guest, cancelled, cookies[cancelled])).StatusCode);
        Assert.Equal(("Confirmed", "Cancelled", "Cancelled"), (await StatusAsync(checkedIn), await StatusAsync(noShow), await StatusAsync(cancelled)));
        Assert.Equal(1, await CheckedInCountAsync());
        var before = await ReadFingerprintAsync();

        var inBody = await AfterHoursOkAsync(await AfterHoursReadAsync(guest, checkedIn, cookies[checkedIn]), checkedIn);
        Assert.Equal((declined, "Declined", false), (inBody.GetProperty("request").GetProperty("requestId").GetGuid(), inBody.GetProperty("request").GetProperty("status").GetString(), inBody.GetProperty("canStartAfterHoursRequest").GetBoolean()));
        var cxBody = await AfterHoursOkAsync(await AfterHoursReadAsync(guest, cancelled, cookies[cancelled]), cancelled);
        Assert.Equal((approved, "Approved", false), (cxBody.GetProperty("request").GetProperty("requestId").GetGuid(), cxBody.GetProperty("request").GetProperty("status").GetString(), cxBody.GetProperty("canStartAfterHoursRequest").GetBoolean()));
        var nsBody = await AfterHoursOkAsync(await AfterHoursReadAsync(guest, noShow, cookies[noShow]), noShow);
        Assert.Equal((JsonValueKind.Null, false), (nsBody.GetProperty("request").ValueKind, nsBody.GetProperty("canStartAfterHoursRequest").GetBoolean()));
        Assert.Equal(before, await ReadFingerprintAsync());
    }

    [Fact]
    public async Task A_Pending_request_past_its_proposed_time_on_a_Confirmed_booking_stays_Pending_and_still_blocks_a_new_one()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var (id, _) = await BookAsync(rig, "ah-late");
        Factory.Clock.UtcNow = Local(CheckIn, "21:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        var pending = await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, CheckIn, "23:30", Factory.Clock.UtcNow);
        using var client = Https(rig.Host);
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "01:00"); // the proposed 23:30 has passed; the session (24 h) still lives
        var before = await ReadFingerprintAsync();

        var body = await AfterHoursOkAsync(await AfterHoursReadAsync(client, id, cookie), id);

        var request = body.GetProperty("request");
        Assert.Equal((pending, "Pending", false), (request.GetProperty("requestId").GetGuid(), request.GetProperty("status").GetString(), body.GetProperty("canStartAfterHoursRequest").GetBoolean()));
        Assert.Equal(("23:30", JsonValueKind.Null, JsonValueKind.Null), (request.GetProperty("arrivalTime").GetString(), request.GetProperty("decidedAtUtc").ValueKind, request.GetProperty("approvedNoShowDeadlineUtc").ValueKind));
        Assert.Equal(before, await ReadFingerprintAsync());
    }

    [Fact]
    public async Task A_read_is_selects_only_with_no_transaction_and_no_lock_and_costs_one_booking_read_and_one_request_read()
    {
        var spy = new ReadCommandSpy();
        using var rig = await StartAsync(arrivalPilot: true, services: services => services.AddScoped(_ => new TheBhaDbContext(
            new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(spy).Options)));
        var (id, cookie) = await GuestBookingAsync(rig, "ah-spy");
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, CheckIn, "23:30", FixedUtc.AddHours(-2), "Declined");
        await AddAfterHoursAsync(id, ArrivalRequestKind.AfterHoursArrival, CheckIn, "23:40", FixedUtc.AddHours(-1));
        using var client = Https(rig.Host);
        var before = await ReadFingerprintAsync();
        spy.Clear();

        await AfterHoursOkAsync(await AfterHoursReadAsync(client, id, cookie), id);

        var commands = spy.Commands;
        Assert.NotEmpty(commands);
        Assert.All(commands, command =>
        {
            Assert.StartsWith("SELECT", command.Text.TrimStart(), StringComparison.Ordinal);
            Assert.DoesNotContain("FOR UPDATE", command.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("FOR NO KEY UPDATE", command.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("FOR SHARE", command.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("pg_advisory", command.Text, StringComparison.OrdinalIgnoreCase);
            Assert.False(command.InTransaction);
        });
        Assert.Equal(1, commands.Count(command => command.Text.Contains("FROM \"ReservationArrivalRequests\"", StringComparison.Ordinal)));
        Assert.Equal(1, commands.Count(command => command.Text.Contains("FROM \"Reservations\"", StringComparison.Ordinal)));
        Assert.Contains(commands, command => command.Text.Contains("LIMIT", StringComparison.OrdinalIgnoreCase) && command.Text.Contains("FROM \"ReservationArrivalRequests\"", StringComparison.Ordinal)); // cut to one row at PostgreSQL
        Assert.Equal(before, await ReadFingerprintAsync());
    }

    // ---- the published contract ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task OpenApi_publishes_the_after_hours_GET_with_its_answers_and_its_two_schemas_and_no_body_or_antiforgery_header()
    {
        using var rig = await StartAsync(arrivalPilot: true);
        var swagger = await rig.Guest.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var route = Assert.Single(swagger.GetProperty("paths").EnumerateObject(), path => path.Name == "/api/v1/reservations/{reservationId}/manage/arrival-requests/after-hours");
        var operation = Assert.Single(route.Value.EnumerateObject());
        Assert.Equal("get", operation.Name);
        var get = operation.Value;

        Assert.Equal(["200", "401", "404"], get.GetProperty("responses").EnumerateObject().Select(response => response.Name).Order().ToArray());
        Assert.False(get.TryGetProperty("requestBody", out _));
        Assert.DoesNotContain(get.GetProperty("parameters").EnumerateArray(), parameter => parameter.GetProperty("name").GetString() == "X-CSRF-TOKEN");
        var description = get.GetProperty("description").GetString()!;
        Assert.Contains("Booking:ReservationManagement:ArrivalRequests:PropertyIds", description);
        Assert.Contains("never the booking's current deadline", description);
        var schemas = swagger.GetProperty("components").GetProperty("schemas");
        string[] Fields(string schema) => schemas.GetProperty(schema).GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(AfterHoursReadFields, Fields("AfterHoursRequestStateDto"));
        Assert.Equal(AfterHoursRequestFields, Fields("AfterHoursRequestDto"));
        Assert.Equal(["Approved", "Declined", "Pending"], schemas.GetProperty("ArrivalRequestState").GetProperty("enum").EnumerateArray().Select(value => value.GetString()!).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["post"], swagger.GetProperty("paths").GetProperty("/api/v1/reservations/{reservationId}/manage/arrival-requests").EnumerateObject().Select(method => method.Name).ToArray()); // the intake stays as it was
    }
}
