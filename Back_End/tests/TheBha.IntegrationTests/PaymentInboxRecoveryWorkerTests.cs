using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16M: decides when the worker's pass starts. The worker waits here before EVERY pass; a test releases one pass at a time and learns that the pass is over when the worker is waiting again. No sleep orders anything; the 30-second limit is only a fail-safe.
/// </summary>
public sealed class WorkerTicks
{
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _go = new(0);
    private readonly SemaphoreSlim _entered = new(0);
    private readonly ConcurrentQueue<TimeSpan> _delays = new();

    /// <summary>The wait each pass asked for, in order.</summary>
    public TimeSpan[] Delays => [.. _delays];

    public Task Pause(TimeSpan delay, CancellationToken cancellationToken)
    {
        _delays.Enqueue(delay);
        _entered.Release();
        return _go.WaitAsync(cancellationToken);
    }

    /// <summary>The worker is waiting (any pass before it is over).</summary>
    public async Task ArriveAsync() => Assert.True(await _entered.WaitAsync(FailSafe), "The worker never reached its wait.");

    public void Release() => _go.Release();

    /// <summary>Lets exactly one pass run and returns when the worker is waiting again.</summary>
    public async Task PassAsync()
    {
        Release();
        await ArriveAsync();
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR16M, no database: the passes, the cursor, the waits, the failure classes and the shutdown of <see cref="PaymentInboxRecoveryWorker"/> with a real <see cref="PaymentInboxRecovery"/> and a real <see cref="PaymentChargeProcessing"/> built on
/// scripted stores, one DI scope per call exactly as a host gives them. These cases are in the integration project because the unit project cannot reference Infrastructure; they need no PostgreSQL. What the real stores do with a Charge, and every race, is covered on PostgreSQL by
/// <c>PaymentInboxRecoveryWorkerStoreTests</c>. The link-changed answer cannot be forced on PostgreSQL (the Staff link does not exist), so it is not covered here either.
/// </summary>
public sealed class PaymentInboxRecoveryWorkerTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-09T03:00:00Z");
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);

    private static PaymentInboxKey Key(int n) => new(T0.AddSeconds(n), Guid.Parse($"00000000-0000-0000-0000-{n:D12}"));

    private static PaymentInboxEntry Row(int n, bool noReference = false, string provider = "fake-test", string? reference = null) =>
        new(Key(n).Id, provider, $"evt_{n}", noReference ? null : reference ?? $"ref_{n}", Key(n).ReceivedAtUtc);

    private static string Tx(int n) => $"txn_ref_{n}";

    private static string[] Txs(params int[] rows) => [.. rows.Select(Tx)];

    private static (PaymentInboxKey? After, PaymentInboxKey Bound, int Limit) Read(PaymentInboxKey? after, PaymentInboxKey bound) => (after, bound, 10);

    private static GatewayReferenceStatus Paid(string reference) =>
        new(reference, [new GatewayCharge("txn_" + reference, GatewayChargeState.Paid, 1_000_000, "VND", "merchant-synthetic")], null);

