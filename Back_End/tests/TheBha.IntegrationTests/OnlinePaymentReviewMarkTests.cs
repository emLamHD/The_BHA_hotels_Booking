using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16I (ADR 0012 D12), phase P2: a Manager's cancel or no-show of an online-paid order durably records, in the same transaction, that a payment decision is owed - and nothing else: no Refund, no folio
/// entry, no gateway call, no payment row touched, no attempt or charge lock. Ordinary orders are never marked. A partial of <see cref="ReservationCheckInTests"/> for its rig, logins and helpers.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private volatile bool _failRecorder;

    private sealed class FailingStaffRecorder(IAdminActivityRecorder inner, ReservationCheckInTests probe) : IAdminActivityRecorder
    {
        public async Task RecordAsync(AdminActivityEntry entry, CancellationToken cancellationToken)
        {
            await inner.RecordAsync(entry, cancellationToken);
            if (probe._failRecorder)
            {
                throw new InvalidOperationException("Injected recorder failure after the marker and the transition were saved, before COMMIT.");
            }
        }
    }

    private void FailRecorderOnDemand(IServiceCollection services)
    {
        var recorder = services.Single(descriptor => descriptor.ServiceType == typeof(IAdminActivityRecorder)).ImplementationType!;
        services.RemoveAll<IAdminActivityRecorder>();
        services.AddScoped<IAdminActivityRecorder>(provider => new FailingStaffRecorder((IAdminActivityRecorder)ActivatorUtilities.CreateInstance(provider, recorder), this));
    }

    private Task<DateTimeOffset?> MarkAsync(Guid id) => ScalarAsync<DateTimeOffset?>($"""SELECT "OnlinePaymentReviewRequiredAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{id}'""");

    private Task<long> MarkedCountAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "Reservations" WHERE "OnlinePaymentReviewRequiredAtUtc" IS NOT NULL""");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Manager_ending_an_online_order_marks_it_at_the_same_instant_writes_no_payment_row_and_a_replay_keeps_the_original_mark(bool noShow)
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var online = await OnlineOrderAsync(null, PaymentOption.Deposit30);
        var (ordinary, _) = await BookAsync(rig, "mark-ordinary");
        Factory.Clock.UtcNow = (noShow ? Local(CheckIn, "22:00") : Local(CheckIn.AddDays(-1), "20:00")).AddTicks(1234567); // sub-microsecond on purpose
        var manager = await Login(rig, Manager);
        var folio = await CountAsync("FolioEntries");
        var payments = await PaymentRowsAsync();
        Assert.Equal(0, await MarkedCountAsync());

        async Task<HttpResponseMessage> EndAsync(Guid id, uint? version = null) => noShow
            ? await NoShowAsync(rig.Staff, id, version ?? await VersionAsync(rig, id, manager), manager)
            : await StaffCancelAsync(rig.Staff, id, version ?? await VersionAsync(rig, id, manager), manager);

        var onlineVersion = await VersionAsync(rig, online, manager);
        var response = await EndAsync(online, onlineVersion);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False((await JsonAsync(response)).GetProperty("replayed").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await EndAsync(ordinary)).StatusCode);

        var cancelledAt = await ScalarAsync<DateTimeOffset>($"""SELECT "CancelledAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{online}'""");
        Assert.Equal(cancelledAt, await MarkAsync(online)); // the same instant, microsecond precision
        Assert.Equal(Factory.Clock.UtcNow.UtcTicks - Factory.Clock.UtcNow.UtcTicks % 10, cancelledAt.UtcTicks);
        Assert.Equal(noShow, await ScalarAsync<bool>($"""SELECT "NoShowAtUtc" IS NOT NULL AS "Value" FROM "Reservations" WHERE "Id" = '{online}'""")); // cancel and no-show stay distinguishable by the columns they already had
        Assert.Equal(noShow, await ScalarAsync<bool>($"""SELECT "CancelledByStaffId" IS NULL AS "Value" FROM "Reservations" WHERE "Id" = '{online}'"""));
        Assert.Null(await MarkAsync(ordinary)); // the control order was ended the same way and is not marked
        Assert.Equal(1, await MarkedCountAsync());
        Assert.Equal(folio, await CountAsync("FolioEntries")); // no refund entry, no folio entry of any kind
        Assert.Equal(payments, await PaymentRowsAsync()); // no attempt, transaction or evidence row was touched: nothing was refunded, nothing was called

        // A retry, days later and with any version, answers replayed with the original mark: nothing is written.
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(3), "09:00");
        manager = await Login(rig, Manager);
        var mark = await MarkAsync(online);
        var xmin = await XminAsync(online);
        var before = await OnlineWrittenAsync();
        foreach (var sent in new[] { onlineVersion, onlineVersion - 1, uint.MaxValue })
        {
            Assert.True((await JsonAsync(await EndAsync(online, sent))).GetProperty("replayed").GetBoolean());
        }

        Assert.Equal((mark, xmin), (await MarkAsync(online), await XminAsync(online)));
        Assert.Equal(before, await OnlineWrittenAsync());
    }

    [Fact]
    public async Task A_refused_Staff_cancel_or_no_show_never_marks_an_online_order_and_writes_nothing()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var online = await OnlineOrderAsync(null, PaymentOption.Full);
        var (desk, manager) = (await Login(rig, Desk), await Login(rig, Manager));
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        manager = await Login(rig, Manager);
        desk = await Login(rig, Desk);
        var version = await VersionAsync(rig, online, manager);
        var before = await OnlineWrittenAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await StaffCancelAsync(rig.Staff, online, version, desk)).StatusCode); // FrontDesk
        Assert.Equal(HttpStatusCode.Forbidden, (await NoShowAsync(rig.Staff, online, version, desk)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffCancelAsync(rig.Staff, online, version, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await StaffCancelAsync(rig.Staff, online, version, manager, property: rig.OtherPropertyId)).StatusCode); // a Manager here has no role there
        Assert.Equal(HttpStatusCode.Forbidden, (await NoShowAsync(rig.Staff, online, version, manager, property: rig.OtherPropertyId)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await StaffCancelAsync(rig.Staff, online, version + 1, manager)).StatusCode); // stale
        Assert.Equal(HttpStatusCode.Conflict, (await NoShowAsync(rig.Staff, online, version, manager)).StatusCode); // before the 22:00 deadline
        Assert.Equal(before, await OnlineWrittenAsync());
        Factory.Clock.UtcNow = Local(CheckIn, "14:00"); // exactly the cutoff: Staff have no override
        manager = await Login(rig, Manager); // a new session writes the Staff account, so the snapshot is taken after it
        before = await OnlineWrittenAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await StaffCancelAsync(rig.Staff, online, version, manager)).StatusCode);
        Assert.Equal(before, await OnlineWrittenAsync());
        Assert.Equal(0, await MarkedCountAsync());

        // A guest who has checked in is never cancelled or marked.
        Factory.Clock.UtcNow = Local(CheckIn, "14:30");
        desk = await Login(rig, Desk);
        manager = await Login(rig, Manager);
        Assert.Equal(HttpStatusCode.OK, (await CheckInAsync(rig, online, await VersionAsync(rig, online, desk), desk)).StatusCode);
        Factory.Clock.UtcNow = Local(CheckIn, "22:30");
        manager = await Login(rig, Manager);
        var state = await OnlineWrittenAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await StaffCancelAsync(rig.Staff, online, await VersionAsync(rig, online, manager), manager)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await NoShowAsync(rig.Staff, online, await VersionAsync(rig, online, manager), manager)).StatusCode);
        Assert.Equal(state, await OnlineWrittenAsync());
        Assert.Equal(0, await MarkedCountAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_after_the_marker_and_the_transition_were_saved_rolls_both_back_together(bool noShow)
    {
        using var rig = await StartAsync(cancellationPilot: true, services: FailRecorderOnDemand);
        var online = await OnlineOrderAsync(null, PaymentOption.Full);
        Factory.Clock.UtcNow = noShow ? Local(CheckIn, "22:00") : Local(CheckIn.AddDays(-1), "20:00");
        var manager = await Login(rig, Manager);
        var version = await VersionAsync(rig, online, manager);
        var before = await OnlineWrittenAsync();
        _hints.Clear();

        Task<HttpResponseMessage> EndAsync() => noShow ? NoShowAsync(rig.Staff, online, version, manager) : StaffCancelAsync(rig.Staff, online, version, manager);

        _failRecorder = true;
        try
        {
            try
            {
                Assert.Equal(HttpStatusCode.InternalServerError, (await EndAsync()).StatusCode);
            }
            catch (InvalidOperationException)
            {
                // the host rethrows an unhandled exception to the caller; either way the request failed
            }
        }
        finally
        {
            _failRecorder = false;
        }

        Assert.Equal(before, await OnlineWrittenAsync()); // not the mark, not the status, not an assignment, not an activity row: one transaction
        Assert.Equal("Confirmed", await StatusAsync(online));
        Assert.Null(await MarkAsync(online));
        Assert.Empty(_hints);

        // The same request succeeds once the recorder works: the failure, and nothing else, was what kept it out.
        Assert.Equal(HttpStatusCode.OK, (await EndAsync()).StatusCode);
        Assert.Equal(await ScalarAsync<DateTimeOffset>($"""SELECT "CancelledAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{online}'"""), await MarkAsync(online));
    }

    [Fact]
    public async Task Staff_cancel_and_no_show_of_an_online_order_never_wait_for_the_attempt_or_the_charge_lock()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var cancelled = await OnlineOrderAsync(null, PaymentOption.Full, offset: 3, txn: "txn_lock_cancel");
        var absent = await OnlineOrderAsync(null, PaymentOption.Deposit30, offset: 5, txn: "txn_lock_noshow");
        var keys = new List<long>();
        foreach (var (reservation, txn) in new[] { (cancelled, "txn_lock_cancel"), (absent, "txn_lock_noshow") })
        {
            keys.Add(BookingAdvisoryLockKeys.ForPaymentAttempt(await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PaymentAttempts" WHERE "ReservationId" = '{reservation}'""")));
            keys.Add(BookingAdvisoryLockKeys.ForPaymentTransaction(OnlineProvider, txn));
        }

        var blockers = new List<System.Data.Common.DbConnection>();
        try
        {
            foreach (var key in keys)
            {
                blockers.Add(await HoldAdvisoryAsync(key)); // the attempt and the charge of both orders are held by someone else
            }

            Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
            var manager = await Login(rig, Manager);
            Assert.Equal(HttpStatusCode.OK, (await StaffCancelAsync(rig.Staff, cancelled, await VersionAsync(rig, cancelled, manager), manager).WaitAsync(Limit)).StatusCode);
            Factory.Clock.UtcNow = Local(CheckIn.AddDays(2), "22:00");
            manager = await Login(rig, Manager);
            Assert.Equal(HttpStatusCode.OK, (await NoShowAsync(rig.Staff, absent, await VersionAsync(rig, absent, manager), manager).WaitAsync(Limit)).StatusCode);
            foreach (var key in keys)
            {
                Assert.Equal(0, await AdvisoryAsync(key, granted: false)); // nobody ever queued for them
            }
        }
        finally
        {
            for (var i = 0; i < blockers.Count; i++)
            {
                await ReleaseAsync((Npgsql.NpgsqlConnection)blockers[i], keys[i]);
            }
        }

        Assert.Equal(2, await MarkedCountAsync());
    }

    [Fact]
    public async Task Two_Managers_cancelling_an_online_order_at_once_write_one_mark_and_the_second_is_a_replay()
    {
        using var rig = await StartAsync(cancellationPilot: true);
        var online = await OnlineOrderAsync(null, PaymentOption.Full);
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(-1), "20:00");
        var first = await Login(rig, Manager);
        var second = await Login(rig, Manager);
        var version = await VersionAsync(rig, online, first);

        var responses = await Task.WhenAll(StaffCancelAsync(rig.Staff, online, version, first), StaffCancelAsync(rig.Staff, online, version, second));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        var replays = await Task.WhenAll(responses.Select(async response => (await JsonAsync(response)).GetProperty("replayed").GetBoolean()));
        Assert.Single(replays, replayed => !replayed);
        Assert.Equal(await ScalarAsync<DateTimeOffset>($"""SELECT "CancelledAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{online}'"""), await MarkAsync(online));
        Assert.Equal(1, await MarkedCountAsync());
    }

    [Theory]
    [InlineData(true)] // the no-show takes the reservation lock first
    [InlineData(false)] // the check-in takes it first
    public async Task A_no_show_and_a_check_in_racing_for_an_online_order_leave_one_winner_and_a_mark_only_if_the_no_show_won(bool noShowFirst)
    {
        using var rig = await StartAsync();
        var online = await OnlineOrderAsync(null, PaymentOption.Full);
        await AssignEveryUnitAsync(rig, online, 1);
        Factory.Clock.UtcNow = Local(CheckIn, "22:30"); // one clock: both the check-in window and the no-show deadline are open
        var (manager, desk) = (await Login(rig, Manager), await Login(rig, Desk));
        var version = await VersionAsync(rig, online, desk);
        var key = BookingAdvisoryLockKeys.ForReservationTransition(online);

        await using var blocker = await HoldAdvisoryAsync(key);
        Task<HttpResponseMessage> NoShowTask() => NoShowAsync(rig.Staff, online, version, manager);
        Task<HttpResponseMessage> CheckInTask() => CheckInAsync(rig, online, version, desk);
        var first = noShowFirst ? NoShowTask() : CheckInTask();
        await WaitForWaitersAsync(key, 1);
        var second = noShowFirst ? CheckInTask() : NoShowTask();
        await WaitForWaitersAsync(key, 2);
        await ReleaseAsync(blocker, key);
        var responses = await Task.WhenAll(first, second);
        var (noShow, checkIn) = noShowFirst ? (responses[0], responses[1]) : (responses[1], responses[0]);

        if (noShowFirst)
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Conflict), (noShow.StatusCode, checkIn.StatusCode));
            Assert.Equal(await ScalarAsync<DateTimeOffset>($"""SELECT "CancelledAtUtc" AS "Value" FROM "Reservations" WHERE "Id" = '{online}'"""), await MarkAsync(online));
            Assert.Equal((1, 1, 0), (await MarkedCountAsync(), await NoShowCountAsync(), await CheckedInCountAsync()));
        }
        else
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Conflict), (checkIn.StatusCode, noShow.StatusCode));
            Assert.Null(await MarkAsync(online)); // a guest who arrived is not owed anything
            Assert.Equal((0, 0, 1), (await MarkedCountAsync(), await NoShowCountAsync(), await CheckedInCountAsync()));
        }
    }
}
