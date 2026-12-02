using System.Net;
using System.Text.Json;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR12B Phase A: <c>canSelfCancel</c> on <c>GET /manage</c> and on the estimated-arrival answer (a partial of <see cref="ReservationCheckInTests"/>, sharing its rig). The signal is a display snapshot:
/// it is computed by the rules the PR12A POST applies, on the server clock, and reading it writes nothing, takes no lock and sends no hint.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private static async Task<JsonElement> ReadManageAsync(HttpClient client, Guid id, string? cookie)
    {
        var response = await GetManageAsync(client, id, cookie);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        AssertNoStore(response);
        return await JsonAsync(response);
    }

    private static bool Signal(JsonElement body) => body.GetProperty("canSelfCancel").GetBoolean();

    [Fact]
    public async Task The_signal_is_true_only_for_the_principal_the_POST_accepts_and_the_pilot_off_host_never_offers_it()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        using var off = ManageHost(SpyOnHints); // the same database, the self-cancel list empty (the default)
        using var owner = Https(rig.Host);
        await CreateCustomerAsync(rig.Host, owner, "sig-owner@example.com");
        var booked = await PostAsync(owner, "sig-acct", Body());
        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);
        var own = (await JsonAsync(booked)).GetProperty("reservationId").GetGuid();
        var (guest, _) = await BookAsync(rig, "sig-guest");
        var guestCookie = await ScSessionAsync(rig.Host, guest); // the clock stays where it is: the sign-ins and this session share it, and the check-in is days away
        using var stranger = Https(rig.Host);
        await CreateCustomerAsync(rig.Host, stranger, "sig-stranger@example.com");
        using var anonymous = Https(rig.Host);
        var before = await WrittenStateAsync();
        _hints.Clear();

        Assert.True(Signal(await ReadManageAsync(anonymous, guest, guestCookie))); // a guest with this reservation's live session
        Assert.True(Signal(await ReadManageAsync(owner, own, null))); // the signed-in owner
        Assert.True(Signal(await ReadManageAsync(owner, own, guestCookie))); // another booking's guest cookie riding along changes nothing for the owner
        // MIXED: the stranger may READ the guest's booking through its cookie, but the POST would act as the stranger, so there is no action.
        var mixed = await GetManageAsync(stranger, guest, guestCookie);
        Assert.Equal(HttpStatusCode.OK, mixed.StatusCode);
        Assert.False(Signal(await JsonAsync(mixed)));
        // Pilot off (the default): the same bookings read fine and carry no action.
        using var offAnonymous = Https(off);
        Assert.False(Signal(await ReadManageAsync(offAnonymous, guest, guestCookie)));

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Empty(_hints);
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        try
        {
            Assert.False(Signal(await ReadManageAsync(anonymous, guest, guestCookie))); // an inactive Property: still readable, no action
            Assert.False(Signal(await ReadManageAsync(owner, own, null)));
        }
        finally
        {
            await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}'""");
        }
    }

    [Fact]
    public async Task Every_final_state_carries_no_action_and_the_booking_stays_readable()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        using var anonymous = Https(rig.Host);
        var (cancelled, _) = await BookAsync(rig, "sig-canc");
        var cancelledCookie = await ScSessionAsync(rig.Host, cancelled);
        Assert.True(Signal(await ReadManageAsync(anonymous, cancelled, cancelledCookie)));
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(anonymous, cancelled, cancelledCookie)).StatusCode); // frees its room for the next two
        var (checkedIn, _) = await BookAsync(rig, "sig-ci");
        var (noShow, _) = await BookAsync(rig, "sig-ns");
        var cookies = new Dictionary<Guid, string> { [cancelled] = cancelledCookie, [checkedIn] = await ScSessionAsync(rig.Host, checkedIn), [noShow] = await ScSessionAsync(rig.Host, noShow) };
        Assert.True(Signal(await ReadManageAsync(anonymous, checkedIn, cookies[checkedIn])));
        Assert.True(Signal(await ReadManageAsync(anonymous, noShow, cookies[noShow])));
        // Arrangement as in PR12A: the stored cutoff is moved past both events so the cutoff is not what ends the booking.
        await ExecuteAsync($"""UPDATE "Reservations" SET "CancellationCutoffUtc" = timestamptz '{Local(CheckIn.AddDays(1), "12:00"):O}' WHERE "Id" IN ('{checkedIn}', '{noShow}')""");
        Factory.Clock.UtcNow = Local(CheckIn, "14:30");
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        var manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, noShow, await VersionAsync(rig, noShow, manager), manager)).StatusCode);

        foreach (var id in new[] { cancelled, checkedIn, noShow })
        {
            // A session lasts 24 hours and the clock moved days on: a fresh one, exchanged at the new time, is what a guest returning to the page would hold.
            Assert.False(Signal(await ReadManageAsync(anonymous, id, await ScSessionAsync(rig.Host, id))));
        }
    }

    [Theory]
    [InlineData(true, -1, "20:00:00", true)] // snapshot: the evening before
    [InlineData(true, 0, "13:59:59", true)] // the check-in day, a second before the cutoff
    [InlineData(true, 0, "14:00:00", false)] // exactly the cutoff
    [InlineData(true, 0, "18:00:00", false)]
    [InlineData(false, -1, "20:00:00", true)] // legacy: the check-in date rule
    [InlineData(false, 0, "00:00:00", false)]
    [InlineData(false, 0, "10:00:00", false)]
    public async Task The_signal_follows_the_same_cutoff_as_the_POST_at_every_edge_and_matches_the_POST_outcome(bool snapshot, int day, string time, bool offered)
    {
        using var rig = await StartAsync(cancellationPilot: snapshot, selfCancelPilot: true);
        var (id, _) = await BookAsync(rig, "sig-cut");
        Assert.Equal(snapshot, await CutoffAsync(id) != string.Empty);
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(day), time);
        var cookie = await ScSessionAsync(rig.Host, id);
        using var client = Https(rig.Host);

        Assert.Equal(offered, Signal(await ReadManageAsync(client, id, cookie)));
        var post = await SelfCancelAsync(client, id, cookie);

        Assert.Equal(offered ? HttpStatusCode.NoContent : HttpStatusCode.Conflict, post.StatusCode); // the hint and the decision agree at the same instant
    }

    [Fact]
    public async Task The_estimated_arrival_answer_carries_the_same_signal_as_the_read_and_neither_an_ETA_nor_an_extension_moves_it()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await BookAsync(rig, "sig-eta");
        await ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = timestamptz '{Local(CheckIn.AddDays(1), "01:00"):O}' WHERE "Id" = '{id}'""");
        Factory.Clock.UtcNow = Local(CheckIn, "13:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        using var client = Https(rig.Host);

        var saved = await SetArrivalAsync(client, id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "23:30" }, cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.True(Signal(await JsonAsync(saved)));
        Assert.True(Signal(await ReadManageAsync(client, id, cookie)));

        Factory.Clock.UtcNow = Local(CheckIn, "14:00"); // the cutoff: the arrival estimate (23:30) and the extension (next day 01:00) do not postpone it
        Assert.False(Signal(await ReadManageAsync(client, id, cookie)));
        var again = await SetArrivalAsync(client, id, new { arrivalDate = $"{CheckIn:yyyy-MM-dd}", arrivalTime = "23:45" }, cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.False(Signal(await JsonAsync(again))); // same rule on the ETA answer as on the read
    }

    [Fact]
    public async Task Reading_the_signal_waits_for_no_lock_writes_nothing_and_sends_no_hint()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var (id, _) = await BookAsync(rig, "sig-lock");
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        var cookie = await ScSessionAsync(rig.Host, id);
        var before = await WrittenStateAsync();
        _hints.Clear();

        await using var blocker = await HoldAdvisoryAsync(BookingAdvisoryLockKeys.ForReservationTransition(id));
        try
        {
            // A cancel, check-in or no-show would queue behind this lock; the read answers at once, so it never takes it.
            Assert.True(Signal(await ReadManageAsync(Https(rig.Host), id, cookie).WaitAsync(Limit)));
        }
        finally
        {
            await ReleaseAsync(blocker, BookingAdvisoryLockKeys.ForReservationTransition(id));
        }

        Assert.Equal(before, await WrittenStateAsync());
        Assert.Empty(_hints);
    }
}
