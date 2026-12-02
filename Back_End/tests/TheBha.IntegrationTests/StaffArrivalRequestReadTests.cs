using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Data.Common;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Api;
using TheBha.Api.Authentication;
using TheBha.Domain.Bookings;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR12D: <c>GET /api/admin/v1/properties/{id}/arrival-requests</c>, the Staff queue of Pending arrival requests (a partial of <see cref="ReservationCheckInTests"/>: its rig, logins, clock and
/// state-fingerprint helpers). Real PostgreSQL. Requests are inserted with the domain constructor at chosen instants, so ties and boundaries are exact; the bookings they belong to are real. The gate is
/// <c>Booking:ReservationManagement:ArrivalRequests:PropertyIds</c> only: the Arrivals list's own gate never opens this route.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private static readonly string[] QueueFields = ["items", "nextCursor", "propertyId"];
    private static readonly string[] QueueItemFields = ["arrivalAtUtc", "arrivalDate", "arrivalTime", "kind", "requestId", "reservationId", "status", "submittedAtUtc", "timeZoneId"];

    private static string QueueUrl(Guid property, string query = "") => $"/api/admin/v1/properties/{property}/arrival-requests{query}";

    private (WebApplicationFactory<Program> Host, HttpClient Client) QueueHost(AdminCalendarAccessMode mode = AdminCalendarAccessMode.Staff, Action<IServiceCollection>? services = null, params Guid[] properties)
    {
        var settings = new List<(string Key, string Value)> { (AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000") };
        settings.AddRange(properties.Select((id, index) => ($"Booking:ReservationManagement:ArrivalRequests:PropertyIds:{index}", id.ToString())));
        var host = Host(false, builder => { SpyOnHints(builder); if (services is not null) builder.ConfigureServices(services); }, [.. settings]);
        return (host, host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false }));
    }

    private static Task<HttpResponseMessage> GetQueueAsync(HttpClient client, string? cookie, Guid property, string query = "") =>
        client.SendAsync(Req(HttpMethod.Get, QueueUrl(property, query), null, cookie));

    private static async Task<JsonElement> QueueOkAsync(HttpClient client, string cookie, string query = "", Guid? property = null)
    {
        var response = await GetQueueAsync(client, cookie, property ?? PropertyId, query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        var body = await JsonAsync(response);
        Assert.Equal(QueueFields, body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        foreach (var item in body.GetProperty("items").EnumerateArray())
        {
            Assert.Equal(QueueItemFields, item.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        }

        return body;
    }

    private static Guid[] QueueIds(JsonElement body) => body.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("requestId").GetGuid()).ToArray();

    private static string CursorQuery(JsonElement next, int? limit = null) =>
        $"?{(limit is { } l ? $"limit={l}&" : string.Empty)}afterArrivalAtUtc={Uri.EscapeDataString(next.GetProperty("afterArrivalAtUtc").GetString()!)}&afterRequestId={next.GetProperty("afterRequestId").GetGuid()}";

    private async Task<Guid> AddRequestAsync(Guid reservation, ArrivalRequestKind kind, DateTimeOffset arrivalAt, string zone = "Asia/Ho_Chi_Minh", string time = "09:00", Guid? id = null)
    {
        var request = new ReservationArrivalRequest(id ?? Guid.NewGuid(), PropertyId, reservation, kind, DateOnly.FromDateTime(arrivalAt.UtcDateTime), TimeOnly.Parse(time), zone, arrivalAt, FixedUtc);
        await using var context = Factory.CreateDbContext();
        context.Add(request);
        await context.SaveChangesAsync();
        return request.Id;
    }

    /// <summary>What a read of the queue must leave alone: everything <see cref="WrittenStateAsync"/> covers, the request rows themselves, and the estimate, cutoff and extended deadline.</summary>
    private async Task<(string, string, string)> QueueWrittenAsync() => (await WrittenStateAsync(), await ArrivalDumpAsync(), await UntouchedAsync());

    // ---- who may read, and where ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_a_Staff_member_with_a_membership_at_this_property_reads_and_authorization_comes_before_the_query_string()
    {
        using var rig = await StartAsync();
        var (reservation, _) = await BookAsync(rig, "aq-auth");
        Factory.Clock.UtcNow = Local(CheckIn, "08:00");
        await AddRequestAsync(reservation, ArrivalRequestKind.EarlyCheckIn, Local(CheckIn, "09:00"));
        await WebsiteAccessAsync(rig, Outsider); // a global right alone is never a Property right
        await Cli(rig.Host, "--email", "gone@example.com", "--property-id", PropertyId.ToString(), "--role", StaffRole.FrontDesk);
        var (host, client) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId, rig.OtherPropertyId);
        using var _ = host;
        using var __ = client;
        var desk = await LoginOnAsync(client, Desk);
        var manager = await LoginOnAsync(client, Manager);
        var outsider = await LoginOnAsync(client, Outsider);
        var gone = await LoginOnAsync(client, "gone@example.com");
        using var customer = Https(host);
        await CreateCustomerAsync(host, customer, "aq-customer@example.com");
        using var output = new StringWriter();
        Assert.Equal(0, await StaffBootstrapCommand.RunAsync(["--staff-disable", "--email", "gone@example.com"], rig.Host.Services, output, () => StaffPassword, CancellationToken.None)); // an account disabled after it signed in
        var before = await QueueWrittenAsync();

        foreach (var cookie in new[] { desk, manager })
        {
            var body = await QueueOkAsync(client, cookie);
            Assert.Equal(PropertyId, body.GetProperty("propertyId").GetGuid());
            Assert.Single(QueueIds(body));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetQueueAsync(client, null, PropertyId)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetQueueAsync(client, ".TheBha.Staff=garbage", PropertyId)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await customer.GetAsync(QueueUrl(PropertyId))).StatusCode); // a signed-in Customer is never a Staff session
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetQueueAsync(client, null, PropertyId, "?limit=0&afterRequestId=x")).StatusCode); // auth before validation
        var otherMember = await GetQueueAsync(client, outsider, PropertyId, "?limit=0"); // a member of another Property, even with a global right: 403, not 400
        Assert.Equal(HttpStatusCode.Forbidden, otherMember.StatusCode);
        Assert.Equal("no-store", Assert.Single(otherMember.Headers.GetValues("Cache-Control")));
        Assert.Equal(HttpStatusCode.Forbidden, (await GetQueueAsync(client, desk, rig.OtherPropertyId)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetQueueAsync(client, desk, Guid.NewGuid())).StatusCode); // no membership, so never a 404 that would tell Staff which ids exist
        Assert.Empty(QueueIds(await QueueOkAsync(client, outsider, property: rig.OtherPropertyId))); // the other Property's own member sees nothing of this one's

        // The disabled account loses its session at once; a session older than 8 hours of the moved clock is gone too.
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetQueueAsync(client, gone, PropertyId)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "08:00").AddHours(9);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetQueueAsync(client, desk, PropertyId)).StatusCode);
        Assert.Equal(before, await QueueWrittenAsync()); 
    }

    [Fact]
    public async Task The_route_is_closed_in_LocalGate_and_outside_its_own_list_and_a_closed_route_never_answers_400()
    {
        using var rig = await StartAsync();
        var (local, localClient) = QueueHost(AdminCalendarAccessMode.LocalGate, null, PropertyId);
        using var _ = local;
        using var __ = localClient;
        Assert.Equal(HttpStatusCode.NotFound, (await GetQueueAsync(localClient, null, PropertyId)).StatusCode);

        var (off, offClient) = QueueHost(); // the default: no Property listed
        using var ___ = off;
        using var ____ = offClient;
        var cookie = await LoginOnAsync(offClient, Desk);
        Assert.Equal(HttpStatusCode.NotFound, (await GetQueueAsync(offClient, cookie, PropertyId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetQueueAsync(offClient, cookie, PropertyId, "?limit=0")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetQueueAsync(offClient, null, PropertyId)).StatusCode); // the session is checked before the gate

        var (elsewhere, elsewhereClient) = QueueHost(AdminCalendarAccessMode.Staff, null, rig.OtherPropertyId);
        using var _____ = elsewhere;
        using var ______ = elsewhereClient;
        Assert.Equal(HttpStatusCode.NotFound, (await GetQueueAsync(elsewhereClient, await LoginOnAsync(elsewhereClient, Desk), PropertyId)).StatusCode);

        // The Arrivals list's own gate (and the no-show pilot, on in this rig) never opens this route.
        using var arrivalsHost = ArrivalsClient(true, AdminCalendarAccessMode.Staff, PropertyId);
        Assert.Equal(HttpStatusCode.OK, (await GetArrivalsAsync(arrivalsHost, await LoginOnAsync(arrivalsHost, Desk))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetQueueAsync(arrivalsHost, await LoginOnAsync(arrivalsHost, Desk), PropertyId)).StatusCode);

        // Listed and active: 200 with an empty list. Then inactive: 404 from the query.
        var (on, onClient) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId);
        using var _______ = on;
        using var ________ = onClient;
        var desk = await LoginOnAsync(onClient, Desk);
        Assert.Empty(QueueIds(await QueueOkAsync(onClient, desk)));
        Assert.Equal(JsonValueKind.Null, (await QueueOkAsync(onClient, desk)).GetProperty("nextCursor").ValueKind);
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        Assert.Equal(HttpStatusCode.NotFound, (await GetQueueAsync(onClient, desk, PropertyId)).StatusCode);
    }

    // ---- which requests ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_still_future_Pending_requests_of_open_Direct_bookings_are_listed_each_kind_on_its_own_with_the_stored_time_untouched()
    {
        using var rig = await StartAsync();
        var (cancelled, cancelToken) = await BookingAsync(rig, false, "aq-cancel");
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, cancelled, cancelToken)).StatusCode); // frees its room before the next bookings
        var (checkedIn, _) = await BookingAsync(rig, false, "aq-in");
        var (noShow, _) = await BookingAsync(rig, false, "aq-ns");
        await AssignEveryUnitAsync(rig, checkedIn, 1);
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        var manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, noShow, await VersionAsync(rig, noShow, manager), manager)).StatusCode);
        var (hold, _) = await BookingAsync(rig, true, "aq-hold");
        var (both, _) = await BookingAsync(rig, false, "aq-both", startOffset: 4);
        var (multi, _) = await BookingAsync(rig, false, "aq-multi", rooms: 2, startOffset: 5);
        var (future, _) = await BookingAsync(rig, false, "aq-future", startOffset: 7);

        var now = Local(CheckIn.AddDays(1), "08:00");
        Factory.Clock.UtcNow = now;
        var early = await AddRequestAsync(both, ArrivalRequestKind.EarlyCheckIn, now.AddHours(1), "Asia/Tokyo", "09:15"); // the stored zone, not the Property's
        var after = await AddRequestAsync(both, ArrivalRequestKind.AfterHoursArrival, now.AddDays(1));
        var onTheDot = await AddRequestAsync(multi, ArrivalRequestKind.EarlyCheckIn, now); // exactly now: no longer in the future
        var justAfter = await AddRequestAsync(multi, ArrivalRequestKind.AfterHoursArrival, now.AddSeconds(1)); // one two-room booking: one row
        await AddRequestAsync(future, ArrivalRequestKind.EarlyCheckIn, now.AddHours(-1)); // past
        var farFuture = await AddRequestAsync(future, ArrivalRequestKind.AfterHoursArrival, now.AddDays(30));
        foreach (var ended in new[] { cancelled, checkedIn, noShow, hold })
        {
            await AddRequestAsync(ended, ArrivalRequestKind.EarlyCheckIn, now.AddDays(2)); // future, but the booking cannot take part any more (a Hold-sourced one never could)
        }

        var (host, client) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId);
        using var _ = host;
        using var __ = client;
        var cookie = await LoginOnAsync(client, Desk);
        var before = await QueueWrittenAsync();
        var hints = _hints.Count;

        var body = await QueueOkAsync(client, cookie);

        var expected = new[] { (early, now.AddHours(1)), (after, now.AddDays(1)), (justAfter, now.AddSeconds(1)), (farFuture, now.AddDays(30)) }
            .OrderBy(row => row.Item2).ThenBy(row => row.Item1.ToString("D"), StringComparer.Ordinal).Select(row => row.Item1).ToArray();
        Assert.Equal(expected, QueueIds(body));
        Assert.DoesNotContain(onTheDot, QueueIds(body));
        var row = body.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("requestId").GetGuid() == early);
        Assert.Equal((both, "EarlyCheckIn", "Pending", "09:15", "Asia/Tokyo"), (row.GetProperty("reservationId").GetGuid(), row.GetProperty("kind").GetString(), row.GetProperty("status").GetString(), row.GetProperty("arrivalTime").GetString(), row.GetProperty("timeZoneId").GetString()));
        Assert.Equal(now.AddHours(1), row.GetProperty("arrivalAtUtc").GetDateTimeOffset());
        Assert.Equal(FixedUtc, row.GetProperty("submittedAtUtc").GetDateTimeOffset());
        Assert.Equal(2, body.GetProperty("items").EnumerateArray().Count(item => item.GetProperty("reservationId").GetGuid() == both)); // two kinds on one booking: two rows
        Assert.Equal(JsonValueKind.Null, body.GetProperty("nextCursor").ValueKind);

        // The Property's zone changing later never reinterprets a stored request; a signed-in read and the cursor-free page leave every table alone.
        await ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = 'Asia/Tokyo' WHERE "Id" = '{PropertyId}'""");
        before = await QueueWrittenAsync();
        var again = await QueueOkAsync(client, cookie);
        Assert.Equal(body.GetRawText(), again.GetRawText());
        Assert.Equal(before, await QueueWrittenAsync());
        Assert.Equal(hints, _hints.Count);

        // No guest name, contact, token, confirmation number, payment or version anywhere in it.
        foreach (var secret in new[] { "Guest Name", "guest@example.com", "token", "Hash", "email", "phone", "confirmation", "payment", "balance", "version", "customerAccount", "staff" })
        {
            Assert.DoesNotContain(secret, body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- paging -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_cursor_walks_every_request_once_through_equal_instants_and_the_guards_hold_on_every_page()
    {
        using var rig = await StartAsync();
        var requests = new List<(Guid Id, DateTimeOffset At)>();
        var now = Local(CheckIn, "08:00");
        Factory.Clock.UtcNow = now;
        for (var i = 0; i < 4; i++)
        {
            var (reservation, _) = await BookingAsync(rig, false, $"aq-page-{i}", startOffset: 3 + i);
            requests.Add((await AddRequestAsync(reservation, ArrivalRequestKind.EarlyCheckIn, now.AddHours(i < 3 ? 1 : 2)), now.AddHours(i < 3 ? 1 : 2))); // three share one instant
            requests.Add((await AddRequestAsync(reservation, ArrivalRequestKind.AfterHoursArrival, now.AddHours(1)), now.AddHours(1)));
        }

        var all = requests.OrderBy(row => row.At).ThenBy(row => row.Id.ToString("D"), StringComparer.Ordinal).Select(row => row.Id).ToArray();
        Assert.Equal(8, all.Length);
        var (host, client) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId, rig.OtherPropertyId);
        using var _ = host;
        using var __ = client;
        var cookie = await LoginOnAsync(client, Desk);
        var outsider = await LoginOnAsync(client, Outsider);
        var before = await QueueWrittenAsync();

        Assert.Equal(all, QueueIds(await QueueOkAsync(client, cookie))); // the default limit holds all eight
        Assert.Equal(all, QueueIds(await QueueOkAsync(client, cookie, "?limit=100")));
        foreach (var limit in new[] { 1, 2, 3, 4, 7, 8 }) // 4 and 8 end exactly on a page boundary: the last page must not promise another
        {
            var seen = new List<Guid>();
            var query = $"?limit={limit}";
            for (var guard = 0; guard < 20; guard++)
            {
                var page = await QueueOkAsync(client, cookie, query);
                Assert.True(page.GetProperty("items").GetArrayLength() is >= 1 && page.GetProperty("items").GetArrayLength() <= limit);
                seen.AddRange(QueueIds(page));
                if (page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null)
                {
                    break;
                }

                var next = page.GetProperty("nextCursor");
                Assert.Equal(["afterArrivalAtUtc", "afterRequestId"], next.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
                Assert.Equal(seen[^1], next.GetProperty("afterRequestId").GetGuid()); // exactly the last item's own key
                query = CursorQuery(next, limit);
            }

            Assert.Equal(all, seen.ToArray());
        }

        // The cursor is only a position: another Property's member, or this one's cursor sent there, never widens or crosses the scope; a cursor past the end is an empty last page.
        var firstPage = await QueueOkAsync(client, cookie, "?limit=2");
        Assert.Empty(QueueIds(await QueueOkAsync(client, outsider, CursorQuery(firstPage.GetProperty("nextCursor")), rig.OtherPropertyId)));
        Assert.Equal(HttpStatusCode.Forbidden, (await GetQueueAsync(client, outsider, PropertyId, CursorQuery(firstPage.GetProperty("nextCursor")))).StatusCode);
        var stranger = await QueueOkAsync(client, cookie, $"?afterArrivalAtUtc={Uri.EscapeDataString(now.AddHours(1).ToString("O"))}&afterRequestId={Guid.NewGuid()}");
        Assert.All(QueueIds(stranger), id => Assert.Contains(id, all)); // a made-up key still reads only this Property's rows
        Assert.Empty(QueueIds(await QueueOkAsync(client, cookie, $"?afterArrivalAtUtc={Uri.EscapeDataString(now.AddHours(2).ToString("O"))}&afterRequestId=ffffffff-ffff-ffff-ffff-ffffffffffff"))); // the largest key at the last instant

        // The same page again after the data changes reflects the data at read time: a request leaves the queue between two pages.
        var second = await QueueOkAsync(client, cookie, CursorQuery(firstPage.GetProperty("nextCursor"), 2));
        var moved = QueueIds(second)[0];
        var original = await ScalarAsync<DateTimeOffset>($"""SELECT "ArrivalAtUtc" AS "Value" FROM "ReservationArrivalRequests" WHERE "Id" = '{moved}'""");
        await ExecuteAsync($"""UPDATE "ReservationArrivalRequests" SET "ArrivalAtUtc" = "SubmittedAtUtc" + interval '1 second' WHERE "Id" = '{moved}'""");
        Factory.Clock.UtcNow = now.AddHours(1).AddMinutes(1);
        Assert.DoesNotContain(moved, QueueIds(await QueueOkAsync(client, cookie, CursorQuery(firstPage.GetProperty("nextCursor"), 2))));
        Factory.Clock.UtcNow = now;
        await ExecuteAsync($"""UPDATE "ReservationArrivalRequests" SET "ArrivalAtUtc" = '{original:O}' WHERE "Id" = '{moved}'""");
        Assert.Equal(before.Item2, await ArrivalDumpAsync());
    }

    [Theory]
    [InlineData("?limit=0")]
    [InlineData("?limit=101")]
    [InlineData("?limit=-1")]
    [InlineData("?limit=abc")]
    [InlineData("?limit=1.5")]
    [InlineData("?limit=")]
    [InlineData("?limit=%205")]
    [InlineData("?limit=1&limit=2")]
    [InlineData("?limit=99999999999")]
    [InlineData("?afterRequestId=00000000-0000-0000-0000-000000000001")] // half a cursor
    [InlineData("?afterArrivalAtUtc=2026-08-10T10%3A00%3A00Z")]
    [InlineData("?afterArrivalAtUtc=2026-08-10T10%3A00%3A00Z&afterRequestId=")]
    [InlineData("?afterArrivalAtUtc=&afterRequestId=00000000-0000-0000-0000-000000000001")]
    [InlineData("?afterArrivalAtUtc=2026-08-10T10%3A00%3A00&afterRequestId=00000000-0000-0000-0000-000000000001")] // no offset
    [InlineData("?afterArrivalAtUtc=2026-08-10T10%3A00%3A00%2B07%3A00&afterRequestId=00000000-0000-0000-0000-000000000001")] // not UTC
    [InlineData("?afterArrivalAtUtc=2026-08-10&afterRequestId=00000000-0000-0000-0000-000000000001")]
    [InlineData("?afterArrivalAtUtc=tomorrow&afterRequestId=00000000-0000-0000-0000-000000000001")]
    [InlineData("?afterArrivalAtUtc=2026-08-10T10%3A00%3A00Z&afterRequestId=not-a-guid")]
    [InlineData("?afterArrivalAtUtc=2026-08-10T10%3A00%3A00Z&afterRequestId=00000000000000000000000000000001")]
    [InlineData("?afterArrivalAtUtc=2026-08-10T10%3A00%3A00Z&afterArrivalAtUtc=2026-08-10T11%3A00%3A00Z&afterRequestId=00000000-0000-0000-0000-000000000001")]
    public async Task A_malformed_limit_or_cursor_is_a_400_after_access_is_proven_and_reads_nothing(string query)
    {
        using var rig = await StartAsync();
        var (host, client) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId);
        using var _ = host;
        using var __ = client;
        var cookie = await LoginOnAsync(client, Desk);
        var before = await QueueWrittenAsync();

        var response = await GetQueueAsync(client, cookie, PropertyId, query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        Assert.Equal(400, (await JsonAsync(response)).GetProperty("status").GetInt32());
        Assert.Equal(before, await QueueWrittenAsync());
    }

    [Fact]
    public async Task An_inactive_property_is_a_404_before_the_query_string_is_validated_and_an_active_one_is_a_400()
    {
        using var rig = await StartAsync();
        var (host, client) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId);
        using var _ = host;
        using var __ = client;
        var desk = await LoginOnAsync(client, Desk);
        string[] malformed = ["?limit=0", "?limit=abc", "?afterRequestId=00000000-0000-0000-0000-000000000001", "?afterArrivalAtUtc=2026-08-10T10%3A00%3A00&afterRequestId=00000000-0000-0000-0000-000000000001"];

        foreach (var query in malformed)
        {
            var active = await GetQueueAsync(client, desk, PropertyId, query);
            Assert.Equal(HttpStatusCode.BadRequest, active.StatusCode);
            Assert.Equal("no-store", Assert.Single(active.Headers.GetValues("Cache-Control")));
        }

        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        var before = await QueueWrittenAsync();
        foreach (var query in malformed.Prepend(string.Empty))
        {
            var inactive = await GetQueueAsync(client, desk, PropertyId, query);
            Assert.Equal(HttpStatusCode.NotFound, inactive.StatusCode);
            Assert.Equal("no-store", Assert.Single(inactive.Headers.GetValues("Cache-Control")));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetQueueAsync(client, null, PropertyId, "?limit=0")).StatusCode); // access is still proven first
        Assert.Equal(before, await QueueWrittenAsync());
    }

    /// <summary>Counts the commands the queue's own query makes (the Property flag and the request page); Staff authorization reads other tables.</summary>
    private sealed class QueueCommandCounter : DbCommandInterceptor
    {
        private int _properties;
        private int _requests;
        public int Properties => Volatile.Read(ref _properties);
        public int Requests => Volatile.Read(ref _requests);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"ReservationArrivalRequests\"", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _requests);
            }
            else if (command.CommandText.Contains("FROM \"Properties\"", StringComparison.Ordinal) && !command.CommandText.Contains("StaffMemberships", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _properties);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task The_query_budget_is_one_property_read_and_one_page_and_a_refused_query_string_costs_only_the_property_read()
    {
        using var rig = await StartAsync();
        var counter = new QueueCommandCounter();
        var (host, client) = QueueHost(AdminCalendarAccessMode.Staff, services => services.AddScoped(_ => new TheBhaDbContext(
            new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(counter).Options)), PropertyId);
        using var _ = host;
        using var __ = client;
        var desk = await LoginOnAsync(client, Desk);

        async Task<(int Properties, int Requests)> CostAsync(string query, HttpStatusCode status)
        {
            var (p, r) = (counter.Properties, counter.Requests);
            Assert.Equal(status, (await GetQueueAsync(client, desk, PropertyId, query)).StatusCode);
            return (counter.Properties - p, counter.Requests - r);
        }

        Assert.Equal((1, 1), await CostAsync(string.Empty, HttpStatusCode.OK));
        Assert.Equal((1, 1), await CostAsync("?limit=100", HttpStatusCode.OK));
        Assert.Equal((1, 0), await CostAsync("?limit=0", HttpStatusCode.BadRequest));
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        Assert.Equal((1, 0), await CostAsync("?limit=0", HttpStatusCode.NotFound));
        Assert.Equal((1, 0), await CostAsync(string.Empty, HttpStatusCode.NotFound));
    }

    [Theory]
    [InlineData("2026-08-10T10:00:00Z")]
    [InlineData("2026-08-10T10:00:00+00:00")]
    [InlineData("2026-08-10T10:00:00.123456Z")]
    [InlineData("2026-08-10T10:00:00.1234567+00:00")]
    public async Task A_cursor_may_spell_the_UTC_instant_with_Z_or_a_zero_offset_and_with_or_without_a_fraction(string instant)
    {
        using var rig = await StartAsync();
        var (host, client) = QueueHost(AdminCalendarAccessMode.Staff, null, PropertyId);
        using var _ = host;
        using var __ = client;
        var cookie = await LoginOnAsync(client, Desk);

        var body = await QueueOkAsync(client, cookie, $"?limit=1&afterArrivalAtUtc={Uri.EscapeDataString(instant)}&afterRequestId={Guid.NewGuid()}");

        Assert.Empty(QueueIds(body));
    }

    // ---- the contract -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task OpenApi_publishes_exactly_this_one_GET_and_the_nine_field_item()
    {
        using var rig = await StartAsync();
        var swagger = await rig.Staff.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var paths = swagger.GetProperty("paths");
        var route = paths.GetProperty("/api/admin/v1/properties/{propertyId}/arrival-requests");
        Assert.Equal(["get"], route.EnumerateObject().Select(operation => operation.Name).ToArray());
        var query = route.GetProperty("get").GetProperty("parameters").EnumerateArray().Where(parameter => parameter.GetProperty("in").GetString() == "query").ToArray();
        Assert.Equal(["afterArrivalAtUtc", "afterRequestId", "limit"], query.Select(parameter => parameter.GetProperty("name").GetString()!).Order(StringComparer.Ordinal).ToArray());
        Assert.All(query, parameter => Assert.False(parameter.TryGetProperty("required", out var required) && required.GetBoolean())); // all optional
        Assert.Equal(["200", "400", "401", "403", "404"], route.GetProperty("get").GetProperty("responses").EnumerateObject().Select(response => response.Name).Order().ToArray());
        // PR12E added the one decision POST (covered by its own tests); the read stays this one GET.
        Assert.Equal(["/api/admin/v1/properties/{propertyId}/arrival-requests", "/api/admin/v1/properties/{propertyId}/arrival-requests/{requestId}/decision"], paths.EnumerateObject().Select(path => path.Name).Where(name => name.Contains("arrival-requests", StringComparison.Ordinal) && name.StartsWith("/api/admin/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());
        var schemas = swagger.GetProperty("components").GetProperty("schemas");
        string[] Fields(string schema) => schemas.GetProperty(schema).GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(QueueFields, Fields("StaffArrivalRequestsDto"));
        Assert.Equal(QueueItemFields, Fields("StaffArrivalRequestItemDto"));
        Assert.Equal(["afterArrivalAtUtc", "afterRequestId"], Fields("StaffArrivalRequestCursorDto"));
    }
}