    private static async Task StopAsync(PaymentInboxRecoveryWorker worker) => await worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);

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

    private sealed class CapturedLog : ILogger<PaymentInboxRecoveryWorker>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));

        public string[] Warnings => [.. Entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.Message)];
    }

    private sealed class FaultyScopes(IServiceScopeFactory inner, int failCreateAt, int failDisposeAt) : IServiceScopeFactory
    {
        private int _count;

        public IServiceScope CreateScope()
        {
            var number = Interlocked.Increment(ref _count);
            if (number == failCreateAt)
            {
                throw new InvalidOperationException("scope SECRET failure");
            }

            var scope = inner.CreateScope();
            return number == failDisposeAt ? new ThrowingScope(scope) : scope;
        }

        private sealed class ThrowingScope(IServiceScope scope) : IServiceScope
        {
            public IServiceProvider ServiceProvider => scope.ServiceProvider;

            public void Dispose()
            {
                scope.Dispose();
                throw new InvalidOperationException("dispose SECRET failure");
            }
        }
    }

    /// <summary>The inbox, the gateway, Capture's store and the clock are doubles; Recovery, Capture, the verifier and the processor are the real classes; every call is counted.</summary>
    private sealed class Rig
    {
        private int _scopeSeq;
        private int _readCount;
        private int _boundReads;
        private int _clockReads;

        public Rig(int rows)
        {
            for (var n = 1; n <= rows; n++)
            {
                Rows.Add(Row(n));
            }

            var services = new ServiceCollection();
            services.AddScoped(_ => new ScopeProbe(this));
            services.AddScoped(provider =>
            {
                var probe = provider.GetRequiredService<ScopeProbe>();
                probe.Kind = "recover";
                Events.Enqueue($"recover:{probe.Id}");
                return new PaymentInboxRecovery(new Inbox(this), [new Gateway(this)], LookupTimeout);
            });
            services.AddScoped(provider =>
            {
                var probe = provider.GetRequiredService<ScopeProbe>();
                probe.Kind = "process";
                Events.Enqueue($"process:{probe.Id}");
                return new PaymentChargeProcessing(
                    new PaymentChargeCapture(new PaymentChargeVerifier(new Attempts(), new Merchants()), new Known(), new Captures(this), new CountingClock(this)), new Triage(), new Settlement());
            });
            Provider = services.BuildServiceProvider();
        }

        public ServiceProvider Provider { get; }
        public TimeSpan? LookupTimeout { get; set; }
        public List<PaymentInboxEntry> Rows { get; } = [];
        public Gauge Gauge { get; } = new();
        public CapturedLog Log { get; } = new();
        public ConcurrentQueue<string> Events { get; } = new();
        public ConcurrentQueue<string> Recorded { get; } = new();
        public ConcurrentQueue<string> Asked { get; } = new();
        public ConcurrentQueue<(PaymentInboxKey? After, PaymentInboxKey Bound, int Limit)> Reads { get; } = new();
        public HashSet<string> FaultyTx { get; } = [];
        public HashSet<string> RetryTx { get; } = [];
        public Func<int, Exception?>? ReadFault { get; set; }
        public Func<string, CancellationToken, Task>? CaptureHook { get; set; }
        public Func<string, CancellationToken, Task<GatewayReferenceStatus>> Answer { get; set; } = (reference, _) => Task.FromResult(Paid(reference));
        public int BoundReads => Volatile.Read(ref _boundReads);
        public int ReadCount => Volatile.Read(ref _readCount);
        public int ClockReads => Volatile.Read(ref _clockReads);

        public PaymentInboxRecoveryWorker NewWorker(PaymentInboxRecoveryWorkerOptions? options = null, WorkerTicks? ticks = null, Func<IServiceScopeFactory, IServiceScopeFactory>? scopes = null)
        {
            var factory = Provider.GetRequiredService<IServiceScopeFactory>();
            return new PaymentInboxRecoveryWorker(scopes?.Invoke(factory) ?? factory, options ?? new PaymentInboxRecoveryWorkerOptions(), Log, ticks is null ? (Func<TimeSpan, CancellationToken, Task>?)null : ticks.Pause);
        }

        private sealed class ScopeProbe(Rig rig) : IDisposable, IAsyncDisposable
        {
            public int Id { get; } = Interlocked.Increment(ref rig._scopeSeq);
            public string Kind { get; set; } = "unused";

            public void Dispose() => rig.Events.Enqueue($"{Kind}-disposed:{Id}");

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private sealed class Inbox(Rig rig) : IPaymentInboxReader
        {
            public async Task<PaymentInboxKey?> ReadUpperBoundAsync(CancellationToken cancellationToken)
            {
                using var gate = rig.Gauge.Enter();
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Increment(ref rig._boundReads);
                return rig.Rows.Count == 0 ? null : rig.Rows.OrderBy(row => row.ReceivedAtUtc).ThenBy(row => row.Id).Select(row => new PaymentInboxKey(row.ReceivedAtUtc, row.Id)).Last();
            }

            public async Task<IReadOnlyList<PaymentInboxEntry>> ReadReceivedAsync(PaymentInboxKey? after, PaymentInboxKey bound, int limit, CancellationToken cancellationToken)
            {
                using var gate = rig.Gauge.Enter();
                await Task.Yield();
                var index = Interlocked.Increment(ref rig._readCount);
                rig.Reads.Enqueue((after, bound, limit));
                if (rig.ReadFault?.Invoke(index) is { } fault)
                {
                    throw fault;
                }

                return [.. rig.Rows
                    .Where(row => (after is null || Compare(new PaymentInboxKey(row.ReceivedAtUtc, row.Id), after) > 0) && Compare(new PaymentInboxKey(row.ReceivedAtUtc, row.Id), bound) <= 0)
                    .OrderBy(row => row.ReceivedAtUtc).ThenBy(row => row.Id).Take(limit)];
            }

            private static int Compare(PaymentInboxKey a, PaymentInboxKey b) => a.ReceivedAtUtc != b.ReceivedAtUtc ? a.ReceivedAtUtc.CompareTo(b.ReceivedAtUtc) : a.Id.CompareTo(b.Id);
        }

        private sealed class Gateway(Rig rig) : IPaymentGateway
        {
            public string Provider => "fake-test";

            public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException();

            public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope) => throw new NotSupportedException();

            public async Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken)
            {
                using var gate = rig.Gauge.Enter();
                rig.Asked.Enqueue(providerReference);
                await Task.Yield();
                return await rig.Answer(providerReference, cancellationToken);
            }
        }

        private sealed class Captures(Rig rig) : IPaymentChargeStore
        {
            public async Task<PaymentChargeRecordStatus> RecordAsync(PaymentChargeObservation observation, CancellationToken cancellationToken)
            {
                using var gate = rig.Gauge.Enter();
                var id = observation.ProviderTransactionId;
                rig.Recorded.Enqueue(id);
                await Task.Yield();
                if (rig.CaptureHook is { } hook)
                {
                    await hook(id, cancellationToken);
                }

                if (rig.FaultyTx.Contains(id))
                {
                    throw new InvalidOperationException("boom SECRET-message");
                }

                return rig.RetryTx.Contains(id) ? PaymentChargeRecordStatus.AttemptChanged : PaymentChargeRecordStatus.ChargeRecorded;
            }
        }

        private sealed class CountingClock(Rig rig) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow()
            {
                Interlocked.Increment(ref rig._clockReads);
                return T0;
            }
        }

        private sealed class Attempts : IPaymentAttemptSnapshotReader
        {
            public Task<PaymentAttemptSnapshot?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken) =>
                Task.FromResult<PaymentAttemptSnapshot?>(new PaymentAttemptSnapshot(Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.Parse("22222222-2222-2222-2222-222222222222"), 1_000_000));
        }

        private sealed class Merchants : IPaymentExpectedMerchants
        {
            public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) => Task.FromResult<string?>("merchant-synthetic");
        }

        private sealed class Known : IPaymentKnownMerchants
        {
            public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken) => Task.FromResult(true);
        }

        /// <summary>Every Charge stops at Triage: the processor answers normally and Tx D is never asked.</summary>
        private sealed class Triage : IPaymentChargeTriageStore
        {
            public Task<PaymentChargeTriageResult> TriageAsync(string provider, string providerTransactionId, CancellationToken cancellationToken) =>
                Task.FromResult(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, null, ConflictMarked: false));
        }

        private sealed class Settlement : IPaymentChargeSettlementStore
        {
            public Task<PaymentChargeSettlementResult> SettleAsync(string provider, string providerTransactionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }

    // ---------- the options ----------

    [Fact]
    public void The_options_default_to_a_batch_of_ten_a_wait_of_thirty_seconds_a_lookup_limit_of_ten_and_three_failures_in_a_row()
    {
        var options = new PaymentInboxRecoveryWorkerOptions();

        Assert.Equal((10, TimeSpan.FromSeconds(30), (TimeSpan?)TimeSpan.FromSeconds(10), 3), (options.BatchSize, options.Pause, options.LookupTimeout, options.MaxConsecutiveRowFaults));
        Assert.Same(options, options.Validate());
        Assert.NotNull(new PaymentInboxRecoveryWorkerOptions { BatchSize = 1, LookupTimeout = null }.Validate());
        Assert.NotNull(new PaymentInboxRecoveryWorkerOptions { BatchSize = PaymentInboxRecovery.MaxBatchSize }.Validate());
    }

    [Theory]
    [InlineData(0, 30, 10, 3)]
    [InlineData(101, 30, 10, 3)]
    [InlineData(10, 0, 10, 3)]
    [InlineData(10, 30, 0, 3)]
    [InlineData(10, 30, 10, 0)]
    public void An_option_outside_its_limits_is_refused_when_the_worker_is_made(int batch, int pauseSeconds, int timeoutSeconds, int faults)
    {
        var options = new PaymentInboxRecoveryWorkerOptions { BatchSize = batch, Pause = TimeSpan.FromSeconds(pauseSeconds), LookupTimeout = TimeSpan.FromSeconds(timeoutSeconds), MaxConsecutiveRowFaults = faults };

        Assert.Throws<ArgumentOutOfRangeException>(() => new Rig(0).NewWorker(options));
    }

    private const long MaxLookupTicks = 4_294_967_294L * TimeSpan.TicksPerMillisecond; // what PaymentInboxRecovery (and CancelAfter) accepts

    [Theory]
    [InlineData(1L, true)]
    [InlineData(MaxLookupTicks, true)]
    [InlineData(MaxLookupTicks + 1, false)]
    [InlineData(long.MaxValue, false)]
    public void A_lookup_limit_is_accepted_up_to_what_Recovery_takes_and_refused_above_it_when_the_worker_is_made(long ticks, bool accepted)
    {
        Assert.Equal(MaxLookupTicks, PaymentInboxRecovery.MaxLookupTimeout.Ticks); // the constant above follows the real bound
        var rig = new Rig(0);
        var options = new PaymentInboxRecoveryWorkerOptions { LookupTimeout = TimeSpan.FromTicks(ticks) };

        if (accepted)
        {
            Assert.Null(rig.NewWorker(options).Cursor);
        }
        else
        {
            var error = Assert.Throws<ArgumentOutOfRangeException>(() => rig.NewWorker(options));
            Assert.Equal(nameof(PaymentInboxRecoveryWorkerOptions.LookupTimeout), error.ParamName);
        }

        Assert.Empty(rig.Events); // the check is at construction: no scope was made and no recovery or processing service was resolved
        Assert.Equal((0, 0), (rig.BoundReads, rig.ReadCount));
    }

    // ---------- the waits, the sweep and its cursor ----------

    [Fact]
    public async Task Every_pass_waits_first_a_sweep_keeps_its_bound_a_finished_sweep_starts_the_next_from_the_beginning_and_no_two_passes_overlap()
    {
        var rig = new Rig(25);
        var ticks = new WorkerTicks();
        var worker = rig.NewWorker(ticks: ticks);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await ticks.ArriveAsync();
            Assert.Equal((0, 0), (rig.BoundReads, rig.ReadCount)); // even the first pass waits
            await ticks.PassAsync(); // rows 1 to 10
            rig.Rows.Add(Row(26)); // commits after the sweep started, behind its bound
            await ticks.PassAsync(); // rows 11 to 20: a FULL batch in the middle of the sweep, and the worker waited again
            Assert.NotNull(worker.Cursor);
            await ticks.PassAsync(); // rows 21 to 25: the sweep is finished
            Assert.Null(worker.Cursor);
            await ticks.PassAsync(); // a new sweep: from the beginning, with a new bound
        }
        finally
        {
            await StopAsync(worker);
        }

        Assert.Equal([Read(null, Key(25)), Read(Key(10), Key(25)), Read(Key(20), Key(25)), Read(null, Key(26))], rig.Reads.ToArray());
        Assert.Equal(Txs([.. Enumerable.Range(1, 25), .. Enumerable.Range(1, 10)]), rig.Recorded.ToArray()); // row 26 was not in the first sweep, and rows 1 to 10 are met again in the second
        Assert.Equal(5, ticks.Delays.Length);
        Assert.All(ticks.Delays, delay => Assert.Equal(TimeSpan.FromSeconds(30), delay));
        Assert.Equal(1, rig.Gauge.Max);
    }

    [Fact]
    public async Task An_empty_inbox_and_a_failed_read_are_paced_by_the_wait_one_pass_for_each_release_and_a_later_pass_recovers()
    {
        var rig = new Rig(0);
        var ticks = new WorkerTicks();
        var worker = rig.NewWorker(ticks: ticks);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await ticks.ArriveAsync();
            await ticks.PassAsync();
            await ticks.PassAsync();
            Assert.Equal((2, 0), (rig.BoundReads, rig.ReadCount)); // an empty sweep reads no page and does not spin

            rig.Rows.AddRange([Row(1), Row(2), Row(3)]);
            rig.ReadFault = _ => new InvalidOperationException("boom SECRET-message");
            await ticks.PassAsync();
            await ticks.PassAsync();
            Assert.Equal(2, rig.ReadCount); // one attempt for each release
            Assert.Null(worker.Cursor);
            Assert.Empty(rig.Recorded);

            rig.ReadFault = null;
            await ticks.PassAsync();
            Assert.Equal(Txs(1, 2, 3), rig.Recorded.ToArray());
        }
        finally
        {
            await StopAsync(worker);
        }

        Assert.Equal(2, rig.Log.Warnings.Length);
        Assert.Equal(1, rig.Gauge.Max);
    }

    [Fact]
    public async Task A_restart_begins_a_new_sweep_from_the_beginning_with_a_new_bound()
    {
        var rig = new Rig(25);
        var first = rig.NewWorker();
        await first.RunPassAsync(CancellationToken.None);
        Assert.NotNull(first.Cursor);

        var restarted = rig.NewWorker();
        Assert.Null(restarted.Cursor);
        await restarted.RunPassAsync(CancellationToken.None);

        Assert.Equal(2, rig.BoundReads);
        Assert.Equal([Read(null, Key(25)), Read(null, Key(25))], rig.Reads.ToArray());
    }

    // ---------- failures other than a shutdown ----------

    [Fact]
    public async Task A_failure_in_reading_stops_the_pass_with_nothing_processed_the_cursor_kept_and_the_next_pass_repeats_the_same_read()
    {
        var rig = new Rig(25);
        var worker = rig.NewWorker();
        await worker.RunPassAsync(CancellationToken.None);
        var kept = worker.Cursor;
        Assert.Equal(Key(10), kept!.After);
        var processedBefore = rig.Recorded.Count;

        rig.ReadFault = index => index == 2 ? new InvalidOperationException("boom SECRET-message") : null;
        var failed = await worker.RunPassAsync(CancellationToken.None);

        Assert.Equal((PaymentInboxPassEnd.Faulted, 0), (failed.End, failed.Rows));
        Assert.Same(kept, worker.Cursor);
        Assert.Equal(processedBefore, rig.Recorded.Count); // nothing was processed
        var tail = rig.Events.TakeLast(2).ToArray();
        Assert.StartsWith("recover:", tail[0]);
        Assert.StartsWith("recover-disposed:", tail[1]); // the scope of the failed read was released

        var next = await worker.RunPassAsync(CancellationToken.None);

        Assert.Equal(PaymentInboxPassEnd.Continued, next.End);
        Assert.Equal(Key(10), rig.Reads.ToArray()[1].After); // the failed read...
        Assert.Equal(Key(10), rig.Reads.ToArray()[2].After); // ...and the one after it ask for the same page
        Assert.Equal(Key(20), worker.Cursor!.After);
    }

    [Fact]
    public async Task A_row_that_fails_is_skipped_in_a_scope_of_its_own_the_pass_goes_on_and_any_normal_answer_resets_the_count()
    {
        var rig = new Rig(15);
        rig.FaultyTx.UnionWith([Tx(2), Tx(3), Tx(5)]);
        rig.RetryTx.Add(Tx(4)); // a normal answer (RetryLater) between the failures
        var worker = rig.NewWorker();

        var pass = await worker.RunPassAsync(CancellationToken.None);

        Assert.Equal((PaymentInboxPassEnd.Continued, 10, 7, 3, 1), (pass.End, pass.Rows, pass.Processed, pass.RowFaults, pass.RetryLaterEntries)); // F F R F: the count never reached three
        Assert.Equal(Key(10), worker.Cursor!.After);
        Assert.Equal(Key(15), worker.Cursor.Bound);
        Assert.Equal(10, rig.ClockReads); // every lookup of the batch was handed to the processor once
        foreach (var n in new[] { 1, 2, 3, 5, 6, 7, 8, 9, 10 })
        {
            Assert.Equal(1, rig.Recorded.Count(id => id == Tx(n)));
        }

        // one scope for the read, released before anything was processed, then one new scope per row, each released before the next row
        var events = rig.Events.ToArray();
        Assert.Equal(2 + 20, events.Length);
        Assert.StartsWith("recover:", events[0]);
        Assert.StartsWith("recover-disposed:", events[1]);
        var scopes = events.Skip(2).Chunk(2).ToArray();
        Assert.All(scopes, pair =>
        {
            Assert.StartsWith("process:", pair[0]);
            Assert.Equal(pair[0].Split(':')[1], pair[1].Replace("process-disposed:", string.Empty));
        });
        Assert.Equal(10, scopes.Select(pair => pair[0]).Distinct().Count());
        Assert.Equal(3, rig.Log.Warnings.Length);
    }

    [Fact]
    public async Task Three_failures_in_a_row_stop_the_pass_the_same_stop_repeats_on_the_next_pass_with_the_cursor_not_moving_and_a_later_pass_goes_on()
    {
        var rig = new Rig(25);
        rig.FaultyTx.UnionWith([Tx(2), Tx(3), Tx(4)]);
        var worker = rig.NewWorker();

        var first = await worker.RunPassAsync(CancellationToken.None);

        Assert.Equal((PaymentInboxPassEnd.Stopped, 10, 1, 3), (first.End, first.Rows, first.Processed, first.RowFaults));
        Assert.Null(worker.Cursor); // as it was before the batch
        Assert.Equal(Txs(1, 2, 3, 4), rig.Recorded.ToArray()); // the rows after the stop were not processed
        Assert.Equal(4, rig.ClockReads);
        Assert.Equal(10, rig.Asked.Count); // but the whole batch had been asked

        var second = await worker.RunPassAsync(CancellationToken.None);

        Assert.Equal((PaymentInboxPassEnd.Stopped, 1, 3), (second.End, second.Processed, second.RowFaults));
        Assert.Null(worker.Cursor);
        Assert.Equal(Txs(1, 2, 3, 4, 1, 2, 3, 4), rig.Recorded.ToArray()); // the start of the batch is replayed, the rest still waits
        Assert.Equal(20, rig.Asked.Count);
        Assert.DoesNotContain(Tx(5), rig.Recorded);

        rig.FaultyTx.Clear();
        var third = await worker.RunPassAsync(CancellationToken.None);

        Assert.Equal((PaymentInboxPassEnd.Continued, 10), (third.End, third.Processed));
        Assert.Equal(Key(10), worker.Cursor!.After);
        Assert.Equal(3, rig.Recorded.Count(id => id == Tx(1))); // replayed once more
    }

    [Theory]
    [InlineData(1, 0, PaymentInboxPassEnd.Faulted, 0)] // the scope of the read cannot be made
    [InlineData(0, 1, PaymentInboxPassEnd.Faulted, 0)] // the scope of the read cannot be released
    [InlineData(4, 0, PaymentInboxPassEnd.Stopped, 2)] // the scope of the third row cannot be made
    [InlineData(0, 3, PaymentInboxPassEnd.Stopped, 2)] // the scope of the second row cannot be released
    public async Task A_scope_that_cannot_be_made_or_released_stops_the_pass_it_is_not_a_row_failure_and_the_cursor_is_kept(int failCreateAt, int failDisposeAt, PaymentInboxPassEnd expected, int rowsProcessed)
    {
        var rig = new Rig(25);
        var worker = rig.NewWorker(scopes: factory => new FaultyScopes(factory, failCreateAt, failDisposeAt));

        var pass = await worker.RunPassAsync(CancellationToken.None);

        Assert.Equal((expected, 0), (pass.End, pass.RowFaults));
        Assert.Null(worker.Cursor);
        Assert.Equal(Txs([.. Enumerable.Range(1, rowsProcessed)]), rig.Recorded.ToArray());
        Assert.Single(rig.Log.Warnings.Where(message => message.Contains("InvalidOperationException", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Every_outcome_of_a_lookup_reaches_the_processor_once_and_those_without_money_reach_no_store()
    {
        var rig = new Rig(0);
        rig.Rows.AddRange([Row(1, noReference: true), Row(2, provider: "other-provider"), Row(3), Row(4), Row(5), Row(6)]);
        rig.Answer = (reference, _) => reference switch
        {
            "ref_3" => throw new PaymentGatewayUnavailableException(),
            "ref_4" => Task.FromResult<GatewayReferenceStatus>(null!),
            "ref_5" => Task.FromResult(new GatewayReferenceStatus(reference, [], null)),
            _ => Task.FromResult(Paid(reference))
        };
        var worker = rig.NewWorker();

        var pass = await worker.RunPassAsync(CancellationToken.None);

        Assert.Equal((PaymentInboxPassEnd.Finished, 6, 6, 0), (pass.End, pass.Rows, pass.Processed, pass.RowFaults)); // missing reference, no gateway, unavailable, failed, looked with nothing, looked with money
        Assert.Equal(6, rig.ClockReads);
        Assert.Equal(Txs(6), rig.Recorded.ToArray()); // only the Paid charge reached Capture's store
        Assert.Equal(6, rig.Events.Count(entry => entry.StartsWith("process:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_logs_hold_only_failure_types_outcomes_and_counts()
    {
        var rig = new Rig(0);
        rig.Rows.AddRange([Row(1, reference: "ref_SECRET_1"), Row(2, reference: "ref_SECRET_2"), Row(3, reference: "ref_SECRET_3")]);
        rig.FaultyTx.Add("txn_ref_SECRET_2");
        rig.Answer = (reference, _) => reference == "ref_SECRET_3" ? throw new InvalidOperationException("gateway SECRET detail") : Task.FromResult(Paid(reference));
        var worker = rig.NewWorker();

        await worker.RunPassAsync(CancellationToken.None);
        rig.ReadFault = _ => new InvalidOperationException("read SECRET detail");
        await worker.RunPassAsync(CancellationToken.None);

        var entries = rig.Log.Entries.ToArray();
        Assert.True(entries.Length >= 3);
        Assert.All(entries, entry =>
        {
            Assert.Null(entry.Exception); // no exception object, so no message and no stack
            Assert.DoesNotContain("SECRET", entry.Message, StringComparison.Ordinal);
        });
        Assert.All(rig.Log.Warnings, message => Assert.Contains("InvalidOperationException", message, StringComparison.Ordinal));
    }

    // ---------- shutdown ----------

    [Fact]
    public async Task A_shutdown_during_the_wait_ends_the_worker_before_any_pass()
    {
        var rig = new Rig(5);
        var ticks = new WorkerTicks();
        var worker = rig.NewWorker(ticks: ticks);
        await worker.StartAsync(CancellationToken.None);
        await ticks.ArriveAsync();

        await StopAsync(worker);

        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal((0, 0, 0), (rig.BoundReads, rig.ReadCount, rig.ClockReads));
        Assert.Empty(rig.Log.Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shutdown_during_a_lookup_ends_the_worker_even_when_the_adapter_wraps_it_and_nothing_is_processed(bool wraps)
    {
        var rig = new Rig(3);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Answer = async (reference, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException) when (wraps)
            {
                throw new InvalidOperationException("wrapped by the adapter");
            }

            return Paid(reference);
        };
        var ticks = new WorkerTicks();
        var worker = rig.NewWorker(ticks: ticks);
        await worker.StartAsync(CancellationToken.None);
        await ticks.ArriveAsync();
        ticks.Release();
        await started.Task.WaitAsync(FailSafe);

        await StopAsync(worker);

        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal(["ref_1"], rig.Asked.ToArray()); // the second row was never asked
        Assert.Empty(rig.Recorded);
        Assert.Equal(0, rig.ClockReads); // the processor was never started
        Assert.Empty(rig.Log.Warnings); // a shutdown is not a failure
        Assert.Null(worker.Cursor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shutdown_during_processing_ends_the_worker_starts_no_new_row_and_is_not_counted_as_a_failure(bool wraps)
    {
        var rig = new Rig(3);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.CaptureHook = async (id, token) =>
        {
            if (id != Tx(2))
            {
                return;
            }

            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException) when (wraps)
            {
                throw new InvalidOperationException("wrapped by the store");
            }
        };
        var ticks = new WorkerTicks();
        var worker = rig.NewWorker(ticks: ticks);
        await worker.StartAsync(CancellationToken.None);
        await ticks.ArriveAsync();
        ticks.Release();
        await started.Task.WaitAsync(FailSafe);

        await StopAsync(worker);

        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal(Txs(1, 2), rig.Recorded.ToArray()); // the third row was not started
        Assert.Equal(2, rig.ClockReads);
        Assert.Equal(2, rig.Events.Count(entry => entry.StartsWith("process:", StringComparison.Ordinal)));
        Assert.Empty(rig.Log.Warnings);
        Assert.Null(worker.Cursor);
    }
}
