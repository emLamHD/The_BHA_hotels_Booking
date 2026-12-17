using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-RECON-SCHEDULER-EXCLUSIVITY, two real hosts of the API composition on one PostgreSQL 18 database and a fake provider: D is the duel (who gets the right, and that the other one runs nothing), H the handoff after a stop, L the loss of the session
/// (<c>pg_terminate_backend</c>) and the window of overlap that the design does not close, F a failed ask and O off by default. A barrier holds one lookup (the third candidate) of whichever worker is running, so "at once" is a fact and not a hope.
/// </summary>
public sealed partial class PaymentReconciliationWorkerHostTests
{
    private static readonly PaymentReconciliationSchedulerSettings FastProbe = new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));

    private static readonly string SchedulerKey = BookingAdvisoryLockKeys.ForPaymentReconciliationScheduler().ToString(System.Globalization.CultureInfo.InvariantCulture);

    private Task<long> SchedulerLocksAsync() =>
        ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND granted AND ((classid::bigint << 32) | objid::bigint) = {SchedulerKey}""");

    private Task<long> HolderPidAsync() =>
        ScalarAsync<long>($"""SELECT coalesce(min(pid), 0)::bigint AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND granted AND ((classid::bigint << 32) | objid::bigint) = {SchedulerKey}""");

    /// <summary>The scheduler sessions, read until the count is the <paramref name="expected"/> one or three seconds have passed: PostgreSQL removes a closed backend a moment after the socket closes.</summary>
    private async Task<long> SchedulerSessionsAsync(long expected)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var count = await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND application_name = '{PaymentReconciliationSchedulerLease.ApplicationName}'""");
            if (count == expected || clock.Elapsed > TimeSpan.FromSeconds(3))
            {
                return count;
            }

            await Task.Delay(25);
        }
    }

    private Task<bool> TerminateSchedulerBackendAsync() =>
        ScalarAsync<bool>($"""SELECT bool_and(pg_terminate_backend(pid)) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND application_name = '{PaymentReconciliationSchedulerLease.ApplicationName}'""");

    /// <summary>Two workers over the same three attempts (Cancelled, Expired, Expired). The lookup of the third one waits at a barrier in whichever worker asks it first; stopping or losing the right cancels that lookup, which then needs its own exit gate opened before it leaves.</summary>
    private sealed class Duel
    {
        private int _inFlight;
        private int _most;

        public required List<PaymentAttemptView> Attempts { get; init; }

        public FakeReferenceLookupGateway[] Gateways { get; } = new FakeReferenceLookupGateway[2];

        public WorkerTicks[] Ticks { get; } = [new(), new()];

        public Reads[] Reads { get; } = [new(), new()];

        public Logs[] Logs { get; } = [new(), new()];

        public WebApplicationFactory<Program>?[] Hosts { get; } = new WebApplicationFactory<Program>?[2];

        public TaskCompletionSource[] Entered { get; } = [Fresh(), Fresh()];

        public TaskCompletionSource[] Cancelled { get; } = [Fresh(), Fresh()];

        public TaskCompletionSource[] ExitGate { get; } = [Open(), Open()];

        public TaskCompletionSource Gate { get; } = Fresh();

        /// <summary>The most lookups of the third candidate that were inside the provider at one moment, in both workers together.</summary>
        public int Most => Volatile.Read(ref _most);

        public int Holder => Entered[0].Task.IsCompleted ? 0 : 1;

        public static TaskCompletionSource Fresh() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static TaskCompletionSource Open()
        {
            var open = Fresh();
            open.SetResult();
            return open;
        }

        public async Task BarrierAsync(int worker, string reference, CancellationToken token)
        {
            if (reference != Attempts[2].ProviderReference)
            {
                return;
            }

            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, now, seen) != seen)
            {
            }

            Entered[worker].TrySetResult();
            try
            {
                await Gate.Task.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                Cancelled[worker].TrySetResult();
                await ExitGate[worker].Task; // the scope takes as long as the test says to leave
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    /// <summary>Both hosts started at the same moment from two threads, and both of their workers waiting (the one that got the right in its holding wait, the other in its retry wait).</summary>
    private async Task<Duel> StartDuelAsync(bool slowExit = false)
    {
        var attempts = await AttemptsAsync("Cancelled", "Expired", "Expired");
        var duel = new Duel { Attempts = attempts };
        for (var i = 0; i < 2; i++)
        {
            var worker = i;
            duel.Gateways[i] = Gateway(attempts, 0, 1, 2);
            duel.Gateways[i].BeforeAnswer = (reference, token) => duel.BarrierAsync(worker, reference, token);
            duel.Hosts[i] = ReconHost(duel.Gateways[i], duel.Ticks[i], logs: duel.Logs[i], reads: duel.Reads[i], scheduler: FastProbe);
            if (slowExit)
            {
                duel.ExitGate[i] = Duel.Fresh();
            }
        }

        await Task.WhenAll(Task.Run(() => duel.Hosts[0]!.Services), Task.Run(() => duel.Hosts[1]!.Services));
        await duel.Ticks[0].ArriveAsync();
        await duel.Ticks[1].ArriveAsync();
        return duel;
    }

    private async Task StopAsync(Duel duel)
    {
        duel.Gate.TrySetResult();
        foreach (var gate in duel.ExitGate)
        {
            gate.TrySetResult();
        }

        foreach (var host in duel.Hosts.Where(host => host is not null))
        {
            await Stop(host!);
        }
    }

    /// <summary>Releases both workers' first wait and returns which one got the right (its lookup is at the barrier) and which did not.</summary>
    private static async Task<(int Holder, int Loser)> RaceAsync(Duel duel)
    {
        duel.Ticks[0].Release();
        duel.Ticks[1].Release();
        await Task.WhenAny(duel.Entered[0].Task, duel.Entered[1].Task).WaitAsync(FailSafe);
        var holder = duel.Holder;
        await duel.Ticks[1 - holder].ArriveAsync(); // the one that was refused is waiting for its next try
        return (holder, 1 - holder);
    }

    // ---------- D: the duel ----------

    [Fact]
    public async Task Two_hosts_started_together_one_holds_the_right_and_runs_every_cycle_the_other_runs_none_and_the_right_survives_the_wait_between_two_cycles()
    {
        var duel = await StartDuelAsync();
        try
        {
            var before = await SnapshotAsync();
            var (holder, loser) = await RaceAsync(duel);
            for (var i = 0; i < 3; i++)
            {
                await duel.Ticks[loser].PassAsync(); // the refused worker tries again, three times, while the other is inside a lookup
            }

            Assert.Equal((1, 0, 1L, 1L), (duel.Most, duel.Gateways[loser].Calls.Length, await SchedulerLocksAsync(), await SchedulerSessionsAsync(1))); // one lookup at a time, one session, one lock
            Assert.Equal(3, duel.Gateways[holder].Calls.Length);
            Assert.All(duel.Gateways[holder].Probes, probe => Assert.Equal((1L, 0L), probe)); // from outside, during every lookup: only the scheduler's own lock, no money-path lock and no open transaction
            var pid = await HolderPidAsync();
            Assert.NotEqual(0L, pid);

            duel.Gate.SetResult();
            await duel.Ticks[holder].ArriveAsync(); // the cycle is over and the holder waits for the next one: the right is kept through this wait
            for (var i = 0; i < 3; i++)
            {
                await duel.Ticks[loser].PassAsync();
            }

            Assert.Equal((pid, 0), (await HolderPidAsync(), duel.Gateways[loser].Calls.Length)); // the same session, not asked again, and the other still has nothing
            await duel.Ticks[holder].PassAsync(); // the second cycle of the same holder
            Assert.Equal((pid, 0, 1), (await HolderPidAsync(), duel.Gateways[loser].Calls.Length, duel.Most));
            Assert.Equal([Minute, Minute, Minute], duel.Ticks[holder].Delays);
            Assert.All(duel.Ticks[loser].Delays, delay => Assert.Equal(Minute, delay));
            Assert.Empty(duel.Logs[loser].Worker.Where(entry => entry.Level >= LogLevel.Warning)); // a refusal is no fault and no outage
            Assert.NotEqual(before, await SnapshotAsync());
            Assert.Equal(3, await CountAsync("PaymentTransactions"));
            await AssertBookingsAsync(2);

            await Stop(duel.Hosts[loser]!);
            Assert.Equal(pid, await HolderPidAsync()); // stopping the one that never held changes nothing for the one that does
            await AssertQuietAsync(schedulerSessions: 1);
            await Stop(duel.Hosts[holder]!);
            Assert.Equal((0L, 0L), (await SchedulerSessionsAsync(0), await SchedulerLocksAsync()));
            await AssertQuietAsync();
        }
        finally
        {
            await StopAsync(duel);
        }
    }

    // ---------- H: the handoff ----------

    [Fact]
    public async Task A_stop_hands_the_right_over_only_after_the_old_cycle_has_left_and_the_new_holder_starts_empty_and_replays_without_writing_anything_twice()
    {
        var duel = await StartDuelAsync(slowExit: true);
        try
        {
            var (holder, loser) = await RaceAsync(duel);
            var attempts = duel.Attempts;
            var kept = await RowsAsync([Txn(0), Txn(1)], attempts.Take(2)); // candidates one and two are committed, candidate three is being asked
            var observed = (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)));
            var asked = duel.Gateways[holder].Calls;

            var stopping = Stop(duel.Hosts[holder]!).AsTask();
            await duel.Cancelled[holder].Task.WaitAsync(FailSafe); // the old lookup was told to stop and its scope has not left
            for (var i = 0; i < 3; i++)
            {
                await duel.Ticks[loser].PassAsync();
            }

            Assert.False(stopping.IsCompleted);
            Assert.Equal((0, 1L), (duel.Gateways[loser].Calls.Length, await SchedulerLocksAsync())); // the old session is still open and the new worker could not take the right

            duel.ExitGate[holder].SetResult(); // the scope leaves
            await stopping.WaitAsync(FailSafe);
            Assert.Equal((0L, 0L), (await SchedulerSessionsAsync(0), await SchedulerLocksAsync())); // the old session is closed and its lock is gone
            await AssertQuietAsync(); // no scope, no transaction, no lock of the old worker
            Assert.Equal(asked, duel.Gateways[holder].Calls);

            Factory.Clock.UtcNow = At.AddHours(1);
            duel.Gate.SetResult();
            await duel.Ticks[loser].PassAsync(); // its next try gets the right; the first wait is spent holding it
            Assert.Equal(1L, await SchedulerLocksAsync());
            await duel.Ticks[loser].PassAsync(); // its first cycle, from empty state

            Assert.Equal([(At.AddHours(1), (PaymentReconciliationCandidateKey?)null, 50)], duel.Reads[loser].Seen); // from the beginning, with a fresh AsOfUtc
            Assert.Equal([attempts[0].ProviderReference, attempts[2].ProviderReference], duel.Gateways[loser].Calls); // the settled second candidate is not asked again
            Assert.Equal(3, await CountAsync("PaymentTransactions"));
            Assert.Equal(3, await CountAsync("PaymentChargeEvidence"));
            Assert.Equal("Confirmed", await AttemptStatusAsync(attempts[2]));
            await AssertBookingsAsync(2);
            Assert.Equal(kept, await RowsAsync([Txn(0), Txn(1)], attempts.Take(2)));
            Assert.Equal(observed, (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1))));
            await AssertQuietAsync(schedulerSessions: 1);
        }
        finally
        {
            await StopAsync(duel);
        }
    }

    // ---------- L: the loss of the session ----------

    [Fact]
    public async Task A_terminated_session_is_found_the_cycle_is_cancelled_and_awaited_nothing_new_starts_with_the_old_right_and_the_overlap_that_can_be_seen_is_the_old_lookup_alone()
    {
        var duel = await StartDuelAsync(slowExit: true);
        try
        {
            var (holder, loser) = await RaceAsync(duel);
            var asked = duel.Gateways[holder].Calls;

            Assert.True(await TerminateSchedulerBackendAsync()); // the session is killed from outside; PostgreSQL lets go of the lock at once
            await duel.Cancelled[holder].Task.WaitAsync(FailSafe); // the monitor found it, within its interval, and the cycle was told through its token
            Assert.Equal(1, duel.Ticks[holder].Delays.Length); // the old worker asks for nothing and starts nothing while its cycle has not left
            Assert.Equal(asked, duel.Gateways[holder].Calls);

            await duel.Ticks[loser].PassAsync(); // the other worker's next try gets the right now free
            duel.Gate.SetResult();
            await duel.Ticks[loser].PassAsync(); // and runs a cycle, while the old lookup is still leaving
            Assert.Equal(2, duel.Most); // the window the design does not close: only the lookup that was already inside, never a new cycle of the old worker
            Assert.Equal(1L, await SchedulerLocksAsync());

            duel.ExitGate[holder].SetResult();
            await duel.Ticks[holder].ArriveAsync(); // the cycle has left and its result is not applied: the old worker waits a minute before it asks again
            Assert.Equal(asked, duel.Gateways[holder].Calls);
            await duel.Ticks[holder].PassAsync(); // it asks again as a new holder, and the right is held: no cycle
            Assert.Equal(asked, duel.Gateways[holder].Calls);
            Assert.Equal(1L, await SchedulerSessionsAsync(1));

            var warnings = duel.Logs[holder].Worker.Where(entry => entry.Level >= LogLevel.Warning).ToArray();
            var lost = Assert.Single(warnings);
            Assert.Contains("right was lost", lost.Message);
            Assert.DoesNotContain("fault", lost.Message, StringComparison.OrdinalIgnoreCase); // a loss is no scan fault and no outage
            Assert.Equal([Minute, Minute, Minute], duel.Ticks[holder].Delays);
            Assert.Equal(3, await CountAsync("PaymentTransactions"));
            await AssertBookingsAsync(2);
        }
        finally
        {
            await StopAsync(duel);
        }

        Assert.Equal((0L, 0L), (await SchedulerSessionsAsync(0), await SchedulerLocksAsync()));
        await AssertQuietAsync();
    }

    // ---------- F and O ----------

    [Fact]
    public async Task A_failed_ask_runs_no_cycle_writes_nothing_and_names_only_the_type()
    {
        var attempts = await AttemptsAsync("Expired");
        var gateway = Gateway(attempts, 0);
        var ticks = new WorkerTicks();
        var logs = new Logs();
        var before = await SnapshotAsync();
        var host = ReconHost(gateway, ticks, logs: logs, scheduler: FastProbe, settings: [("ConnectionStrings:TheBhaDatabase", new NpgsqlConnectionStringBuilder(Factory.ConnectionString) { Database = "no_such_database_for_the_scheduler" }.ConnectionString)]);
        _ = host.Services;
        await ticks.ArriveAsync();
        await ticks.PassAsync();

        var warnings = logs.Worker.Where(entry => entry.Level >= LogLevel.Warning).ToArray();
        Assert.Equal(2, warnings.Length); // one for each try
        Assert.All(warnings, entry => Assert.Contains(nameof(PostgresException), entry.Message));
        Assert.All(logs.Worker, entry => Assert.DoesNotContain("no_such_database", entry.Message));
        Assert.All(logs.Worker, entry => Assert.Null(entry.Exception));
        Assert.Equal([Minute, Minute], ticks.Delays);
        Assert.Empty(gateway.Calls);
        Assert.Equal(0L, await SchedulerSessionsAsync(0));
        await Stop(host);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task The_default_host_has_no_scheduler_lease_and_holds_no_session()
    {
        var attempts = await AttemptsAsync("Expired");
        using var host = ReconHost(Gateway(attempts, 0), registrations: 0);
        _ = host.Services;

        Assert.Null(host.Services.GetService<IPaymentReconciliationSchedulerLease>());
        Assert.Null(host.Services.GetService<PaymentReconciliationSchedulerSettings>());
        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<PaymentReconciliationWorker>());
        await Task.Delay(300);
        Assert.Equal((0L, 0L), (await SchedulerSessionsAsync(0), await SchedulerLocksAsync()));
    }
}
