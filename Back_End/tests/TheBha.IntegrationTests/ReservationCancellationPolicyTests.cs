using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR10C: the per-booking cancellation cutoff (a partial of <see cref="ReservationCheckInTests"/>, so it shares its rig, logins and lock helpers). Real PostgreSQL, the Property's wall clock (UTC+7: the
/// 14:00 cutoff of the check-in date is 07:00Z), a cancellation pilot that names the seeded Property on the rig's host, and a second host without it for "pilot off".
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private const string CancelPilotKey = "Booking:Cancellation:PropertyIds:0";

    private Task<string> CutoffAsync(Guid id) => ScalarAsync<string>($"""SELECT coalesce(to_char("CancellationCutoffUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS'), '') AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""");

    private static string Stamp(DateTimeOffset instant) => instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss");

    private async Task<(Guid Id, string Token)> FamilyBookAsync(HttpClient guest, string key)
    {
        var token = NewToken();
        var response = await PostAsync(guest, key, Body(FamilyId, total: 2_200_000m), token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await JsonAsync(response)).GetProperty("reservationId").GetGuid(), token);
    }

    [Fact]
    public async Task A_pilot_Direct_booking_saves_its_cutoff_once_and_a_Hold_and_a_Direct_outside_the_pilot_keep_none()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        using var offHost = Host(); // Direct on, the cancellation pilot off
        using var offGuest = Https(offHost);
        var token = NewToken();
        var created = await PostAsync(rig.Guest, "pol-1", Body(total: 1_500_000m), token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await JsonAsync(created)).GetProperty("reservationId").GetGuid();
        var (holdId, _) = await HoldWithTokenAsync(rig, "pol-h");
        var (outside, _) = await FamilyBookAsync(offGuest, "pol-off");

        Assert.Equal(Stamp(Local(CheckIn, "14:00")), await CutoffAsync(id)); // 14:00 of the check-in date on the Property clock, as UTC (07:00Z), exactly
        Assert.Equal(string.Empty, await CutoffAsync(holdId));
        Assert.Equal(string.Empty, await CutoffAsync(outside));

        // The creation replay (even on a host with the pilot off) answers from the stored request and changes nothing.
        var replay = await PostAsync(offGuest, "pol-1", Body(total: 1_500_000m), token);
        Assert.Equal(id, (await JsonAsync(replay)).GetProperty("reservationId").GetGuid());
        Assert.Equal(Stamp(Local(CheckIn, "14:00")), await CutoffAsync(id));

        // The stored value is not recomputed: after the Property's time zone changes, 15:00 local (08:00Z) is still after the 07:00Z cutoff.
        await ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = 'Etc/UTC' WHERE "Id" = '{PropertyId}'""");
        Assert.Equal(Stamp(Local(CheckIn, "14:00")), await CutoffAsync(id));
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");
        Assert.Equal(HttpStatusCode.Conflict, (await GuestCancelAsync(rig.Guest, id, token)).StatusCode); // recomputing 14:00 in UTC (14:00Z) would have allowed it
        Assert.Equal("Confirmed", await StatusAsync(id));
    }

    [Theory]
    [InlineData(-1, "20:00:00", HttpStatusCode.OK)] // the evening before
    [InlineData(0, "10:00:00", HttpStatusCode.OK)] // on the check-in day, before the cutoff: the cutoff replaces the date rule
    [InlineData(0, "13:59:59", HttpStatusCode.OK)]
    [InlineData(0, "14:00:00", HttpStatusCode.Conflict)] // exactly the cutoff
    [InlineData(0, "18:00:00", HttpStatusCode.Conflict)]
    public async Task A_snapshotted_booking_is_cancellable_strictly_before_14_00_of_its_check_in_day(int day, string time, HttpStatusCode expected)
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var (id, token) = await BookAsync(rig, "win-1");
        var sold = await SoldStateAsync();
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(day), time);

        var cancel = await GuestCancelAsync(rig.Guest, id, token);

        Assert.Equal(expected, cancel.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal("Cancelled", await StatusAsync(id));
            Assert.Equal(Factory.Clock.UtcNow, await ScalarAsync<DateTimeOffset>($"""SELECT "CancelledAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""));
        }
        else
        {
            Assert.Equal("Confirmed", await StatusAsync(id));
            Assert.Equal(sold, await SoldStateAsync());
        }
    }

    [Fact]
    public async Task The_stored_cutoff_survives_the_pilot_being_turned_off_and_a_Hold_and_a_Direct_outside_it_keep_the_check_in_date_rule()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        using var offHost = Host();
        using var offGuest = Https(offHost);
        var (snapshotted, snapshotToken) = await BookAsync(rig, "off-1");
        var (hold, holdToken) = await HoldWithTokenAsync(rig, "off-h");
        var (outside, outsideToken) = await FamilyBookAsync(offGuest, "off-2");

        Factory.Clock.UtcNow = Local(CheckIn, "10:00");
        Assert.Equal(HttpStatusCode.Conflict, (await GuestCancelAsync(rig.Guest, hold, holdToken)).StatusCode); // no snapshot: not on the check-in date
        Assert.Equal(HttpStatusCode.Conflict, (await GuestCancelAsync(rig.Guest, outside, outsideToken)).StatusCode); // an old Direct (created while the pilot was off) judged on a host where it is ON: still no snapshot, still the date rule
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(offGuest, snapshotted, snapshotToken)).StatusCode); // with the pilot off, the stored cutoff still applies (the date rule alone would refuse)

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, hold, holdToken)).StatusCode); // and the evening before is fine for both
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(offGuest, outside, outsideToken)).StatusCode);
    }

    [Fact]
    public async Task Neither_an_arrival_estimate_nor_an_approved_no_show_extension_moves_the_cancellation_cutoff()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var (id, token) = await BookAsync(rig, "eta-pol-1");
        await ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = timestamptz '{Local(CheckIn.AddDays(1), "01:00"):O}' WHERE "Id" = '{id}'""");
        Factory.Clock.UtcNow = Local(CheckIn, "13:00");
        var link = await IssueLinkAsync(rig.Host, id);
        var exchange = await ExchangeAsync(rig.Guest, id, link);
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetArrivalAsync(rig.Guest, id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "23:30" }, cookie: CookieHeader(CookieValue(exchange)!))).StatusCode);
        Assert.Equal(Stamp(Local(CheckIn, "14:00")), await CutoffAsync(id));

        Factory.Clock.UtcNow = Local(CheckIn, "14:00");

        Assert.Equal(HttpStatusCode.Conflict, (await GuestCancelAsync(rig.Guest, id, token)).StatusCode); // the late estimate and the extension did not buy more time
        Assert.Equal("Confirmed", await StatusAsync(id));
    }

    [Fact]
    public async Task A_public_cancel_that_waits_for_a_lock_across_14_00_uses_the_clock_read_after_the_wait()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var (id, token) = await BookAsync(rig, "wait-1");
        var unit = await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "ReservationUnits" WHERE "ReservationId" = '{id}'""");
        var key = BookingAdvisoryLockKeys.ForReservationUnit(unit); // taken after the transition lock and the ownership read, before the clock is read
        Factory.Clock.UtcNow = Local(CheckIn, "13:59:59");

        await using var blocker = await HoldAdvisoryAsync(key);
        try
        {
            var cancel = GuestCancelAsync(rig.Guest, id, token);
            await WaitForWaitersAsync(key, 1); // it started before 14:00 and is stuck behind the unit lock
            Factory.Clock.UtcNow = Local(CheckIn, "14:00:00");
            await ReleaseAsync(blocker, key);

            var response = await cancel.WaitAsync(Limit);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode); // the time it started is not the time it is judged at
        }
        finally
        {
            await ReleaseAsync(blocker, key);
        }

        Assert.Equal("Confirmed", await StatusAsync(id));
    }

    [Fact]
    public async Task A_public_cancel_whose_time_zone_lookup_is_held_across_14_00_is_judged_at_the_clock_read_after_it()
    {
        var gate = new TimeZoneLookupGate();
        using var rig = await StartAsync(cancellationPilot: true, services: services => services.AddScoped(_ => new TheBhaDbContext(
            new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(gate).Options)));
        var (id, token) = await OpenBookingAsync(rig, false, "tz-pub-1"); // Direct: the 14:00 snapshot and both rooms assigned (Effective)
        Factory.Clock.UtcNow = Local(CheckIn, "13:59:59");
        var before = await WrittenStateAsync();
        _hints.Clear();
        gate.Arm();

        var cancel = GuestCancelAsync(rig.Guest, id, token);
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
}
