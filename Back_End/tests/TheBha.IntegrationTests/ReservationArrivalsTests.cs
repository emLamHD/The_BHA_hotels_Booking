using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using TheBha.Api;
using TheBha.Api.Authentication;
using TheBha.Domain.Bookings;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR11B: the Staff Arrivals list. A partial of <see cref="ReservationCheckInTests"/> (its rig, logins and clock helpers). Real PostgreSQL; the Property's wall clock is UTC+7, so local midnight is 17:00Z and
/// the 22:00 cut-off of a check-in date is 15:00Z. The seeded stay (<c>CheckIn</c>) is local today + 3. Every case reads through its own host so the Arrivals and no-show pilots can be set independently of the rig's.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private static string ArrivalsUrl(Guid property) => $"/api/admin/v1/properties/{property}/arrivals";

    private static readonly string[] ArrivalsFields = ["items", "localDate", "propertyId", "timeZoneId"];
    private static readonly string[] ArrivalItemFields = ["checkIn", "checkOut", "confirmationNumber", "estimatedArrival", "guestDisplayName", "isNoShowDue", "noShowDeadlineUtc", "reservationId"];

    /// <summary>A host with the Arrivals pilot on the given Properties and the no-show pilot on or off, hints spied; the Direct sale switch is off (a read needs none).</summary>
    private HttpClient ArrivalsClient(bool noShowPilot, AdminCalendarAccessMode mode = AdminCalendarAccessMode.Staff, params Guid[] arrivalsProperties)
    {
        var settings = new List<(string Key, string Value)> { (AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000") };
        settings.AddRange(arrivalsProperties.Select((id, index) => ($"Booking:Arrivals:PropertyIds:{index}", id.ToString())));
        if (noShowPilot)
        {
            settings.Add((NoShowPilotKey, PropertyId.ToString()));
        }

        var host = Host(false, SpyOnHints, [.. settings]);
        return host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
    }

    private static Task<HttpResponseMessage> GetArrivalsAsync(HttpClient client, string? cookie, Guid? property = null) =>
        client.SendAsync(Req(HttpMethod.Get, ArrivalsUrl(property ?? PropertyId), null, cookie));

    private static async Task<JsonElement> ArrivalsOkAsync(HttpClient client, string cookie)
    {
        var response = await GetArrivalsAsync(client, cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        var body = await JsonAsync(response);
        Assert.Equal(ArrivalsFields, body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        foreach (var item in body.GetProperty("items").EnumerateArray())
        {
            Assert.Equal(ArrivalItemFields, item.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        }

        return body;
    }

    private static readonly string[] ForbiddenNameParts = ["token", "Hash", "email", "phone", "payment", "staff", "reason", "version", "customerAccount", "folio", "balance"];

    /// <summary>Every property name of the document, at any depth: objects inside objects, and inside array elements.</summary>
    private static IEnumerable<string> PropertyNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                yield return property.Name;
                foreach (var name in PropertyNames(property.Value))
                {
                    yield return name;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in element.EnumerateArray().SelectMany(PropertyNames))
            {
                yield return name;
            }
        }
    }

    /// <summary>Every string value of the document, decoded (so "+84" is "+84", not its JSON escape), at any depth.</summary>
    private static IEnumerable<string> StringValues(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Object => element.EnumerateObject().SelectMany(property => StringValues(property.Value)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(StringValues),
        _ => [],
    };

    /// <summary>The property names that name a forbidden thing, compared without regard to case. Only names: a value that spells one of the words (a confirmation number can) is not a finding.</summary>
    private static string[] ForbiddenNamesIn(JsonElement body) =>
        PropertyNames(body).Where(name => ForbiddenNameParts.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase))).ToArray();

    /// <summary>The protected values that appear inside any string of the document, under whatever property, compared without regard to case.</summary>
    private static string[] LeakedValuesIn(JsonElement body, IEnumerable<string> protectedValues)
    {
        var strings = StringValues(body).ToList();
        return protectedValues.Where(value => strings.Any(text => text.Contains(value, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    [Fact]
    public void The_sensitive_checks_pass_a_confirmation_number_that_spells_hash_and_still_catch_a_forbidden_property_name_at_any_depth_and_a_protected_value_under_a_valid_property()
    {
        // 1. The value that failed CI: a valid confirmation number that contains HASH. Names are clean and no protected value is in it.
        var spellsHash = JsonDocument.Parse("""{"items":[{"reservationId":"6f1d8a8e-5d4b-4a35-9b4a-3c2f4a6d7e10","confirmationNumber":"BHASHDOTPP65OV4Q6NUQSB"}]}""").RootElement;
        Assert.Empty(ForbiddenNamesIn(spellsHash));
        Assert.Empty(LeakedValuesIn(spellsHash, ["FAKE-SECRET-MARKER-ARR1", "guest@example.com"]));

        // 2. A forbidden property NAME is found, whatever its case, in an object, inside an object and inside an array element.
        Assert.Equal(["Email"], ForbiddenNamesIn(JsonDocument.Parse("""{"Email":"a"}""").RootElement));
        Assert.Equal(["customerAccountId"], ForbiddenNamesIn(JsonDocument.Parse("""{"items":[{"estimatedArrival":{"customerAccountId":"a"}}]}""").RootElement));
        Assert.Equal(["GuestAccessTokenHash", "PHONE"], ForbiddenNamesIn(JsonDocument.Parse("""{"items":[{"x":1},{"y":{"GuestAccessTokenHash":"a"},"z":[{"PHONE":"b"}]}]}""").RootElement).Order(StringComparer.Ordinal));

        // 3. A protected VALUE is found under a perfectly valid property name, inside a longer text, in any case, in an array element, and once the JSON escape of "+" is decoded.
        Assert.Equal(["FAKE-SECRET-MARKER-ARR1"], LeakedValuesIn(JsonDocument.Parse("""{"items":[{"confirmationNumber":"xfake-secret-marker-arr1y"}]}""").RootElement, ["FAKE-SECRET-MARKER-ARR1", "other"]));
        Assert.Equal(["+84 123 4567"], LeakedValuesIn(JsonDocument.Parse("""{"items":[{"guestDisplayName":"call \u002B84 123 4567 now"}]}""").RootElement, ["+84 123 4567"]));
    }

    private static Guid[] ArrivalIds(JsonElement body) => body.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("reservationId").GetGuid()).ToArray();

    private static Guid[] InListOrder(params (DateOnly CheckIn, Guid Id)[] rows) => rows.OrderBy(row => row.CheckIn).ThenBy(row => row.Id.ToString("D"), StringComparer.Ordinal).Select(row => row.Id).ToArray();

    private async Task AddEstimateAsync(Guid reservation, DateOnly date, string time, string zone)
    {
        await using var context = Factory.CreateDbContext();
        context.Add(new ReservationArrivalEstimate(PropertyId, reservation, date, TimeOnly.Parse(time), zone, FixedUtc));
        await context.SaveChangesAsync();
    }

    private static async Task WebsiteAccessAsync(Rig rig, string email)
    {
        using var output = new StringWriter();
        var exit = await StaffBootstrapCommand.RunAsync(["--staff-website-access", "--email", email, "--enabled", "true"], rig.Host.Services, output, () => StaffPassword, CancellationToken.None);
        Assert.True(exit == 0, output.ToString());
    }

    // ---- who may read, and where ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task FrontDesk_and_Manager_read_their_own_property_and_nobody_else_is_let_in()
    {
        using var rig = await StartAsync();
        await WebsiteAccessAsync(rig, Outsider); // a global right alone is never a Property right
        using var client = ArrivalsClient(false, AdminCalendarAccessMode.Staff, PropertyId, rig.OtherPropertyId);
        var desk = await LoginOnAsync(client, Desk);
        var manager = await LoginOnAsync(client, Manager);
        var outsider = await LoginOnAsync(client, Outsider);

        foreach (var cookie in new[] { desk, manager })
        {
            var body = await ArrivalsOkAsync(client, cookie);
            Assert.Equal(PropertyId, body.GetProperty("propertyId").GetGuid());
            Assert.Empty(ArrivalIds(body)); // a valid Property with no booking due is 200 with no rows
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetArrivalsAsync(client, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetArrivalsAsync(client, ".TheBha.Staff=garbage")).StatusCode);
        var otherMember = await GetArrivalsAsync(client, outsider); // a member of another Property, even with a global right
        Assert.Equal(HttpStatusCode.Forbidden, otherMember.StatusCode);
        Assert.Equal("no-store", Assert.Single(otherMember.Headers.GetValues("Cache-Control")));
        Assert.Equal(HttpStatusCode.Forbidden, (await GetArrivalsAsync(client, desk, rig.OtherPropertyId)).StatusCode);
        // Staff authorization comes first: a Property that does not exist has no membership, so it is the same 403, never a 404 that would tell Staff which ids exist.
        Assert.Equal(HttpStatusCode.Forbidden, (await GetArrivalsAsync(client, desk, Guid.NewGuid())).StatusCode);
        // Both Properties are in the pilot; the other one's own member reads the other one's (empty) list, never this one's rows.
        Assert.Empty(ArrivalIds(await JsonAsync(await GetArrivalsAsync(client, outsider, rig.OtherPropertyId))));
    }

    [Fact]
    public async Task The_route_is_closed_in_LocalGate_and_outside_the_arrivals_pilot_whatever_the_other_pilots_say()
    {
        using var rig = await StartAsync();
        using var local = ArrivalsClient(true, AdminCalendarAccessMode.LocalGate, PropertyId);
        Assert.Equal(HttpStatusCode.NotFound, (await GetArrivalsAsync(local, null)).StatusCode);

        using var defaultOff = ArrivalsClient(true); // no Arrivals list at all, the no-show pilot on
        var cookie = await LoginOnAsync(defaultOff, Desk);
        Assert.Equal(HttpStatusCode.NotFound, (await GetArrivalsAsync(defaultOff, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetArrivalsAsync(defaultOff, null)).StatusCode); // the session is checked before the pilot

        using var elsewhere = ArrivalsClient(true, AdminCalendarAccessMode.Staff, rig.OtherPropertyId); // the pilot names another Property
        Assert.Equal(HttpStatusCode.NotFound, (await GetArrivalsAsync(elsewhere, await LoginOnAsync(elsewhere, Desk))).StatusCode);

        // The one Property that exists, is in the pilot and has a member, yet is not an active Property (as for the board): 404 from the query itself.
        using var inPilot = ArrivalsClient(false, AdminCalendarAccessMode.Staff, PropertyId);
        var desk = await LoginOnAsync(inPilot, Desk);
        Assert.Equal(HttpStatusCode.OK, (await GetArrivalsAsync(inPilot, desk)).StatusCode);
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        Assert.Equal(HttpStatusCode.NotFound, (await GetArrivalsAsync(inPilot, desk)).StatusCode);
    }

    [Fact]
    public async Task The_two_pilots_are_independent_and_with_the_no_show_pilot_off_both_signals_are_present_and_null()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "arr-pilot");
        Factory.Clock.UtcNow = Local(CheckIn, "23:00"); // well past the 22:00 cut-off: the signal would be true if the pilot were on

        using var arrivalsOnly = ArrivalsClient(false, AdminCalendarAccessMode.Staff, PropertyId);
        var off = Assert.Single((await ArrivalsOkAsync(arrivalsOnly, await LoginOnAsync(arrivalsOnly, Desk))).GetProperty("items").EnumerateArray());
        Assert.Equal(id, off.GetProperty("reservationId").GetGuid());
        Assert.Equal(JsonValueKind.Null, off.GetProperty("noShowDeadlineUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, off.GetProperty("isNoShowDue").ValueKind);

        using var both = ArrivalsClient(true, AdminCalendarAccessMode.Staff, PropertyId);
        var on = Assert.Single((await ArrivalsOkAsync(both, await LoginOnAsync(both, Desk))).GetProperty("items").EnumerateArray());
        Assert.Equal(Local(CheckIn, "22:00"), on.GetProperty("noShowDeadlineUtc").GetDateTimeOffset());
        Assert.True(on.GetProperty("isNoShowDue").GetBoolean());
    }

    // ---- which bookings, on which Property-local day ----------------------------------------------------------------------------

    [Fact]
    public async Task Today_and_yesterday_Hold_sourced_and_Direct_one_row_per_booking_in_a_stable_order_with_exactly_the_published_data()
    {
        using var rig = await StartAsync();
        var (direct, directToken) = await BookingAsync(rig, false, "arr-direct", startOffset: 3);
        var (held, heldToken) = await BookingAsync(rig, true, "arr-hold"); // a Hold-sourced booking is always local today + 3
        var (multi, multiToken) = await BookingAsync(rig, false, "arr-multi", rooms: 2, startOffset: 4);
        var (tooEarly, _) = await BookingAsync(rig, false, "arr-early", startOffset: 2); // two days before "today" once the clock moves
        var (tomorrow, _) = await BookingAsync(rig, false, "arr-tomorrow", startOffset: 5);
        var openHold = await OpenHoldAsync(rig); // an unconfirmed Hold is not a booking at all
        await AddEstimateAsync(direct, CheckIn, "09:30", "Asia/Tokyo"); // kept in its own zone
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "12:00"); // today = CheckIn + 1; yesterday = CheckIn
        using var client = ArrivalsClient(false, AdminCalendarAccessMode.Staff, PropertyId);
        var cookie = await LoginOnAsync(client, Desk);
        var before = await WrittenStateAsync();
        var hints = _hints.Count;

        var body = await ArrivalsOkAsync(client, cookie);

        Assert.Equal(CheckIn.AddDays(1).ToString("yyyy-MM-dd"), body.GetProperty("localDate").GetString());
        Assert.Equal("Asia/Ho_Chi_Minh", body.GetProperty("timeZoneId").GetString());
        Assert.Equal(InListOrder((CheckIn, direct), (CheckIn, held), (CheckIn.AddDays(1), multi)), ArrivalIds(body)); // checkIn then id; the two-room booking is one row
        Assert.DoesNotContain(tooEarly, ArrivalIds(body));
        Assert.DoesNotContain(tomorrow, ArrivalIds(body));
        Assert.DoesNotContain(openHold, ArrivalIds(body));
        var row = body.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("reservationId").GetGuid() == direct);
        Assert.Equal("Guest Name", row.GetProperty("guestDisplayName").GetString());
        Assert.Equal(CheckIn.ToString("yyyy-MM-dd"), row.GetProperty("checkIn").GetString());
        Assert.Equal(CheckIn.AddDays(1).ToString("yyyy-MM-dd"), row.GetProperty("checkOut").GetString());
        Assert.Matches("^[A-Za-z0-9-]+$", row.GetProperty("confirmationNumber").GetString()!);
        var estimate = row.GetProperty("estimatedArrival");
        Assert.Equal(["date", "time", "timeZoneId"], estimate.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(CheckIn.ToString("yyyy-MM-dd"), estimate.GetProperty("date").GetString());
        Assert.Equal("09:30", estimate.GetProperty("time").GetString());
        Assert.Equal("Asia/Tokyo", estimate.GetProperty("timeZoneId").GetString());
        var noEstimate = body.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("reservationId").GetGuid() == multi);
        Assert.Equal(JsonValueKind.Null, noEstimate.GetProperty("estimatedArrival").ValueKind);

        // No contact, account, token, payment, Staff, note or version anywhere in it. By NAME: no property, at any depth and in any array element, is named like one. By VALUE: nothing the fixture seeded for them appears in any string, whatever property holds it
        // (the stored hash of each guest token is read back, so the keyword "Hash" is not needed to see a leak of it; a confirmation number may spell "hash" and is not one).
        var tokenHashes = new List<string>();
        foreach (var reservation in new[] { direct, held, multi })
        {
            tokenHashes.Add(await ScalarAsync<string>($"""SELECT coalesce("GuestAccessTokenHash", '') AS "Value" FROM "Reservations" WHERE "Id" = '{reservation}'"""));
        }

        Assert.All(tokenHashes, hash => Assert.Matches("^[0-9a-f]{64}$", hash)); // the values to protect exist, so an empty list cannot pass for a clean answer
        Assert.Empty(ForbiddenNamesIn(body));
        Assert.Empty(LeakedValuesIn(body, ["guest@example.com", "+84 123 4567", Desk, directToken, heldToken, multiToken, .. tokenHashes]));

        // A read writes nothing and publishes no hint, however often it runs.
        await ArrivalsOkAsync(client, cookie);
        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(hints, _hints.Count);
    }

    private async Task<Guid> OpenHoldAsync(Rig rig)
    {
        var held = await PostHoldAsync(rig.Guest, "arr-open-hold", HoldBody(startOffset: 6));
        Assert.Equal(HttpStatusCode.Created, held.StatusCode);
        return (await JsonAsync(held)).GetProperty("holdId").GetGuid();
    }

    [Fact]
    public async Task Checked_in_cancelled_and_no_show_bookings_are_not_listed_and_the_other_property_never_shows_through()
    {
        using var rig = await StartAsync();
        var (cancelled, cancelToken) = await BookingAsync(rig, false, "arr-cancel");
        var (checkedIn, _) = await BookingAsync(rig, false, "arr-in");
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, cancelled, cancelToken)).StatusCode); // frees its room before the next booking
        var (noShow, _) = await BookingAsync(rig, false, "arr-ns");
        var (listed, _) = await BookingAsync(rig, false, "arr-listed", startOffset: 4); // the only one still due: the others are yesterday's, but ended
        await AssignEveryUnitAsync(rig, checkedIn, 1);

        Factory.Clock.UtcNow = Local(CheckIn, "15:00");
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        var manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, noShow, await VersionAsync(rig, noShow, manager), manager)).StatusCode);

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "10:00"); // today = the listed one's day; yesterday = the three that left the list
        using var client = ArrivalsClient(true, AdminCalendarAccessMode.Staff, PropertyId, rig.OtherPropertyId);
        Assert.Equal([listed], ArrivalIds(await ArrivalsOkAsync(client, await LoginOnAsync(client, Desk))));
        Assert.Empty(ArrivalIds(await JsonAsync(await GetArrivalsAsync(client, await LoginOnAsync(client, Outsider), rig.OtherPropertyId)))); // the other Property's own member: nothing of this Property's
    }

    [Fact]
    public async Task The_window_follows_the_property_clock_not_the_server_day_it_opens_at_local_midnight_and_closes_at_the_second_one()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookingAsync(rig, false, "arr-midnight");
        using var client = ArrivalsClient(false, AdminCalendarAccessMode.Staff, PropertyId);

        foreach (var (instant, listed) in new[]
        {
            (Local(CheckIn.AddDays(-1), "23:59").AddSeconds(59), false), // 16:59:59Z: still the day before
            (Local(CheckIn, "00:00"), true), // 17:00:00Z: check-in day begins on the Property's clock
            (Local(CheckIn.AddDays(1), "23:59").AddSeconds(59), true), // last second of "yesterday's" arrivals
            (Local(CheckIn.AddDays(2), "00:00"), false)
        })
        {
            Factory.Clock.UtcNow = instant;
            var body = await ArrivalsOkAsync(client, await LoginOnAsync(client, Desk)); // a Staff session lasts 8 hours of the (moved) clock
            Assert.Equal(listed ? new[] { id } : [], ArrivalIds(body));
            Assert.Equal(DateOnly.FromDateTime(instant.ToOffset(TimeSpan.FromHours(7)).DateTime).ToString("yyyy-MM-dd"), body.GetProperty("localDate").GetString());
        }
    }

    // ---- "is due" ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_due_signal_follows_the_no_show_deadline_the_approved_extension_and_never_the_guests_estimate_and_changes_nothing()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookingAsync(rig, false, "arr-due");
        await AddEstimateAsync(id, CheckIn.AddDays(1), "02:00", "Asia/Ho_Chi_Minh"); // "after midnight": it must not move the deadline
        using var client = ArrivalsClient(true, AdminCalendarAccessMode.Staff, PropertyId);
        var standard = Local(CheckIn, "22:00");

        async Task<(DateTimeOffset Deadline, bool Due)> ReadAtAsync(DateTimeOffset instant)
        {
            Factory.Clock.UtcNow = instant;
            var item = Assert.Single((await ArrivalsOkAsync(client, await LoginOnAsync(client, Manager))).GetProperty("items").EnumerateArray());
            Assert.Equal(id, item.GetProperty("reservationId").GetGuid());
            return (item.GetProperty("noShowDeadlineUtc").GetDateTimeOffset(), item.GetProperty("isNoShowDue").GetBoolean());
        }

        Assert.Equal((standard, false), await ReadAtAsync(standard.AddTicks(-1)));
        Assert.Equal((standard, true), await ReadAtAsync(standard)); // exactly the deadline is due
        Assert.Equal((standard, true), await ReadAtAsync(standard.AddSeconds(1)));
        Assert.Equal((standard, true), await ReadAtAsync(Local(CheckIn.AddDays(1), "13:00"))); // yesterday's booking stays listed after the 12:00 check-out time, and stays due

        Factory.Clock.UtcNow = standard.AddMinutes(5);
        var session = await LoginOnAsync(client, Manager); // signing in writes the Staff row, so it comes before the fingerprint
        var before = await WrittenStateAsync();
        await ArrivalsOkAsync(client, session);
        Assert.Equal(before, await WrittenStateAsync());

        // An approved extension past midnight moves the deadline (and only it); one earlier than the standard never shortens it. The stored historical deadline column is not what is read.
        var extended = Local(CheckIn.AddDays(1), "01:30");
        await ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = '{extended:O}' WHERE "Id" = '{id}'""");
        Assert.Equal((extended, false), await ReadAtAsync(standard.AddMinutes(1)));
        Assert.Equal((extended, false), await ReadAtAsync(extended.AddTicks(-1)));
        Assert.Equal((extended, true), await ReadAtAsync(extended));
        await ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = '{Local(CheckIn, "20:00"):O}' WHERE "Id" = '{id}'""");
        Assert.Equal((standard, true), await ReadAtAsync(standard));
    }
}
