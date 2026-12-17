using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 one reconciliation cycle (a partial of the page runner's class: its fixtures, the manual clock, the scopes and the rig of the retry phase). P is the retry state as pure transitions; B the budgets and the order of the two phases on a manual monotonic clock with barriers
/// and hooks, never a sleep; M several calls of one pass; G the money path on PostgreSQL with a fake provider: a retry kept from the scan and asked first when it is due, a failure in the middle of a page and a cancellation right after a commit, each followed by the replay in new scopes.
/// Synthetic data, no provider, credential or network.
/// </summary>
public sealed partial class PaymentReconciliationPageRunnerTests
{
    private const PaymentReconciliationRetryGroup FailedGroup = PaymentReconciliationRetryGroup.Failed;
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    // ---------- fixtures of the cycle ----------

    private static PaymentReconciliationCycle Both(Scopes scopes, TimeProvider clock)
    {
        var factory = scopes.Provider.GetRequiredService<IServiceScopeFactory>();
        return new(new PaymentReconciliationRetryFirstPhase(factory, clock), new PaymentReconciliationScanCycle(factory, clock), clock);
    }

    private static PaymentReconciliationRetryItem Item(PaymentReconciliationCandidate candidate, PaymentReconciliationRetryGroup group, DateTimeOffset due, int done = 0) => new(candidate, group, due, done);

    private static PaymentReconciliationCycleState StateOf(params PaymentReconciliationRetryItem[] items) => new(null, items, []);

    private static PaymentReconciliationPageEntry Entry(PaymentReconciliationCandidate candidate, PaymentReconciliationLookupResult result) => new(candidate, result);

    private static PaymentReconciliationLookupResult Finished => Lookup(PaymentReconciliationLookupOutcome.Processed);

    /// <summary>Candidates in memory behind the real runner and lookup (a fake provider that finds no charge), a manual clock at <see cref="PassAsOf"/> and the attempts the lookup finds again.</summary>
    private RetryRig CycleRig(int count)
    {
        Factory.Clock.UtcNow = PassAsOf;
        var candidates = Candidates(count);
        var gateway = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>());
        var spy = new SpyReader();
        return new RetryRig(ScopesFor([gateway], spy, _ => new StubReader(candidates, true)), gateway, new ManualClock { Wall = PassAsOf }, candidates, spy);
    }

    private static PaymentReconciliationRetryItem DueNow(RetryRig rig, int index, int done = 0) => Item(rig.Candidates[index], Unavailable, rig.Clock.Wall!.Value, done);

    private static void AllUnavailable(RetryRig rig) => Answer(rig.Gateway, _ => new PaymentGatewayUnavailableException());

    /// <summary>Every question fails in another way (outcome Failed): the retry group is Failed and the outage breaker takes no notice of it.</summary>
    private static void AllFailing(RetryRig rig) => Answer(rig.Gateway, _ => new InvalidOperationException("synthetic gateway failure"));

    /// <summary>The time the FIRST question to the provider (the retry phase's) spends before it answers whole; later questions take none.</summary>
    private static void SpendInRetry(RetryRig rig, TimeSpan by)
    {
        var spent = false;
        rig.Gateway.BeforeAnswer = (_, _) =>
        {
            if (!spent)
            {
                spent = true;
                rig.Clock.Advance(by);
            }

            return Task.CompletedTask;
        };
    }

    /// <summary>Everything the state holds, as text: the records print every field.</summary>
    private static string Snapshot(PaymentReconciliationCycleState state) => $"{state.Continuation}#{string.Join(";", state.Retries)}#{string.Join(";", state.Exhausted)}";

    /// <summary>Cancels the caller (and spends <paramref name="spend"/>) when the first timer is made, which is the retry phase starting its budget: with nothing due, nothing in the phase looks at the token again, so only the cycle can see it.</summary>
    private sealed class CancelAtFirstTimer(ManualClock inner, CancellationTokenSource caller, TimeSpan spend) : TimeProvider
    {
        private bool _cancelled;

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (!_cancelled)
            {
                _cancelled = true;
                inner.Advance(spend);
                caller.Cancel();
            }

            return inner.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>Spends <paramref name="by"/> at the first wall-clock read after the retry phase started its budget: that read is the cycle's, taking the asOf of a new pass, so the scan is entered with the budget gone.</summary>
    private sealed class SpendWhenAsOfIsRead(ManualClock inner, TimeSpan by) : TimeProvider
    {
        private bool _armed;

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow()
        {
            if (_armed)
            {
                _armed = false;
                inner.Advance(by);
            }

            return inner.GetUtcNow();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _armed = true;
            return inner.CreateTimer(callback, state, dueTime, period);
        }
    }

    // ---------- P: the retry state as transitions ----------

    [Fact]
    public void The_state_copies_what_it_is_given_refuses_two_slots_for_one_attempt_and_cannot_be_changed_through_its_lists()
    {
        var c = RetryCandidates(3);
        var retries = new List<PaymentReconciliationRetryItem> { Item(c[0], Unavailable, At) };
        var marks = new List<PaymentReconciliationCandidate> { c[1] };

        var state = new PaymentReconciliationCycleState(null, retries, marks);
        retries.Add(Item(c[2], Unavailable, At));
        marks.Clear();

        Assert.Equal([c[0]], state.Retries.Select(item => item.Candidate));
        Assert.Equal([c[1]], state.Exhausted);
        Assert.Equal(2, state.Slots);
        Assert.True(((ICollection<PaymentReconciliationRetryItem>)state.Retries).IsReadOnly);
        Assert.True(((ICollection<PaymentReconciliationCandidate>)state.Exhausted).IsReadOnly);
        Assert.Throws<ArgumentException>(() => new PaymentReconciliationCycleState(null, [Item(c[0], Unavailable, At), Item(c[0], FailedGroup, At)], []));
        Assert.Throws<ArgumentException>(() => new PaymentReconciliationCycleState(null, [Item(c[0], Unavailable, At)], [c[0]]));
        Assert.Throws<ArgumentException>(() => new PaymentReconciliationCycleState(null, [], [c[1], c[1]]));
        Assert.Equal(200, PaymentReconciliationCycleState.MaxSlots);
    }

    [Theory]
    [InlineData(200, 0, true)]
    [InlineData(0, 200, true)]
    [InlineData(120, 80, true)] // exactly the cap is a valid state, whichever way it is split
    [InlineData(201, 0, false)] // over the cap through the active items
    [InlineData(0, 201, false)] // through the exhausted marks
    [InlineData(100, 101, false)] // through the two together
    public void A_state_holds_at_most_the_cap_of_slots_active_and_exhausted_together_and_one_over_is_refused_without_trimming(int active, int exhausted, bool accepted)
    {
        var c = RetryCandidates(201); // distinct attempts
        var retries = c.Take(active).Select(candidate => Item(candidate, Unavailable, At)).ToList();
        var marks = c.Skip(active).Take(exhausted).ToList();

        if (accepted)
        {
            var state = new PaymentReconciliationCycleState(null, retries, marks);

            Assert.Equal((active, exhausted), (state.Retries.Count, state.Exhausted.Count));
            return;
        }

        var refused = Assert.Throws<ArgumentException>(() => new PaymentReconciliationCycleState(null, retries, marks));
        Assert.Contains($"{PaymentReconciliationCycleState.MaxSlots} slots", refused.Message, StringComparison.Ordinal); // the shared cap is named
    }

    [Fact]
    public void A_candidate_with_no_slot_gets_an_item_with_no_retry_done_in_the_group_of_its_outcome_and_a_finished_outcome_gets_none()
    {
        var c = RetryCandidates(5);
        PaymentReconciliationPageEntry[] entries =
        [
            Entry(c[0], Unreachable), Entry(c[1], Failed), Entry(c[2], MoneyRetryLater), Entry(c[3], Lookup(PaymentReconciliationLookupOutcome.NoGateway)), Entry(c[4], Finished)
        ];

        var (state, rejected) = PaymentReconciliationCycleState.Empty.Admit(entries, At);

        Assert.Equal(0, rejected);
        Assert.Equal(
            [
                new PaymentReconciliationRetryItem(c[0], Unavailable, At.AddSeconds(30), 0), // the scan itself is not a retry
                new PaymentReconciliationRetryItem(c[1], FailedGroup, At.AddSeconds(30), 0),
                new PaymentReconciliationRetryItem(c[2], PaymentReconciliationRetryGroup.RetryLater, At.AddSeconds(10), 0)
            ],
            state.Retries);
        Assert.Empty(state.Exhausted);
    }

    [Fact]
    public void An_equal_candidate_keeps_its_due_time_and_counter_and_takes_the_group_of_the_new_outcome_and_one_past_the_table_of_that_group_becomes_an_exhausted_mark()
    {
        var c = RetryCandidates(3);
        var due = At.AddMinutes(7);
        var state = StateOf(Item(c[0], Unavailable, due, 1), Item(c[1], Unavailable, due, 2), Item(c[2], PaymentReconciliationRetryGroup.RetryLater, due, 2));
        var before = Snapshot(state);

        var (next, rejected) = state.Admit([Entry(c[0], Failed), Entry(c[1], Failed), Entry(c[2], Unreachable)], At.AddHours(1));

        Assert.Equal(0, rejected);
        Assert.Equal([Item(c[0], FailedGroup, due, 1), Item(c[2], Unavailable, due, 2)], next.Retries); // one retry done is inside the table of Failed (2), two are inside that of Unavailable (3)
        Assert.Equal([c[1]], next.Exhausted); // two retries done are past the table of Failed
        Assert.Equal(before, Snapshot(state));
    }

    [Fact]
    public void A_different_candidate_replaces_the_slot_an_exhausted_mark_included_and_an_outcome_that_ends_removes_whatever_slot_it_finds()
    {
        var c = RetryCandidates(6);
        var due = At.AddMinutes(7);
        var changed = c[0] with { Status = PaymentAttemptStatus.Expired };
        var other = c[1] with { ProviderReference = "ref_other" };
        var state = new PaymentReconciliationCycleState(
            null, [Item(c[0], Unavailable, due, 2), Item(c[2], Unavailable, due, 1), Item(c[3], Unavailable, due, 1)], [c[1], c[4]]);
        var now = At.AddHours(1);

        var (next, _) = state.Admit(
            [Entry(changed, Unreachable), Entry(other, Failed), Entry(c[2], Lookup(PaymentReconciliationLookupOutcome.NoGateway)), Entry(c[3], Finished), Entry(c[4], Finished), Entry(c[5], Finished)], now);

        Assert.Equal([Item(changed, Unavailable, now.AddSeconds(30)), Item(other, FailedGroup, now.AddSeconds(30))], next.Retries); // counter 0 again, the old due time and counter gone
        Assert.Empty(next.Exhausted);
    }

    [Fact]
    public void An_exhausted_candidate_stays_exhausted_when_the_scan_asks_for_a_retry_again_and_the_end_of_the_pass_clears_the_marks_and_keeps_the_active_items()
    {
        var c = RetryCandidates(2);
        var cursor = new PaymentReconciliationScanContinuation(PassAsOf, c[1].Key);
        var state = new PaymentReconciliationCycleState(cursor, [Item(c[1], Unavailable, At.AddMinutes(1), 1)], [c[0]]);

        var (next, rejected) = state.Admit([Entry(c[0], Unreachable)], At);
        var ended = next.WithoutExhausted();

        Assert.Equal(0, rejected);
        Assert.Equal([c[0]], next.Exhausted);
        Assert.Equal([c[1]], next.Retries.Select(item => item.Candidate)); // not given retries again in this pass
        Assert.Empty(ended.Exhausted);
        Assert.Equal(next.Retries, ended.Retries);
        Assert.Equal(cursor, ended.Continuation);
    }

    [Fact]
    public void The_cap_counts_active_and_exhausted_slots_together_turns_away_only_a_key_without_a_slot_and_still_updates_replaces_and_removes_the_slots_it_has()
    {
        var c = RetryCandidates(205);
        var state = new PaymentReconciliationCycleState(null, c.Take(150).Select(candidate => Item(candidate, Unavailable, At)), c.Skip(150).Take(49)); // 199 slots
        var changed = c[1] with { Status = PaymentAttemptStatus.Expired };

        var (next, rejected) = state.Admit(
            [Entry(c[199], Unreachable), Entry(c[200], Unreachable), Entry(c[2], Finished), Entry(c[201], Unreachable), Entry(c[202], Unreachable), Entry(changed, Failed), Entry(c[0], Failed)], At);

        Assert.Equal(2, rejected); // the 201st key and the 202nd; the one that came after a slot was freed was admitted
        Assert.Equal(PaymentReconciliationCycleState.MaxSlots, next.Slots);
        var kept = next.Retries.Select(item => item.Candidate).ToList();
        Assert.Contains(c[199], kept);
        Assert.Contains(c[201], kept);
        Assert.DoesNotContain(c[200], kept);
        Assert.DoesNotContain(c[202], kept);
        Assert.DoesNotContain(c[2], kept);
        Assert.Contains(changed, kept); // replaced at the cap
        Assert.Equal(FailedGroup, next.Retries.Single(item => item.AttemptId == c[0].AttemptId).Group); // updated at the cap
        Assert.Equal(199, state.Slots);
    }

    [Fact]
    public void A_slot_leaves_when_its_window_ends_at_the_exact_instant_and_stays_one_tick_before()
    {
        var gone = new PaymentReconciliationCandidate(Guid.Parse("00000000-0000-0000-0000-0000000000a1"), "fake-test", "ref_gone", PaymentAttemptStatus.Cancelled, At - PaymentChargeTriageRules.Window);
        var goneMark = gone with { AttemptId = Guid.Parse("00000000-0000-0000-0000-0000000000a2") };
        var open = gone with { AttemptId = Guid.Parse("00000000-0000-0000-0000-0000000000a3"), ExpiresAtUtc = At - PaymentChargeTriageRules.Window + TimeSpan.FromTicks(1) };
        var openMark = open with { AttemptId = Guid.Parse("00000000-0000-0000-0000-0000000000a4") };
        var state = new PaymentReconciliationCycleState(null, [Item(gone, Unavailable, At), Item(open, Unavailable, At)], [goneMark, openMark]);

        var next = state.Prune(At);

        Assert.Equal([open], next.Retries.Select(item => item.Candidate));
        Assert.Equal([openMark], next.Exhausted);
        Assert.Equal(4, state.Slots);
    }

    [Fact]
    public void What_the_retry_phase_finished_replaces_removes_or_exhausts_its_items_and_leaves_the_others_and_an_answer_for_a_stranger_is_refused()
    {
        var c = RetryCandidates(5);
        var due = At.AddMinutes(1);
        var items = new[] { Item(c[0], Unavailable, due, 0), Item(c[1], Unavailable, due, 0), Item(c[2], Unavailable, due, 2), Item(c[3], Unavailable, due, 0) };
        var state = new PaymentReconciliationCycleState(null, items, []);
        var again = Item(c[0], Unavailable, At.AddMinutes(2), 1);
        var retry = new PaymentReconciliationRetryPhaseResult(
            PaymentReconciliationRetryPhaseEnd.Completed,
            [
                new PaymentReconciliationRetryUpdate(items[0], Unreachable, again),
                new PaymentReconciliationRetryUpdate(items[1], Finished, null),
                new PaymentReconciliationRetryUpdate(items[2], Unreachable, null) // asked again but no retries left
            ]);

        var next = state.Apply(retry);

        Assert.Equal([again, items[3]], next.Retries);
        Assert.Equal([c[2]], next.Exhausted);
        Assert.Equal(items, state.Retries);
        Assert.Throws<ArgumentException>(() => state.Apply(new(PaymentReconciliationRetryPhaseEnd.Completed, [new PaymentReconciliationRetryUpdate(Item(c[4], Unavailable, due), Finished, null)])));
    }

    // ---------- B: the budgets and the order of the two phases ----------

    [Theory]
    [InlineData(109_999, PaymentReconciliationScanCycleEnd.CountBudgetUsed, 2)] // 10 s went to the retry phase: the scan has 110 s of the 120 s
    [InlineData(110_000, PaymentReconciliationScanCycleEnd.SoftBudgetPassed, 1)]
    [InlineData(169_999, PaymentReconciliationScanCycleEnd.SoftBudgetPassed, 1)] // and 170 s of the 180 s
    [InlineData(170_000, PaymentReconciliationScanCycleEnd.DeadlineReached, 1)]
    public async Task The_retry_phase_runs_first_and_the_scan_gets_the_soft_and_hard_budget_that_is_left_of_the_cycle(int insideFirstPageMilliseconds, PaymentReconciliationScanCycleEnd end, int reads)
    {
        using var rig = CycleRig(120);
        SpendInRetry(rig, TimeSpan.FromSeconds(10)); // an answer inside the phase's 24 s: it counts
        rig.Spy.AfterRead = () =>
        {
            if (rig.Spy.Reads.Count == 1)
            {
                rig.Clock.Advance(TimeSpan.FromMilliseconds(insideFirstPageMilliseconds));
            }

            return Task.CompletedTask;
        };

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(StateOf(DueNow(rig, 0)), CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Completed, result.Retry.End);
        Assert.Single(result.Retry.Updates);
        Assert.Equal(end, result.Scan!.End);
        Assert.Equal(reads, rig.Spy.Reads.Count);
        Assert.Equal("ref_0", rig.Gateway.Calls[0]); // the retry before the scan
        Assert.Equal(["made:1", "released:1"], rig.Scopes.Events.Take(2));
        Assert.Equal(PassAsOf.AddSeconds(10), rig.Spy.Reads[0].AsOf); // a new pass takes its asOf when the scan starts, not when the call did
    }

    [Theory]
    [InlineData(119_999, false, false)] // 1 ms of the soft budget is left: the scan starts
    [InlineData(120_000, false, true)]
    [InlineData(120_000, true, true)]
    [InlineData(179_999, true, true)]
    [InlineData(180_000, true, true)] // both are used: the hard one is the reason
    public async Task A_scan_is_not_started_when_the_retry_phase_left_no_soft_or_no_hard_budget_and_the_continuation_and_the_marks_stay_as_they_were(int spentMilliseconds, bool inAPass, bool skipped)
    {
        using var rig = CycleRig(3);
        SpendInRetry(rig, TimeSpan.FromMilliseconds(spentMilliseconds)); // the answer comes back whole after the phase's own 24 s: the item counts for nothing
        var cursor = inAPass ? new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[0].Key) : null;
        var item = DueNow(rig, 1);
        var state = new PaymentReconciliationCycleState(cursor, [item], [rig.Candidates[2]]);
        var before = Snapshot(state);

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(state, CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.PhaseBudgetUsed, result.Retry.End);
        Assert.Empty(result.Retry.Updates);
        Assert.Equal(before, Snapshot(state));
        if (!skipped)
        {
            Assert.Null(result.ScanSkipped);
            Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, result.Scan!.End);
            return;
        }

        Assert.Equal(spentMilliseconds >= 180_000 ? PaymentReconciliationCycleScanSkip.HardBudgetUsed : PaymentReconciliationCycleScanSkip.SoftBudgetUsed, result.ScanSkipped);
        Assert.Null(result.Scan);
        Assert.Empty(rig.Spy.Reads);
        Assert.Equal(["made:1", "released:1"], rig.Scopes.Events); // the retry's scope only: none for the scan
        Assert.Equal(before, Snapshot(result.State)); // the continuation (null stays null: no AsOfUtc was taken), the item with its due time and counter, the mark
    }

    [Fact]
    public async Task A_scan_entered_with_the_budget_gone_stops_before_its_first_page_and_a_pass_that_has_not_begun_keeps_no_asOf()
    {
        using var rig = CycleRig(3);

        var result = await Both(rig.Scopes, new SpendWhenAsOfIsRead(rig.Clock, TimeSpan.FromSeconds(120))).RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.SoftBudgetPassed, result.Scan!.End);
        Assert.Empty(result.Scan.Pages);
        Assert.Null(result.Scan.Failure);
        Assert.Null(result.State.Continuation); // the scan's continuation carries the asOf it was handed; the pass did not start
        Assert.Empty(rig.Spy.Reads);
        Assert.Empty(rig.Scopes.Events);
    }

    [Fact]
    public async Task The_hard_budget_in_the_second_page_keeps_the_first_page_its_entries_and_the_cursor_the_scan_gives()
    {
        using var rig = CycleRig(120);
        AllFailing(rig); // neither Unavailable nor Processed: the outage breaker (five Unavailable in a row) is not what this test is about
        rig.Spy.AfterRead = () =>
        {
            if (rig.Spy.Reads.Count == 2)
            {
                rig.Clock.Advance(PaymentReconciliationCycle.Deadline); // the second page has been read, its candidates not asked yet
            }

            return Task.CompletedTask;
        };

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.DeadlineReached, result.Scan!.End);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Scan.Failure);
        Assert.Single(result.Scan.Pages);
        Assert.Equal(rig.Candidates.Take(50), result.State.Retries.Select(item => item.Candidate)); // the finished page only, in order
        Assert.All(result.State.Retries, item => Assert.Equal((FailedGroup, 0, rig.Clock.Wall!.Value + Soon), (item.Group, item.RetriesDone, item.DueAtUtc)));
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[49].Key), result.State.Continuation); // the cursor of the page that was cut is the input one
        Assert.Equal(50, rig.Gateway.Calls.Length); // not one candidate of the cut page was asked
    }

    [Theory]
    [InlineData("between the phases")]
    [InlineData("while the retry's scope is released")]
    [InlineData("while the scan's scope is released")]
    [InlineData("with the hard budget in the same moment")]
    public async Task A_cancellation_of_the_caller_is_raised_wherever_it_is_seen_and_the_state_the_caller_handed_in_is_as_it_was(string where)
    {
        using var rig = CycleRig(3);
        using var caller = new CancellationTokenSource();
        TimeProvider clock = rig.Clock;
        var state = PaymentReconciliationCycleState.Empty;
        switch (where)
        {
            case "between the phases":
                clock = new CancelAtFirstTimer(rig.Clock, caller, PaymentReconciliationCycle.Deadline); // nothing is due: the phase returns whole, and the budget is gone too: without the token the scan would be skipped and the cycle answer
                break;
            case "while the retry's scope is released":
                state = StateOf(DueNow(rig, 0));
                rig.Scopes.WhileReleasing = number => number == 1 ? caller.CancelAsync() : Task.CompletedTask;
                break;
            case "while the scan's scope is released":
                rig.Scopes.WhileReleasing = number => number == 1 ? caller.CancelAsync() : Task.CompletedTask;
                break;
            default:
                rig.Spy.AfterRead = () =>
                {
                    rig.Clock.Advance(PaymentReconciliationCycle.Deadline);
                    return caller.CancelAsync();
                };
                break;
        }

        var before = Snapshot(state);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Both(rig.Scopes, clock).RunAsync(state, caller.Token));

        Assert.Equal(before, Snapshot(state));
        Assert.Equal(where == "between the phases" ? 0 : 1, rig.Scopes.Events.Count(e => e.StartsWith("made", StringComparison.Ordinal))); // none at all, the retry's one, or the scan's first
        Assert.Equal(where is "between the phases" or "while the retry's scope is released" ? 0 : 1, rig.Spy.Reads.Count); // no scan scope after a cancellation seen before it
    }

    [Fact]
    public async Task A_retry_phase_that_faulted_keeps_the_item_it_finished_reports_the_failure_and_the_scan_still_runs_with_the_slots_it_found()
    {
        using var rig = CycleRig(3);
        AllUnavailable(rig);
        rig.Spy.FailFindNumber = 2; // the second item's read again
        var second = DueNow(rig, 1);

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(StateOf(DueNow(rig, 0), second), CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.Faulted, result.Retry.End);
        Assert.IsType<InvalidOperationException>(result.Retry.Failure);
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, result.Scan!.End);
        var wall = rig.Clock.Wall!.Value;
        Assert.Equal(
            [Item(rig.Candidates[0], Unavailable, wall + TimeSpan.FromMinutes(2), 1), second with { DueAtUtc = wall + PaymentReconciliationCycle.RetryFaultDeferral }, Item(rig.Candidates[2], Unavailable, wall + Soon)],
            result.State.Retries); // the finished one moved on, the faulted one stayed (since the fault deferral: put off ten minutes, counter and group kept), the scan found both again and changed neither, and it admitted the third with no retry done
        Assert.Equal(["ref_0", "ref_0", "ref_1", "ref_2"], rig.Gateway.Calls);
    }

    // ---------- M: several calls of one pass ----------

    [Fact]
    public async Task The_pass_keeps_its_asOf_and_cursor_across_calls_a_full_page_then_an_empty_one_ends_it_and_only_the_next_scan_that_starts_takes_a_new_asOf()
    {
        using var rig = CycleRig(100);
        var both = Both(rig.Scopes, rig.Clock);

        var first = await both.RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        var second = await both.RunAsync(first.State, CancellationToken.None);
        rig.Clock.Advance(TimeSpan.FromMinutes(7));
        var third = await both.RunAsync(second.State, CancellationToken.None);

        var newAsOf = PassAsOf.AddMinutes(12);
        var keys = rig.Candidates.Select(candidate => (PaymentReconciliationCandidateKey?)candidate.Key).ToList();
        Assert.Equal(PaymentReconciliationScanCycleEnd.CountBudgetUsed, first.Scan!.End);
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[99].Key), first.State.Continuation);
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, second.Scan!.End); // the page after a full last page is empty
        Assert.Equal(0, second.Scan.CandidatesRead);
        Assert.Null(second.State.Continuation);
        Assert.Equal(PaymentReconciliationScanCycleEnd.CountBudgetUsed, third.Scan!.End);
        Assert.Equal([PassAsOf, PassAsOf, PassAsOf, newAsOf, newAsOf], rig.Spy.Reads.Select(read => read.AsOf));
        Assert.Equal([null, keys[49], keys[99], null, keys[49]], rig.Spy.Reads.Select(read => read.After));
    }

    [Fact]
    public async Task A_page_that_failed_moves_no_cursor_and_the_next_call_replays_it_from_the_cursor_it_was_handed_with_the_same_asOf_while_the_retries_it_kept_run_first()
    {
        using var rig = CycleRig(120);
        AllFailing(rig); // neither Unavailable nor Processed: the outage breaker (five Unavailable in a row) is not what this test is about
        rig.Spy.AfterRead = () =>
        {
            rig.Spy.FailRead = true; // the page after the first one fails
            return Task.CompletedTask;
        };
        var both = Both(rig.Scopes, rig.Clock);

        var first = await both.RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);
        rig.Spy.FailRead = false;
        rig.Spy.AfterRead = null;
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        var second = await both.RunAsync(first.State, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PageFaulted, first.Scan!.End);
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[49].Key), first.State.Continuation);
        Assert.Equal(50, first.State.Retries.Count); // the entries of the page that finished, not of the failed one
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, second.Scan!.End);
        Assert.All(rig.Spy.Reads, read => Assert.Equal(PassAsOf, read.AsOf)); // the same asOf although the clock moved
        Assert.Equal(
            [null, rig.Candidates[49].Key, rig.Candidates[49].Key, rig.Candidates[99].Key],
            rig.Spy.Reads.Select(read => read.After)); // the failed read, and then the same cursor again
        Assert.Equal(20, second.Retry.Updates.Count); // the phase ran its 20 first
        Assert.Equal(120, second.State.Retries.Count);
        Assert.Equal(20, second.State.Retries.Count(item => item.RetriesDone == 1)); // the 20 that ran as retries; the scan only added the candidates of the pages it read
    }

    [Fact]
    public async Task The_last_page_of_a_pass_is_handled_before_the_exhausted_marks_go_and_the_next_pass_may_give_the_marked_candidate_retries_again()
    {
        using var rig = CycleRig(30);
        AllFailing(rig); // neither Unavailable nor Processed: the outage breaker (five Unavailable in a row) is not what this test is about
        var marked = rig.Candidates[5];
        var both = Both(rig.Scopes, rig.Clock);

        var first = await both.RunAsync(new(null, [], [marked]), CancellationToken.None);
        var second = await both.RunAsync(first.State, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, first.Scan!.End);
        Assert.Equal(29, first.State.Retries.Count); // every candidate but the marked one
        Assert.DoesNotContain(marked, first.State.Retries.Select(item => item.Candidate));
        Assert.Empty(first.State.Exhausted);
        Assert.Null(first.State.Continuation);
        Assert.Equal(30, second.State.Retries.Count); // a new pass: the candidate has retries again, from 0
        Assert.Equal(0, second.State.Retries.Single(item => item.AttemptId == marked.AttemptId).RetriesDone);
        Assert.Empty(second.Retry.Updates); // nothing was due yet
    }

    [Fact]
    public async Task An_exhausted_candidate_is_not_asked_by_the_retry_phase_and_is_not_given_retries_by_the_scan_while_the_pass_goes_on()
    {
        using var rig = CycleRig(120);
        AllFailing(rig); // neither Unavailable nor Processed: the outage breaker (five Unavailable in a row) is not what this test is about
        var marked = rig.Candidates[0];

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(new(null, [], [marked]), CancellationToken.None);

        Assert.Empty(result.Retry.Updates);
        Assert.Equal(1, rig.Gateway.Calls.Count(reference => reference == "ref_0")); // the scan's own question only
        Assert.Equal([marked], result.State.Exhausted);
        Assert.DoesNotContain(marked, result.State.Retries.Select(item => item.Candidate));
        Assert.Equal(PaymentReconciliationScanCycleEnd.CountBudgetUsed, result.Scan!.End);
        Assert.NotNull(result.State.Continuation);
        Assert.Equal(0, result.RetryRejected);
    }

    [Fact]
    public async Task A_slot_whose_window_has_ended_is_dropped_before_the_retry_phase_and_one_that_ends_during_the_cycle_after_the_scan()
    {
        using var rig = CycleRig(3);
        var wall = rig.Clock.Wall!.Value;
        var gone = new PaymentReconciliationCandidate(Guid.Parse("00000000-0000-0000-0000-0000000000b1"), "fake-test", "ref_gone", PaymentAttemptStatus.Cancelled, wall - PaymentChargeTriageRules.Window);
        var closing = gone with { AttemptId = Guid.Parse("00000000-0000-0000-0000-0000000000b2"), ProviderReference = "ref_closing", ExpiresAtUtc = wall - PaymentChargeTriageRules.Window + TimeSpan.FromMinutes(1) };
        var closingMark = closing with { AttemptId = Guid.Parse("00000000-0000-0000-0000-0000000000b3"), ProviderReference = "ref_closing_mark" };
        rig.Spy.AfterRead = () =>
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(90)); // the window of the two "closing" ones ends while the scan runs
            return Task.CompletedTask;
        };
        var state = new PaymentReconciliationCycleState(null, [Item(gone, Unavailable, wall), Item(closing, Unavailable, wall.AddHours(1))], [closingMark]);

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(state, CancellationToken.None);

        Assert.Empty(result.Retry.Updates);
        Assert.DoesNotContain("ref_gone", rig.Gateway.Calls); // never handed to the phase
        Assert.Empty(result.State.Retries);
        Assert.Empty(result.State.Exhausted);
        Assert.Equal(3, state.Slots); // the input is as it was
    }

    // ---------- G: the money path on PostgreSQL, a fake provider ----------

    [Fact]
    public async Task An_unavailable_answer_of_the_scan_is_kept_and_asked_first_by_the_next_cycle_when_it_is_due_and_nothing_is_written_twice()
    {
        var attempts = await AttemptsAsync(["Expired"]);
        var gateway = Gateway(attempts, 0);
        var down = true;
        gateway.BeforeAnswer = (_, _) => down ? throw new PaymentGatewayUnavailableException() : Task.CompletedTask;
        var clock = new ManualClock { Wall = At };
        using var scopes = ScopesFor([gateway], new SpyReader());
        var both = Both(scopes, clock);

        var first = await both.RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, first.Scan!.End);
        var kept = Assert.Single(first.State.Retries);
        Assert.Equal((attempts[0].AttemptId, Unavailable, At.AddSeconds(30), 0), (kept.AttemptId, kept.Group, kept.DueAtUtc, kept.RetriesDone)); // from the scan: not a retry yet
        Assert.Equal(0, await CountAsync("PaymentTransactions"));

        down = false;
        clock.Advance(TimeSpan.FromSeconds(31));
        var second = await both.RunAsync(first.State, CancellationToken.None);

        Assert.Equal([attempts[0].ProviderReference, attempts[0].ProviderReference], gateway.Calls); // the retry, not the scan: the attempt is Confirmed by then and is no candidate
        Assert.Single(second.Retry.Updates);
        Assert.Empty(second.State.Retries);
        Assert.Equal(0, second.Scan!.CandidatesRead);
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await CountAsync("PaymentTransactions")));
        await AssertBookingsAsync(1);
        Assert.All(gateway.Probes, probe => Assert.Equal((0L, 0L), probe)); // no lock and no open transaction while the provider was asked
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_failure_in_the_middle_of_a_page_leaves_the_state_the_pass_began_with_and_the_replay_in_new_scopes_from_it_writes_nothing_twice()
    {
        var attempts = await AttemptsAsync(["Cancelled", "Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1, 2);
        var fail = new FailOnNth("INSERT INTO \"Reservations\"", 2); // the first booking goes through, the second fails
        var spy = new SpyReader();
        var clock = new ManualClock { Wall = At };
        using var scopes = ScopesFor([gateway], spy, null, null, fail);
        var both = Both(scopes, clock);

        var first = await both.RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);

        Assert.True(fail.Fired);
        Assert.Equal(PaymentReconciliationScanCycleEnd.PageFaulted, first.Scan!.End);
        Assert.Equal(new PaymentReconciliationScanContinuation(At, null), first.State.Continuation); // the pass began; no page moved the cursor
        Assert.Empty(first.State.Retries);
        Assert.Equal("UnderReview|AttemptTerminal|-", await ChargeAsync(Txn(0)));
        Assert.Equal(("Applied|-|-", "Confirmed", "Expired"), (await ChargeAsync(Txn(1)), await AttemptStatusAsync(attempts[1]), await AttemptStatusAsync(attempts[2])));
        await AssertBookingsAsync(1);
        var rows = await RowsAsync([Txn(0), Txn(1)], attempts.Take(2));
        var observed = (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)), await FirstObservedAsync(Txn(2)));

        Factory.Clock.UtcNow = At.AddHours(1);
        clock.Advance(TimeSpan.FromHours(1));
        var second = await both.RunAsync(first.State, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, second.Scan!.End);
        Assert.Equal(At, spy.Reads[^1].AsOf); // the same asOf after an hour, from the cursor the first call left (none)
        Assert.Null(spy.Reads[^1].After);
        Assert.Equal(("UnderReview|AttemptTerminal|-", "Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(0)), await ChargeAsync(Txn(2)), await AttemptStatusAsync(attempts[2])));
        Assert.Equal(3, await CountAsync("PaymentTransactions"));
        Assert.Equal(3, await CountAsync("PaymentChargeEvidence"));
        await AssertBookingsAsync(2); // one for each Expired attempt, none for a transaction handled twice
        Assert.Equal(rows, await RowsAsync([Txn(0), Txn(1)], attempts.Take(2)));
        Assert.Equal(observed, (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)), await FirstObservedAsync(Txn(2)))); // no first observation moved
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_cancellation_right_after_a_commit_is_raised_keeps_the_commit_and_the_state_handed_in_and_the_same_call_again_writes_nothing_twice()
    {
        var attempts = await AttemptsAsync(["Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);
        using var caller = new CancellationTokenSource();
        var hint = new Hint { OnPublish = () => caller.Cancel() }; // right after the first candidate's Tx D commit
        using var scopes = ScopesFor([gateway], new SpyReader(), null, hint);
        var both = Both(scopes, new ManualClock { Wall = At });
        var state = PaymentReconciliationCycleState.Empty;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => both.RunAsync(state, caller.Token));

        Assert.Equal([attempts[0].ProviderReference], gateway.Calls);
        Assert.Equal(("Applied|-|-", "Confirmed", "Expired"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await AttemptStatusAsync(attempts[1])));
        await AssertBookingsAsync(1);
        var rows = await RowsAsync([Txn(0)], attempts.Take(1));
        var observed = await FirstObservedAsync(Txn(0));

        hint.OnPublish = null;
        var again = await both.RunAsync(state, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, again.Scan!.End);
        Assert.Equal([attempts[0].ProviderReference, attempts[1].ProviderReference], gateway.Calls); // the settled attempt is no candidate any more
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(1)), await AttemptStatusAsync(attempts[1])));
        Assert.Equal(2, await CountAsync("PaymentTransactions"));
        await AssertBookingsAsync(2);
        Assert.Equal(rows, await RowsAsync([Txn(0)], attempts.Take(1)));
        Assert.Equal(observed, await FirstObservedAsync(Txn(0)));
        await AssertQuietAsync();
    }
}
