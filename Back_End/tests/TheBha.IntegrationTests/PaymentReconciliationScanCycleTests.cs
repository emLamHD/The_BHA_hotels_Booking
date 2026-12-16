using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 reconciliation scan cycle (the same fixtures as the page runner, a partial of its class): ONE bounded cycle of the main scan over the real page runner, each page in a scope of its own, with a controllable monotonic clock (no sleep decides an
/// order and the cycle must not read the wall clock: the manual clock refuses it). The count and time limits are proved on an in-memory set of candidates behind the same runner and lookup; failures, commits, the deadline and the whole money path on PostgreSQL with
/// the real reader and a fake provider. Synthetic data, no provider, credential or network.
/// </summary>
public sealed partial class PaymentReconciliationPageRunnerTests
{
    private static readonly DateTimeOffset PassAsOf = DateTimeOffset.Parse("2026-12-17T10:00:00Z");

    // ---------- fixtures of the cycle ----------

    /// <summary>A monotonic clock the test moves by hand; its timers fire when moved past their due time. It has no wall clock: asking for one fails the test.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        private readonly List<ManualTimer> _timers = [];

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        /// <summary>Null (the default): asking for the wall clock fails the test, as the scan cycle must not. Set for the retry phase, which reads it; <see cref="Advance"/> moves it with the monotonic one.</summary>
        public DateTimeOffset? Wall { get; set; }

        public override DateTimeOffset GetUtcNow() => Wall ?? throw new InvalidOperationException("The scan cycle must not read the wall clock.");

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _ticks += by.Ticks;
            Wall = Wall + by;
            foreach (var timer in _timers.ToArray())
            {
                timer.FireIfDue(_ticks);
            }
        }

        private sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state) : ITimer
        {
            private long? _dueAt;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._ticks + dueTime.Ticks;
                return true;
            }

            public void FireIfDue(long now)
            {
                if (_dueAt is { } due && now >= due)
                {
                    _dueAt = null;
                    callback(state);
                }
            }

            public void Dispose() => _dueAt = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Candidates held in memory, read in the reader's contract order; a read again finds nothing (the lookup answers AttemptMissing and asks no provider).</summary>
    private sealed class StubReader(IReadOnlyList<PaymentReconciliationCandidate> all, bool findsThem = false) : IPaymentReconciliationCandidateReader
    {
        public Task<IReadOnlyList<PaymentReconciliationCandidate>> ReadAsync(DateTimeOffset asOfUtc, PaymentReconciliationCandidateKey? after, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PaymentReconciliationCandidate>>(
                [.. all.Where(candidate => candidate.ExpiresAtUtc <= asOfUtc && (after is null || Compare(candidate.Key, after) > 0)).OrderBy(candidate => candidate.Key, Comparer<PaymentReconciliationCandidateKey>.Create(Compare)).Take(limit)]);

        public Task<PaymentReconciliationCandidate?> FindAsync(Guid attemptId, CancellationToken cancellationToken) =>
            Task.FromResult(findsThem ? all.FirstOrDefault(candidate => candidate.AttemptId == attemptId) : null);

        private static int Compare(PaymentReconciliationCandidateKey left, PaymentReconciliationCandidateKey right) =>
            left.ExpiresAtUtc != right.ExpiresAtUtc ? left.ExpiresAtUtc.CompareTo(right.ExpiresAtUtc) : left.AttemptId.CompareTo(right.AttemptId);
    }

    /// <summary>Counts the scopes made and released, in order.</summary>
    private sealed class ScopeProbe(Scopes scopes, int number) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (scopes.WhileReleasing is { } hold)
            {
                await hold(number); // the test holds the release open, then lets it leave normally
            }

            scopes.Events.Add($"released:{number}");
        }
    }

    private sealed class Scopes : IDisposable
    {
        public List<string> Events { get; } = [];

        public List<TheBhaDbContext> Contexts { get; } = [];

        public ServiceProvider Provider { get; set; } = null!;

        /// <summary>Awaited by a scope's release, after the page it ran has left (the number is the scope's).</summary>
        public Func<int, Task>? WhileReleasing { get; set; }

        public void Dispose() => Provider.Dispose();
    }

    /// <summary>Every scope has a context of its own (with the given interceptors) and the runner over the reader the spy wraps; the spy and the gateways are the test's.</summary>
    private Scopes ScopesFor(IEnumerable<IPaymentGateway> gateways, SpyReader spy, Func<TheBhaDbContext, IPaymentReconciliationCandidateReader>? reader = null, Hint? hint = null, params IInterceptor[] interceptors)
    {
        var scopes = new Scopes();
        var made = 0;
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            var context = NewContext(interceptors);
            scopes.Contexts.Add(context);
            return context;
        });
        services.AddScoped(_ =>
        {
            scopes.Events.Add($"made:{++made}");
            return new ScopeProbe(scopes, made);
        });
        services.AddScoped(provider =>
        {
            var context = provider.GetRequiredService<TheBhaDbContext>();
            provider.GetRequiredService<ScopeProbe>();
            spy.Inner = reader?.Invoke(context) ?? new PaymentReconciliationCandidateReader(context);
            return new PaymentReconciliationLookup(spy, gateways, Processor(context, Factory.Clock, hint ?? new Hint()), Factory.Clock, TimeSpan.FromSeconds(5)); // what the retry phase resolves
        });
        services.AddScoped(provider =>
        {
            var context = provider.GetRequiredService<TheBhaDbContext>();
            provider.GetRequiredService<ScopeProbe>();
            spy.Inner = reader?.Invoke(context) ?? new PaymentReconciliationCandidateReader(context);
            return new PaymentReconciliationPageRunner(spy, new PaymentReconciliationLookup(spy, gateways, Processor(context, Factory.Clock, hint ?? new Hint()), Factory.Clock));
        });
        scopes.Provider = services.BuildServiceProvider();
        return scopes;
    }

    private static PaymentReconciliationScanCycle Cycle(Scopes scopes, TimeProvider clock, PaymentReconciliationScanCycleOptions? options = null) =>
        new(scopes.Provider.GetRequiredService<IServiceScopeFactory>(), clock, options);

    private static IReadOnlyList<PaymentReconciliationCandidate> Candidates(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new PaymentReconciliationCandidate(
            Guid.Parse($"00000000-0000-0000-0000-{i:D12}"), "fake-test", $"ref_{i}", PaymentAttemptStatus.Cancelled, PassAsOf.AddDays(-1).AddMinutes(i / 2)))]; // pairs share one expiry

    private Scopes StubScopes(int count, SpyReader spy) => ScopesFor([], spy, _ => new StubReader(Candidates(count)));

    private static IEnumerable<Guid> Seen(IEnumerable<PaymentReconciliationScanCycleResult> results) =>
        results.SelectMany(result => result.Pages).SelectMany(page => page.Entries).Select(entry => entry.Candidate.AttemptId);

    // ---------- A1: the limits of a cycle and the continuation across cycles ----------

    [Fact]
    public async Task Two_cycles_read_two_pages_of_fifty_each_with_the_same_asOf_continue_at_the_cursor_and_the_last_short_page_ends_the_pass_without_a_page_too_many()
    {
        var spy = new SpyReader();
        using var scopes = StubScopes(230, spy);
        var cycle = Cycle(scopes, new ManualClock());
        var all = Candidates(230);

        var first = await cycle.RunAsync(new(PassAsOf, null), CancellationToken.None);
        var second = await cycle.RunAsync(first.Continuation!, CancellationToken.None);
        var third = await cycle.RunAsync(second.Continuation!, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.CountBudgetUsed, first.End);
        Assert.Equal(100, first.CandidatesRead);
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, all[99].Key), first.Continuation); // from the last finished page, the same asOf
        Assert.Equal(PaymentReconciliationScanCycleEnd.CountBudgetUsed, second.End);
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, all[199].Key), second.Continuation);
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, third.End); // 30 of 50: short
        Assert.Equal(30, third.CandidatesRead);
        Assert.Null(third.Continuation); // the pass is over; the cycle starts no new one
        Assert.Equal(
            [(PassAsOf, null, 50), (PassAsOf, all[49].Key, 50), (PassAsOf, all[99].Key, 50), (PassAsOf, all[149].Key, 50), (PassAsOf, all[199].Key, 50)],
            spy.Reads.Select(read => (read.AsOf, read.After, read.Limit))); // five reads, never a sixth, never back to the start
        Assert.Equal(all.Select(candidate => candidate.AttemptId), Seen([first, second, third])); // everyone once, in order
        Assert.Equal(["made:1", "released:1", "made:2", "released:2", "made:3", "released:3", "made:4", "released:4", "made:5", "released:5"], scopes.Events); // a scope for each page, released before the next
        Assert.Equal(5, scopes.Contexts.Distinct().Count());
    }

    [Fact]
    public async Task A_pass_of_exactly_one_hundred_ends_on_the_next_cycle_by_an_empty_page_that_counts_as_a_read()
    {
        var spy = new SpyReader();
        using var scopes = StubScopes(100, spy);
        var cycle = Cycle(scopes, new ManualClock());

        var first = await cycle.RunAsync(new(PassAsOf, null), CancellationToken.None);
        var second = await cycle.RunAsync(first.Continuation!, CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.CountBudgetUsed, first.End);
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, second.End);
        var empty = Assert.Single(second.Pages);
        Assert.Empty(empty.Entries);
        Assert.Null(second.Continuation);
        Assert.Equal(3, spy.Reads.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task An_empty_or_short_first_page_ends_the_pass_after_one_read_and_asks_for_no_second_page(int count)
    {
        var spy = new SpyReader();
        using var scopes = StubScopes(count, spy);

        var result = await Cycle(scopes, new ManualClock()).RunAsync(new(PassAsOf, null), CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, result.End);
        Assert.Equal(count, result.CandidatesRead);
        Assert.Null(result.Continuation);
        Assert.Equal([(PassAsOf, (PaymentReconciliationCandidateKey?)null, 50)], spy.Reads.Select(read => (read.AsOf, read.After, read.Limit)));
    }

    [Fact]
    public async Task The_page_asked_for_is_cut_to_the_candidates_still_allowed()
    {
        var spy = new SpyReader();
        using var scopes = StubScopes(300, spy);
        var options = new PaymentReconciliationScanCycleOptions { PageSize = 50, MaxPageReads = 3, MaxCandidates = 120 };

        var result = await Cycle(scopes, new ManualClock(), options).RunAsync(new(PassAsOf, null), CancellationToken.None);

        Assert.Equal([50, 50, 20], spy.Reads.Select(read => read.Limit));
        Assert.Equal(PaymentReconciliationScanCycleEnd.CountBudgetUsed, result.End);
        Assert.Equal(120, result.CandidatesRead);
        Assert.Equal(Candidates(300)[119].Key, result.Continuation!.After); // the cut page was full against its own limit: its last key is the cursor
    }

    [Theory]
    [InlineData(0, 100, 120, 180)]
    [InlineData(101, 100, 120, 180)]
    [InlineData(50, 0, 120, 180)]
    [InlineData(50, 100, 0, 180)]
    [InlineData(50, 100, 120, 120)]
    public void Limits_that_make_no_sense_are_refused_when_the_cycle_is_made(int pageSize, int maxCandidates, int softSeconds, int deadlineSeconds)
    {
        var options = new PaymentReconciliationScanCycleOptions { PageSize = pageSize, MaxCandidates = maxCandidates, SoftBudget = TimeSpan.FromSeconds(softSeconds), Deadline = TimeSpan.FromSeconds(deadlineSeconds) };

        Assert.ThrowsAny<ArgumentOutOfRangeException>(() => new PaymentReconciliationScanCycle(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, options));
    }

    // ---------- A2: the soft budget, the deadline, the caller ----------

    [Theory]
    [InlineData(119_999, PaymentReconciliationScanCycleEnd.CountBudgetUsed, 3)]
    [InlineData(120_000, PaymentReconciliationScanCycleEnd.SoftBudgetPassed, 1)]
    public async Task The_soft_budget_stops_the_next_page_at_a_page_boundary_and_not_a_moment_sooner(int firstPageMilliseconds, PaymentReconciliationScanCycleEnd end, int reads)
    {
        var clock = new ManualClock();
        var spy = new SpyReader();
        var advanced = false;
        spy.AfterRead = () =>
        {
            if (!advanced)
            {
                advanced = true;
                clock.Advance(TimeSpan.FromMilliseconds(firstPageMilliseconds)); // the first page took this long
            }

            return Task.CompletedTask;
        };
        using var scopes = StubScopes(500, spy);
        var options = new PaymentReconciliationScanCycleOptions { MaxPageReads = 3, MaxCandidates = 1000 };

        var result = await Cycle(scopes, clock, options).RunAsync(new(PassAsOf, null), CancellationToken.None);

        Assert.Equal(end, result.End);
        Assert.Equal(reads, spy.Reads.Count);
        Assert.Equal(Candidates(500)[(reads * 50) - 1].Key, result.Continuation!.After);
        Assert.Null(result.Failure);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task The_deadline_stops_the_running_page_waits_for_it_to_leave_keeps_the_input_cursor_of_that_page_and_what_was_committed_before(int blocked)
    {
        var attempts = await AttemptsAsync(["Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);
        var (reached, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.BeforeAnswer = async (reference, token) =>
        {
            if (reference == attempts[blocked].ProviderReference)
            {
                asked.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token); // only the deadline can end this
                }
                catch (OperationCanceledException)
                {
                    reached.TrySetResult(); // the page has seen its cancellation and is still on its way out
                    await release.Task;
                    throw;
                }
            }
        };
        var clock = new ManualClock();
        var spy = new SpyReader();
        using var scopes = ScopesFor([gateway], spy);
        var start = new PaymentReconciliationScanContinuation(At, null);

        var running = Cycle(scopes, clock, new PaymentReconciliationScanCycleOptions { PageSize = 1 }).RunAsync(start, CancellationToken.None);
        await asked.Task.WaitAsync(FailSafe);
        clock.Advance(TimeSpan.FromSeconds(179));
        Assert.False(reached.Task.IsCompleted); // not yet
        clock.Advance(TimeSpan.FromSeconds(1)); // 180 s on the monotonic clock
        await reached.Task.WaitAsync(FailSafe);

        Assert.False(running.IsCompleted); // the cycle waits for the page to leave
        Assert.DoesNotContain($"released:{blocked + 1}", scopes.Events); // and the scope is held until it has
        release.SetResult();
        var result = await running.WaitAsync(FailSafe);

        Assert.Equal(PaymentReconciliationScanCycleEnd.DeadlineReached, result.End);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Failure);
        Assert.Equal(blocked, result.Pages.Count);
        var expectedAfter = blocked == 0 ? null : result.Pages[0].Next;
        Assert.Equal(new PaymentReconciliationScanContinuation(At, expectedAfter), result.Continuation); // the input cursor of the page that was stopped, never one from it
        Assert.Equal(blocked == 0 ? (Guid?)null : attempts[0].AttemptId, expectedAfter?.AttemptId);
        Assert.Equal(blocked + 1, scopes.Contexts.Count);
        Assert.Equal(blocked + 1, scopes.Events.Count(e => e.StartsWith("released:", StringComparison.Ordinal)));
        Assert.Equal(blocked, await CountAsync("PaymentTransactions")); // what finished before stands, the stopped candidate wrote nothing
        await AssertBookingsAsync(blocked);
        Assert.Equal("Expired", await AttemptStatusAsync(attempts[blocked]));
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancellation_of_the_caller_is_raised_and_wins_when_the_deadline_comes_with_it(bool deadlineToo)
    {
        var attempts = await AttemptsAsync(["Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);
        var (asked, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        gateway.BeforeAnswer = async (reference, token) =>
        {
            if (reference == attempts[1].ProviderReference)
            {
                asked.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    await release.Task;
                    throw;
                }
            }
        };
        var clock = new ManualClock();
        using var scopes = ScopesFor([gateway], new SpyReader());
        using var caller = new CancellationTokenSource();

        var running = Cycle(scopes, clock, new PaymentReconciliationScanCycleOptions { PageSize = 1 }).RunAsync(new(At, null), caller.Token);
        await asked.Task.WaitAsync(FailSafe);
        if (deadlineToo)
        {
            clock.Advance(TimeSpan.FromSeconds(180));
        }

        await caller.CancelAsync();
        release.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(FailSafe)); // raised, never returned as a result
        Assert.Equal(1, await CountAsync("PaymentTransactions")); // the first page's commit stands
        await AssertBookingsAsync(1);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_caller_already_cancelled_starts_nothing()
    {
        var spy = new SpyReader();
        using var scopes = StubScopes(10, spy);
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Cycle(scopes, new ManualClock()).RunAsync(new(PassAsOf, null), caller.Token));

        Assert.Empty(spy.Reads);
        Assert.Empty(scopes.Events);
    }

    /// <summary>
    /// C1: the page has already returned (or failed) and its scope is still being released when the caller cancels; the release then leaves normally. Whatever the cycle was about to answer (the end of the pass, the count or the soft budget, the deadline,
    /// a page failure) or do (start the next page), the caller's cancellation is raised: no result, no continuation, no second scope. The page's commits are not undone (nothing here writes).
    /// </summary>
    [Theory]
    [InlineData("last")]
    [InlineData("count")]
    [InlineData("soft")]
    [InlineData("next")]
    [InlineData("fault")]
    [InlineData("deadline")]
    public async Task A_cancellation_of_the_caller_while_a_finished_scope_is_released_is_raised_whatever_the_cycle_was_about_to_answer(string about)
    {
        var clock = new ManualClock();
        var spy = new SpyReader();
        var options = new PaymentReconciliationScanCycleOptions();
        var count = 500;
        switch (about)
        {
            case "last":
                count = 30; // a short page: the pass would be over
                break;
            case "count":
                options = options with { MaxPageReads = 1 }; // the limit reached with a full page
                break;
            case "soft":
                options = options with { MaxPageReads = 3, MaxCandidates = 1000 };
                spy.AfterRead = () =>
                {
                    clock.Advance(TimeSpan.FromSeconds(120)); // the soft budget has passed at the boundary
                    return Task.CompletedTask;
                };
                break;
            case "next":
                break; // a full page with budget left: the next page would start
            case "fault":
                count = 10;
                spy.FailRead = true;
                break;
            case "deadline":
                count = 10;
                spy.AfterRead = () =>
                {
                    clock.Advance(TimeSpan.FromSeconds(180)); // the deadline stops this page
                    return Task.CompletedTask;
                };
                break;
        }

        using var scopes = StubScopes(count, spy);
        var (releasing, proceed) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        scopes.WhileReleasing = async _ =>
        {
            releasing.TrySetResult();
            await proceed.Task;
        };
        using var caller = new CancellationTokenSource();

        var running = Cycle(scopes, clock, options).RunAsync(new(PassAsOf, null), caller.Token);
        await releasing.Task.WaitAsync(FailSafe); // the page has left and its scope is being released
        Assert.False(running.IsCompleted);
        await caller.CancelAsync();
        proceed.SetResult(); // and the release leaves normally

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(FailSafe)); // raised, never a result and never a continuation
        Assert.Single(spy.Reads); // no page after it
        Assert.Equal(["made:1", "released:1"], scopes.Events); // no second scope
    }

    // ---------- A6: the budget a caller has LEFT ----------

    private static void Tick(TimeProvider clock, TimeSpan by)
    {
        if (clock is ManualClock manual)
        {
            manual.Advance(by);
        }
        else
        {
            ((SilentClock)clock).Advance(by);
        }
    }

    [Theory]
    [InlineData(10, 180, 10_000, PaymentReconciliationScanCycleEnd.SoftBudgetPassed, 1)] // what the caller has left (10 s) is shorter than the options' 120 s
    [InlineData(10, 180, 9_999, PaymentReconciliationScanCycleEnd.CountBudgetUsed, 2)]
    [InlineData(600, 600, 120_000, PaymentReconciliationScanCycleEnd.SoftBudgetPassed, 1)] // the options' 120 s are shorter than what the caller has left
    [InlineData(600, 600, 119_999, PaymentReconciliationScanCycleEnd.CountBudgetUsed, 2)]
    public async Task The_shorter_of_the_remaining_soft_budget_and_the_options_is_the_one_used_and_a_page_that_was_running_when_it_passed_is_taken(
        int softSeconds, int hardSeconds, int firstPageMilliseconds, PaymentReconciliationScanCycleEnd end, int reads)
    {
        var clock = new ManualClock();
        var spy = new SpyReader();
        var advanced = false;
        spy.AfterRead = () =>
        {
            if (!advanced)
            {
                advanced = true;
                clock.Advance(TimeSpan.FromMilliseconds(firstPageMilliseconds)); // the first page, running, takes this long; the hard budget is far
            }

            return Task.CompletedTask;
        };
        using var scopes = StubScopes(500, spy);

        var result = await Cycle(scopes, clock).RunAsync(new(PassAsOf, null), TimeSpan.FromSeconds(softSeconds), TimeSpan.FromSeconds(hardSeconds), CancellationToken.None);

        Assert.Equal(end, result.End);
        Assert.Equal(reads, spy.Reads.Count);
        Assert.Equal(reads, result.Pages.Count); // the page that was running when the soft budget passed is taken
        Assert.Equal(Candidates(500)[(reads * 50) - 1].Key, result.Continuation!.After);
        Assert.Null(result.Failure);
    }

    [Theory]
    [InlineData(0, 180, PaymentReconciliationScanCycleEnd.SoftBudgetPassed)]
    [InlineData(-5, 180, PaymentReconciliationScanCycleEnd.SoftBudgetPassed)]
    [InlineData(120, 0, PaymentReconciliationScanCycleEnd.DeadlineReached)]
    [InlineData(120, -5, PaymentReconciliationScanCycleEnd.DeadlineReached)]
    [InlineData(0, 0, PaymentReconciliationScanCycleEnd.DeadlineReached)] // both used: the hard one wins
    public async Task A_cycle_entered_with_a_budget_already_used_starts_no_page_and_hands_back_its_input_continuation(int softSeconds, int hardSeconds, PaymentReconciliationScanCycleEnd end)
    {
        var spy = new SpyReader();
        using var scopes = StubScopes(10, spy);
        var start = new PaymentReconciliationScanContinuation(PassAsOf, Candidates(10)[3].Key);

        var result = await Cycle(scopes, new ManualClock()).RunAsync(start, TimeSpan.FromSeconds(softSeconds), TimeSpan.FromSeconds(hardSeconds), CancellationToken.None);

        Assert.Equal(end, result.End);
        Assert.Empty(result.Pages);
        Assert.Null(result.Failure);
        Assert.Equal(start, result.Continuation);
        Assert.Empty(spy.Reads);
        Assert.Empty(scopes.Events); // no scope was made
    }

    [Fact]
    public async Task A_caller_already_cancelled_wins_over_a_budget_that_is_already_used()
    {
        using var scopes = StubScopes(10, new SpyReader());
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Cycle(scopes, new ManualClock()).RunAsync(new(PassAsOf, null), TimeSpan.Zero, TimeSpan.Zero, caller.Token));

        Assert.Empty(scopes.Events);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task The_remaining_hard_budget_stops_the_running_page_the_cycle_waits_for_it_and_its_scope_keeps_the_finished_pages_and_the_input_cursor_of_the_page_that_was_cut(int blocked)
    {
        var attempts = await AttemptsAsync(["Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);
        var (reached, release, asked) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        gateway.BeforeAnswer = async (reference, token) =>
        {
            if (reference == attempts[blocked].ProviderReference)
            {
                asked.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    reached.TrySetResult();
                    await release.Task;
                    throw;
                }
            }
        };
        var clock = new ManualClock();
        using var scopes = ScopesFor([gateway], new SpyReader());

        var running = Cycle(scopes, clock, new PaymentReconciliationScanCycleOptions { PageSize = 1 }).RunAsync(new(At, null), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(30), CancellationToken.None);
        await asked.Task.WaitAsync(FailSafe);
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.False(reached.Task.IsCompleted); // the caller's 30 s, not the options' 180 s, are the deadline: not yet
        clock.Advance(TimeSpan.FromSeconds(1));
        await reached.Task.WaitAsync(FailSafe);

        Assert.False(running.IsCompleted);
        Assert.DoesNotContain($"released:{blocked + 1}", scopes.Events); // the scope is held until the page has left
        release.SetResult();
        var result = await running.WaitAsync(FailSafe);

        Assert.Equal(PaymentReconciliationScanCycleEnd.DeadlineReached, result.End);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Failure);
        Assert.Equal(blocked, result.Pages.Count);
        Assert.Equal(new PaymentReconciliationScanContinuation(At, blocked == 0 ? null : result.Pages[0].Next), result.Continuation); // the input cursor of the page that was cut
        Assert.Equal(blocked, await CountAsync("PaymentTransactions"));
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_full_page_that_comes_back_whole_at_the_hard_deadline_is_taken_the_cursor_moves_and_no_page_is_started_whether_or_not_the_timer_has_reported(bool timerReports, bool countLimitToo)
    {
        TimeProvider clock = timerReports ? new ManualClock() : new SilentClock();
        var spy = new SpyReader();
        using var scopes = StubScopes(500, spy);
        scopes.WhileReleasing = _ =>
        {
            Tick(clock, TimeSpan.FromSeconds(30)); // the page has left; its scope is released as the caller's 30 s are used
            return Task.CompletedTask;
        };
        var options = countLimitToo ? new PaymentReconciliationScanCycleOptions { MaxPageReads = 1 } : new PaymentReconciliationScanCycleOptions();

        var result = await Cycle(scopes, clock, options).RunAsync(new(PassAsOf, null), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.DeadlineReached, result.End); // the deadline before the count limit
        Assert.Null(result.Failure);
        var page = Assert.Single(result.Pages);
        Assert.Equal(50, page.Entries.Count);
        Assert.Equal(new PaymentReconciliationScanContinuation(PassAsOf, page.Next), result.Continuation); // the cursor of the page just taken
        Assert.Single(spy.Reads);
        Assert.Equal(["made:1", "released:1"], scopes.Events); // no scope after it
    }

    [Theory]
    [InlineData(30)]
    [InlineData(0)]
    public async Task A_short_or_empty_page_that_comes_back_whole_at_the_hard_deadline_ends_the_pass_with_no_continuation(int count)
    {
        var clock = new ManualClock();
        using var scopes = StubScopes(count, new SpyReader());
        scopes.WhileReleasing = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            return Task.CompletedTask;
        };

        var result = await Cycle(scopes, clock).RunAsync(new(PassAsOf, null), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, result.End);
        Assert.Null(result.Continuation);
        Assert.Null(result.Failure);
        Assert.Equal(count, Assert.Single(result.Pages).Entries.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task While_the_hard_budget_passes_the_count_limit_and_the_end_of_the_pass_come_before_the_soft_budget(bool fullPage)
    {
        var clock = new ManualClock();
        using var scopes = StubScopes(fullPage ? 500 : 30, new SpyReader());
        scopes.WhileReleasing = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(10)); // the soft budget (10 s) has passed; the hard one (180 s) is far
            return Task.CompletedTask;
        };

        var result = await Cycle(scopes, clock, new PaymentReconciliationScanCycleOptions { MaxPageReads = 1 }).RunAsync(new(PassAsOf, null), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(180), CancellationToken.None);

        Assert.Equal(fullPage ? PaymentReconciliationScanCycleEnd.CountBudgetUsed : PaymentReconciliationScanCycleEnd.PassFinished, result.End);
        Assert.Single(result.Pages);
    }

    [Fact]
    public async Task A_cancellation_of_the_caller_reported_while_a_scope_is_released_as_the_hard_budget_passes_is_raised_and_no_page_follows()
    {
        var clock = new ManualClock();
        var spy = new SpyReader();
        using var scopes = StubScopes(500, spy);
        var (releasing, proceed) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        scopes.WhileReleasing = async _ =>
        {
            releasing.TrySetResult();
            await proceed.Task;
        };
        using var caller = new CancellationTokenSource();

        var running = Cycle(scopes, clock).RunAsync(new(PassAsOf, null), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(30), caller.Token);
        await releasing.Task.WaitAsync(FailSafe);
        clock.Advance(TimeSpan.FromSeconds(30)); // the hard budget passes while the scope is held
        await caller.CancelAsync();
        proceed.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(FailSafe)); // the caller wins over the hard budget
        Assert.Single(spy.Reads);
        Assert.Equal(["made:1", "released:1"], scopes.Events);
    }

    // ---------- A3: a failure after a commit, then a cycle again in a new scope ----------

    [Fact]
    public async Task A_page_that_fails_after_an_earlier_page_committed_keeps_the_cursor_of_that_page_drops_its_scope_and_the_next_cycle_writes_nothing_twice()
    {
        var attempts = await AttemptsAsync(["Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);
        var fail = new FailOnNth("INSERT INTO \"Reservations\"", 2); // the first booking goes through, the second one (the second page's candidate) fails
        var spy = new SpyReader();
        using var scopes = ScopesFor([gateway], spy, interceptors: fail);
        var cycle = Cycle(scopes, new ManualClock(), new PaymentReconciliationScanCycleOptions { PageSize = 1 });

        var failed = await cycle.RunAsync(new(At, null), CancellationToken.None);

        Assert.True(fail.Fired);
        Assert.Equal(PaymentReconciliationScanCycleEnd.PageFaulted, failed.End);
        Assert.Equal("Injected failure at one write step.", failed.Failure!.GetBaseException().Message); // EF wraps it; the cycle hands the exception over as it came
        var done = Assert.Single(failed.Pages);
        Assert.Equal(attempts[0].AttemptId, Assert.Single(done.Entries).Candidate.AttemptId);
        Assert.Equal(new PaymentReconciliationScanContinuation(At, done.Next), failed.Continuation); // the cursor of the finished page, nothing from the failed one
        Assert.Equal(["made:1", "released:1", "made:2", "released:2"], scopes.Events); // the failed scope was released
        Assert.Equal([attempts[0].ProviderReference, attempts[1].ProviderReference], gateway.Calls);
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0])));
        Assert.Equal("Expired", await AttemptStatusAsync(attempts[1])); // its Tx D rolled back, its Capture had committed
        await AssertBookingsAsync(1);
        var kept = await RowsAsync([Txn(0)], attempts.Take(1));
        var observed = (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)));

        Factory.Clock.UtcNow = At.AddHours(1);
        var again = await cycle.RunAsync(failed.Continuation!, CancellationToken.None); // failure removed, a scope that is new

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, again.End);
        Assert.Equal([attempts[1].AttemptId], Seen([again]));
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(1)), await AttemptStatusAsync(attempts[1])));
        Assert.Equal(["made:1", "released:1", "made:2", "released:2", "made:3", "released:3", "made:4", "released:4"], scopes.Events);
        Assert.Equal(4, scopes.Contexts.Distinct().Count()); // not one context was used twice, the failed one included
        Assert.Equal(2, await CountAsync("PaymentTransactions"));
        Assert.Equal(2, await CountAsync("PaymentChargeEvidence"));
        await AssertBookingsAsync(2); // one for each attempt, none twice
        Assert.Equal(kept, await RowsAsync([Txn(0)], attempts.Take(1))); // the finished page's rows did not move
        Assert.Equal(observed, (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)))); // no first observation moved
        await AssertQuietAsync();
    }

    // ---------- A4: the outcomes of a finished page, the cursor that moves, no retry ----------

    [Fact]
    public async Task The_outcomes_the_caller_must_act_on_stay_in_the_finished_page_the_cursor_moves_past_them_and_nothing_is_asked_twice()
    {
        var attempts = await AttemptsAsync(["Expired", "Cancelled", "Cancelled"]);
        var gateway = Gateway(attempts, 0);
        gateway.BeforeAnswer = (reference, _) =>
            reference == attempts[1].ProviderReference ? throw new InvalidOperationException("synthetic provider failure")
            : reference == attempts[2].ProviderReference ? throw new PaymentGatewayUnavailableException()
            : Task.CompletedTask;
        var spy = new SpyReader();
        using var scopes = ScopesFor([gateway], spy);
        var options = new PaymentReconciliationScanCycleOptions { PageSize = 3, MaxPageReads = 1 };

        var result = await Cycle(scopes, new ManualClock(), options).RunAsync(new(At, null), CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.CountBudgetUsed, result.End);
        var page = Assert.Single(result.Pages);
        Assert.Equal(
            [PaymentReconciliationLookupOutcome.Processed, PaymentReconciliationLookupOutcome.Failed, PaymentReconciliationLookupOutcome.Unavailable],
            page.Entries.Select(entry => entry.Result.Outcome));
        Assert.Equal(new PaymentReconciliationScanContinuation(At, page.Entries[2].Candidate.Key), result.Continuation); // past the unavailable one, which stays a candidate for the caller
        Assert.Equal(attempts.Select(attempt => attempt.ProviderReference), gateway.Calls); // each asked once, no inline retry
        Assert.Equal(3, spy.Finds); // one read again each, nothing else
        Assert.Single(spy.Reads);
        Assert.Equal(1, await CountAsync("PaymentTransactions"));
        await AssertBookingsAsync(1);
    }

    // ---------- A5: a lost webhook through the cycle, on the migrated database ----------

    [Fact]
    public async Task A_lost_webhook_goes_through_the_cycle_the_real_reader_the_index_migration_applied_and_the_fake_provider_to_exactly_one_booking_and_folio_Payment()
    {
        var attempts = await AttemptsAsync(["Expired"]);
        var gateway = Gateway(attempts, 0);
        Assert.Equal(0, await CountAsync("PaymentProviderEvents"));
        Assert.Equal(
            "1|true",
            await ScalarAsync<string>(
                """
                SELECT count(*)::text || '|' || coalesce(bool_and(i.indisvalid), false)::text AS "Value" FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid
                WHERE c.relname = 'IX_PaymentAttempts_ExpiresAtUtc_Id_Candidates' AND i.indrelid = '"PaymentAttempts"'::regclass
                """)); // the index of #234 is there and valid on this database
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261216071239_AddPaymentReconciliationCandidateIndex' """));
        using var scopes = ScopesFor([gateway], new SpyReader());
        var cycle = Cycle(scopes, new ManualClock()); // the contract values: 50, two reads, 100 candidates

        var result = await cycle.RunAsync(new(At, null), CancellationToken.None);

        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, result.End);
        var entry = Assert.Single(Assert.Single(result.Pages).Entries);
        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, entry.Result.Outcome);
        Assert.Equal(PaymentChargeProcessingStatus.Settlement, Assert.Single(entry.Result.Processing!.Entries).Status);
        Assert.Equal([attempts[0].ProviderReference], gateway.Calls);
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await CountAsync("PaymentTransactions")));
        await AssertBookingsAsync(1);
        Assert.Equal(0, await CountAsync("PaymentProviderEvents")); // no webhook, no inbox row

        var rows = await RowsAsync([Txn(0)], attempts);
        var next = await cycle.RunAsync(new(At.AddHours(1), null), CancellationToken.None); // a later pass: the settled attempt is no candidate any more
        Assert.Equal(PaymentReconciliationScanCycleEnd.PassFinished, next.End);
        Assert.Equal(0, next.CandidatesRead);
        Assert.Equal(rows, await RowsAsync([Txn(0)], attempts));
        await AssertBookingsAsync(1);
        await AssertQuietAsync();
    }
}
