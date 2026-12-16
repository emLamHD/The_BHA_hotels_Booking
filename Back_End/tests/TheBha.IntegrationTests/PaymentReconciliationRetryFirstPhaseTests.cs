using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 retry-first phase (a partial of the page runner's class: its fixtures, the manual clock and the scopes of the scan cycle tests). A1 is the policy and the order of one phase; A2 the budgets, on a manual monotonic clock and with barriers,
/// never a sleep; A3 the single lookup per item on PostgreSQL with a fake provider, the skips, and a failure or a cancellation after a commit with the replay in a new scope; A4 a phase that ends on its budget followed by the scan cycle from the continuation
/// the caller still holds. Synthetic data, no provider, credential or network.
/// </summary>
public sealed partial class PaymentReconciliationPageRunnerTests
{
    private const PaymentReconciliationRetryGroup Unavailable = PaymentReconciliationRetryGroup.Unavailable;

    // ---------- fixtures of the retry phase ----------

    private static PaymentReconciliationLookupResult Lookup(PaymentReconciliationLookupOutcome outcome, params PaymentChargeProcessingStatus[] steps) =>
        new(outcome, steps.Length == 0 ? null : new PaymentChargeProcessingResult(
            PaymentInboxLookupOutcome.Looked, default, null, 0, [.. steps.Select((status, i) => new PaymentChargeProcessingEntry($"txn_{i}", PaymentChargeCaptureOutcome.ChargeRecorded, status))]));

    private static PaymentReconciliationLookupResult Failed => Lookup(PaymentReconciliationLookupOutcome.Failed);

    private static PaymentReconciliationLookupResult Unreachable => Lookup(PaymentReconciliationLookupOutcome.Unavailable);

    private static PaymentReconciliationLookupResult MoneyRetryLater => Lookup(PaymentReconciliationLookupOutcome.Processed, PaymentChargeProcessingStatus.Settlement, PaymentChargeProcessingStatus.RetryLater);

    private static IReadOnlyList<PaymentReconciliationCandidate> RetryCandidates(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new PaymentReconciliationCandidate(
            Guid.Parse($"00000000-0000-0000-0000-{i:D12}"), "fake-test", $"ref_{i}", PaymentAttemptStatus.Cancelled, At.AddHours(-1).AddMinutes(i)))];

    private static PaymentReconciliationRetryItem RetryItem(PaymentReconciliationCandidate candidate, PaymentReconciliationRetryGroup group, TimeSpan dueFromNow, int done = 0) =>
        new(candidate, group, At + dueFromNow, done);

    private static PaymentReconciliationRetryItem ItemOf(PaymentAttemptView attempt, PaymentAttemptStatus status, TimeSpan dueFromNow) =>
        RetryItem(new PaymentReconciliationCandidate(attempt.AttemptId, attempt.Provider, attempt.ProviderReference, status, attempt.ExpiresAtUtc), Unavailable, dueFromNow);

    /// <summary>A manual clock whose timers never fire: a budget can then be told only by reading the monotonic clock, as when the timer has not yet reported.</summary>
    private sealed class SilentClock : TimeProvider
    {
        private long _ticks;

        public DateTimeOffset Wall { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override DateTimeOffset GetUtcNow() => Wall;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Never();

        public void Advance(TimeSpan by)
        {
            _ticks += by.Ticks;
            Wall += by;
        }

        private sealed class Never : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RetryRig(Scopes scopes, FakeReferenceLookupGateway gateway, ManualClock clock, IReadOnlyList<PaymentReconciliationCandidate> candidates, SpyReader spy) : IDisposable
    {
        public Scopes Scopes { get; } = scopes;

        public FakeReferenceLookupGateway Gateway { get; } = gateway;

        public ManualClock Clock { get; } = clock;

        public IReadOnlyList<PaymentReconciliationCandidate> Candidates { get; } = candidates;

        public SpyReader Spy { get; } = spy;

        public IReadOnlyList<PaymentReconciliationRetryItem> DueItems => [.. Candidates.Select(candidate => RetryItem(candidate, Unavailable, TimeSpan.Zero))];

        public void Dispose() => Scopes.Dispose();
    }

    /// <summary>Candidates in memory that the single lookup finds again, a fake provider that answers every reference with no charge unless the test says otherwise, and a clock that has a wall time (<see cref="At"/>).</summary>
    private RetryRig Rig(int count)
    {
        Factory.Clock.UtcNow = At;
        var candidates = RetryCandidates(count);
        var gateway = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>());
        var spy = new SpyReader();
        return new RetryRig(ScopesFor([gateway], spy, _ => new StubReader(candidates, true)), gateway, new ManualClock { Wall = At }, candidates, spy);
    }

    private static Task<PaymentReconciliationRetryPhaseResult> RunPhase(
        Scopes scopes, TimeProvider clock, IReadOnlyCollection<PaymentReconciliationRetryItem> items, TimeSpan? soft = null, TimeSpan? hard = null, CancellationToken cancellationToken = default) =>
        new PaymentReconciliationRetryFirstPhase(scopes.Provider.GetRequiredService<IServiceScopeFactory>(), clock).RunAsync(items, soft ?? TimeSpan.FromSeconds(120), hard ?? TimeSpan.FromSeconds(180), cancellationToken);

    /// <summary>What the caller does with the result: each finished item is replaced by its next one or dropped; every other item stays exactly as it was.</summary>
    private static List<PaymentReconciliationRetryItem> Apply(IEnumerable<PaymentReconciliationRetryItem> items, PaymentReconciliationRetryPhaseResult result) =>
        [.. items.SelectMany(item => result.Updates.SingleOrDefault(update => update.Item.AttemptId == item.AttemptId) is { } update ? (update.Next is null ? [] : new[] { update.Next }) : [item])];

    private static void Answer(FakeReferenceLookupGateway gateway, Func<string, Exception?> failure) =>
        gateway.BeforeAnswer = (reference, _) => failure(reference) is { } exception ? throw exception : Task.CompletedTask;

    /// <summary>Holds the lookup of one reference until the budget cancels it, then keeps it on its way out until the test lets it leave.</summary>
    private sealed class Barrier
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<string, CancellationToken, Task> On(string reference) => async (asked, token) =>
        {
            if (asked != reference)
            {
                return;
            }

            Asked.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                Reached.TrySetResult(); // the lookup has seen its cancellation and is still on its way out
                await Release.Task;
                throw;
            }
        };
    }

    // ---------- A1: the table, the order, the cap ----------

    [Fact]
    public void The_delays_follow_the_group_of_the_outcome_and_one_counter_whatever_the_outcome_is_the_end_of_the_table_ends_the_retries()
    {
        var candidate = RetryCandidates(1)[0];
        (PaymentReconciliationLookupResult Result, PaymentReconciliationRetryGroup Group, int[] Seconds)[] tables =
        [
            (Unreachable, Unavailable, [30, 120, 600]),
            (Failed, PaymentReconciliationRetryGroup.Failed, [30, 120]),
            (MoneyRetryLater, PaymentReconciliationRetryGroup.RetryLater, [10, 60, 300])
        ];

        foreach (var (result, group, seconds) in tables)
        {
            for (var done = 0; done < seconds.Length; done++)
            {
                Assert.Equal(new PaymentReconciliationRetryItem(candidate, group, At.AddSeconds(seconds[done]), done), PaymentReconciliationRetryPolicy.Next(candidate, result, done, At));
            }

            Assert.Null(PaymentReconciliationRetryPolicy.Next(candidate, result, seconds.Length, At)); // the table has ended: three, two, three retries
            Assert.Null(PaymentReconciliationRetryPolicy.Next(candidate, result, seconds.Length + 1, At));
        }

        // the counter is the item's, the table the new outcome's
        Assert.Equal(At.AddMinutes(2), PaymentReconciliationRetryPolicy.Next(candidate, Failed, 1, At)!.DueAtUtc); // Unavailable once, now Failed: second entry of Failed
        Assert.Null(PaymentReconciliationRetryPolicy.Next(candidate, Failed, 2, At)); // Unavailable twice, now Failed: no retry left
        Assert.Equal(At.AddMinutes(10), PaymentReconciliationRetryPolicy.Next(candidate, Unreachable, 2, At)!.DueAtUtc); // Failed twice, now Unavailable: third entry of Unavailable
        Assert.Equal(At.AddMinutes(5), PaymentReconciliationRetryPolicy.Next(candidate, MoneyRetryLater, 2, At)!.DueAtUtc);
        Assert.Null(PaymentReconciliationRetryPolicy.Next(candidate, MoneyRetryLater, 3, At));
        Assert.Equal(At.AddSeconds(10), PaymentReconciliationRetryPolicy.Next(candidate, MoneyRetryLater, 0, At)!.DueAtUtc);
    }

    [Fact]
    public void Every_other_outcome_finishes_the_item_whatever_the_counter_and_only_a_retry_later_step_makes_a_processed_one_retry()
    {
        var candidate = RetryCandidates(1)[0];
        PaymentReconciliationLookupResult[] finished =
        [
            Lookup(PaymentReconciliationLookupOutcome.NoGateway), Lookup(PaymentReconciliationLookupOutcome.AttemptMissing), Lookup(PaymentReconciliationLookupOutcome.IdentityChanged),
            Lookup(PaymentReconciliationLookupOutcome.StatusNotCandidate), Lookup(PaymentReconciliationLookupOutcome.NotYetExpired), Lookup(PaymentReconciliationLookupOutcome.WindowEnded),
            Lookup(PaymentReconciliationLookupOutcome.Processed),
            Lookup(PaymentReconciliationLookupOutcome.Processed, PaymentChargeProcessingStatus.StoppedAtCapture, PaymentChargeProcessingStatus.StoppedAtTriage, PaymentChargeProcessingStatus.Settlement)
        ];

        foreach (var result in finished)
        {
            Assert.Null(PaymentReconciliationRetryPolicy.GroupOf(result));
            Assert.Null(PaymentReconciliationRetryPolicy.Next(candidate, result, 0, At));
            Assert.False(new PaymentReconciliationRetryUpdate(RetryItem(candidate, Unavailable, TimeSpan.Zero), result, null).Exhausted);
        }

        Assert.Equal(PaymentReconciliationRetryGroup.RetryLater, PaymentReconciliationRetryPolicy.GroupOf(MoneyRetryLater));
        Assert.True(new PaymentReconciliationRetryUpdate(RetryItem(candidate, Unavailable, TimeSpan.Zero), Unreachable, null).Exhausted); // asked again, but none left
    }

    [Fact]
    public async Task Due_items_run_once_each_retry_later_first_then_by_due_time_then_attempt_id_and_the_ones_not_yet_due_do_not_run()
    {
        using var rig = Rig(6);
        var c = rig.Candidates;
        Answer(rig.Gateway, reference => reference switch
        {
            "ref_0" or "ref_3" or "ref_5" => new PaymentGatewayUnavailableException(),
            "ref_2" => new InvalidOperationException("synthetic provider failure"),
            _ => null
        });
        PaymentReconciliationRetryItem[] items =
        [
            RetryItem(c[0], Unavailable, TimeSpan.FromMinutes(-10)),
            RetryItem(c[1], PaymentReconciliationRetryGroup.RetryLater, TimeSpan.FromMinutes(-1)), // later than the others, but first
            RetryItem(c[2], PaymentReconciliationRetryGroup.Failed, TimeSpan.FromMinutes(-5), 1),
            RetryItem(c[3], Unavailable, TimeSpan.FromMinutes(-5)), // the same due time as the one before: the attempt id decides
            RetryItem(c[4], Unavailable, TimeSpan.FromSeconds(1)), // not yet due
            RetryItem(c[5], Unavailable, TimeSpan.Zero) // due at this very instant
        ];

        var result = await RunPhase(rig.Scopes, rig.Clock, [.. items.Reverse()]);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Completed, result.End);
        Assert.Equal(["ref_1", "ref_0", "ref_2", "ref_3", "ref_5"], rig.Gateway.Calls); // each once, in this order, the fifth never
        Assert.Equal([c[1], c[0], c[2], c[3], c[5]], result.Updates.Select(update => update.Item.Candidate));
        Assert.Equal(
            [
                null,
                new PaymentReconciliationRetryItem(c[0], Unavailable, At.AddMinutes(2), 1),
                null,
                new PaymentReconciliationRetryItem(c[3], Unavailable, At.AddMinutes(2), 1),
                new PaymentReconciliationRetryItem(c[5], Unavailable, At.AddMinutes(2), 1)
            ],
            result.Updates.Select(update => update.Next));
        Assert.Equal([false, false, true, false, false], result.Updates.Select(update => update.Exhausted)); // the Failed one had its two retries
        Assert.Equal(5, rig.Spy.Finds); // one read again for each lookup, nothing else
        Assert.Equal(5, rig.Scopes.Events.Count(e => e.StartsWith("released:", StringComparison.Ordinal))); // a scope for each, released
        Assert.Equal(5, rig.Scopes.Contexts.Distinct().Count());
    }

    [Fact]
    public async Task At_most_twenty_items_run_the_others_are_left_as_they_were_and_nothing_is_due_means_no_scope_at_all()
    {
        using var rig = Rig(25);
        Answer(rig.Gateway, _ => new PaymentGatewayUnavailableException());
        var items = rig.Candidates.Select((candidate, i) => RetryItem(candidate, Unavailable, TimeSpan.FromSeconds(-100 + i))).ToList();

        var capped = await RunPhase(rig.Scopes, rig.Clock, items);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.CapReached, capped.End);
        Assert.Equal(20, capped.Updates.Count);
        Assert.Equal(rig.Candidates.Take(20).Select(candidate => candidate.ProviderReference), rig.Gateway.Calls); // the oldest due first
        Assert.Equal(items.Take(20), capped.Updates.Select(update => update.Item));
        Assert.All(capped.Updates, update => Assert.Equal(1, update.Next!.RetriesDone));

        using var idle = Rig(3);
        var none = await RunPhase(idle.Scopes, idle.Clock, [.. idle.Candidates.Select(candidate => RetryItem(candidate, Unavailable, TimeSpan.FromSeconds(1)))]);
        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Completed, none.End);
        Assert.Empty(none.Updates);
        Assert.Empty(idle.Scopes.Events);
        Assert.Empty(idle.Gateway.Calls);
    }

    [Fact]
    public async Task A_list_with_two_items_for_one_attempt_is_refused_before_anything_runs()
    {
        using var rig = Rig(2);
        var item = RetryItem(rig.Candidates[0], Unavailable, TimeSpan.Zero);

        await Assert.ThrowsAsync<ArgumentException>(() => RunPhase(rig.Scopes, rig.Clock, [item, item with { DueAtUtc = At.AddMinutes(-1) }]));

        Assert.Empty(rig.Scopes.Events);
        Assert.Empty(rig.Gateway.Calls);
    }

    // ---------- A2: the budgets, a manual monotonic clock and barriers ----------

    [Theory]
    [InlineData(23_999, 1, 2)]
    [InlineData(24_000, 0, 1)]
    public async Task A_new_item_starts_until_the_instant_the_phases_own_twenty_four_seconds_are_used_and_an_answer_that_is_whole_only_then_is_not_accepted(int firstItemMilliseconds, int updates, int started)
    {
        using var rig = Rig(3);
        rig.Scopes.WhileReleasing = number =>
        {
            rig.Clock.Advance(TimeSpan.FromMilliseconds(number == 1 ? firstItemMilliseconds : 1)); // the item took this long, its scope is released after that
            return Task.CompletedTask;
        };
        var items = rig.DueItems;

        var result = await RunPhase(rig.Scopes, rig.Clock, items);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.PhaseBudgetUsed, result.End);
        Assert.Equal(updates, result.Updates.Count); // 23.999 s: the first answer counts, the second item started but its answer is whole at 24 s: not accepted. 24 s: not even the first
        Assert.Equal(started, rig.Gateway.Calls.Length); // and no item was started at or after the budget
        Assert.Equal(started, rig.Scopes.Contexts.Count);
        Assert.Equal(items.Skip(updates), Apply(items, result).TakeLast(items.Count - updates)); // the ones not accepted are as they were: same candidate, due time and counter
        Assert.Null(result.Failure);
    }

    [Fact]
    public async Task The_remaining_soft_budget_of_the_parent_stops_the_phase_before_its_own_twenty_four_seconds()
    {
        using var rig = Rig(3);
        rig.Scopes.WhileReleasing = _ =>
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(10));
            return Task.CompletedTask;
        };

        var result = await RunPhase(rig.Scopes, rig.Clock, rig.DueItems, soft: TimeSpan.FromSeconds(10));

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.ParentBudgetUsed, result.End);
        Assert.Single(result.Updates);
        Assert.Single(rig.Gateway.Calls);
    }

    [Fact]
    public async Task A_lookup_that_answers_after_the_parents_soft_budget_but_before_the_hard_one_is_accepted_and_no_new_item_is_started()
    {
        using var rig = Rig(3);
        rig.Gateway.BeforeAnswer = (reference, _) =>
        {
            if (reference == "ref_1")
            {
                rig.Clock.Advance(TimeSpan.FromSeconds(10)); // the soft budget of the parent is used while the second lookup runs; the hard one (24 s) is far
            }

            return Task.CompletedTask;
        };

        var result = await RunPhase(rig.Scopes, rig.Clock, rig.DueItems, soft: TimeSpan.FromSeconds(10));

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.ParentBudgetUsed, result.End);
        Assert.Equal(rig.Candidates.Take(2), result.Updates.Select(update => update.Item.Candidate)); // the item that was running is accepted
        Assert.Equal(["ref_0", "ref_1"], rig.Gateway.Calls); // the third one is not started
        Assert.Equal(["made:1", "released:1", "made:2", "released:2"], rig.Scopes.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lookup_that_returns_whole_at_the_hard_deadline_is_not_accepted_even_when_it_would_exhaust_the_item_whether_or_not_the_timer_has_reported(bool timerReports)
    {
        using var rig = Rig(3);
        Answer(rig.Gateway, reference => reference == "ref_1" ? new PaymentGatewayUnavailableException() : null); // the second item answers "unavailable": a retryable outcome
        var (manual, silent) = (new ManualClock { Wall = At }, new SilentClock { Wall = At });
        TimeProvider clock = timerReports ? manual : silent;
        rig.Scopes.WhileReleasing = number =>
        {
            if (number == 2) // the lookup has its answer and the money path is done; the 24 s are used while its scope is released
            {
                if (timerReports)
                {
                    manual.Advance(PaymentReconciliationRetryFirstPhase.PhaseDeadline);
                }
                else
                {
                    silent.Advance(PaymentReconciliationRetryFirstPhase.PhaseDeadline);
                }
            }

            return Task.CompletedTask;
        };
        var items = rig.DueItems.Select((item, i) => i == 1 ? item with { RetriesDone = 2 } : item).ToList(); // the second item has used two of its three retries: this answer would exhaust it

        var result = await RunPhase(rig.Scopes, clock, items);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.PhaseBudgetUsed, result.End);
        Assert.Equal(items[0].AttemptId, Assert.Single(result.Updates).Item.AttemptId); // the earlier update is returned
        Assert.DoesNotContain(result.Updates, update => update.Exhausted); // and the late one was not taken for the end of the retries
        Assert.Equal(items.Skip(1), Apply(items, result).TakeLast(2)); // the item that finished late and the one not started: same candidate, due time and counter (2 and 0)
        Assert.Equal([2, 0], Apply(items, result).TakeLast(2).Select(item => item.RetriesDone));
        Assert.Equal(["ref_0", "ref_1"], rig.Gateway.Calls);
        Assert.Equal(["made:1", "released:1", "made:2", "released:2"], rig.Scopes.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_scope_held_in_its_release_until_the_parents_hard_deadline_is_waited_for_its_item_is_not_accepted_and_a_cancellation_of_the_caller_wins(bool callerCancels)
    {
        using var rig = Rig(3);
        var (releasing, proceed) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        rig.Scopes.WhileReleasing = async number =>
        {
            if (number == 2)
            {
                releasing.TrySetResult();
                await proceed.Task; // the second lookup answered whole before its time; its scope leaves only when the test lets it
            }
        };
        using var caller = new CancellationTokenSource();
        var items = rig.DueItems;

        var running = RunPhase(rig.Scopes, rig.Clock, items, hard: TimeSpan.FromSeconds(5), cancellationToken: caller.Token);
        await releasing.Task.WaitAsync(FailSafe);
        rig.Clock.Advance(TimeSpan.FromSeconds(5)); // the parent's hard deadline (shorter than 24 s) passes while the scope is held
        if (callerCancels)
        {
            await caller.CancelAsync();
        }

        Assert.False(running.IsCompleted); // the phase waits for the scope
        proceed.SetResult();

        Assert.Equal(["ref_0", "ref_1"], rig.Gateway.Calls);
        if (callerCancels)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(FailSafe)); // the caller's cancellation wins over the budget
            return;
        }

        var result = await running.WaitAsync(FailSafe);
        Assert.Equal(PaymentReconciliationRetryPhaseEnd.ParentBudgetUsed, result.End);
        Assert.Equal(items[0].AttemptId, Assert.Single(result.Updates).Item.AttemptId);
        Assert.Equal(items.Skip(1), Apply(items, result).TakeLast(2)); // the item whose scope was held and the unrun one are as they were
        Assert.Equal(["made:1", "released:1", "made:2", "released:2"], rig.Scopes.Events);
    }

    [Theory]
    [InlineData(0, 180)]
    [InlineData(-5, 180)]
    [InlineData(120, 0)]
    [InlineData(120, -5)]
    public async Task A_phase_that_enters_with_no_budget_left_starts_nothing(int softSeconds, int hardSeconds)
    {
        using var rig = Rig(3);

        var result = await RunPhase(rig.Scopes, rig.Clock, rig.DueItems, TimeSpan.FromSeconds(softSeconds), TimeSpan.FromSeconds(hardSeconds));

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.ParentBudgetUsed, result.End);
        Assert.Empty(result.Updates);
        Assert.Empty(rig.Scopes.Events);
        Assert.Empty(rig.Gateway.Calls);
    }

    [Theory]
    [InlineData(24, 180, PaymentReconciliationRetryPhaseEnd.PhaseBudgetUsed)]
    [InlineData(5, 5, PaymentReconciliationRetryPhaseEnd.ParentBudgetUsed)]
    public async Task The_budget_asks_the_running_item_to_stop_the_phase_waits_for_it_and_its_scope_and_the_stopped_item_counts_for_nothing(int advanceSeconds, int parentHardSeconds, PaymentReconciliationRetryPhaseEnd end)
    {
        using var rig = Rig(3);
        var barrier = new Barrier();
        rig.Gateway.BeforeAnswer = barrier.On("ref_1");
        var items = rig.DueItems.Select((item, i) => item with { RetriesDone = i }).ToList(); // counters 0, 1, 2: the stopped and the unrun items carry one that must not move

        var running = RunPhase(rig.Scopes, rig.Clock, items, hard: TimeSpan.FromSeconds(parentHardSeconds));
        await barrier.Asked.Task.WaitAsync(FailSafe); // the first item is done, the second is being asked
        rig.Clock.Advance(TimeSpan.FromSeconds(advanceSeconds));
        await barrier.Reached.Task.WaitAsync(FailSafe);

        Assert.False(running.IsCompleted); // the phase waits for the lookup to leave
        Assert.DoesNotContain("released:2", rig.Scopes.Events); // and holds its scope
        barrier.Release.SetResult();
        var result = await running.WaitAsync(FailSafe);

        Assert.Equal(end, result.End);
        var finished = Assert.Single(result.Updates); // the first item keeps its answer, the stopped one is not in the result: its due time and counter stay
        Assert.Equal(rig.Candidates[0], finished.Item.Candidate);
        Assert.Equal(["ref_0", "ref_1"], rig.Gateway.Calls); // the third was never started
        Assert.Equal(["made:1", "released:1", "made:2", "released:2"], rig.Scopes.Events);
        Assert.Equal(items.Skip(1), Apply(items, result).Where(item => item.AttemptId != items[0].AttemptId)); // the caller's view: the stopped item and the unrun one have the same identity, due time and counter as before the phase
        Assert.Equal([1, 2], Apply(items, result).Where(item => item.AttemptId != items[0].AttemptId).Select(item => item.RetriesDone)); // none of the two counters moved
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancellation_of_the_caller_is_raised_and_wins_when_a_budget_comes_with_it(bool budgetToo)
    {
        using var rig = Rig(2);
        var barrier = new Barrier();
        rig.Gateway.BeforeAnswer = barrier.On("ref_0");
        using var caller = new CancellationTokenSource();

        var running = RunPhase(rig.Scopes, rig.Clock, rig.DueItems, cancellationToken: caller.Token);
        await barrier.Asked.Task.WaitAsync(FailSafe);
        if (budgetToo)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(24));
        }

        await caller.CancelAsync();
        barrier.Release.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(FailSafe));
        Assert.Single(rig.Gateway.Calls); // the second item was never started
    }

    [Fact]
    public async Task A_cancellation_of_the_caller_reported_while_a_finished_items_scope_is_released_is_raised_and_the_retry_does_not_count()
    {
        using var rig = Rig(2);
        var (releasing, proceed) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        rig.Scopes.WhileReleasing = async _ =>
        {
            releasing.TrySetResult();
            await proceed.Task;
        };
        using var caller = new CancellationTokenSource();

        var running = RunPhase(rig.Scopes, rig.Clock, rig.DueItems, cancellationToken: caller.Token);
        await releasing.Task.WaitAsync(FailSafe);
        await caller.CancelAsync();
        proceed.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(FailSafe)); // no result: the caller's list, and every counter in it, is as it was
        Assert.Single(rig.Gateway.Calls);
        Assert.Equal(["made:1", "released:1"], rig.Scopes.Events);
    }

    // ---------- A3: one read again per lookup, the skips, a failure or a cancellation after a commit ----------

    [Fact]
    public async Task An_item_whose_attempt_changed_or_left_the_window_is_skipped_by_the_single_lookup_with_one_read_again_and_the_provider_is_never_asked()
    {
        var attempts = await AttemptsAsync(["Cancelled", "Cancelled", "Cancelled", "Cancelled"]);
        var gateway = Gateway(attempts);
        Answer(gateway, reference => reference == attempts[3].ProviderReference ? new PaymentGatewayUnavailableException() : null);
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "ProviderReference" = 'ref_changed_synthetic' WHERE "Id" = '{attempts[1].AttemptId}' """);
        await SetStatusAsync(attempts[2], "NeedsReview");
        Factory.Clock.UtcNow = attempts[0].ExpiresAtUtc + TimeSpan.FromHours(168); // the first attempt's window ends now (and the others' a minute or more later)
        var spy = new SpyReader();
        using var scopes = ScopesFor([gateway], spy);
        var clock = new ManualClock { Wall = Factory.Clock.UtcNow };
        var written = await WrittenAsync();

        var result = await RunPhase(scopes, clock, [.. attempts.Select((attempt, i) => ItemOf(attempt, PaymentAttemptStatus.Cancelled, TimeSpan.FromSeconds(i)))]);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Completed, result.End);
        Assert.Equal(
            [PaymentReconciliationLookupOutcome.WindowEnded, PaymentReconciliationLookupOutcome.IdentityChanged, PaymentReconciliationLookupOutcome.StatusNotCandidate, PaymentReconciliationLookupOutcome.Unavailable],
            result.Updates.Select(update => update.Result.Outcome));
        Assert.Equal([attempts[3].ProviderReference], gateway.Calls); // the three skips never asked the provider
        Assert.Equal(4, spy.Finds); // one read again for each lookup
        Assert.Equal([null, null, null], result.Updates.Take(3).Select(update => update.Next)); // done: no retry for an attempt that changed or left the window
        Assert.Equal(new PaymentReconciliationRetryItem(result.Updates[3].Item.Candidate, Unavailable, clock.Wall!.Value.AddMinutes(2), 1), result.Updates[3].Next);
        Assert.Equal(written, await WrittenAsync()); // nothing was written
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_failure_after_an_earlier_item_committed_ends_the_phase_keeps_the_rest_and_the_replay_in_a_new_scope_writes_nothing_twice()
    {
        var attempts = await AttemptsAsync(["Expired", "Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1, 2);
        var fail = new FailOnNth("INSERT INTO \"Reservations\"", 2); // the first booking goes through, the second one (the second item's) fails
        using var scopes = ScopesFor([gateway], new SpyReader(), interceptors: fail);
        var items = attempts.Select((attempt, i) => ItemOf(attempt, PaymentAttemptStatus.Expired, TimeSpan.FromSeconds(i - 10)) with { RetriesDone = i }).ToList(); // counters 0, 1, 2
        var before = items.ToList();

        var failed = await RunPhase(scopes, new ManualClock { Wall = At }, items);

        Assert.True(fail.Fired);
        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Faulted, failed.End);
        Assert.NotNull(failed.Failure);
        var done = Assert.Single(failed.Updates); // the item before the failure keeps its answer; the failing one and the one after it are not in the result, nothing is retried inline
        Assert.Equal(attempts[0].AttemptId, done.Item.AttemptId);
        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, done.Result.Outcome);
        Assert.Null(done.Next);
        Assert.Equal(["made:1", "released:1", "made:2", "released:2"], scopes.Events); // the failed scope was released and no scope was opened for the third item
        Assert.Equal([attempts[0].ProviderReference, attempts[1].ProviderReference], gateway.Calls); // the third item never asked the provider
        Assert.Equal(("Applied|-|-", "Confirmed", "Expired", "Expired"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await AttemptStatusAsync(attempts[1]), await AttemptStatusAsync(attempts[2])));
        await AssertBookingsAsync(1);
        var kept = await RowsAsync([Txn(0)], attempts.Take(1));
        var observed = (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1))); // the failing item's Capture had committed

        var remaining = Apply(items, failed); // the caller applies the updates
        Assert.Equal(before, items); // the list it handed in was not touched
        Assert.Equal(before.Skip(1), remaining); // the failing and the unrun item: same candidate, due time and counter as before the phase (1 and 2)
        Assert.Equal([1, 2], remaining.Select(item => item.RetriesDone));

        Factory.Clock.UtcNow = At.AddHours(1);
        var replay = await RunPhase(scopes, new ManualClock { Wall = At.AddHours(1) }, remaining); // a new phase, new scopes

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Completed, replay.End);
        Assert.Equal(before.Skip(1), replay.Updates.Select(update => update.Item)); // handed in as they were, whatever the policy then does to them
        Assert.Equal([PaymentReconciliationLookupOutcome.Processed, PaymentReconciliationLookupOutcome.Processed], replay.Updates.Select(update => update.Result.Outcome));
        Assert.Equal(4, scopes.Contexts.Distinct().Count()); // two scopes of the failed phase and two of the replay: not one context was used twice
        Assert.Equal(("Applied|-|-", "Applied|-|-", "Confirmed", "Confirmed"), (await ChargeAsync(Txn(1)), await ChargeAsync(Txn(2)), await AttemptStatusAsync(attempts[1]), await AttemptStatusAsync(attempts[2])));
        Assert.Equal(3, await CountAsync("PaymentTransactions"));
        Assert.Equal(3, await CountAsync("PaymentChargeEvidence"));
        await AssertBookingsAsync(3); // one for each attempt, none twice
        Assert.Equal(kept, await RowsAsync([Txn(0)], attempts.Take(1)));
        Assert.Equal(observed, (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)))); // no first observation moved
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_cancellation_after_an_items_commit_is_raised_without_a_result_and_the_replay_of_the_whole_list_writes_nothing_twice()
    {
        var attempts = await AttemptsAsync(["Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);
        using var caller = new CancellationTokenSource();
        var hint = new Hint { OnPublish = () => caller.Cancel() }; // right after the first item's Tx D commit
        using var scopes = ScopesFor([gateway], new SpyReader(), hint: hint);
        var items = attempts.Select((attempt, i) => ItemOf(attempt, PaymentAttemptStatus.Expired, TimeSpan.FromSeconds(i - 10))).ToList();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunPhase(scopes, new ManualClock { Wall = At }, items, cancellationToken: caller.Token));

        Assert.Equal([attempts[0].ProviderReference], gateway.Calls);
        Assert.Equal(("Applied|-|-", "Confirmed", "Expired"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await AttemptStatusAsync(attempts[1])));
        await AssertBookingsAsync(1);
        var kept = await RowsAsync([Txn(0)], attempts.Take(1));
        var observed = await FirstObservedAsync(Txn(0));

        Factory.Clock.UtcNow = At.AddHours(1);
        var replay = await RunPhase(scopes, new ManualClock { Wall = At.AddHours(1) }, items); // the caller's list was not touched: both items, same counters

        Assert.Equal(
            [PaymentReconciliationLookupOutcome.StatusNotCandidate, PaymentReconciliationLookupOutcome.Processed],
            replay.Updates.Select(update => update.Result.Outcome)); // the settled one is no candidate any more, so the provider is not asked for it again
        Assert.Equal([attempts[0].ProviderReference, attempts[1].ProviderReference], gateway.Calls);
        Assert.Equal(2, await CountAsync("PaymentTransactions"));
        Assert.Equal(2, await CountAsync("PaymentChargeEvidence"));
        await AssertBookingsAsync(2);
        Assert.Equal(kept, await RowsAsync([Txn(0)], attempts.Take(1)));
        Assert.Equal(observed, await FirstObservedAsync(Txn(0)));
        await AssertQuietAsync();
    }

    // ---------- A4: a phase that hits its budget, then the scan cycle from the continuation the caller holds ----------

    [Fact]
    public async Task After_a_phase_that_ends_on_its_budget_the_scan_continues_at_the_same_cursor_and_asOf_without_any_wiring()
    {
        var attempts = await AttemptsAsync(["Cancelled", "Cancelled", "Cancelled", "Cancelled"]);
        var gateway = Gateway(attempts);
        var spy = new SpyReader();
        using var scopes = ScopesFor([gateway], spy);
        var cycle = Cycle(scopes, new ManualClock(), new PaymentReconciliationScanCycleOptions { PageSize = 2, MaxPageReads = 1 });
        var first = await cycle.RunAsync(new(At, null), CancellationToken.None);
        var cursor = new PaymentReconciliationCandidateKey(attempts[1].ExpiresAtUtc, attempts[1].AttemptId);
        Assert.Equal(new PaymentReconciliationScanContinuation(At, cursor), first.Continuation);

        var clock = new ManualClock { Wall = At };
        var released = 0;
        scopes.WhileReleasing = _ =>
        {
            if (++released == 2)
            {
                clock.Advance(PaymentReconciliationRetryFirstPhase.PhaseDeadline); // the second retried item uses the whole budget of the phase: its answer is not accepted
            }

            return Task.CompletedTask;
        };
        var phase = await RunPhase(scopes, clock, [ItemOf(attempts[0], PaymentAttemptStatus.Cancelled, TimeSpan.FromSeconds(-2)), ItemOf(attempts[1], PaymentAttemptStatus.Cancelled, TimeSpan.FromSeconds(-1))]);
        scopes.WhileReleasing = null;
        Assert.Equal(PaymentReconciliationRetryPhaseEnd.PhaseBudgetUsed, phase.End);
        Assert.Single(phase.Updates);

        var second = await cycle.RunAsync(first.Continuation!, CancellationToken.None); // the caller still has budget: the scan goes on, not from the start

        Assert.Equal((At, (PaymentReconciliationCandidateKey?)cursor, 2), (spy.Reads[^1].AsOf, spy.Reads[^1].After, spy.Reads[^1].Limit));
        Assert.Equal([attempts[2].AttemptId, attempts[3].AttemptId], Seen([second]));
        Assert.Equal(new PaymentReconciliationScanContinuation(At, new PaymentReconciliationCandidateKey(attempts[3].ExpiresAtUtc, attempts[3].AttemptId)), second.Continuation);
        Assert.Equal(2, spy.Reads.Count);
        Assert.Equal(attempts.Select(attempt => attempt.ProviderReference).Concat([attempts[0].ProviderReference, attempts[1].ProviderReference]).Order(), gateway.Calls.Order()); // the scan asked each once, the two retried items once more
    }
}
