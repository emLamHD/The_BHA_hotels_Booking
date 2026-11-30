using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Bookings;
using TheBha.Application.Notifications;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR11D: the no-show review reminder PRODUCER. A partial of <see cref="ReservationCheckInTests"/> (its rig, bookings, clock and advisory-lock helpers). Real PostgreSQL, a fixed clock, the Property's wall clock
/// (UTC+7: 22:00 of the check-in date is 15:00Z), and one scan called directly (no timer) unless the case is about the hosted worker. Every case reads and writes through its own hosts over the same database.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private const string Mark = "ReservationNoShowReviewDue";

    private WebApplicationFactory<Program> ReminderHost(
        bool reminders = true, bool arrivals = true, bool noShow = true, bool worker = false, Guid[]? remindProperties = null, Action<IWebHostBuilder>? configure = null, params (string Key, string Value)[] extra)
    {
        var settings = new List<(string Key, string Value)>();
        var listed = remindProperties ?? [PropertyId];
        if (reminders) settings.AddRange(listed.Select((id, index) => ($"Booking:NoShowReminders:PropertyIds:{index}", id.ToString())));
        if (arrivals) settings.AddRange(listed.Select((id, index) => ($"Booking:Arrivals:PropertyIds:{index}", id.ToString())));
        if (noShow) settings.AddRange(listed.Select((id, index) => ($"Booking:NoShow:PropertyIds:{index}", id.ToString())));
        if (worker) settings.Add(("Booking:NoShowReminders:WorkerEnabled", "true"));
        settings.AddRange(extra);
        return Host(false, builder => { SpyOnHints(builder); configure?.Invoke(builder); }, [.. settings]);
    }

    private static async Task<NoShowReminderScanResult> ScanAsync(WebApplicationFactory<Program> host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<INoShowReminderScan>().ScanAsync(CancellationToken.None);
    }

    private Task<long> EventCountAsync() => ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{Mark}'""");

    private async Task<(Guid Id, string Type, int Version, Guid PropertyId, string Payload, string Status, int Attempts)[]> EventsAsync()
    {
        await using var context = Factory.CreateDbContext();
        var rows = await context.EmailOutboxEvents.Where(row => row.EventType == Mark).ToListAsync();
        return [.. rows.OrderBy(row => row.Id).Select(row => (row.Id, row.EventType, row.SchemaVersion, row.PropertyId, row.PayloadJson, row.Status, row.FanoutAttempts))];
    }

    private static string DeadlineOf(string payload) => JsonDocument.Parse(payload).RootElement.GetProperty("deadlineUtc").GetString()!;

    private static Guid ReservationOf(string payload) => Guid.Parse(JsonDocument.Parse(payload).RootElement.GetProperty("reservationId").GetString()!);

    /// <summary>Everything a scan must leave exactly as it was: every business table the booking flows write (rows and xmin), but not the outbox, which is what a scan writes.</summary>
    private async Task<string> BusinessStateAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[] { "Reservations", "ReservationUnits", "ReservationUnitNights", "RoomOccupancySegments", "RoomOccupancySegmentAudits", "DailyInventoryControls", "FolioEntries", "InventoryHolds", "AdminActivities", "MenuActivityStreams", "ReservationArrivalEstimates", "ReservationManagementLinks", "ReservationManagementSessions", "EmailOutboxDeliveries" })
        {
            parts.Add($"{table}={await ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text || t.xmin::text, '|' ORDER BY to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t""")}");
        }

        return string.Join(", ", parts);
    }

    private Task SetExtensionAsync(Guid reservation, DateTimeOffset? until) =>
        ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = {(until is { } at ? $"'{at:O}'" : "NULL")} WHERE "Id" = '{reservation}'""");

    // ---- off by default, and every gate is a gate ---------------------------------------------------------------------------------

    [Fact]
    public async Task Nothing_is_scanned_or_queued_unless_the_property_is_listed_active_and_in_both_pilots()
    {
        using var rig = await StartAsync();
        await BookingAsync(rig, false, "rem-gates");
        Factory.Clock.UtcNow = Local(CheckIn, "23:00");
        var before = await BusinessStateAsync();

        using var defaults = Host(false); // no reminder, Arrivals or no-show setting at all
        Assert.Equal(NoShowReminderScanResult.None, await ScanAsync(defaults));
        foreach (var (reminders, arrivals, noShow) in new[] { (false, true, true), (true, false, true), (true, true, false) })
        {
            using var gated = ReminderHost(reminders, arrivals, noShow);
            Assert.Equal(NoShowReminderScanResult.None, await ScanAsync(gated));
        }

        using var elsewhere = ReminderHost(remindProperties: [rig.OtherPropertyId]); // every gate names another Property: it is scanned, and has no booking, so this Property's booking is never seen
        var other = await ScanAsync(elsewhere);
        Assert.Equal((1, 0, 0), (other.Properties, other.Candidates, other.Enqueued));
        Assert.Equal(0, await EventCountAsync());

        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        using var inactive = ReminderHost();
        Assert.Equal(NoShowReminderScanResult.None, await ScanAsync(inactive));
        Assert.Equal(0, await EventCountAsync());
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}'""");
        Assert.Equal(before, await BusinessStateAsync());

        using var all = ReminderHost(); // every gate on: now it queues
        var on = await ScanAsync(all);
        Assert.Equal(1, on.Enqueued);
        Assert.Equal(1, await EventCountAsync());
    }

    [Fact]
    public async Task The_hosted_worker_scans_at_start_up_through_the_normal_entry_point_only_when_its_flag_is_on()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookingAsync(rig, false, "rem-worker");
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");

        using (var off = ReminderHost(worker: false))
        {
            _ = off.Server; // started: its hosted services run
            await Task.Delay(1500);
            Assert.Equal(0, await EventCountAsync());
        }

        using var on = ReminderHost(worker: true);
        _ = on.Server;
        using var timeout = new CancellationTokenSource(Limit);
        while (await EventCountAsync() == 0)
        {
            await Task.Delay(100, timeout.Token);
        }

        var queued = Assert.Single(await EventsAsync());
        Assert.Equal(id, ReservationOf(queued.Payload));
        Assert.Equal(BookingEmailEvents.NoShowReviewDueEventId(PropertyId, id, Local(CheckIn, "22:00")), queued.Id);
    }

    // ---- who, and from when -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_direct_and_a_hold_sourced_booking_get_one_event_each_exactly_at_the_deadline_the_window_closes_after_yesterday_and_a_scan_changes_nothing_else()
    {
        using var rig = await StartAsync();
        var (direct, _) = await BookingAsync(rig, false, "rem-d");
        var (held, _) = await BookingAsync(rig, true, "rem-h"); // a Hold-sourced booking is always local today + 3
        var (far, _) = await BookingAsync(rig, false, "rem-far", startOffset: 6); // never in the window here
        using var host = ReminderHost();
        var standard = Local(CheckIn, "22:00");
        var hints = _hints.Count;

        Factory.Clock.UtcNow = standard.AddTicks(-1);
        Assert.Equal(0, (await ScanAsync(host)).Enqueued); // before the deadline
        Assert.Equal(0, await EventCountAsync());

        Factory.Clock.UtcNow = standard; // exactly the deadline is due
        var before = await BusinessStateAsync();
        var first = await ScanAsync(host);
        Assert.Equal(1, first.Properties);
        Assert.Equal(2, first.Enqueued);
        Assert.Equal(0, first.Duplicates);
        Assert.Equal(await BusinessStateAsync(), before); // no reservation, demand, assignment, folio, Calendar row, delivery or hint
        Assert.Equal(hints, _hints.Count);
        var events = await EventsAsync();
        Assert.Equal(2, events.Length);
        Assert.All(events, queued =>
        {
            Assert.Equal(Mark, queued.Type);
            Assert.Equal(1, queued.Version);
            Assert.Equal(PropertyId, queued.PropertyId);
            Assert.Equal("Pending", queued.Status);
            Assert.Equal(0, queued.Attempts);
            Assert.Equal(["deadlineUtc", "reservationId"], JsonDocument.Parse(queued.Payload).RootElement.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(BookingEmailEvents.DeadlineText(standard), DeadlineOf(queued.Payload));
            Assert.Equal(BookingEmailEvents.NoShowReviewDueEventId(PropertyId, ReservationOf(queued.Payload), standard), queued.Id);
        });
        Assert.Equal(new[] { direct, held }.Order().ToArray(), events.Select(queued => ReservationOf(queued.Payload)).Order().ToArray());
        Assert.DoesNotContain(far, events.Select(queued => ReservationOf(queued.Payload)));

        // Later the same day and the next morning ("yesterday's" booking, past its expected check-out): the same events, nothing new.
        foreach (var instant in new[] { standard.AddMinutes(1), Local(CheckIn.AddDays(1), "13:00"), Local(CheckIn.AddDays(1), "23:59").AddSeconds(59) })
        {
            Factory.Clock.UtcNow = instant;
            var again = await ScanAsync(host);
            Assert.Equal((0, 2), (again.Enqueued, again.Duplicates));
        }

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(2), "00:00"); // the window has closed
        var closed = await ScanAsync(host);
        Assert.Equal(0, closed.Candidates);
        Assert.Equal(2, await EventCountAsync());
    }

    [Fact]
    public async Task An_approved_extension_moves_the_deadline_past_midnight_an_earlier_one_never_shortens_it_and_the_guests_estimate_never_moves_it()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookingAsync(rig, false, "rem-ext");
        await ExecuteAsync($"""INSERT INTO "ReservationArrivalEstimates" ("PropertyId", "ReservationId", "ArrivalDate", "ArrivalTime", "TimeZoneId", "UpdatedAtUtc") VALUES ('{PropertyId}', '{id}', '{CheckIn.AddDays(1):yyyy-MM-dd}', '02:00', 'Asia/Ho_Chi_Minh', now())""");
        using var host = ReminderHost();
        var standard = Local(CheckIn, "22:00");
        var extended = Local(CheckIn.AddDays(1), "01:30");

        await SetExtensionAsync(id, Local(CheckIn, "20:00")); // earlier than the standard one: no effect
        Factory.Clock.UtcNow = standard;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued); // the estimate (02:00 next day) did not move it either
        var first = Assert.Single(await EventsAsync());
        Assert.Equal(BookingEmailEvents.DeadlineText(standard), DeadlineOf(first.Payload));

        await SetExtensionAsync(id, extended); // approved later: a different deadline, and it is not yet reached
        Factory.Clock.UtcNow = standard.AddHours(1);
        var notYet = await ScanAsync(host);
        Assert.Equal((0, 0, 1), (notYet.Enqueued, notYet.Duplicates, notYet.Skipped));
        Factory.Clock.UtcNow = extended.AddTicks(-1);
        Assert.Equal(0, (await ScanAsync(host)).Enqueued);
        Assert.Single(await EventsAsync());

        Factory.Clock.UtcNow = extended; // reached: a NEW event for the new deadline; the old one stays
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        var both = await EventsAsync();
        Assert.Equal(2, both.Length);
        Assert.Equal(2, both.Select(queued => queued.Id).Distinct().Count());
        Assert.Equal(new[] { BookingEmailEvents.DeadlineText(standard), BookingEmailEvents.DeadlineText(extended) }.Order().ToArray(), both.Select(queued => DeadlineOf(queued.Payload)).Order().ToArray());
        var again = await ScanAsync(host); // and the next scan only finds the booking's CURRENT deadline, already queued
        Assert.Equal((0, 1), (again.Enqueued, again.Duplicates));
    }

    [Fact]
    public async Task Checked_in_cancelled_and_no_show_bookings_and_those_outside_the_two_days_are_never_queued()
    {
        using var rig = await StartAsync();
        var (cancelled, cancelToken) = await BookingAsync(rig, false, "rem-c");
        var (checkedIn, _) = await BookingAsync(rig, false, "rem-k");
        Assert.Equal(HttpStatusCode.OK, (await GuestCancelAsync(rig.Guest, cancelled, cancelToken)).StatusCode);
        var (ended, _) = await BookingAsync(rig, false, "rem-n");
        var (listed, _) = await BookingAsync(rig, false, "rem-l", startOffset: 4);
        await BookingAsync(rig, false, "rem-old", startOffset: 2); // three days back once the clock moves
        await BookingAsync(rig, false, "rem-new", startOffset: 5); // tomorrow
        await AssignEveryUnitAsync(rig, checkedIn, 1);
        Factory.Clock.UtcNow = Local(CheckIn, "15:00");
        var desk = await Login(rig, Desk);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, checkedIn, await VersionAsync(rig, checkedIn, desk), desk)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        var manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, ended, await VersionAsync(rig, ended, manager), manager)).StatusCode);

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "22:00"); // today = the listed one's day, yesterday = the three that left the list
        using var host = ReminderHost();
        var scan = await ScanAsync(host);

        Assert.Equal(1, scan.Enqueued);
        Assert.Equal(listed, ReservationOf(Assert.Single(await EventsAsync()).Payload));
    }

    // ---- again, together, and between the scan and the write ------------------------------------------------------------------

    [Fact]
    public async Task A_rerun_a_restart_and_a_second_instance_find_the_same_events_and_queue_nothing_more()
    {
        using var rig = await StartAsync();
        await BookingAsync(rig, false, "rem-again");
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        using var first = ReminderHost();
        Assert.Equal(1, (await ScanAsync(first)).Enqueued);
        var stored = await EventsAsync();

        using var restarted = ReminderHost(); // a new host: same database, nothing remembered in memory
        using var neighbour = ReminderHost();
        var results = await Task.WhenAll(ScanAsync(restarted), ScanAsync(neighbour), ScanAsync(first));

        Assert.All(results, result => Assert.Equal((0, 1), (result.Enqueued, result.Duplicates)));
        Assert.Equal(stored, await EventsAsync()); // the same id, the same payload, still one row
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_producers_racing_for_the_same_booking_queue_exactly_one_event_and_the_other_sees_it_as_already_queued(bool hold)
    {
        using var rig = await StartAsync();
        var (id, _) = await BookingAsync(rig, hold, "rem-race");
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        using var one = ReminderHost();
        using var two = ReminderHost();
        // The lock every cancel, check-in and no-show of this booking takes first: the Hold's for a Hold-sourced booking, the Reservation's for a Direct one. A scan that took the other key would never be seen waiting here.
        var key = hold
            ? BookingAdvisoryLockKeys.ForHoldTransition(await ScalarAsync<Guid>($"""SELECT "SourceHoldId" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'"""))
            : BookingAdvisoryLockKeys.ForReservationTransition(id);

        await using var blocker = await HoldAdvisoryAsync(key);
        var a = ScanAsync(one);
        var b = ScanAsync(two);
        await WaitForWaitersAsync(key, 2); // both have read the candidate and are queued on the transition lock, before any write
        Assert.Equal(0, await EventCountAsync());
        await ReleaseAsync(blocker, key);
        var results = await Task.WhenAll(a, b);

        Assert.Equal(1, results.Sum(result => result.Enqueued));
        Assert.Equal(1, results.Sum(result => result.Duplicates));
        Assert.Equal(0, results.Sum(result => result.Conflicts));
        Assert.Equal(1, await EventCountAsync());
    }

    [Theory]
    [InlineData("checked-in")]
    [InlineData("extended")]
    public async Task A_booking_that_changes_after_the_scan_read_it_but_before_it_is_queued_is_not_queued_and_the_scan_goes_on_to_the_next(string change)
    {
        using var rig = await StartAsync();
        await BookingAsync(rig, false, "rem-s1");
        await BookingAsync(rig, false, "rem-s2");
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        var order = await ScalarAsync<string>("""SELECT string_agg("Id"::text, ',' ORDER BY "CheckIn", "Id") AS "Value" FROM "Reservations" """);
        var (firstId, secondId) = (Guid.Parse(order.Split(',')[0]), Guid.Parse(order.Split(',')[1]));
        using var host = ReminderHost();
        var key = BookingAdvisoryLockKeys.ForReservationTransition(firstId);

        await using var blocker = await HoldAdvisoryAsync(key);
        var scan = ScanAsync(host);
        await WaitForWaitersAsync(key, 1); // the scan has its candidates and waits for the first booking's lock
        await ExecuteAsync(change switch
        {
            "checked-in" => $"""UPDATE "Reservations" SET "CheckedInAtUtc" = now(), "CheckedInByStaffId" = (SELECT "Id" FROM "StaffAccounts" LIMIT 1) WHERE "Id" = '{firstId}'""",
            _ => $"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = '{Local(CheckIn.AddDays(1), "01:30"):O}' WHERE "Id" = '{firstId}'"""
        });
        await ReleaseAsync(blocker, key);
        var result = await scan;

        Assert.Equal((1, 1), (result.Enqueued, result.Skipped));
        Assert.Equal(secondId, ReservationOf(Assert.Single(await EventsAsync()).Payload)); // the later booking was not starved by the one that left
    }

    [Fact]
    public async Task A_failed_write_rolls_the_event_back_and_the_next_scan_queues_it_once()
    {
        using var rig = await StartAsync();
        await BookingAsync(rig, false, "rem-roll");
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        var failing = new FailAfterInsert { On = true };
        using var host = ReminderHost(configure: builder => builder.ConfigureServices(services =>
        {
            var original = services.Single(descriptor => descriptor.ServiceType == typeof(IEmailOutbox));
            services.Remove(original);
            services.AddScoped<IEmailOutbox>(provider => new FlakyOutbox((IEmailOutbox)ActivatorUtilities.CreateInstance(provider, original.ImplementationType!), failing));
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => ScanAsync(host)); // the insert ran, then the caller's transaction failed
        Assert.Equal(0, await EventCountAsync());

        failing.On = false;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        Assert.Equal(1, await EventCountAsync());
        var again = await ScanAsync(host);
        Assert.Equal((0, 1), (again.Enqueued, again.Duplicates));
    }

    [Fact]
    public async Task An_event_with_the_same_id_and_other_content_is_reported_as_a_conflict_and_left_alone()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookingAsync(rig, false, "rem-conflict");
        var standard = Local(CheckIn, "22:00");
        var eventId = BookingEmailEvents.NoShowReviewDueEventId(PropertyId, id, standard);
        var otherPayload = JsonSerializer.Serialize(new Dictionary<string, string> { ["reservationId"] = id.ToString("D"), ["deadlineUtc"] = "other" });
        await ExecuteAsync($"""INSERT INTO "EmailOutboxEvents" ("Id", "EventType", "SchemaVersion", "PropertyId", "Payload", "Status", "FanoutAttempts", "NextAttemptAtUtc", "CreatedAtUtc") VALUES ('{eventId}', '{Mark}', 1, '{PropertyId}', '{otherPayload.Replace("{", "{{").Replace("}", "}}")}'::jsonb, 'Pending', 0, now(), now())""");
        Factory.Clock.UtcNow = standard;
        using var host = ReminderHost();

        var result = await ScanAsync(host);

        Assert.Equal((0, 0, 1), (result.Enqueued, result.Duplicates, result.Conflicts));
        var stored = Assert.Single(await EventsAsync());
        Assert.Equal(eventId, stored.Id);
        Assert.Contains("other", stored.Payload); // unchanged, and no second id was tried
    }

    // ---- candidates in pages ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_first_page_full_of_events_that_already_exist_does_not_hide_a_valid_booking_on_the_next_page()
    {
        using var rig = await StartAsync();
        var (template, _) = await BookingAsync(rig, false, "rem-page-t"); // 100 bookings (this one and 99 copies) due on day 1
        var (later, _) = await BookingAsync(rig, false, "rem-page-l", startOffset: 4); // one more, due on day 2: it sorts after all of them
        await ExecuteAsync(
            $"""
            INSERT INTO "Reservations"
            SELECT (jsonb_populate_record(NULL::"Reservations", to_jsonb(t) || jsonb_build_object('Id', gen_random_uuid(), 'ConfirmationNumber', 'BHACLONE' || lpad(g::text, 6, '0'), 'GuestAccessTokenHash', md5(random()::text) || md5(random()::text)))).*
            FROM "Reservations" t, generate_series(1, 99) g WHERE t."Id" = '{template}'
            """);
        Assert.Equal(100, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "Reservations" WHERE "CheckIn" = '{CheckIn:yyyy-MM-dd}' """));
        using var host = ReminderHost();

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "10:00"); // day 1 is yesterday and due; day 2's deadline is not yet reached
        var first = await ScanAsync(host);
        Assert.Equal((100, 100, 0), (first.Candidates, first.Enqueued, first.Duplicates));

        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "22:00"); // now the first page is 100 existing events; the new one is alone on page two
        var second = await ScanAsync(host);

        Assert.Equal((101, 1, 100), (second.Candidates, second.Enqueued, second.Duplicates));
        Assert.Equal(101, await EventCountAsync());
        Assert.Contains(later, (await EventsAsync()).Select(queued => ReservationOf(queued.Payload)));

        // And a booking on the SAME day as the last row of a full page: it sorts after every one of them (the highest uuid), so page two reaches it through the same-day branch of the cursor, not only the later-day one.
        var lastOfDay = Guid.Parse("ffffffff-ffff-4fff-bfff-ffffffffffff");
        await ExecuteAsync(
            $"""
            INSERT INTO "Reservations"
            SELECT (jsonb_populate_record(NULL::"Reservations", to_jsonb(t) || jsonb_build_object('Id', '{lastOfDay}'::uuid, 'ConfirmationNumber', 'BHACLONE999999', 'GuestAccessTokenHash', md5(random()::text) || md5(random()::text)))).*
            FROM "Reservations" t WHERE t."Id" = '{template}'
            """);
        var third = await ScanAsync(host);

        Assert.Equal((102, 1, 101), (third.Candidates, third.Enqueued, third.Duplicates));
        Assert.Equal(102, await EventCountAsync());
        Assert.Contains(lastOfDay, (await EventsAsync()).Select(queued => ReservationOf(queued.Payload)));
    }

    // ---- no handler: nothing is sent ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task With_no_handler_the_event_stays_pending_costs_no_attempt_makes_no_delivery_and_never_calls_the_transport()
    {
        using var rig = await StartAsync();
        await BookingAsync(rig, false, "rem-nohandler");
        Factory.Clock.UtcNow = Local(CheckIn, "22:00");
        var transport = new SpyTransport();
        using var host = ReminderHost(
            configure: builder => builder.ConfigureServices(services =>
            {
                services.Remove(services.Single(descriptor => descriptor.ServiceType == typeof(IEmailTransport)));
                services.AddSingleton<IEmailTransport>(transport);
            }),
            extra: [("Email:Outbox:DispatchEnabled", "true"), ("Email:Outbox:Resend:ApiKey", "test-key-not-real"), ("Email:Outbox:Resend:FromAddress", "from@example.test")]);
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        var business = await BusinessStateAsync();

        await using var scope = host.Services.CreateAsyncScope();
        var batch = await scope.ServiceProvider.GetRequiredService<IEmailOutboxDispatcher>().ProcessBatchAsync(CancellationToken.None); // the dispatcher is ON

        Assert.Equal((0, 0), (batch.EventsFannedOut, batch.DeliveriesProcessed));
        var stored = Assert.Single(await EventsAsync());
        Assert.Equal(("Pending", 0), (stored.Status, stored.Attempts));
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Equal(0, transport.Calls);
        Assert.Equal(business, await BusinessStateAsync());
    }

    private sealed class FailAfterInsert
    {
        public volatile bool On;
    }

    private sealed class FlakyOutbox(IEmailOutbox inner, FailAfterInsert failing) : IEmailOutbox
    {
        public async Task<EmailOutboxEnqueueStatus> EnqueueAsync(EmailOutboxEventRequest request, CancellationToken cancellationToken)
        {
            var status = await inner.EnqueueAsync(request, cancellationToken);
            return failing.On ? throw new InvalidOperationException("injected failure after the insert") : status;
        }
    }

    private sealed class SpyTransport : IEmailTransport
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public EmailTransportIdentity? Identity { get; } = new("test-fingerprint", "from@example.test");

        public Task<EmailSendResult> SendAsync(EmailSendRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new EmailSendResult(EmailSendOutcome.Accepted, "accepted"));
        }
    }
}
