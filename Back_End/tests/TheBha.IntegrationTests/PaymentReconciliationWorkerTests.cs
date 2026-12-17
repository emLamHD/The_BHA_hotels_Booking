using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 reconciliation scheduler P1a, no database: the loop and the pacing of <see cref="PaymentReconciliationWorker"/> over a scripted cycle (the worker's one seam), with <see cref="WorkerTicks"/> deciding when a wait ends: no sleep, no clock.
/// L is the loop and the state it carries, F the faults at a position, O the outage count, C the stop, G the logs, W the real cycle behind the public constructor. What a cycle itself does with budgets, retries and pages is the cycle's own tests (#235 to #238).
/// </summary>
public sealed class PaymentReconciliationWorkerTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-17T03:00:00Z");
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);

    // ---------- fixtures ----------

    private sealed class Gauge
    {
        private int _current;
        private int _max;

        public int Max => Volatile.Read(ref _max);

        public IDisposable Enter()
        {
            var now = Interlocked.Increment(ref _current);
            int seen;
            while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen)
            {
            }

            return new Exit(this);
        }

        private sealed class Exit(Gauge gauge) : IDisposable
        {
            public void Dispose() => Interlocked.Decrement(ref gauge._current);
        }
    }

    private sealed class CapturedLog : ILogger<PaymentReconciliationWorker>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));

        public string[] Messages => [.. Entries.Select(entry => entry.Message)];
    }

    /// <summary>The scripted cycle and everything a test needs to see of it: the states it was given, how many calls, how many at once, and the waits the worker asked for.</summary>
    private sealed class Rig
    {
        private readonly Func<int, PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> _script;
        private int _calls;

        public Rig(Func<int, PaymentReconciliationCycleState, PaymentReconciliationCycleResult> script, WorkerTicks? ticks = null, Func<TimeSpan, CancellationToken, Task>? pause = null)
            : this((n, state, _) => Task.FromResult(script(n, state)), ticks, pause)
        {
        }

        public Rig(
            Func<int, PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> script, WorkerTicks? ticks = null, Func<TimeSpan, CancellationToken, Task>? pause = null)
        {
            _script = script;
            Ticks = ticks ?? new WorkerTicks();
            Worker = new PaymentReconciliationWorker(Cycle, Log, pause ?? Ticks.Pause);
        }

        public WorkerTicks Ticks { get; }

        public CapturedLog Log { get; } = new();

        public ConcurrentQueue<PaymentReconciliationCycleState> Seen { get; } = new();

        public Gauge Overlap { get; } = new();

        public PaymentReconciliationWorker Worker { get; }

        public int Calls => Volatile.Read(ref _calls);

        private async Task<PaymentReconciliationCycleResult> Cycle(PaymentReconciliationCycleState state, CancellationToken cancellationToken)
        {
            using var inside = Overlap.Enter();
            var number = Interlocked.Increment(ref _calls);
            Seen.Enqueue(state);
            return await _script(number, state, cancellationToken);
        }

        /// <summary>Starts the worker, lets exactly <paramref name="cycles"/> cycles run (each one when the worker is waiting) and stops it while it waits for the next. Returns the waits it asked for: the first, then the one after each cycle.</summary>
        public async Task<string> RunAsync(int cycles)
        {
            await Worker.StartAsync(CancellationToken.None);
            await Ticks.ArriveAsync();
            for (var i = 0; i < cycles; i++)
            {
                await Ticks.PassAsync();
            }

            await Worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);
            return Waits;
        }

        public string Waits => string.Join(",", Ticks.Delays.Select(delay => (int)delay.TotalSeconds));
    }

    private static PaymentReconciliationCandidateKey KeyOf(int n) => new(T0.AddMinutes(n), Guid.Parse($"00000000-0000-0000-0000-{n:D12}"));

    /// <summary>A scan position: pass <paramref name="pass"/> (its AsOfUtc) at the cursor of candidate <paramref name="n"/> (0: the start).</summary>
    private static PaymentReconciliationScanContinuation Pos(int n, int pass = 0) => new(T0.AddHours(pass), n == 0 ? null : KeyOf(n));

    private static PaymentReconciliationCycleState StateAt(PaymentReconciliationScanContinuation? position) => new(position, [], []);

    private static PaymentReconciliationCandidate Candidate(int n, string provider) =>
        new(Guid.Parse($"00000000-0000-0000-0000-{n:D12}"), provider, $"ref_{n}", PaymentAttemptStatus.Initiated, T0.AddMinutes(n));

    private static PaymentReconciliationLookupResult Answer(PaymentReconciliationLookupOutcome outcome) => new(outcome);

    private static PaymentReconciliationRetryPhaseResult NoRetry => new(PaymentReconciliationRetryPhaseEnd.Completed, []);

    private static PaymentReconciliationCycleResult Result(
        PaymentReconciliationCycleState state, PaymentReconciliationScanCycleResult? scan = null, PaymentReconciliationRetryPhaseResult? retry = null, int rejected = 0) =>
        new(state, retry ?? NoRetry, scan, scan is null ? PaymentReconciliationCycleScanSkip.SoftBudgetUsed : null, rejected);

    /// <summary>A cycle that read an empty page: the pass is over, nothing failed, nothing was asked.</summary>
    private static PaymentReconciliationCycleResult Quiet() =>
        Result(PaymentReconciliationCycleState.Empty, new(PaymentReconciliationScanCycleEnd.PassFinished, [new PaymentReconciliationPage([], null)], null));

    /// <summary>The scan failed at <paramref name="position"/> (the continuation it answers with), with <paramref name="pages"/> finished before the failure; the state is the one a cycle would hand back.</summary>
    private static PaymentReconciliationCycleResult ScanFault(
        PaymentReconciliationScanContinuation position, PaymentReconciliationScanCycleEnd end = PaymentReconciliationScanCycleEnd.PageFaulted, params PaymentReconciliationPage[] pages) =>
        Result(StateAt(position), new(end, pages, position, new InvalidOperationException("scan SECRET failure")));

    private static PaymentReconciliationCycleResult Clean(PaymentReconciliationScanContinuation? position = null) =>
        Result(StateAt(position), new(PaymentReconciliationScanCycleEnd.CountBudgetUsed, [new PaymentReconciliationPage([], KeyOf(9))], position ?? Pos(9)));

    /// <summary>Answers written as "aU bP": the first letter is the provider, the second the outcome (U unavailable, P processed, F failed, N no gateway, W window ended).</summary>
    private static List<(PaymentReconciliationCandidate Candidate, PaymentReconciliationLookupResult Result)> Answers(string code, int first)
    {
        var list = new List<(PaymentReconciliationCandidate, PaymentReconciliationLookupResult)>();
        foreach (var token in code.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var outcome = token[1] switch
            {
                'U' => PaymentReconciliationLookupOutcome.Unavailable,
                'P' => PaymentReconciliationLookupOutcome.Processed,
                'F' => PaymentReconciliationLookupOutcome.Failed,
                'N' => PaymentReconciliationLookupOutcome.NoGateway,
                'W' => PaymentReconciliationLookupOutcome.WindowEnded,
                _ => throw new ArgumentOutOfRangeException(nameof(code))
            };
            list.Add((Candidate(first + list.Count, $"provider-{token[0]}"), Answer(outcome)));
        }

        return list;
    }

    /// <summary>One cycle that retried <paramref name="retry"/> and then read one finished page of <paramref name="scan"/>; it ended with no failure (or, with <paramref name="failAt"/>, with the scan's failure at that position).</summary>
    private static PaymentReconciliationCycleResult Asked(string retry, string scan, PaymentReconciliationScanContinuation? failAt = null)
    {
        var updates = Answers(retry, 100)
            .Select(answer => new PaymentReconciliationRetryUpdate(
                new PaymentReconciliationRetryItem(answer.Candidate, PaymentReconciliationRetryGroup.Unavailable, T0, 0), answer.Result, null))
            .ToList();
        var page = new PaymentReconciliationPage([.. Answers(scan, 200).Select(answer => new PaymentReconciliationPageEntry(answer.Candidate, answer.Result))], KeyOf(9));
        var scanResult = failAt is null
            ? new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.CountBudgetUsed, [page], Pos(9))
            : new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.PageFaulted, [page], failAt, new InvalidOperationException("scan failure"));
        return Result(StateAt(failAt ?? Pos(9)), scanResult, new PaymentReconciliationRetryPhaseResult(PaymentReconciliationRetryPhaseEnd.Completed, updates));
    }

    /// <summary>A cycle whose scan did not run (a budget was used up by the retry phase) and that returns the retry answers written as in <see cref="Answers"/>.</summary>
    private static PaymentReconciliationCycleResult Skipped(string retry, PaymentReconciliationCycleState? state = null) =>
        Result(
            state ?? StateAt(Pos(9)),
            null,
            new PaymentReconciliationRetryPhaseResult(
                PaymentReconciliationRetryPhaseEnd.Completed,
                [.. Answers(retry, 100).Select(answer => new PaymentReconciliationRetryUpdate(new PaymentReconciliationRetryItem(answer.Candidate, PaymentReconciliationRetryGroup.Unavailable, T0, 0), answer.Result, null))]));

    private static Rig Script(params Func<PaymentReconciliationCycleState, PaymentReconciliationCycleResult>[] steps) =>
        new((n, state) => steps[Math.Min(n, steps.Length) - 1](state));

    private static Func<PaymentReconciliationCycleState, PaymentReconciliationCycleResult> Is(PaymentReconciliationCycleResult result) => _ => result;

    private static Func<PaymentReconciliationCycleState, PaymentReconciliationCycleResult> Throws(Exception exception) => _ => throw exception;

    // ---------- L: the loop and the state it carries ----------

    [Fact]
    public async Task A_cycle_waits_sixty_seconds_first_and_after_an_empty_one_and_two_cycles_never_overlap()
    {
        var rig = Script(Is(Quiet()));
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();

        Assert.Equal(0, rig.Calls); // nothing runs before the first wait is over
        Assert.Equal(new[] { PaymentReconciliationWorker.NormalPause }, rig.Ticks.Delays);
        await rig.Ticks.PassAsync();
        await rig.Ticks.PassAsync();
        await rig.Ticks.PassAsync();
        await rig.Worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);

        Assert.Equal("60,60,60,60", rig.Waits); // the wait before the first cycle, and one after each, an empty one included
        Assert.Equal(3, rig.Calls);
        Assert.Equal(1, rig.Overlap.Max);
    }

    [Fact]
    public async Task A_worker_starts_with_the_empty_state_each_cycle_gets_the_state_the_last_one_returned_a_failed_phase_included_and_a_new_worker_starts_empty_again()
    {
        var first = StateAt(Pos(1));
        var second = StateAt(Pos(2));
        var third = StateAt(Pos(3));
        var rig = Script(
            Is(Result(first, new(PaymentReconciliationScanCycleEnd.CountBudgetUsed, [new PaymentReconciliationPage([], KeyOf(1))], Pos(1)))),
            Is(Result(second, new(PaymentReconciliationScanCycleEnd.PageFaulted, [], Pos(2), new InvalidOperationException("scan")), new PaymentReconciliationRetryPhaseResult(PaymentReconciliationRetryPhaseEnd.Faulted, [], new InvalidOperationException("retry")))),
            Is(Result(third)));

        await rig.RunAsync(3);
        var again = Script(Is(Quiet()));
        await again.RunAsync(1);

        Assert.Same(PaymentReconciliationCycleState.Empty, rig.Seen.ElementAt(0));
        Assert.Same(first, rig.Seen.ElementAt(1)); // what the scan finished is kept
        Assert.Same(second, rig.Seen.ElementAt(2)); // a failure of both phases leaves a state worth keeping: the cycle's answer is applied as it is
        Assert.Same(PaymentReconciliationCycleState.Empty, again.Seen.Single()); // a restart is a new worker, with nothing
    }

    // ---------- F: faults at a position ----------

    [Theory]
    [InlineData(PaymentReconciliationScanCycleEnd.PageFaulted)]
    [InlineData(PaymentReconciliationScanCycleEnd.DeadlineReached)]
    public async Task A_fault_at_the_same_position_waits_sixty_twice_then_five_minutes_for_as_long_as_it_lasts_and_a_clean_cycle_brings_the_sixty_back(PaymentReconciliationScanCycleEnd end)
    {
        var fault = Is(ScanFault(Pos(1), end));
        var rig = Script(fault, fault, fault, fault, Is(Clean()), fault);

        var waits = await rig.RunAsync(6);

        Assert.Equal("60,60,60,300,300,60,60", waits); // first wait, then after: 1st, 2nd, 3rd, 4th fault, the clean cycle, a fresh fault that starts again at 1
    }

    [Fact]
    public async Task A_fault_after_finished_pages_is_a_fault_at_the_new_position_and_a_new_AsOfUtc_is_a_new_position_too()
    {
        var progressed = new PaymentReconciliationPage([], KeyOf(2));
        var rig = Script(
            Is(ScanFault(Pos(1))), Is(ScanFault(Pos(1))), // 1, 2 at the first position
            Is(ScanFault(Pos(2), PaymentReconciliationScanCycleEnd.PageFaulted, progressed)), // a page finished, then a fault further on: starts at 1, the state is kept
            Is(ScanFault(Pos(2))), Is(ScanFault(Pos(2))), // 2, 3
            Is(ScanFault(Pos(2, pass: 1))), Is(ScanFault(Pos(2, pass: 1)))); // the same cursor in a later pass: 1, 2

        var waits = await rig.RunAsync(7);

        Assert.Equal("60,60,60,60,60,300,60,60", waits);
        Assert.Equal(Pos(2), rig.Seen.ElementAt(3).Continuation); // the cycle after the progress is given the state that carries it
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(OperationCanceledException))] // not the host's stop: the host token is clear, so it is a failure like any other
    public async Task An_exception_out_of_the_cycle_keeps_the_state_and_is_a_fault_at_the_continuation_it_was_given_null_included(Type type)
    {
        var raise = Throws((Exception)Activator.CreateInstance(type, "cycle SECRET failure")!);
        var rig = Script(raise, raise, raise, Is(Quiet()), raise);

        var waits = await rig.RunAsync(5);

        Assert.Equal("60,60,60,300,60,60", waits); // a null position counts like any other; the clean cycle clears it; then it starts at 1
        Assert.All(rig.Seen.Take(3), seen => Assert.Same(PaymentReconciliationCycleState.Empty, seen)); // the state is the one it was given, every time
        Assert.Same(PaymentReconciliationCycleState.Empty, rig.Seen.ElementAt(3));
    }

    [Fact]
    public async Task A_scan_fault_and_an_exception_at_the_same_position_are_one_chain()
    {
        var position = Pos(1);
        var rig = new Rig((n, state) => n == 2 ? throw new InvalidOperationException("cycle") : ScanFault(position));

        var waits = await rig.RunAsync(3);

        Assert.Equal("60,60,60,300", waits); // 1 (scan), 2 (exception, given a state at the same position), 3 (scan)
        Assert.Equal(position, rig.Seen.ElementAt(1).Continuation);
        Assert.Same(rig.Seen.ElementAt(1), rig.Seen.ElementAt(2)); // the cycle that threw leaves the worker with the state it was given, not an empty one
    }

    [Theory]
    [InlineData("deadline without a failure")]
    [InlineData("a page then the count budget")]
    [InlineData("pass finished")]
    public async Task A_scan_that_ran_and_failed_nowhere_clears_the_count_a_deadline_with_no_failure_a_budget_stop_and_a_finished_pass_included(string kind)
    {
        var clean = kind switch
        {
            "deadline without a failure" => Result(StateAt(Pos(1)), new(PaymentReconciliationScanCycleEnd.DeadlineReached, [], Pos(1))),
            "a page then the count budget" => Clean(Pos(2)),
            _ => Quiet()
        };
        var fault = Is(ScanFault(Pos(1)));
        var rig = Script(fault, fault, Is(clean), fault, fault, fault);

        var waits = await rig.RunAsync(6);

        Assert.Equal("60,60,60,60,60,60,300", waits); // 1, 2, cleared, then 1, 2, 3 again
    }

    [Fact]
    public async Task A_skipped_scan_applies_the_state_and_keeps_the_position_and_the_count_so_the_next_fault_there_is_the_third()
    {
        var skippedState = StateAt(Pos(1));
        var fault = Is(ScanFault(Pos(1)));
        var rig = Script(fault, fault, Is(Result(skippedState)), fault);

        var waits = await rig.RunAsync(4);

        Assert.Equal("60,60,60,60,300", waits); // 1, 2, kept by the skipped scan, then the third
        Assert.Same(skippedState, rig.Seen.ElementAt(3)); // the state of a skipped scan is applied like any other
    }

    [Fact]
    public async Task A_skipped_scan_during_a_long_pause_keeps_five_minutes_and_a_scan_that_runs_clean_brings_sixty_back()
    {
        var fault = Is(ScanFault(Pos(1)));
        var skipped = Is(Result(StateAt(Pos(1))));
        var rig = Script(fault, fault, fault, skipped, skipped, Is(Clean(Pos(2))));

        var waits = await rig.RunAsync(6);

        Assert.Equal("60,60,60,300,300,300,60", waits);
    }

    [Fact]
    public async Task A_skipped_scan_still_counts_the_outage_of_the_retry_answers_it_returns_with_no_fault_in_the_chain()
    {
        var rig = Script(Is(Skipped("aU aU aU aU")), Is(Skipped("aU aU aU aU aU")), Is(Skipped("aU aU aU aU aP")));

        var waits = await rig.RunAsync(3);

        Assert.Equal("60,60,300,60", waits); // four, five, five and then an answer
    }

    // ---------- the outage breaker of the cycle ----------

    /// <summary>A scan the outage breaker stopped: the prefix is not what the worker looks at, the continuation it answers with and the breaker's flag are.</summary>
    private static PaymentReconciliationCycleResult OutageScan(PaymentReconciliationScanContinuation position) =>
        Result(StateAt(position), new(PaymentReconciliationScanCycleEnd.OutageBreakerOpened, [], position)) with { OutageOpened = true };

    [Fact]
    public async Task A_cycle_that_reports_its_breaker_open_makes_the_next_wait_five_minutes_whatever_answers_it_returned_and_never_adds_it_to_a_fault_wait()
    {
        var fault = Is(ScanFault(Pos(1)));
        var rig = Script(Is(Quiet() with { OutageOpened = true }), Is(Quiet()), fault, fault, Is(ScanFault(Pos(1)) with { OutageOpened = true }));

        var waits = await rig.RunAsync(5);

        Assert.Equal("60,300,60,60,60,300", waits); // the flag alone is enough; the third fault at one position and the breaker in the same cycle: five minutes, not ten
    }

    [Fact]
    public async Task A_scan_the_breaker_stopped_before_the_cursor_left_the_position_of_the_chain_is_no_recovery_and_one_that_moved_it_clears_the_chain()
    {
        var fault = Is(ScanFault(Pos(1)));
        var kept = Script(fault, fault, Is(OutageScan(Pos(1))), fault);
        var cleared = Script(fault, fault, Is(OutageScan(Pos(5))), Is(ScanFault(Pos(5))));

        Assert.Equal("60,60,60,300,300", await kept.RunAsync(4)); // 1, 2, the outage at the same position keeps the count, then the third
        Assert.Equal("60,60,60,300,60", await cleared.RunAsync(4)); // the prefix moved the cursor: the old position is behind it and the new one starts at 1
    }

    [Fact]
    public async Task A_scan_skipped_because_of_the_outage_keeps_the_chain_and_waits_five_minutes()
    {
        var fault = Is(ScanFault(Pos(1)));
        var skipped = Is(Result(StateAt(Pos(1))) with { ScanSkipped = PaymentReconciliationCycleScanSkip.OutageBreakerOpen, OutageOpened = true });
        var rig = Script(fault, fault, skipped, fault);

        var waits = await rig.RunAsync(4);

        Assert.Equal("60,60,60,300,300", waits);
    }

    [Fact]
    public async Task A_cycle_stopped_by_the_breaker_is_logged_as_a_warning_with_counts_and_the_reason_and_no_provider_candidate_or_cursor()
    {
        var rig = Script(Is(Asked("", "aU aU aU aU aU") with { OutageOpened = true }));

        await rig.RunAsync(1);

        var warning = Assert.Single(rig.Log.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("5 unavailable, breaker open True", warning.Message, StringComparison.Ordinal);
        Assert.Contains("next wait 300 s (gateway)", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("provider-", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ref_", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("0000", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_of_the_retry_phase_is_logged_and_not_counted_and_the_state_it_leaves_is_applied()
    {
        var retryFault = new PaymentReconciliationRetryPhaseResult(PaymentReconciliationRetryPhaseEnd.Faulted, [], new TimeoutException("retry SECRET"));
        var kept = StateAt(Pos(4));
        var rig = Script(Is(Result(StateAt(Pos(3)), new(PaymentReconciliationScanCycleEnd.CountBudgetUsed, [new PaymentReconciliationPage([], KeyOf(3))], Pos(3)), retryFault)), Is(Result(kept, null, retryFault)));

        var waits = await rig.RunAsync(2);

        Assert.Equal("60,60,60", waits); // never a fault at a position, however often the retry phase fails
        Assert.Equal(Pos(3), rig.Seen.ElementAt(1).Continuation);
        Assert.Equal(2, rig.Log.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("TimeoutException", StringComparison.Ordinal)));
    }

    // ---------- O: the outage count ----------

    [Theory]
    [InlineData("", "aU aU aU aU", 60)] // four
    [InlineData("", "aU aU aU aU aU", 300)] // five
    [InlineData("aU aU aU", "aU aU", 300)] // the retry phase and the scan make one run
    [InlineData("aU aU", "aU aU", 60)]
    [InlineData("aU aU aU", "aP aU aU", 60)] // an answer clears it
    [InlineData("", "aU aU aU aU aU aP", 300)] // five open the breaker for good: a later answer would not close it (a real cycle asks nobody after the fifth)
    [InlineData("", "aU aU aU aU aP aU", 60)]
    [InlineData("", "aU aU aU aF aU aU", 300)] // Failed neither counts nor clears
    [InlineData("", "aU aU aU aN aW aU aU", 300)] // what asked nobody is no answer
    [InlineData("", "aU bU aU bU aU bU aU", 60)] // four of one provider, three of another: apart
    [InlineData("", "aU bU aU bU aU bU aU aU", 300)]
    [InlineData("", "aU aU aU aU bP aU", 300)] // another provider's answer clears nothing of this one
    public async Task Five_unavailable_in_a_row_of_one_provider_make_the_next_wait_five_minutes(string retry, string scan, int expected)
    {
        var rig = Script(Is(Asked(retry, scan)));

        var waits = await rig.RunAsync(1);

        Assert.Equal($"60,{expected}", waits);
    }

    [Fact]
    public async Task The_outage_wait_acts_after_the_cycle_for_the_next_one_only_and_a_longer_wait_is_not_added_to_another()
    {
        var down = Asked("", "aU aU aU aU aU");
        var rig = Script(Is(down), Is(Asked("", "aP")), Is(ScanFault(Pos(1))), Is(ScanFault(Pos(1))), Is(Asked("aU aU aU", "aU aU", failAt: Pos(1))));
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();

        await rig.Ticks.PassAsync();
        Assert.Equal(1, rig.Calls); // the cycle that met the outage was the one that ran; its wait is the next one
        Assert.Equal("60,300", rig.Waits);
        await rig.Ticks.PassAsync(); // an answer: back to sixty
        await rig.Ticks.PassAsync(); // fault at Pos(1): 1
        await rig.Ticks.PassAsync(); // fault at Pos(1): 2
        await rig.Ticks.PassAsync(); // fault at Pos(1): 3 and an outage in the same cycle
        await rig.Worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);

        Assert.Equal("60,300,60,60,60,300", rig.Waits); // the longer of the two, never the sum
    }

    // ---------- C: the stop ----------

    [Fact]
    public async Task A_stop_while_the_worker_waits_ends_it_with_no_cycle()
    {
        var rig = Script(Is(Quiet()));
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();

        await rig.Worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);

        Assert.Equal(0, rig.Calls);
        Assert.True(rig.Worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Single(rig.Ticks.Delays);
    }

    [Theory]
    [InlineData("returns")] // the deadline of the cycle and the stop at the same moment: the cycle answers
    [InlineData("cancelled")]
    [InlineData("wrapped")]
    public async Task A_stop_during_a_cycle_waits_for_it_starts_no_other_and_ends_the_worker_whatever_the_cycle_ends_with(string how)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new SemaphoreSlim(0);
        var cancelled = new SemaphoreSlim(0);
        var rig = new Rig(async (n, state, token) =>
        {
            entered.Release();
            token.Register(() => cancelled.Release());
            await gate.Task;
            return how switch
            {
                "returns" => Result(StateAt(Pos(1)), new(PaymentReconciliationScanCycleEnd.DeadlineReached, [], Pos(1))),
                "cancelled" => throw new OperationCanceledException(token),
                _ => throw new InvalidOperationException("wrapped", new OperationCanceledException(token))
            };
        });
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();
        rig.Ticks.Release();
        Assert.True(await entered.WaitAsync(FailSafe));

        var stop = rig.Worker.StopAsync(CancellationToken.None);
        Assert.True(await cancelled.WaitAsync(FailSafe), "The cycle never saw the stop."); // the host's token reaches the cycle as it is
        Assert.False(stop.IsCompleted); // the stop waits for the cycle: nothing is cut off here
        gate.SetResult();
        await stop.WaitAsync(FailSafe);

        Assert.Equal(1, rig.Calls);
        Assert.Single(rig.Ticks.Delays); // no wait was asked after it: no new cycle
        Assert.True(rig.Worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    // ---------- P: a wait that fails ----------

    [Theory]
    [InlineData(typeof(InvalidOperationException), 1)]
    [InlineData(typeof(OperationCanceledException), 1)] // not the host's stop: its token is clear
    [InlineData(typeof(InvalidOperationException), 2)] // after a cycle
    public async Task A_wait_that_fails_while_the_host_runs_ends_the_worker_with_one_sanitized_error_and_no_cycle_or_second_wait(Type type, int failingWait)
    {
        var ticks = new WorkerTicks();
        var asked = 0;
        var again = new SemaphoreSlim(0);
        Task Pause(TimeSpan delay, CancellationToken token)
        {
            var call = Interlocked.Increment(ref asked);
            if (call == failingWait)
            {
                throw (Exception)Activator.CreateInstance(type, "pause SECRET failure")!;
            }

            if (call > failingWait)
            {
                again.Release(); // a worker that goes on asks for another wait
                return Task.Delay(Timeout.Infinite, token);
            }

            return ticks.Pause(delay, token);
        }

        var rig = new Rig((n, state) => Quiet(), ticks, Pause);
        await rig.Worker.StartAsync(CancellationToken.None);
        try
        {
            if (failingWait == 2)
            {
                await ticks.ArriveAsync();
                ticks.Release();
            }

            await Task.WhenAny(rig.Worker.ExecuteTask!, again.WaitAsync(FailSafe));

            Assert.True(rig.Worker.ExecuteTask!.IsCompletedSuccessfully, "The worker went on after a wait failed.");
            Assert.Equal(failingWait, Volatile.Read(ref asked)); // no second try of the wait
            Assert.Equal(failingWait - 1, rig.Calls); // and no cycle after it
            var error = Assert.Single(rig.Log.Entries, entry => entry.Level >= LogLevel.Warning);
            Assert.Equal(LogLevel.Error, error.Level);
            Assert.Null(error.Exception);
            Assert.Contains(type.Name, error.Message, StringComparison.Ordinal);
            Assert.Contains("wait", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await rig.Worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);
        }
    }

    [Fact]
    public async Task A_wait_that_fails_because_the_host_stopped_is_a_shutdown_and_not_an_error()
    {
        var entered = new SemaphoreSlim(0);
        var rig = new Rig(
            (n, state) => Quiet(),
            pause: async (delay, token) =>
            {
                entered.Release();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                    throw new InvalidOperationException("the wait wrapped the stop");
                }
            });
        await rig.Worker.StartAsync(CancellationToken.None);
        Assert.True(await entered.WaitAsync(FailSafe));

        await rig.Worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);

        Assert.Equal(0, rig.Calls);
        Assert.True(rig.Worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.DoesNotContain(rig.Log.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    // ---------- G: the logs ----------

    [Fact]
    public async Task The_logs_hold_only_end_reasons_counts_waits_and_failure_types()
    {
        var down = Asked("", "aU aU aU aU aU", failAt: Pos(7));
        var rig = Script(Is(down), Throws(new InvalidOperationException("cycle SECRET failure")), Is(ScanFault(Pos(7))));

        await rig.RunAsync(3);

        var messages = rig.Log.Messages;
        Assert.All(rig.Log.Entries, entry => Assert.Null(entry.Exception)); // no exception object travels into a log
        Assert.DoesNotContain(messages, message => message.Contains("SECRET", StringComparison.Ordinal) || message.Contains("failure", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains("provider-", StringComparison.Ordinal) || message.Contains("ref_", StringComparison.Ordinal) || message.Contains("0000-0000", StringComparison.Ordinal)); // no provider, reference or id
        Assert.DoesNotContain(messages, message => message.Contains(KeyOf(7).ExpiresAtUtc.ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture) + "-", StringComparison.Ordinal)); // no cursor instant
        Assert.Contains(messages, message => message.Contains("scan PageFaulted (InvalidOperationException)", StringComparison.Ordinal) && message.Contains("1 faults in a row", StringComparison.Ordinal) && message.Contains("300 s (gateway)", StringComparison.Ordinal));
        Assert.Contains(messages, message => message.StartsWith("InvalidOperationException out of the payment reconciliation cycle", StringComparison.Ordinal) && message.Contains("2 faults in a row", StringComparison.Ordinal));
        Assert.Contains(messages, message => message.Contains("3 faults in a row", StringComparison.Ordinal) && message.Contains("300 s (faults)", StringComparison.Ordinal));
        Assert.Equal(3, rig.Log.Entries.Count(entry => entry.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task A_quiet_cycle_is_logged_below_a_warning_and_a_busy_one_as_information()
    {
        var rig = Script(Is(Quiet()), Is(Asked("", "aP")));

        await rig.RunAsync(2);

        Assert.Equal(new[] { LogLevel.Debug, LogLevel.Information }, rig.Log.Entries.Select(entry => entry.Level));
    }

    // ---------- W: the real cycle behind the public constructor ----------

    [Fact]
    public async Task A_worker_made_from_a_real_cycle_runs_it_once_a_wait_and_keeps_its_failure_as_a_fault_at_its_position()
    {
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(); // nothing registered: the scan's page runner cannot be made, so the cycle answers with a failed page
        var clock = TimeProvider.System;
        var cycle = new PaymentReconciliationCycle(new PaymentReconciliationRetryFirstPhase(scopes, clock), new PaymentReconciliationScanCycle(scopes, clock), clock);
        var log = new CapturedLog();
        var ticks = new WorkerTicks();
        var worker = new PaymentReconciliationWorker(cycle, log, ticks.Pause);

        await worker.StartAsync(CancellationToken.None);
        await ticks.ArriveAsync();
        await ticks.PassAsync();
        await worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);

        Assert.Equal(2, ticks.Delays.Length);
        Assert.Equal(PaymentReconciliationWorker.NormalPause, ticks.Delays[1]);
        Assert.Contains(log.Messages, message => message.Contains("scan PageFaulted (InvalidOperationException)", StringComparison.Ordinal) && message.Contains("1 faults in a row", StringComparison.Ordinal));
    }
}
