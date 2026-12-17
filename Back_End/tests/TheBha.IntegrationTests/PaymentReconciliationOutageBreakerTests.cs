using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-RECON-OUTAGE-BREAKER (a partial of the page runner's class: its fixtures, the manual clock, the scopes and the rigs of the phases). B is the counting rule of <see cref="PaymentReconciliationOutageBreaker"/> alone and through the real runner;
/// R the retry phase (the fifth answer ends it, an answer that is discarded counts for nothing, a cancellation wins); S the scan (a full and a short page cut into a prefix, the cursor on the last candidate HANDLED, no further page, the pass not closed, the resume);
/// C the budgets and the cancellation at the moment of the threshold and a scope that fails after a prefix; G the money path on PostgreSQL: commits, then a run of unavailable answers, a stop, and the resume after the last key in new scopes. A fake clock and hooks, never a sleep;
/// synthetic data, no provider, credential or network.
/// </summary>
public sealed partial class PaymentReconciliationPageRunnerTests
{
    private static readonly TimeSpan SoftLeft = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan HardLeft = TimeSpan.FromSeconds(180);

    // ---------- fixtures of the breaker ----------

    private static PaymentReconciliationLookupOutcome OutcomeOf(char code) => code switch
    {
        'U' => PaymentReconciliationLookupOutcome.Unavailable,
        'P' => PaymentReconciliationLookupOutcome.Processed,
        'F' => PaymentReconciliationLookupOutcome.Failed,
        'N' => PaymentReconciliationLookupOutcome.NoGateway,
        'W' => PaymentReconciliationLookupOutcome.WindowEnded,
        _ => throw new ArgumentOutOfRangeException(nameof(code))
    };

    private static string[] Tokens(string script) => script.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Candidates written as "aU bP": the first letter is the provider (a, b: two gateways, n: none), the second what the provider does at that question (U unavailable, P answers with no charge, F fails in another way).</summary>
    private sealed class OutageRig : IDisposable
    {
        public OutageRig(PaymentReconciliationPageRunnerTests owner, string script)
        {
            var tokens = Tokens(script);
            Candidates = [.. tokens.Select((token, i) => new PaymentReconciliationCandidate(
                Guid.Parse($"00000000-0000-0000-0000-{i:D12}"), token[0] switch { 'a' => "fake-test", 'b' => "other-test", _ => "none-test" }, $"ref_{i}", PaymentAttemptStatus.Cancelled, PassAsOf.AddDays(-1).AddMinutes(i)))];
            Factory = owner.Factory;
            Factory.Clock.UtcNow = PassAsOf;
            Clock = new ManualClock { Wall = PassAsOf };
            A = new FakeReferenceLookupGateway(owner.Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>());
            B = new FakeReferenceLookupGateway(owner.Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>()) { Provider = "other-test" };
            foreach (var gateway in new[] { A, B })
            {
                gateway.BeforeAnswer = (reference, _) => tokens[int.Parse(reference["ref_".Length..])][1] switch
                {
                    'U' => throw new PaymentGatewayUnavailableException(),
                    'F' => throw new InvalidOperationException("synthetic gateway failure"),
                    _ => Task.CompletedTask
                };
            }

            Scopes = owner.ScopesFor([A, B], Spy, _ => new StubReader(Candidates, true));
        }

        public PostgreSqlWebApplicationFactory Factory { get; }

        public IReadOnlyList<PaymentReconciliationCandidate> Candidates { get; }

        public ManualClock Clock { get; }

        public FakeReferenceLookupGateway A { get; }

        public FakeReferenceLookupGateway B { get; }

        public SpyReader Spy { get; } = new();

        public Scopes Scopes { get; }

        public int Asked => A.Calls.Length + B.Calls.Length;

        public void Dispose() => Scopes.Dispose();
    }

    private static Task<PaymentReconciliationScanCycleResult> Scan(Scopes scopes, TimeProvider clock, PaymentReconciliationScanContinuation start, PaymentReconciliationOutageBreaker? breaker, CancellationToken cancellationToken = default) =>
        Cycle(scopes, clock).RunAsync(start, SoftLeft, HardLeft, cancellationToken, breaker);

    private static PaymentReconciliationScanContinuation FromStart => new(PassAsOf, null);

    private static IEnumerable<PaymentReconciliationCandidateKey> KeysOf(IEnumerable<PaymentReconciliationCandidate> candidates) => candidates.Select(candidate => candidate.Key);

    // ---------- B: the counting rule ----------

    [Theory]
    [InlineData("aU aU aU aU", 0)]
    [InlineData("aU aU aU aU aU", 5)]
    [InlineData("aU aU aU aU aP aU", 0)] // an answer clears the count
    [InlineData("aU aU aU aF aN aW aU aU", 8)] // Failed and what asked nobody neither count nor clear
    [InlineData("aU bU aU bU aU bU aU bU", 0)] // four of each, apart
    [InlineData("aU bU aU bU aU bU aU bU aU", 9)]
    [InlineData("aU aU aU aU bP aU", 6)] // another provider's answer clears nothing of this one
    [InlineData("aU aU aU aU aU aP", 5)] // open for good: nothing after the fifth counts
    public void The_breaker_opens_on_the_fifth_unavailable_in_a_row_of_one_provider_and_stays_open(string script, int opensAt)
    {
        var breaker = new PaymentReconciliationOutageBreaker();
        var opened = 0;
        var answers = Tokens(script).Select(token => (token[0].ToString(), new PaymentReconciliationLookupResult(OutcomeOf(token[1])))).ToList();
        for (var i = 0; i < answers.Count; i++)
        {
            if (breaker.Observe(answers[i].Item1, answers[i].Item2) && opened == 0)
            {
                opened = i + 1;
            }
        }

        Assert.Equal(opensAt, opened);
        Assert.Equal(opensAt > 0, breaker.IsOpen);
        Assert.Equal(opensAt > 0, PaymentReconciliationOutageBreaker.Opens(answers)); // the worker counts the answers it was given by the same rule
        Assert.False(new PaymentReconciliationOutageBreaker().IsOpen); // a new cycle makes a new breaker
    }

    [Theory]
    [InlineData("aU aU aU aU", false, 4)]
    [InlineData("aU aU aU aU aU aU", true, 5)] // the sixth is not handled
    [InlineData("aU aU aU aU aP aU", false, 6)]
    [InlineData("aU aU aU aF aU aU", true, 6)] // Failed neither counts nor clears
    [InlineData("aU aU aU nU aU aU", true, 6)] // no gateway: nobody was asked
    [InlineData("aU bU aU bU aU bU aU bU", false, 8)] // two providers, four of each
    [InlineData("aU bU aU bU aU bU aU bU aU aU", true, 9)]
    [InlineData("aU aU aU aU bP aU", true, 6)] // another provider's answer clears nothing of this one
    public async Task Through_the_real_runner_the_fifth_unavailable_of_one_provider_ends_the_page_and_the_pass_is_not_closed(string script, bool opens, int handled)
    {
        using var rig = new OutageRig(this, script);
        var breaker = new PaymentReconciliationOutageBreaker();

        var result = await Scan(rig.Scopes, rig.Clock, FromStart, breaker);

        Assert.Equal(opens, breaker.IsOpen);
        Assert.Equal(Tokens(script).Take(handled).Count(token => token[0] != 'n'), rig.Asked); // a candidate of a provider nobody serves is handled and asks nobody
        Assert.Equal(rig.Candidates.Take(handled).Select(candidate => candidate.AttemptId), Seen([result]));
        if (opens)
        {
            Assert.Equal(PaymentReconciliationScanCycleEnd.OutageBreakerOpened, result.End);
            Assert.True(result.Pages.Single().StoppedByOutage);
            Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[handled - 1].Key), result.Continuation); // the last candidate HANDLED, a short page included
        }
        else
        {
            Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, result.End);
            Assert.Null(result.Continuation);
        }

        Assert.Null(result.Failure);
    }

    [Fact]
    public async Task A_new_cycle_starts_with_a_new_counter_four_answers_in_each_of_two_cycles_never_open_it()
    {
        using var rig = CycleRig(4);
        AllUnavailable(rig);
        var both = Both(rig.Scopes, rig.Clock);

        var first = await both.RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);
        var second = await both.RunAsync(first.State, CancellationToken.None); // nothing is due yet: the scan of the next pass asks the same four again

        Assert.Equal([false, false], [first.OutageOpened, second.OutageOpened]);
        Assert.Equal([PaymentReconciliationScanCycleEnd.PassFinished, PaymentReconciliationScanCycleEnd.PassFinished], [first.Scan!.End, second.Scan!.End]);
        Assert.Equal(8, rig.Gateway.Calls.Length);
    }

    [Fact]
    public async Task The_retry_phase_and_the_scan_of_one_cycle_make_one_run_and_the_fifth_answer_is_the_last_one_asked()
    {
        using var rig = CycleRig(10);
        AllUnavailable(rig);
        var state = StateOf(DueNow(rig, 0), DueNow(rig, 1), DueNow(rig, 2));

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(state, CancellationToken.None);

        Assert.Equal(3, result.Retry.Updates.Count);
        Assert.Equal(PaymentReconciliationScanCycleEnd.OutageBreakerOpened, result.Scan!.End); // three from the retry phase, two from the scan
        var prefix = Assert.Single(result.Scan.Pages);
        Assert.Equal(rig.Candidates.Take(2), prefix.Entries.Select(entry => entry.Candidate));
        Assert.True(prefix.StoppedByOutage);
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[1].Key), result.State.Continuation);
        Assert.True(result.OutageOpened);
        Assert.Equal(5, rig.Gateway.Calls.Length);
    }

    [Fact]
    public async Task Without_a_breaker_a_page_is_handled_whole_as_before_and_an_open_breaker_starts_nothing_in_any_part()
    {
        using var rig = CycleRig(60);
        AllUnavailable(rig);

        var whole = await Scan(rig.Scopes, rig.Clock, FromStart, null);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, whole.End);
        Assert.Equal([50, 10], whole.Pages.Select(page => page.Entries.Count)); // sixty unavailable answers, every page whole
        Assert.DoesNotContain(whole.Pages, page => page.StoppedByOutage);
        var callsBefore = rig.Gateway.Calls.Length;
        var readsBefore = rig.Spy.Reads.Count;
        var open = new PaymentReconciliationOutageBreaker();
        foreach (var _ in Enumerable.Range(0, 5))
        {
            open.Observe("fake-test", Unreachable);
        }

        var scan = await Scan(rig.Scopes, rig.Clock, new(PassAsOf, rig.Candidates[9].Key), open);
        var retry = await new PaymentReconciliationRetryFirstPhase(rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>(), rig.Clock).RunAsync([DueNow(rig, 3)], SoftLeft, HardLeft, CancellationToken.None, open);
        await using var scope = rig.Scopes.Provider.CreateAsyncScope();
        var page = await scope.ServiceProvider.GetRequiredService<PaymentReconciliationPageRunner>().RunAsync(PassAsOf, rig.Candidates[9].Key, 50, CancellationToken.None, open);

        Assert.Equal((PaymentReconciliationScanCycleEnd.OutageBreakerOpened, 0, new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[9].Key)), (scan.End, scan.Pages.Count, scan.Continuation));
        Assert.Equal((PaymentReconciliationRetryPhaseEnd.OutageBreakerOpened, 0), (retry.End, retry.Updates.Count));
        Assert.Equal((0, rig.Candidates[9].Key, true), (page.Entries.Count, page.Next, page.StoppedByOutage));
        Assert.Equal((callsBefore, readsBefore), (rig.Gateway.Calls.Length, rig.Spy.Reads.Count)); // not one read, not one question
    }

    // ---------- R: the retry phase ----------

    [Fact]
    public async Task The_fifth_unavailable_in_the_retry_phase_keeps_the_five_updates_asks_no_sixth_skips_the_scan_and_leaves_the_rest_as_they_were()
    {
        using var rig = CycleRig(30);
        AllUnavailable(rig);
        var continuation = new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[20].Key);
        var mark = rig.Candidates[25];
        var items = Enumerable.Range(0, 8).Select(i => DueNow(rig, i)).ToList();
        var state = new PaymentReconciliationCycleState(continuation, items, [mark]);
        var wall = rig.Clock.Wall!.Value;

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(state, CancellationToken.None);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.OutageBreakerOpened, result.Retry.End);
        Assert.Equal(rig.Candidates.Take(5).Select(candidate => candidate.AttemptId), result.Retry.Updates.Select(update => update.Item.AttemptId));
        Assert.Equal(rig.Candidates.Take(5).Select(candidate => candidate.ProviderReference), rig.Gateway.Calls); // no sixth question
        Assert.Null(result.Scan);
        Assert.Equal(PaymentReconciliationCycleScanSkip.OutageBreakerOpen, result.ScanSkipped);
        Assert.True(result.OutageOpened);
        Assert.Empty(rig.Spy.Reads);
        Assert.Equal(continuation, result.State.Continuation); // the pass keeps its cursor and its AsOfUtc
        Assert.Equal([mark], result.State.Exhausted);
        Assert.Equal(items.Skip(5), result.State.Retries.Skip(5)); // the three that did not run: same due time, same counter
        Assert.All(result.State.Retries.Take(5), item => Assert.Equal((Unavailable, 1, wall + TimeSpan.FromMinutes(2)), (item.Group, item.RetriesDone, item.DueAtUtc)));
    }

    [Fact]
    public async Task An_answer_the_phase_discards_for_the_hard_deadline_counts_for_nothing_so_it_does_not_open_the_breaker()
    {
        using var rig = Rig(5);
        var calls = 0;
        rig.Gateway.BeforeAnswer = (_, _) =>
        {
            if (++calls == 5)
            {
                rig.Clock.Advance(TimeSpan.FromSeconds(25)); // the fifth answer comes back after the phase's own 24 s
            }

            throw new PaymentGatewayUnavailableException();
        };
        var breaker = new PaymentReconciliationOutageBreaker();

        var result = await new PaymentReconciliationRetryFirstPhase(rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>(), rig.Clock).RunAsync(rig.DueItems, SoftLeft, HardLeft, CancellationToken.None, breaker);

        Assert.Equal(PaymentReconciliationRetryPhaseEnd.PhaseBudgetUsed, result.End);
        Assert.Equal(4, result.Updates.Count); // late answer discarded (#236 C1)
        Assert.False(breaker.IsOpen);
    }

    [Fact]
    public async Task A_cancellation_of_the_caller_seen_when_the_fifth_scope_is_released_wins_over_the_threshold()
    {
        using var rig = Rig(8);
        AllUnavailable(rig);
        using var caller = new CancellationTokenSource();
        rig.Scopes.WhileReleasing = number =>
        {
            if (number == 5)
            {
                caller.Cancel();
            }

            return Task.CompletedTask;
        };
        var breaker = new PaymentReconciliationOutageBreaker();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PaymentReconciliationRetryFirstPhase(rig.Scopes.Provider.GetRequiredService<IServiceScopeFactory>(), rig.Clock).RunAsync(rig.DueItems, SoftLeft, HardLeft, caller.Token, breaker));

        Assert.False(breaker.IsOpen); // the answer was not accepted
        Assert.Equal(5, rig.Gateway.Calls.Length);
    }

    // ---------- S: the scan ----------

    [Fact]
    public async Task The_fifth_unavailable_on_a_full_page_gives_the_prefix_and_the_cursor_of_the_last_candidate_handled_and_the_resume_reads_the_rest_with_the_same_asOf()
    {
        using var rig = CycleRig(120);
        AllUnavailable(rig);

        var first = await Scan(rig.Scopes, rig.Clock, FromStart, new PaymentReconciliationOutageBreaker());

        Assert.Equal(PaymentReconciliationScanCycleEnd.OutageBreakerOpened, first.End);
        Assert.Null(first.Failure);
        var prefix = Assert.Single(first.Pages);
        Assert.Equal(rig.Candidates.Take(5), prefix.Entries.Select(entry => entry.Candidate));
        Assert.Equal(rig.Candidates[4].Key, prefix.Next); // the last candidate handled, not the last one read (the page held fifty)
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[4].Key), first.Continuation);
        Assert.Equal(1, rig.Spy.Reads.Count); // no next page
        Assert.Equal(5, rig.Gateway.Calls.Length);

        Answer(rig.Gateway, _ => null); // the provider is back
        var second = await Scan(rig.Scopes, rig.Clock, first.Continuation!, new PaymentReconciliationOutageBreaker());

        Assert.Equal(PaymentReconciliationScanCycleEnd.CountBudgetUsed, second.End);
        Assert.Equal([(PassAsOf, (PaymentReconciliationCandidateKey?)null, 50), (PassAsOf, rig.Candidates[4].Key, 50), (PassAsOf, rig.Candidates[54].Key, 50)], rig.Spy.Reads);
        Assert.Equal(Enumerable.Range(0, 105).Select(i => $"ref_{i}"), rig.Gateway.Calls); // each candidate once, in order: those read and not asked are asked now
    }

    [Fact]
    public async Task The_fifth_unavailable_on_a_short_page_does_not_end_the_pass_and_the_next_call_finds_the_page_empty()
    {
        using var rig = CycleRig(5);
        AllUnavailable(rig);

        var first = await Scan(rig.Scopes, rig.Clock, FromStart, new PaymentReconciliationOutageBreaker());

        Assert.Equal(PaymentReconciliationScanCycleEnd.OutageBreakerOpened, first.End); // not PassFinished although the page was short
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[4].Key), first.Continuation);

        var second = await Scan(rig.Scopes, rig.Clock, first.Continuation!, new PaymentReconciliationOutageBreaker());

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, second.End);
        Assert.Null(second.Continuation);
        Assert.Equal(0, second.CandidatesRead);
        Assert.Equal(5, rig.Gateway.Calls.Length); // nobody asked twice
    }

    [Fact]
    public async Task A_prefix_enters_the_state_by_the_admission_rules_keeps_the_exhausted_marks_and_the_next_cycle_resumes_with_the_same_asOf()
    {
        using var rig = CycleRig(30);
        AllUnavailable(rig);
        var mark = rig.Candidates[10];
        var both = Both(rig.Scopes, rig.Clock);

        var first = await both.RunAsync(new(null, [], [mark]), CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.OutageBreakerOpened, first.Scan!.End);
        Assert.Null(first.ScanSkipped);
        Assert.True(first.OutageOpened);
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[4].Key), first.State.Continuation);
        Assert.Equal([mark], first.State.Exhausted); // the pass is not closed: the marks stay
        Assert.Equal(rig.Candidates.Take(5), first.State.Retries.Select(item => item.Candidate));
        Assert.All(first.State.Retries, item => Assert.Equal((Unavailable, 0, rig.Clock.Wall!.Value + Soon), (item.Group, item.RetriesDone, item.DueAtUtc)));

        Answer(rig.Gateway, _ => null);
        rig.Clock.Advance(TimeSpan.FromSeconds(31));
        var second = await both.RunAsync(first.State, CancellationToken.None);

        Assert.Equal(5, second.Retry.Updates.Count); // the five are due and asked first
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, second.Scan!.End);
        Assert.Equal([(PassAsOf, (PaymentReconciliationCandidateKey?)null, 50), (PassAsOf, rig.Candidates[4].Key, 50)], rig.Spy.Reads);
        Assert.Empty(second.State.Exhausted); // the pass ended now
        Assert.False(second.OutageOpened);
    }

    [Theory]
    [InlineData("candidates")]
    [InlineData("pages")]
    public async Task A_prefix_on_the_last_page_or_the_last_candidates_the_cycle_may_take_is_reported_as_the_outage_and_not_as_a_used_up_count_budget(string limit)
    {
        using var rig = CycleRig(60);
        AllUnavailable(rig);
        var options = limit == "candidates"
            ? new PaymentReconciliationScanCycleOptions { PageSize = 5, MaxCandidates = 5 }
            : new PaymentReconciliationScanCycleOptions { MaxPageReads = 1 };

        var result = await Cycle(rig.Scopes, rig.Clock, options).RunAsync(FromStart, SoftLeft, HardLeft, CancellationToken.None, new PaymentReconciliationOutageBreaker());

        Assert.Equal(PaymentReconciliationScanCycleEnd.OutageBreakerOpened, result.End);
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[4].Key), result.Continuation);
    }

    // ---------- C: the budgets and the cancellation at the threshold ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancellation_of_the_caller_seen_when_the_scope_of_the_prefix_is_released_is_raised_also_with_the_hard_budget_in_the_same_moment(bool withHard)
    {
        using var rig = CycleRig(60);
        AllUnavailable(rig);
        using var caller = new CancellationTokenSource();
        rig.Scopes.WhileReleasing = _ =>
        {
            caller.Cancel();
            if (withHard)
            {
                rig.Clock.Advance(PaymentReconciliationCycle.Deadline);
            }

            return Task.CompletedTask;
        };
        var breaker = new PaymentReconciliationOutageBreaker();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Scan(rig.Scopes, rig.Clock, FromStart, breaker, caller.Token));

        Assert.Equal(5, rig.Gateway.Calls.Length);
    }

    [Fact]
    public async Task The_hard_budget_that_passes_while_the_scope_of_the_prefix_is_released_keeps_the_prefix_and_its_cursor_reports_the_deadline_and_still_signals_the_outage()
    {
        using var rig = CycleRig(60);
        AllUnavailable(rig);
        rig.Scopes.WhileReleasing = _ =>
        {
            rig.Clock.Advance(PaymentReconciliationCycle.Deadline);
            return Task.CompletedTask;
        };

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.DeadlineReached, result.Scan!.End);
        Assert.Null(result.Scan.Failure);
        Assert.Equal(5, Assert.Single(result.Scan.Pages).Entries.Count);
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[4].Key), result.State.Continuation);
        Assert.Equal(5, result.State.Retries.Count);
        Assert.True(result.OutageOpened); // for the pace of the worker
    }

    [Fact]
    public async Task The_hard_budget_before_the_threshold_cuts_the_page_and_keeps_the_pages_accepted_before_it_without_opening_the_breaker()
    {
        using var rig = CycleRig(120);
        rig.Gateway.BeforeAnswer = (reference, _) =>
        {
            var number = int.Parse(reference["ref_".Length..]);
            if (number == 52)
            {
                rig.Clock.Advance(PaymentReconciliationCycle.Deadline); // the third question of the second page
            }

            return number >= 50 ? throw new PaymentGatewayUnavailableException() : Task.CompletedTask;
        };
        var breaker = new PaymentReconciliationOutageBreaker();

        var result = await Scan(rig.Scopes, rig.Clock, FromStart, breaker);

        Assert.Equal(PaymentReconciliationScanCycleEnd.DeadlineReached, result.End);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Failure);
        Assert.Equal(50, Assert.Single(result.Pages).Entries.Count); // the first page, whole
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[49].Key), result.Continuation);
        Assert.False(breaker.IsOpen);
    }

    [Fact]
    public async Task A_scope_that_fails_when_it_is_released_after_a_prefix_loses_that_prefix_keeps_the_earlier_page_and_the_outage_is_still_signalled()
    {
        using var rig = CycleRig(120);
        rig.Gateway.BeforeAnswer = (reference, _) => int.Parse(reference["ref_".Length..]) >= 50 ? throw new PaymentGatewayUnavailableException() : Task.CompletedTask;
        rig.Scopes.WhileReleasing = number => number == 2 ? throw new InvalidOperationException("synthetic scope failure") : Task.CompletedTask;

        var result = await Both(rig.Scopes, rig.Clock).RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PageFaulted, result.Scan!.End);
        Assert.IsType<InvalidOperationException>(result.Scan.Failure);
        Assert.Equal(50, Assert.Single(result.Scan.Pages).Entries.Count); // the page accepted before it
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, rig.Candidates[49].Key), result.State.Continuation); // the prefix moved nothing: replay from the input cursor of that page
        Assert.DoesNotContain(rig.Candidates[50], result.State.Retries.Select(item => item.Candidate));
        Assert.True(result.OutageOpened);
    }

    // ---------- G: the money path on PostgreSQL ----------

    [Fact]
    public async Task Commits_then_five_unavailable_stop_the_cycle_and_a_new_cycle_in_new_scopes_resumes_after_the_last_key_without_skipping_or_writing_twice()
    {
        var attempts = await AttemptsAsync(["Expired", "Cancelled", "Cancelled", "Cancelled", "Cancelled", "Cancelled", "Cancelled", "Cancelled"]); // one booking, then the run of five, then two candidates behind it that settle as UnderReview
        var gateway = Gateway(attempts, 0, 6, 7);
        var down = true;
        var unavailable = attempts.Skip(1).Take(5).Select(attempt => attempt.ProviderReference).ToHashSet();
        gateway.BeforeAnswer = (reference, _) => down && unavailable.Contains(reference) ? throw new PaymentGatewayUnavailableException() : Task.CompletedTask;
        var spy = new SpyReader();
        var clock = new ManualClock { Wall = At };
        PaymentReconciliationCycleResult first;
        using (var scopes = ScopesFor([gateway], spy))
        {
            first = await Both(scopes, clock).RunAsync(PaymentReconciliationCycleState.Empty, CancellationToken.None);
        }

        Assert.Equal(PaymentReconciliationScanCycleEnd.OutageBreakerOpened, first.Scan!.End);
        Assert.True(first.OutageOpened);
        Assert.Equal([.. attempts.Take(6).Select(attempt => attempt.ProviderReference)], gateway.Calls); // the two candidates read after the fifth were not asked
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await CountAsync("PaymentTransactions")));
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" IN ('{Txn(6)}', '{Txn(7)}') """)); // the two read and not asked wrote nothing
        await AssertBookingsAsync(1);
        var rows = await RowsAsync([Txn(0)], attempts.Take(1));
        var observed = await FirstObservedAsync(Txn(0));
        var cursor = Assert.IsType<PaymentReconciliationScanContinuation>(first.State.Continuation);
        Assert.Equal(attempts[5].AttemptId, cursor.After!.AttemptId); // the last candidate handled
        Assert.Equal(5, first.State.Retries.Count);
        await AssertQuietAsync(); // the cycle stopped on purpose and holds nothing

        down = false;
        clock.Advance(TimeSpan.FromSeconds(31));
        var (second, reads) = await ResumeAsync(gateway, clock, first.State);

        Assert.Equal(5, second.Retry.Updates.Count);
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, second.Scan!.End);
        Assert.Equal(At, reads[0].AsOf); // the same asOf as the cursor it resumed
        Assert.Equal(cursor.After, reads[0].After);
        var asked = gateway.Calls;
        Assert.Equal([.. attempts.Take(6).Select(attempt => attempt.ProviderReference)], asked.Take(6));
        Assert.Equal([.. attempts.Skip(1).Take(5).Select(attempt => attempt.ProviderReference).Order()], asked.Skip(6).Take(5).Order()); // the five retries first (their order is the phase's: due time, then attempt id)
        Assert.Equal([attempts[6].ProviderReference, attempts[7].ProviderReference], asked.Skip(11)); // then the two candidates that were read and not asked: none skipped, none asked twice by the scan
        Assert.Equal(3, await CountAsync("PaymentTransactions"));
        Assert.Equal(3, await CountAsync("PaymentChargeEvidence"));
        Assert.Equal(("UnderReview|AttemptTerminal|-", "UnderReview|AttemptTerminal|-"), (await ChargeAsync(Txn(6)), await ChargeAsync(Txn(7))));
        await AssertBookingsAsync(1); // no second booking, none for the transaction handled once already
        Assert.Equal(rows, await RowsAsync([Txn(0)], attempts.Take(1)));
        Assert.Equal(observed, await FirstObservedAsync(Txn(0)));
        await AssertQuietAsync();
    }

    private async Task<(PaymentReconciliationCycleResult Result, List<(DateTimeOffset AsOf, PaymentReconciliationCandidateKey? After, int Limit)> Reads)> ResumeAsync(
        FakeReferenceLookupGateway gateway, ManualClock clock, PaymentReconciliationCycleState state)
    {
        var spy = new SpyReader();
        using var scopes = ScopesFor([gateway], spy); // new scopes, new contexts
        return (await Both(scopes, clock).RunAsync(state, CancellationToken.None), spy.Reads);
    }
}
