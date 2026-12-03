using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Api;
using TheBha.Api.Authentication;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Infrastructure.Identity;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR13A: <c>GET /api/admin/v1/properties/{id}/reservations/{id}/folio/balance</c>, a Manager's read of one Reservation's ledger balance (a partial of <see cref="ReservationCheckInTests"/>: its rig, logins and
/// state-fingerprint helpers). Real PostgreSQL, real HTTP. The gate is <c>Booking:Folio:PropertyIds</c> only. Ledger lines are posted through the one writer, <see cref="IFolioPosting"/>, so the numbers are the real ledger's.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private static readonly string[] BalanceFields = ["balanceDueAmount", "collectedAmount", "currencyCode", "ledgerState", "receivableAmount", "reservationId"];

    private static string BalanceUrl(Guid property, Guid reservation) => $"/api/admin/v1/properties/{property}/reservations/{reservation}/folio/balance";

    private (WebApplicationFactory<Program> Host, HttpClient Client) FolioHost(AdminCalendarAccessMode mode = AdminCalendarAccessMode.Staff, params Guid[] properties)
    {
        var settings = new List<(string Key, string Value)> { (AdminCalendarAccess.ModeKey, mode.ToString()), ("StaffAuthentication:LoginRateLimiting:PermitLimit", "10000") };
        settings.AddRange(properties.Select((id, index) => ($"Booking:Folio:PropertyIds:{index}", id.ToString())));
        var host = Host(false, builder => SpyOnHints(builder), [.. settings]);
        return (host, host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false }));
    }

    private static Task<HttpResponseMessage> GetBalanceAsync(HttpClient client, string? cookie, Guid property, Guid reservation) =>
        client.SendAsync(Req(HttpMethod.Get, BalanceUrl(property, reservation), null, cookie));

    private static async Task<JsonElement> BalanceOkAsync(HttpClient client, string cookie, Guid reservation, Guid? property = null)
    {
        var response = await GetBalanceAsync(client, cookie, property ?? PropertyId, reservation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        var body = await JsonAsync(response);
        Assert.Equal(BalanceFields, body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray()); // the allowlist, nothing more
        Assert.Equal(reservation, body.GetProperty("reservationId").GetGuid());
        Assert.Equal("VND", body.GetProperty("currencyCode").GetString());
        return body;
    }

    private static async Task AssertClosedAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        Assert.DoesNotContain("amount", (await response.Content.ReadAsStringAsync()).ToLowerInvariant()); // a refusal never carries a number
    }

    private static (string?, string?, string?) Amounts(JsonElement body) =>
        (Text(body, "receivableAmount"), Text(body, "collectedAmount"), Text(body, "balanceDueAmount"));

    private static string? Text(JsonElement body, string name) =>
        body.GetProperty(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : body.GetProperty(name).ValueKind == JsonValueKind.Null ? null : throw new Xunit.Sdk.XunitException($"{name} is neither a string nor null");

    private async Task<Guid> PostFolioAsync(Rig rig, Guid reservation, FolioEntryKind kind, decimal amount, string key, Guid? reference = null, string? reason = null, Guid? staff = null)
    {
        await using var scope = rig.Host.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IFolioPosting>().PostAsync(
            new FolioPostingRequest(PropertyId, reservation, kind, amount, "VND", key, reference, staff is { } id ? FolioActor.Staff(id) : FolioActor.System, reason, FixedUtc), CancellationToken.None);
        Assert.True(result.Succeeded, result.Error);
        return result.Entry!.Id;
    }

    private Task<Guid> ChargeIdAsync(Guid reservation) => ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "FolioEntries" WHERE "ReservationId" = '{reservation}' AND "Kind" = 'RoomCharge'""");

    /// <summary>A Direct reservation written straight to the database, so it has no RoomCharge (and, with another currency, can never get one).</summary>
    private async Task<Guid> LedgerlessDirectAsync(string number, string currency)
    {
        var reservation = Reservation.CreateDirect(
            Guid.NewGuid(), number, PropertyId, null, "Direct Guest", "ledgerless@example.com", "+84 900 000 777", CheckIn, CheckIn.AddDays(2), 2, 0, currency, FixedUtc,
            new string('2', 64), [new ReservationUnitPlan(null, DeluxeId, [new NightlyCommitmentSnapshot(CheckIn, RatePlanId, 100m, null), new NightlyCommitmentSnapshot(CheckIn.AddDays(1), RatePlanId, 100m, null)])]);
        await using var context = Factory.CreateDbContext();
        context.Reservations.Add(reservation);
        await context.SaveChangesAsync();
        return reservation.Id;
    }

    // ---- who may read, and where ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_a_Manager_with_a_membership_at_this_property_reads_the_balance_and_every_answer_is_no_store()
    {
        using var rig = await StartAsync();
        var (reservation, _) = await BookAsync(rig, "fb-auth");
        await WebsiteAccessAsync(rig, Outsider); // a global right alone is never a Property right
        await Cli(rig.Host, "--email", "other-manager@example.com", "--property-id", rig.OtherPropertyId.ToString(), "--role", StaffRole.Manager);
        await Cli(rig.Host, "--email", "gone@example.com", "--property-id", PropertyId.ToString(), "--role", StaffRole.Manager);
        var (host, client) = FolioHost(AdminCalendarAccessMode.Staff, PropertyId, rig.OtherPropertyId);
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var desk = await LoginOnAsync(client, Desk);
        var outsider = await LoginOnAsync(client, Outsider);
        var otherManager = await LoginOnAsync(client, "other-manager@example.com");
        var gone = await LoginOnAsync(client, "gone@example.com");
        using var customer = Https(host);
        await CreateCustomerAsync(host, customer, "fb-customer@example.com");
        using var output = new StringWriter();
        Assert.Equal(0, await StaffBootstrapCommand.RunAsync(["--staff-disable", "--email", "gone@example.com"], rig.Host.Services, output, () => StaffPassword, CancellationToken.None));
        var before = await WrittenStateAsync();
        _hints.Clear();

        var body = await BalanceOkAsync(client, manager, reservation);
        Assert.Equal("Recorded", body.GetProperty("ledgerState").GetString());

        foreach (var (cookie, status) in new (string?, HttpStatusCode)[] { (null, HttpStatusCode.Unauthorized), (".TheBha.Staff=garbage", HttpStatusCode.Unauthorized) })
        {
            await AssertClosedAsync(await GetBalanceAsync(client, cookie, PropertyId, reservation), status);
        }

        await AssertClosedAsync(await customer.GetAsync(BalanceUrl(PropertyId, reservation)), HttpStatusCode.Unauthorized); // a signed-in Customer is never a Staff session
        await AssertClosedAsync(await GetBalanceAsync(client, desk, PropertyId, reservation), HttpStatusCode.Forbidden); // FrontDesk at this very Property
        await AssertClosedAsync(await GetBalanceAsync(client, outsider, PropertyId, reservation), HttpStatusCode.Forbidden); // a global right and a membership elsewhere
        await AssertClosedAsync(await GetBalanceAsync(client, otherManager, PropertyId, reservation), HttpStatusCode.Forbidden); // a Manager of another Property
        await AssertClosedAsync(await GetBalanceAsync(client, manager, rig.OtherPropertyId, reservation), HttpStatusCode.Forbidden); // this Manager has no membership at the other one
        await AssertClosedAsync(await GetBalanceAsync(client, manager, Guid.NewGuid(), reservation), HttpStatusCode.Forbidden); // no membership: never a 404 that tells which ids exist
        await AssertClosedAsync(await GetBalanceAsync(client, gone, PropertyId, reservation), HttpStatusCode.Unauthorized); // disabled after sign-in

        // The other Property's own Manager never reaches this Property's reservation through their own route: 404, and the number never crosses over.
        await AssertClosedAsync(await GetBalanceAsync(client, otherManager, rig.OtherPropertyId, reservation), HttpStatusCode.NotFound);

        Factory.Clock.UtcNow = FixedUtc.AddHours(9); // a Staff session is gone after 8 hours
        await AssertClosedAsync(await GetBalanceAsync(client, manager, PropertyId, reservation), HttpStatusCode.Unauthorized);
        Factory.Clock.UtcNow = FixedUtc;
        Assert.Equal(before, await WrittenStateAsync());
        Assert.Empty(_hints);
    }

    [Fact]
    public async Task The_route_is_closed_in_LocalGate_outside_its_own_list_for_an_inactive_property_and_for_a_reservation_out_of_scope()
    {
        using var rig = await StartAsync();
        var (direct, _) = await BookAsync(rig, "fb-scope");
        var hold = await HoldReservationAsync(rig, "fb-hold");
        await PostFolioAsync(rig, hold, FolioEntryKind.RoomCharge, 1_500_000m, "charge:initial"); // even a Hold-sourced reservation that has a ledger stays closed here
        var usd = await LedgerlessDirectAsync("BHA-FB-USD", "USD");

        var (local, localClient) = FolioHost(AdminCalendarAccessMode.LocalGate, PropertyId);
        using var _ = local;
        using var __ = localClient;
        await AssertClosedAsync(await GetBalanceAsync(localClient, null, PropertyId, direct), HttpStatusCode.NotFound);

        var (off, offClient) = FolioHost(); // the default: no Property listed
        using var ___ = off;
        using var ____ = offClient;
        var offCookie = await LoginOnAsync(offClient, Manager);
        await AssertClosedAsync(await GetBalanceAsync(offClient, offCookie, PropertyId, direct), HttpStatusCode.NotFound);
        await AssertClosedAsync(await GetBalanceAsync(offClient, null, PropertyId, direct), HttpStatusCode.Unauthorized); // the session is judged before the list

        var (elsewhere, elsewhereClient) = FolioHost(AdminCalendarAccessMode.Staff, rig.OtherPropertyId);
        using var _____ = elsewhere;
        using var ______ = elsewhereClient;
        await AssertClosedAsync(await GetBalanceAsync(elsewhereClient, await LoginOnAsync(elsewhereClient, Manager), PropertyId, direct), HttpStatusCode.NotFound); // listed for another Property only

        var (host, client) = FolioHost(AdminCalendarAccessMode.Staff, PropertyId);
        using var _______ = host;
        using var ________ = client;
        var manager = await LoginOnAsync(client, Manager);
        Assert.Equal("Recorded", (await BalanceOkAsync(client, manager, direct)).GetProperty("ledgerState").GetString());
        foreach (var closed in new[] { hold, usd, Guid.NewGuid() }) // Hold-sourced, not VND, and no such reservation: one alike
        {
            await AssertClosedAsync(await GetBalanceAsync(client, manager, PropertyId, closed), HttpStatusCode.NotFound);
        }

        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        try
        {
            await AssertClosedAsync(await GetBalanceAsync(client, manager, PropertyId, direct), HttpStatusCode.NotFound);
        }
        finally
        {
            await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}'""");
        }

        Assert.Equal(HttpStatusCode.OK, (await GetBalanceAsync(client, manager, PropertyId, direct)).StatusCode);
    }

    // ---- what it reads --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_balance_is_what_the_ledger_derives_never_the_booking_price_or_status_and_a_read_writes_nothing()
    {
        using var rig = await StartAsync();
        var managerId = await StaffIdAsync(Manager);
        // The test property sells two rooms of this type: a cancelled booking frees its room, so the three bookings fit.
        var (cancelled, cancelledToken) = await BookAsync(rig, "fb-cancelled");
        await PostFolioAsync(rig, cancelled, FolioEntryKind.Payment, 2_000_000m, "payment:cash:2"); // more than the 1,500,000 charge
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, cancelled, cancelledToken)).StatusCode);
        var (charged, _) = await BookAsync(rig, "fb-ledger");
        var charge = await ChargeIdAsync(charged);
        var payment = await PostFolioAsync(rig, charged, FolioEntryKind.Payment, 400_000m, "payment:cash:1", staff: managerId);
        await PostFolioAsync(rig, charged, FolioEntryKind.Refund, 100_000m, "refund:1", reference: payment, reason: "guest asked");
        await PostFolioAsync(rig, charged, FolioEntryKind.RoomChargeReversal, 200_000m, "reversal:1", reference: charge, reason: "one night waived");
        await ExecuteAsync($"""UPDATE "Reservations" SET "TotalAmount" = 9999999 WHERE "Id" = '{charged}'"""); // the price snapshot says something else: it must not matter

        var (big, _) = await BookAsync(rig, "fb-big");
        await PostFolioAsync(rig, big, FolioEntryKind.RoomCharge, 9_007_199_253_240_993m, "charge:extra"); // 1,500,000 + this = 9,007,199,254,740,993, above 2^53

        var ledgerless = await LedgerlessDirectAsync("BHA-FB-NOCHARGE", "VND");
        var onlyPayment = await LedgerlessDirectAsync("BHA-FB-ONLYPAY", "VND");
        await PostFolioAsync(rig, onlyPayment, FolioEntryKind.Payment, 700_000m, "payment:only");

        Factory.Clock.UtcNow = Local(CheckIn, "14:00");
        var desk = await Login(rig, Desk);
        var checkInVersion = await VersionAsync(rig, big, desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, big, checkInVersion, desk)).StatusCode);

        var (host, client) = FolioHost(AdminCalendarAccessMode.Staff, PropertyId);
        using var _ = host;
        using var __ = client;
        var manager = await LoginOnAsync(client, Manager);
        var before = await WrittenStateAsync();
        _hints.Clear();

        var ledger = await BalanceOkAsync(client, manager, charged);
        Assert.Equal("Recorded", ledger.GetProperty("ledgerState").GetString());
        Assert.Equal(("1300000", "300000", "1000000"), Amounts(ledger)); // R = 1,500,000 − 200,000; C = 400,000 − 100,000; B = R − C. Not 9,999,999 − anything.
        Assert.Equal(JsonValueKind.String, ledger.GetProperty("receivableAmount").ValueKind); // strings, not JSON numbers

        // A cancelled booking keeps exactly its ledger (not read as waived or refunded), and an overpayment is a negative balance with its sign.
        Assert.Equal(("1500000", "2000000", "-500000"), Amounts(await BalanceOkAsync(client, manager, cancelled)));
        // A checked-in booking is not read as paid: exact beyond what a JavaScript number holds, and a zero stays "0".
        Assert.Equal(("9007199254740993", "0", "9007199254740993"), Amounts(await BalanceOkAsync(client, manager, big)));
        Assert.Equal("Cancelled", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "Reservations" WHERE "Id" = '{cancelled}'"""));
        Assert.NotNull(await ScalarAsync<DateTimeOffset?>($"""SELECT "CheckedInAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{big}'"""));

        foreach (var reservation in new[] { ledgerless, onlyPayment }) // no RoomCharge: nothing is known, so no "paid", "unpaid" or number, whatever else was posted
        {
            var body = await BalanceOkAsync(client, manager, reservation);
            Assert.Equal("NotRecorded", body.GetProperty("ledgerState").GetString());
            Assert.Equal((null, null, null), Amounts(body));
        }

        Assert.Equal(before, await WrittenStateAsync()); // the reads wrote nothing: no row, no version, no activity
        Assert.Empty(_hints); // and published no board hint
    }

    [Fact]
    public async Task OpenApi_publishes_the_route_with_string_amounts_and_the_closed_status_list()
    {
        using var rig = await StartAsync();
        var swagger = await rig.Staff.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var route = swagger.GetProperty("paths").GetProperty("/api/admin/v1/properties/{propertyId}/reservations/{reservationId}/folio/balance");
        Assert.Equal(["get"], route.EnumerateObject().Select(operation => operation.Name).ToArray());
        Assert.Equal(["200", "401", "403", "404"], route.GetProperty("get").GetProperty("responses").EnumerateObject().Select(response => response.Name).Order(StringComparer.Ordinal).ToArray());
        var schema = swagger.GetProperty("components").GetProperty("schemas").GetProperty("StaffFolioBalanceDto");
        var properties = schema.GetProperty("properties");
        Assert.Equal(BalanceFields, properties.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        foreach (var name in new[] { "receivableAmount", "collectedAmount", "balanceDueAmount" })
        {
            Assert.Equal("string", properties.GetProperty(name).GetProperty("type").GetString());
            Assert.True(properties.GetProperty(name).GetProperty("nullable").GetBoolean(), name);
        }

        Assert.Equal(("string", "uuid"), (properties.GetProperty("reservationId").GetProperty("type").GetString()!, properties.GetProperty("reservationId").GetProperty("format").GetString()!));
        Assert.Equal("string", properties.GetProperty("currencyCode").GetProperty("type").GetString());
        Assert.False(properties.GetProperty("currencyCode").TryGetProperty("nullable", out var nullable) && nullable.GetBoolean());
        Assert.Equal(["NotRecorded", "Recorded"], swagger.GetProperty("components").GetProperty("schemas").GetProperty("LedgerState").GetProperty("enum").EnumerateArray().Select(value => value.GetString()!).Order(StringComparer.Ordinal).ToArray());
    }
}
