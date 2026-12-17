using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-RECON-RETRY-FAULT-DEFERRAL (a partial of the page runner's class: its fixtures, the manual clocks, the scopes and the rigs of the phases). D is the state step alone; F the faults the retry phase can meet (the scope, the lookup, the release) and what the result names;
/// C the cycle (the item is put off by ten minutes, the later item runs, the due moment, the cancellation and the hard deadline, the scan skipped for budget, the scan that runs); G the money path on PostgreSQL: a failure after a commit, then the replay of the put-off item in new scopes.
/// A fake clock and hooks, never a sleep; synthetic data, no provider, credential or network.
/// </summary>
public sealed partial class PaymentReconciliationPageRunnerTests
{
    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    // ---------- fixtures of the deferral ----------

    /// <summary>Fails the scope of the given number where the test says: when it is made, or when the lookup is taken from it. Everything else is the real provider's.</summary>
    private sealed class FaultingScopes(IServiceScopeFactory inner, string stage, int number) : IServiceScopeFactory
    {
        private int _made;

        public IServiceScope CreateScope()
        {
            var at = ++_made;
            if (stage == "create" && at == number)
            {
                throw new InvalidOperationException("synthetic scope failure");
            }

            var scope = inner.CreateScope();
            return stage == "resolve" && at == number ? new RefusingScope(scope) : scope;
        }

        private sealed class RefusingScope(IServiceScope scope) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider { get; } = new Refusing(scope.ServiceProvider);

            public void Dispose() => scope.Dispose();

            public ValueTask DisposeAsync() => scope is IAsyncDisposable disposable ? disposable.DisposeAsync() : ValueTask.CompletedTask;
        }

        private sealed class Refusing(IServiceProvider inner) : IServiceProvider
        {
            public object? GetService(Type serviceType) =>
                serviceType == typeof(PaymentReconciliationLookup) ? throw new InvalidOperationException("synthetic resolve failure") : inner.GetService(serviceType);
        }
    }

    /// <summary>A clock whose monotonic time moves only by hand and whose timers never fire; a hook runs once, right AFTER the next read of the wall clock (so a test can move time between two steps of the cycle).</summary>
    private sealed class JumpClock : TimeProvider
    {
        private long _ticks;

        public DateTimeOffset Wall { get; set; }

        public Action? AfterNextUtcNow { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override DateTimeOffset GetUtcNow()
        {
            var now = Wall;
            var hook = AfterNextUtcNow;
            AfterNextUtcNow = null;
            hook?.Invoke();
            return now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Idle();

        public void Advance(TimeSpan by)
        {
            _ticks += by.Ticks;
            Wall += by;
        }

        private sealed class Idle : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static PaymentReconciliationCycle CycleOver(IServiceScopeFactory factory, TimeProvider clock, PaymentReconciliationScanCycleOptions? options = null) =>
        new(new PaymentReconciliationRetryFirstPhase(factory, clock), new PaymentReconciliationScanCycle(factory, clock, options), clock);

    /// <summary>The second scope of the cycle fails where the stage says: "create" and "resolve" through a factory, "lookup" in the read again of the attempt, "release" when the scope is released (after the lookup answered).</summary>
    private static IServiceScopeFactory Arm(RetryRig rig, string stage, int number = 2)
    {
        var inner = rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>();
        switch (stage)
        {
            case "lookup":
                rig.Spy.FailFindNumber = number;
                break;
            case "release":
                rig.Scopes.WhileReleasing = made => made == number ? throw new InvalidOperationException("synthetic release failure") : Task.CompletedTask;
                break;
        }

        return stage is "create" or "resolve" ? new FaultingScopes(inner, stage, number) : inner;
    }

    /// <summary>A state whose scan has nothing left to read (the cursor is past the last candidate), so only the retry phase has anything to do.</summary>
    private static PaymentReconciliationCycleState Parked(RetryRig rig, params PaymentReconciliationRetryItem[] items) =>
        new(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[^1].Key), items, []);

    private static PaymentReconciliationRetryItem Due(RetryRig rig, int index, TimeSpan fromNow, int done = 0, PaymentReconciliationRetryGroup group = Unavailable) =>
        Item(rig.Candidates[index], group, rig.Clock.Wall!.Value + fromNow, done);

    // ---------- D: the state step ----------

    [Fact]
    public void Defer_puts_off_only_the_slot_that_is_still_exactly_the_faulted_item_to_the_later_of_its_own_due_time_and_the_new_one()
    {
        var c = RetryCandidates(4);
        var items = new[] { Item(c[0], Unavailable, At, 1), Item(c[1], PaymentReconciliationRetryGroup.Failed, At.AddMinutes(30), 0), Item(c[2], Unavailable, At, 0) };
        var state = new PaymentReconciliationCycleState(new PaymentReconciliationScanContinuation(At, c[0].Key), items, [c[3]]);
        var notBefore = At.AddMinutes(10);

        var deferred = state.Defer(items[0], notBefore);

        Assert.Equal([items[0] with { DueAtUtc = notBefore }, items[1], items[2]], deferred.Retries); // same place, candidate, group and counter: only the due time
        Assert.Equal(state.Continuation, deferred.Continuation); // the cursor as it was
        Assert.Equal(state.Exhausted, deferred.Exhausted);
        Assert.Equal(4, deferred.Slots); // no slot added, no exhausted mark made
        Assert.Equal(items, state.Retries); // the state it was called on is as it was
        Assert.Same(state, state.Defer(items[1], notBefore)); // already later than that: nothing is brought forward
        Assert.Same(state, state.Defer(items[0] with { RetriesDone = 2 }, notBefore)); // the slot is no longer that item (the scan or another cycle changed it)
        Assert.Same(state, state.Defer(Item(c[3], Unavailable, At), notBefore)); // only an exhausted mark: not an active slot
        Assert.Same(state, state.Defer(Item(RetryCandidates(5)[4], Unavailable, At), notBefore)); // a stranger
    }

    [Fact]
    public void A_put_off_slot_is_pruned_when_the_window_of_its_attempt_ends_and_not_one_tick_before()
    {
        var item = Item(RetryCandidates(1)[0], Unavailable, At);
        var end = item.Candidate.ExpiresAtUtc + PaymentChargeTriageRules.Window; // 168 h after the expiry
        var state = new PaymentReconciliationCycleState(null, [item], []).Defer(item, end.AddDays(1)); // put off far beyond the window: the deferral does not extend it

        Assert.Equal(168, PaymentChargeTriageRules.Window.TotalHours);
        Assert.Single(state.Prune(end - TimeSpan.FromTicks(1)).Retries);
        Assert.Empty(state.Prune(end).Retries);
    }

    // ---------- F and C: the faults and the cycle ----------

    [Theory]
    [InlineData("create", 0)]
    [InlineData("resolve", 0)]
    [InlineData("lookup", 0)]
    [InlineData("release", 1)]
    public async Task A_fault_on_the_second_item_names_it_keeps_the_first_update_and_the_third_item_and_the_cycle_puts_only_the_second_off_ten_minutes(string stage, int asked)
    {
        using var rig = CycleRig(3);
        AllUnavailable(rig);
        var now = rig.Clock.Wall!.Value;
        var items = new[] { Due(rig, 0, TimeSpan.FromMinutes(-3)), Due(rig, 1, TimeSpan.FromMinutes(-2)), Due(rig, 2, TimeSpan.FromMinutes(-1)) };
        var input = Parked(rig, items);

        var result = await CycleOver(Arm(rig, stage), rig.Clock).RunAsync(input, CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Faulted, result.Retry.End);
        Assert.IsType<InvalidOperationException>(result.Retry.Failure);
        Assert.Equal(items[1], result.Retry.FaultedItem); // the item as it was handed in
        Assert.Equal([items[0].AttemptId], result.Retry.Updates.Select(update => update.Item.AttemptId)); // the first answer is kept, the faulted one is not an update
        Assert.Equal(rig.Candidates.Take(1 + asked).Select(candidate => candidate.ProviderReference), rig.Gateway.Calls); // "release": the lookup of the second item had answered, its answer is lost; the third was never asked
        Assert.Equal([Item(rig.Candidates[0], Unavailable, now + TimeSpan.FromMinutes(2), 1), items[1] with { DueAtUtc = now + TenMinutes }, items[2]], result.State.Retries);
        Assert.Equal((3, 0), (result.State.Slots, result.State.Exhausted.Count)); // the same three slots, no exhausted mark
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, result.Scan!.End); // the scan ran: nothing of its own was changed by the fault
        Assert.False(result.OutageOpened);
        Assert.Equal(items, input.Retries); // the state handed in is as it was
    }

    [Fact]
    public async Task A_faulted_item_is_not_an_answer_for_the_outage_breaker_four_unavailable_answers_and_a_fault_do_not_open_it()
    {
        using var rig = CycleRig(5);
        AllUnavailable(rig);
        var items = Enumerable.Range(0, 5).Select(i => Due(rig, i, TimeSpan.FromSeconds(i - 10))).ToArray();

        var result = await CycleOver(Arm(rig, "release", 5), rig.Clock).RunAsync(Parked(rig, items), CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Faulted, result.Retry.End);
        Assert.Equal(4, result.Retry.Updates.Count);
        Assert.Equal(5, rig.Gateway.Calls.Length); // the fifth was asked and answered Unavailable, but its scope failed: it is not counted
        Assert.False(result.OutageOpened);
        Assert.Null(result.ScanSkipped);
    }

    [Fact]
    public async Task Failed_and_Unavailable_answers_keep_the_policy_of_the_tables_and_are_not_put_off_ten_minutes()
    {
        using var rig = CycleRig(2);
        Answer(rig.Gateway, reference => reference == "ref_0" ? new InvalidOperationException("synthetic gateway failure") : new PaymentGatewayUnavailableException());
        var now = rig.Clock.Wall!.Value;

        var result = await CycleOver(rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>(), rig.Clock).RunAsync(Parked(rig, Due(rig, 0, TimeSpan.Zero), Due(rig, 1, TimeSpan.Zero)), CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Completed, result.Retry.End);
        Assert.Null(result.Retry.FaultedItem);
        Assert.Equal([Item(rig.Candidates[0], PaymentReconciliationRetryGroup.Failed, now + TimeSpan.FromMinutes(2), 1), Item(rig.Candidates[1], Unavailable, now + TimeSpan.FromMinutes(2), 1)], result.State.Retries);
    }

    [Fact]
    public async Task The_next_cycles_run_the_item_behind_before_the_due_moment_and_the_faulted_item_exactly_at_it_and_a_second_fault_puts_it_off_again()
    {
        using var rig = CycleRig(3);
        AllUnavailable(rig);
        var now = rig.Clock.Wall!.Value;
        var items = new[] { Due(rig, 0, TimeSpan.FromMinutes(-3)), Due(rig, 1, TimeSpan.FromMinutes(-2)), Due(rig, 2, TimeSpan.FromMinutes(-1)) };
        var first = await CycleOver(Arm(rig, "release"), rig.Clock).RunAsync(Parked(rig, items), CancellationToken.None);
        rig.Scopes.WhileReleasing = null;
        var kept = first.State.Retries;
        var before = rig.Gateway.Calls.Length;

        async Task<string[]> RunAt(TimeSpan later)
        {
            rig.Clock.Wall = now + later;
            await new PaymentReconciliationRetryFirstPhase(rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>(), rig.Clock).RunAsync(kept, SoftLeft, HardLeft, CancellationToken.None);
            var asked = rig.Gateway.Calls.Skip(before).ToArray();
            before = rig.Gateway.Calls.Length;
            return asked;
        }

        Assert.Equal(["ref_2"], await RunAt(TimeSpan.FromMinutes(1))); // the faulted item is not due and the one behind it is
        Assert.DoesNotContain("ref_1", await RunAt(TenMinutes - TimeSpan.FromSeconds(1)));
        Assert.Contains("ref_1", await RunAt(TenMinutes)); // exactly at the due moment

        rig.Clock.Wall = now + TenMinutes;
        rig.Spy.FailFindNumber = rig.Spy.Finds + 1; // the next read again fails: it is the faulted item's, the only one due
        var again = await CycleOver(rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>(), rig.Clock).RunAsync(Parked(rig, kept[1]), CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Faulted, again.Retry.End);
        Assert.Equal([kept[1] with { DueAtUtc = now + TenMinutes + TenMinutes }], again.State.Retries); // put off again by the same rule: same counter, group and slot
    }

    [Fact]
    public async Task A_cancellation_of_the_caller_wins_over_the_fault_and_the_caller_keeps_the_state_it_handed_in()
    {
        using var rig = CycleRig(2);
        AllUnavailable(rig);
        using var caller = new CancellationTokenSource();
        rig.Scopes.WhileReleasing = made =>
        {
            if (made == 2)
            {
                caller.Cancel();
                throw new InvalidOperationException("synthetic release failure");
            }

            return Task.CompletedTask;
        };
        var items = new[] { Due(rig, 0, TimeSpan.FromMinutes(-2)), Due(rig, 1, TimeSpan.FromMinutes(-1)) };
        var input = Parked(rig, items);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CycleOver(rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>(), rig.Clock).RunAsync(input, caller.Token));

        Assert.Equal(items, input.Retries);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("silent")] // its timers never fire: the deadline can be told only by reading the monotonic clock
    public async Task A_failure_that_comes_once_the_hard_deadline_is_reached_is_a_budget_stop_and_not_a_fault_so_nothing_is_put_off(string clockKind)
    {
        using var rig = CycleRig(3);
        AllUnavailable(rig);
        var silent = new SilentClock { Wall = rig.Clock.Wall!.Value };
        TimeProvider clock = clockKind == "silent" ? silent : rig.Clock;
        rig.Scopes.WhileReleasing = made =>
        {
            if (made == 2)
            {
                if (clockKind == "silent")
                {
                    silent.Advance(TimeSpan.FromSeconds(25)); // past the 24 s of the phase
                }
                else
                {
                    rig.Clock.Advance(TimeSpan.FromSeconds(25));
                }

                throw new InvalidOperationException("synthetic release failure");
            }

            return Task.CompletedTask;
        };
        var now = rig.Clock.Wall!.Value;
        var items = new[] { Due(rig, 0, TimeSpan.FromMinutes(-3)), Due(rig, 1, TimeSpan.FromMinutes(-2)), Due(rig, 2, TimeSpan.FromMinutes(-1)) };

        var result = await CycleOver(rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>(), clock).RunAsync(Parked(rig, items), CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.PhaseBudgetUsed, result.Retry.End);
        Assert.Null(result.Retry.FaultedItem);
        Assert.Null(result.Retry.Failure);
        Assert.Single(result.Retry.Updates);
        Assert.Equal([Item(rig.Candidates[0], Unavailable, now + TimeSpan.FromMinutes(2), 1), items[1], items[2]], result.State.Retries); // the stopped item and the unrun one: same due time and counter
    }

    [Fact]
    public async Task A_scan_skipped_for_the_budget_still_keeps_the_deferral()
    {
        using var rig = CycleRig(3);
        AllUnavailable(rig);
        var jump = new JumpClock { Wall = PassAsOf };
        rig.Scopes.WhileReleasing = made =>
        {
            if (made == 2)
            {
                jump.AfterNextUtcNow = () => jump.Advance(TimeSpan.FromSeconds(130)); // the cycle's own read of the wall clock, to put the item off, is followed by the soft budget being used
                throw new InvalidOperationException("synthetic release failure");
            }

            return Task.CompletedTask;
        };
        var items = new[] { Due(rig, 0, TimeSpan.FromMinutes(-3)), Due(rig, 1, TimeSpan.FromMinutes(-2)), Due(rig, 2, TimeSpan.FromMinutes(-1)) };

        var result = await CycleOver(rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>(), jump).RunAsync(Parked(rig, items), CancellationToken.None);

        Assert.Null(result.Scan);
        Assert.Equal(PaymentReconciliationCycleScanSkip.SoftBudgetUsed, result.ScanSkipped);
        Assert.Equal(items[1] with { DueAtUtc = PassAsOf + TenMinutes }, result.State.Retries[1]);
        Assert.Equal(items[2], result.State.Retries[2]);
    }

    [Theory]
    [InlineData("failed")] // the same candidate answers in another group: it keeps the due time that was put off and its counter
    [InlineData("finished")] // an outcome that ends the retries clears the slot, put off or not
    public async Task When_the_scan_runs_the_same_candidate_keeps_the_due_time_put_off_or_loses_its_slot_and_the_cursor_is_the_scans_own(string scanAnswer)
    {
        using var rig = CycleRig(4);
        Answer(rig.Gateway, reference => rig.Spy.Reads.Count == 0 ? new PaymentGatewayUnavailableException() : reference == "ref_1" && scanAnswer == "finished" ? null : new InvalidOperationException("synthetic gateway failure"));
        var now = rig.Clock.Wall!.Value;
        var items = new[] { Due(rig, 0, TimeSpan.FromMinutes(-3)), Due(rig, 1, TimeSpan.FromMinutes(-2)), Due(rig, 2, TimeSpan.FromMinutes(-1)) };
        var input = new PaymentReconciliationCycleState(null, items, []);
        var options = new PaymentReconciliationScanCycleOptions { PageSize = 3, MaxPageReads = 1 };

        var result = await CycleOver(Arm(rig, "release"), rig.Clock, options).RunAsync(input, CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Faulted, result.Retry.End);
        Assert.Equal(rig.Candidates.Take(3), result.Scan!.Pages.Single().Entries.Select(entry => entry.Candidate)); // the put-off candidate is still scanned
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[2].Key), result.State.Continuation); // the cursor is the scan's: no page is skipped or stepped over for the fault
        var kept = scanAnswer == "failed" ? items[1] with { Group = PaymentReconciliationRetryGroup.Failed, DueAtUtc = now + TenMinutes } : null;
        Assert.Equal(
            [Item(rig.Candidates[0], PaymentReconciliationRetryGroup.Failed, now + TimeSpan.FromMinutes(2), 1), .. kept is null ? Array.Empty<PaymentReconciliationRetryItem>() : [kept], items[2] with { Group = PaymentReconciliationRetryGroup.Failed }],
            result.State.Retries);
        Assert.Empty(result.State.Exhausted);
    }

    [Fact]
    public async Task When_the_scan_reads_a_different_candidate_for_the_put_off_attempt_it_takes_the_admission_rule_and_replaces_the_slot()
    {
        using var rig = CycleRig(2);
        Answer(rig.Gateway, reference => rig.Spy.Reads.Count == 0 ? new PaymentGatewayUnavailableException() : new InvalidOperationException("synthetic gateway failure"));
        var now = rig.Clock.Wall!.Value;
        var changed = rig.Candidates[1] with { Status = PaymentAttemptStatus.Expired }; // what the reader now holds is another candidate for that attempt
        var item = Item(changed, Unavailable, now.AddMinutes(-1)); // the retry asks it, the identity differs: a finished lookup, whose scope then fails to be released

        var result = await CycleOver(Arm(rig, "release", 1), rig.Clock).RunAsync(new PaymentReconciliationCycleState(null, [item], []), CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Faulted, result.Retry.End);
        Assert.Equal(item, result.Retry.FaultedItem);
        Assert.Equal([Item(rig.Candidates[1], PaymentReconciliationRetryGroup.Failed, now + TimeSpan.FromSeconds(30), 0)], result.State.Retries.Where(slot => slot.AttemptId == item.AttemptId)); // fresh slot: the deferral belonged to the old candidate
    }

    // ---------- G: the money path on PostgreSQL ----------

    [Fact]
    public async Task A_failure_after_a_commit_puts_the_item_off_and_the_replay_at_its_due_moment_in_new_scopes_writes_nothing_twice()
    {
        var attempts = await AttemptsAsync(["Expired", "Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1, 2);
        var items = attempts.Select((attempt, i) => ItemOf(attempt, PaymentAttemptStatus.Expired, TimeSpan.FromSeconds(i - 10))).ToList();
        var parked = new PaymentReconciliationScanContinuation(At, new PaymentReconciliationCandidateKey(At.AddDays(30), Guid.Empty)); // past every candidate: only the retry phase has work
        PaymentReconciliationCycleState Park(PaymentReconciliationCycleState state) => new(parked, state.Retries, state.Exhausted); // a finished pass starts a new one, which would find the attempts itself
        var input = new PaymentReconciliationCycleState(parked, items, []);
        var fail = new FailOnNth("INSERT INTO \"Reservations\"", 2); // the first booking goes through, the second item's fails
        Factory.Clock.UtcNow = At;
        PaymentReconciliationCycleResult first;
        using (var scopes = ScopesFor([gateway], new SpyReader(), interceptors: fail))
        {
            first = await CycleOver(scopes.Provider.GetRequiredService<IServiceScopeFactory>(), new ManualClock { Wall = At }).RunAsync(input, CancellationToken.None);
        }

        Assert.True(fail.Fired);
        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Faulted, first.Retry.End);
        Assert.Equal(items[1], first.Retry.FaultedItem);
        Assert.Equal([items[1] with { DueAtUtc = At + TenMinutes }, items[2]], first.State.Retries); // the first item finished; the failing one is put off and the third is as it was
        Assert.Equal(("Applied|-|-", "Confirmed", "Expired", "Expired"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await AttemptStatusAsync(attempts[1]), await AttemptStatusAsync(attempts[2])));
        await AssertBookingsAsync(1);
        var kept = await RowsAsync([Txn(0)], attempts.Take(1));
        var observed = (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1))); // the failing item's Capture had committed

        // A minute later, in new scopes: the third item runs and the faulted one stays put off.
        Factory.Clock.UtcNow = At.AddMinutes(1);
        PaymentReconciliationCycleResult second;
        using (var scopes = ScopesFor([gateway], new SpyReader()))
        {
            second = await CycleOver(scopes.Provider.GetRequiredService<IServiceScopeFactory>(), new ManualClock { Wall = At.AddMinutes(1) }).RunAsync(Park(first.State), CancellationToken.None);
        }

        Assert.Equal([attempts[2].AttemptId], second.Retry.Updates.Select(update => update.Item.AttemptId));
        Assert.Equal(first.State.Retries[0], second.State.Retries.Single());
        await AssertBookingsAsync(2);

        // Exactly at the due moment: the faulted item is replayed through the lookup and the idempotent money path.
        Factory.Clock.UtcNow = At + TenMinutes;
        PaymentReconciliationCycleResult third;
        using (var scopes = ScopesFor([gateway], new SpyReader()))
        {
            third = await CycleOver(scopes.Provider.GetRequiredService<IServiceScopeFactory>(), new ManualClock { Wall = At + TenMinutes }).RunAsync(Park(second.State), CancellationToken.None);
        }

        Assert.Equal([attempts[1].AttemptId], third.Retry.Updates.Select(update => update.Item.AttemptId));
        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, third.Retry.Updates.Single().Result.Outcome);
        Assert.Empty(third.State.Retries);
        Assert.Equal(3, await CountAsync("PaymentTransactions"));
        Assert.Equal(3, await CountAsync("PaymentChargeEvidence"));
        await AssertBookingsAsync(3); // one for each charge: none twice
        Assert.Equal(kept, await RowsAsync([Txn(0)], attempts.Take(1)));
        Assert.Equal(observed, (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)))); // FirstObservedAtUtc did not move
        await AssertQuietAsync();
    }

    /// <summary>The xmin and a hash of every reservation, folio entry and confirmation e-mail: whatever a replay writes, moves or duplicates shows.</summary>
    private Task<string> BookingRowsAsync() =>
        ScalarAsync<string>(
            """
            SELECT coalesce((SELECT string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)) FROM "Reservations" t), '') || ';' ||
                   coalesce((SELECT string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)) FROM "FolioEntries" t), '') || ';' ||
                   coalesce((SELECT string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)) FROM "EmailOutboxEvents" t), '') AS "Value"
            """);

    [Fact]
    public async Task An_attempt_whose_money_committed_before_its_scope_failed_is_put_off_and_at_its_due_moment_the_lookup_in_a_new_scope_reads_the_state_now_and_the_replay_adds_and_moves_nothing()
    {
        var attempts = await AttemptsAsync(["Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);
        var items = attempts.Select((attempt, i) => ItemOf(attempt, PaymentAttemptStatus.Expired, TimeSpan.FromSeconds(i - 10))).ToList();
        var parked = new PaymentReconciliationScanContinuation(At, new PaymentReconciliationCandidateKey(At.AddDays(30), Guid.Empty)); // past every candidate: the scan finds nothing, so only the retry phase can replay
        PaymentReconciliationCycleState Park(PaymentReconciliationCycleState state) => new(parked, state.Retries, state.Exhausted);

        async Task<(string Money, string Bookings, string Observed, long Charges, long Evidence)> SnapshotAsync() =>
            (await RowsAsync([Txn(0), Txn(1)], attempts), await BookingRowsAsync(), $"{await FirstObservedAsync(Txn(0))}|{await FirstObservedAsync(Txn(1))}", await CountAsync("PaymentTransactions"), await CountAsync("PaymentChargeEvidence"));

        // The second item asks the provider, captures, triages and settles (all committed); only then does the release of ITS scope fail.
        Factory.Clock.UtcNow = At;
        PaymentReconciliationCycleResult first;
        using (var scopes = ScopesFor([gateway], new SpyReader()))
        {
            scopes.WhileReleasing = made => made == 2 ? throw new InvalidOperationException("synthetic release failure") : Task.CompletedTask;
            first = await CycleOver(scopes.Provider.GetRequiredService<IServiceScopeFactory>(), new ManualClock { Wall = At }).RunAsync(new PaymentReconciliationCycleState(parked, items, []), CancellationToken.None);
        }

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Faulted, first.Retry.End);
        Assert.Equal(items[1], first.Retry.FaultedItem); // the same attempt whose money is committed below
        Assert.Equal([items[0].AttemptId], first.Retry.Updates.Select(update => update.Item.AttemptId)); // its answer was lost with its scope: it is not an update
        Assert.Equal([items[1] with { DueAtUtc = At + TenMinutes }], first.State.Retries);
        Assert.Equal([attempts[0].ProviderReference, attempts[1].ProviderReference], gateway.Calls);

        // On another connection: the faulted item's commit exists BEFORE any replay.
        Assert.Equal(("Applied|-|-", "Applied|-|-", "Confirmed", "Confirmed"), (await ChargeAsync(Txn(0)), await ChargeAsync(Txn(1)), await AttemptStatusAsync(attempts[0]), await AttemptStatusAsync(attempts[1])));
        var before = await SnapshotAsync();
        Assert.Equal((2L, 2L), (before.Charges, before.Evidence));
        await AssertBookingsAsync(2); // two reservations, folio payments, room charges and confirmation e-mails
        await AssertQuietAsync();

        // One second before the due moment, in new scopes: the item is not asked, not even read again, and nothing moves.
        Factory.Clock.UtcNow = At + TenMinutes - TimeSpan.FromSeconds(1);
        var early = new SpyReader();
        PaymentReconciliationCycleResult beforeDue;
        using (var scopes = ScopesFor([gateway], early))
        {
            beforeDue = await CycleOver(scopes.Provider.GetRequiredService<IServiceScopeFactory>(), new ManualClock { Wall = At + TenMinutes - TimeSpan.FromSeconds(1) }).RunAsync(Park(first.State), CancellationToken.None);
        }

        Assert.Empty(beforeDue.Retry.Updates);
        Assert.Equal(0, early.Finds);
        Assert.Equal(2, gateway.Calls.Length);
        Assert.Equal(first.State.Retries, beforeDue.State.Retries);
        Assert.Equal(before, await SnapshotAsync());

        // Exactly at the due moment, in new scopes: the same attempt goes through the lookup, which reads its state NOW.
        Factory.Clock.UtcNow = At + TenMinutes;
        var onTime = new SpyReader();
        PaymentReconciliationCycleResult atDue;
        IReadOnlyList<string> events;
        int contexts;
        using (var scopes = ScopesFor([gateway], onTime))
        {
            atDue = await CycleOver(scopes.Provider.GetRequiredService<IServiceScopeFactory>(), new ManualClock { Wall = At + TenMinutes }).RunAsync(Park(beforeDue.State), CancellationToken.None);
            events = [.. scopes.Events];
            contexts = scopes.Contexts.Count;
        }

        var replay = Assert.Single(atDue.Retry.Updates);
        Assert.Equal(first.State.Retries[0], replay.Item); // the put-off item, as the state kept it
        Assert.Equal(PaymentReconciliationLookupOutcome.StatusNotCandidate, replay.Result.Outcome); // its attempt is Confirmed now: the lookup says so and does not ask the provider again
        Assert.Null(replay.Next);
        Assert.Equal(1, onTime.Finds); // the attempt was read again
        Assert.Equal(["made:1", "released:1"], events.Take(2)); // a scope of its own, numbered from 1: not the one that failed
        Assert.True(contexts >= 1);
        Assert.Equal(2, gateway.Calls.Length);
        Assert.Empty(atDue.State.Retries);
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, atDue.Scan!.End);
        Assert.Empty(atDue.Scan.Pages.SelectMany(page => page.Entries)); // the scan did not touch the attempt: this is the retry phase's replay alone
        Assert.Equal([(At, parked.After, 50)], onTime.Reads);

        // Nothing was added, moved or re-stamped by the replay.
        Assert.Equal(before, await SnapshotAsync()); // xmin and hash of every charge, evidence, attempt, reservation, folio entry and e-mail; FirstObservedAtUtc; the counts
        await AssertBookingsAsync(2);
        await AssertQuietAsync();
    }
}
