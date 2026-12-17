using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-RECON-SCHEDULER-EXCLUSIVITY, no database: <see cref="PaymentReconciliationWorker"/> with a scripted lease and a scripted cycle. X is the right (contention, a failed ask, a held right across cycles and waits), Y the loss of it (while waiting, before a cycle, inside a cycle) and Z the way out
/// (stop, a session that cannot be closed). What the PostgreSQL session itself does is in <c>PaymentReconciliationSchedulerLeaseTests</c> and in the two-host tests.
/// </summary>
public sealed class PaymentReconciliationSchedulerWorkerTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-17T03:00:00Z");
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);

    private sealed class CapturedLog : ILogger<PaymentReconciliationWorker>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));

        public string[] Warnings => [.. Entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.Message)];
    }

    private sealed class Session(ConcurrentQueue<string> events, string name) : IPaymentReconciliationSchedulerSession
    {
        private readonly CancellationTokenSource _lost = new();

        public bool VerifyAnswer { get; set; } = true;

        public int Verified { get; private set; }

        public int Disposed { get; private set; }

        public Exception? DisposeFailure { get; set; }

        public CancellationToken Lost => _lost.Token;

        public bool IsLost => _lost.IsCancellationRequested;

        public void Lose() => _lost.Cancel();

        public Task<bool> VerifyAsync(CancellationToken cancellationToken)
        {
            Verified++;
            if (!VerifyAnswer)
            {
                _lost.Cancel();
            }

            return Task.FromResult(VerifyAnswer);
        }

        public ValueTask DisposeAsync()
        {
            Disposed++;
            events.Enqueue($"dispose:{name}");
            return DisposeFailure is null ? ValueTask.CompletedTask : throw DisposeFailure;
        }
    }

    /// <summary>The answers of the lease in order: a session, null (contended) or an exception.</summary>
    private sealed class Lease(ConcurrentQueue<string> events, params object?[] answers) : IPaymentReconciliationSchedulerLease
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public Task<IPaymentReconciliationSchedulerSession?> TryAcquireAsync(CancellationToken cancellationToken)
        {
            var answer = answers[Math.Min(Interlocked.Increment(ref _asked), answers.Length) - 1];
            events.Enqueue("ask");
            return answer is Exception exception ? throw exception : Task.FromResult((IPaymentReconciliationSchedulerSession?)(IPaymentReconciliationSchedulerSession?)answer);
        }
    }

    private sealed class Rig
    {
        private int _calls;
        private int _inside;

        public Rig(ConcurrentQueue<string> events, Func<int, PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> script, params object?[] answers)
        {
            Events = events;
            Script = script;
            Lease = new Lease(Events, answers);
            Worker = new PaymentReconciliationWorker(Cycle, Logs, Ticks.Pause, Lease);
        }

        public ConcurrentQueue<string> Events { get; }

        public WorkerTicks Ticks { get; } = new();

        public CapturedLog Logs { get; } = new();

        public Lease Lease { get; }

        public PaymentReconciliationWorker Worker { get; }

        public ConcurrentQueue<PaymentReconciliationCycleState> Seen { get; } = new();

        public int MostInside { get; private set; }

        public int Calls => Volatile.Read(ref _calls);

        private Func<int, PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> Script { get; }

        public string Waits => string.Join(",", Ticks.Delays.Select(delay => (int)delay.TotalSeconds));

        private async Task<PaymentReconciliationCycleResult> Cycle(PaymentReconciliationCycleState state, CancellationToken cancellationToken)
        {
            MostInside = Math.Max(MostInside, Interlocked.Increment(ref _inside));
            var number = Interlocked.Increment(ref _calls);
            Seen.Enqueue(state);
            Events.Enqueue($"cycle:{number}:start");
            try
            {
                return await Script(number, state, cancellationToken);
            }
            finally
            {
                Events.Enqueue($"cycle:{number}:end");
                Interlocked.Decrement(ref _inside);
            }
        }

        public async Task StopAsync() => await Worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);
    }

    private static PaymentReconciliationCycleResult Done(PaymentReconciliationCycleState state) =>
        new(state, new PaymentReconciliationRetryPhaseResult(PaymentReconciliationRetryPhaseEnd.Completed, []), new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.CountBudgetUsed, [new PaymentReconciliationPage([], null)], state.Continuation), null, 0);

    /// <summary>A cycle that moved the scan on (its state has a continuation), so a worker that carried it can be told from one that started over.</summary>
    private static PaymentReconciliationCycleResult Moved() => Done(new PaymentReconciliationCycleState(new PaymentReconciliationScanContinuation(T0, new PaymentReconciliationCandidateKey(T0, Guid.Empty)), [], []));

    /// <summary>A cycle whose pages hold five Unavailable answers of one provider: an outage, for any worker that counted it.</summary>
    private static PaymentReconciliationCycleResult Outage()
    {
        var entries = Enumerable.Range(1, 5)
            .Select(n => new PaymentReconciliationPageEntry(
                new PaymentReconciliationCandidate(Guid.Parse($"00000000-0000-0000-0000-{n:D12}"), "provider-a", $"ref_{n}", PaymentAttemptStatus.Initiated, T0.AddMinutes(n)),
                new PaymentReconciliationLookupResult(PaymentReconciliationLookupOutcome.Unavailable)))
            .ToArray();
        return new(PaymentReconciliationCycleState.Empty, new PaymentReconciliationRetryPhaseResult(PaymentReconciliationRetryPhaseEnd.Completed, []), new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.CountBudgetUsed, [new PaymentReconciliationPage(entries, null)], null), null, 0);
    }

    private static Task<PaymentReconciliationCycleResult> Quiet(int _, PaymentReconciliationCycleState state, CancellationToken __) => Task.FromResult(Done(state));

    private static Task<PaymentReconciliationCycleResult> Advance(int _, PaymentReconciliationCycleState __, CancellationToken ___) => Task.FromResult(Moved());

    // ---------- X: the right ----------

    [Fact]
    public async Task A_worker_that_does_not_get_the_right_runs_no_cycle_changes_nothing_and_counts_no_fault_and_asks_again_after_a_minute()
    {
        var rig = new Rig(new(), Quiet, null, null, null);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync(); // the first ask was at once, the wait is the retry wait
        await rig.Ticks.PassAsync();
        await rig.Ticks.PassAsync();
        await rig.StopAsync();

        Assert.Equal((0, 3), (rig.Calls, rig.Lease.Asked));
        Assert.Equal("60,60,60", rig.Waits);
        Assert.Empty(rig.Logs.Warnings); // contention is not a fault, not an outage, not even a warning
        Assert.DoesNotContain("dispose", string.Join(",", rig.Events)); // there was nothing to let go of
    }

    [Fact]
    public async Task An_ask_that_fails_runs_no_cycle_names_only_the_type_and_waits_a_minute()
    {
        var rig = new Rig(new(), Quiet, new InvalidOperationException("SECRET connection string"), null);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();
        await rig.Ticks.PassAsync();
        await rig.StopAsync();

        Assert.Equal((0, 2), (rig.Calls, rig.Lease.Asked));
        var warning = Assert.Single(rig.Logs.Warnings);
        Assert.Contains(nameof(InvalidOperationException), warning);
        Assert.DoesNotContain("SECRET", warning);
        Assert.All(rig.Logs.Entries, entry => Assert.Null(entry.Exception));
        Assert.Equal("60,60", rig.Waits);
    }

    [Fact]
    public async Task A_stop_while_the_worker_waits_for_its_next_ask_ends_it_without_another_ask()
    {
        var rig = new Rig(new(), Quiet, null);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();

        await rig.StopAsync();

        Assert.True(rig.Worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal((0, 1), (rig.Calls, rig.Lease.Asked));
    }

    [Fact]
    public async Task A_held_right_is_asked_once_for_every_cycle_and_wait_it_is_checked_before_each_cycle_and_the_state_is_carried()
    {
        var events = new ConcurrentQueue<string>();
        var session = new Session(events, "a");
        var rig = new Rig(events, Advance, session);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();
        Assert.Equal((0, 1), (rig.Calls, rig.Lease.Asked)); // held at once, and the first wait (60 s) is spent holding it
        await rig.Ticks.PassAsync();
        await rig.Ticks.PassAsync();
        await rig.Ticks.PassAsync();
        await rig.StopAsync();

        Assert.Equal((3, 1, 3), (rig.Calls, rig.Lease.Asked, session.Verified)); // never asked again on the same session
        Assert.Equal("60,60,60,60", rig.Waits);
        Assert.Equal([true, false, false], rig.Seen.Select(state => state.Continuation is null)); // the first cycle starts empty, the next two get what the cycle before answered
        Assert.Equal(1, rig.MostInside);
        Assert.Equal(1, session.Disposed);
    }

    // ---------- Y: the right is lost ----------

    [Fact]
    public async Task A_right_lost_while_the_worker_waits_starts_no_cycle_closes_the_session_and_asks_again_after_a_minute_with_empty_state()
    {
        var events = new ConcurrentQueue<string>();
        var first = new Session(events, "a");
        var second = new Session(events, "b");
        var rig = new Rig(events, Advance, first, second);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();
        await rig.Ticks.PassAsync(); // a cycle under the first right: the state now has a continuation
        Assert.Equal(1, rig.Calls);

        first.Lose(); // while the worker waits for its next cycle
        await rig.Ticks.ArriveAsync(); // the wait after the loss: a minute before it asks again
        Assert.Equal((1, 1, 1), (rig.Calls, rig.Lease.Asked, first.Disposed));

        await rig.Ticks.PassAsync(); // the ask: a new holder, a wait spent holding
        Assert.Equal(2, rig.Lease.Asked);
        await rig.Ticks.PassAsync();
        await rig.StopAsync();

        Assert.Equal([true, true], rig.Seen.Select(state => state.Continuation is null)); // the new holder starts empty
        Assert.Equal(2, rig.Calls);
        Assert.Equal("60,60,60,60,60", rig.Waits);
        var warning = Assert.Single(rig.Logs.Warnings); // the loss, once, and no fault
        Assert.DoesNotContain("fault", warning, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, second.Disposed);
    }

    [Fact]
    public async Task A_check_that_fails_before_a_cycle_means_no_cycle_and_the_session_is_closed()
    {
        var events = new ConcurrentQueue<string>();
        var session = new Session(events, "a") { VerifyAnswer = false };
        var rig = new Rig(events, Quiet, session, null);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();
        await rig.Ticks.PassAsync(); // the wait is over, the check fails, and the worker waits a minute before it asks again
        await rig.StopAsync();

        Assert.Equal((0, 1, 1), (rig.Calls, session.Verified, session.Disposed));
    }

    [Fact]
    public async Task A_right_lost_inside_a_cycle_cancels_it_waits_for_it_drops_its_late_result_closes_the_session_after_and_counts_no_outage_or_fault()
    {
        var events = new ConcurrentQueue<string>();
        var first = new Session(events, "a");
        var second = new Session(events, "b");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig(
            events,
            async (n, state, token) =>
            {
                if (n > 1)
                {
                    return Done(state);
                }

                token.Register(() => cancelled.TrySetResult());
                await release.Task; // the cycle sees the cancellation and still finishes late with a result of its own: five Unavailable answers
                return Outage();
            },
            first,
            second);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();
        rig.Ticks.Release(); // the cycle starts and is held inside
        while (rig.Calls == 0)
        {
            await Task.Delay(5);
        }

        first.Lose();
        await cancelled.Task.WaitAsync(FailSafe); // the cycle was told through its token
        await Task.Delay(100);
        Assert.Equal(0, first.Disposed); // the session is not let go of while the cycle is still inside
        Assert.Equal(1, rig.Ticks.Delays.Length);
        release.SetResult();
        await rig.Ticks.ArriveAsync(); // the wait after the loss, a minute and not the long one an outage would have made
        await rig.Ticks.PassAsync();
        await rig.Ticks.PassAsync();
        await rig.StopAsync();

        var all = rig.Events.ToArray();
        Assert.True(Array.IndexOf(all, "cycle:1:end") < Array.IndexOf(all, "dispose:a")); // the cycle and its scopes first, the session after
        Assert.True(Array.IndexOf(all, "dispose:a") < all.Select((entry, index) => (entry, index)).Where(pair => pair.entry == "ask").ElementAt(1).index); // and only then the new ask
        Assert.Equal(1, rig.MostInside);
        Assert.Equal("60,60,60,60", rig.Waits);
        Assert.Equal([true, true], rig.Seen.Select(state => state.Continuation is null)); // the dropped result moved nothing: the second holding starts empty
        Assert.Single(rig.Logs.Warnings);
    }

    [Fact]
    public async Task A_cycle_cancelled_by_the_loss_that_throws_is_no_fault_even_three_times()
    {
        var events = new ConcurrentQueue<string>();
        var sessions = Enumerable.Range(0, 4).Select(i => new Session(events, $"s{i}")).ToArray();
        var rig = new Rig(
            events,
            async (_, _, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Done(PaymentReconciliationCycleState.Empty);
            },
            [.. sessions]);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();
        for (var i = 0; i < 3; i++)
        {
            var calls = rig.Calls;
            rig.Ticks.Release();
            while (rig.Calls == calls)
            {
                await Task.Delay(5);
            }

            sessions[i].Lose();
            await rig.Ticks.ArriveAsync(); // the wait after the loss
            await rig.Ticks.PassAsync(); // the next ask, and its holding wait
        }

        await rig.StopAsync();

        Assert.Equal(3, rig.Calls);
        Assert.Equal("60,60,60,60,60,60,60", rig.Waits); // never the five minutes three faults in a row would have asked for
        Assert.All(rig.Logs.Warnings, message => Assert.DoesNotContain("faults in a row", message));
    }

    // ---------- Z: the way out ----------

    [Fact]
    public async Task A_stop_inside_a_cycle_cancels_it_waits_for_it_and_only_then_lets_go_of_the_session()
    {
        var events = new ConcurrentQueue<string>();
        var session = new Session(events, "a");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig(
            events,
            async (_, _, token) =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    await Task.Delay(100); // the scope takes a moment to leave
                    throw;
                }

                return Done(PaymentReconciliationCycleState.Empty);
            },
            session);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();
        rig.Ticks.Release();
        await entered.Task.WaitAsync(FailSafe);

        await rig.StopAsync();

        Assert.Equal(["ask", "cycle:1:start", "cycle:1:end", "dispose:a"], rig.Events.ToArray());
        Assert.True(rig.Worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(rig.Logs.Warnings);
    }

    [Fact]
    public async Task A_session_that_cannot_be_closed_does_not_fail_the_worker_and_is_named_by_its_type_only()
    {
        var events = new ConcurrentQueue<string>();
        var session = new Session(events, "a") { DisposeFailure = new InvalidOperationException("SECRET detail") };
        var rig = new Rig(events, Quiet, session);
        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Ticks.ArriveAsync();

        await rig.StopAsync();

        Assert.True(rig.Worker.ExecuteTask!.IsCompletedSuccessfully);
        var warning = Assert.Single(rig.Logs.Warnings);
        Assert.Contains(nameof(InvalidOperationException), warning);
        Assert.DoesNotContain("SECRET", warning);
    }
}
