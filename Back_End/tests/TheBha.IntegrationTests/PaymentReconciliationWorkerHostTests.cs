using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-RECON-SCHEDULER P1b, on PostgreSQL: the explicit registration <see cref="PaymentReconciliationWorkerRegistration.AddPaymentReconciliationWorker"/> through the REAL composition of the API host. Only these tests call it: the default host has no
/// reconciliation worker and no reconciliation-only registration, whatever gateway is registered. A host that opted in has exactly one worker (also when the extension is called twice), starts only with the three seams present (the missing one is named, before
/// a wait, a scope, a connection or a lookup), keeps what a caller registered and what the inbox worker registered and gives the lookup its own 5 s. The loop runs behind its one seam (a barrier instead of sleeping): the first cycle waits 60 s, cycles never overlap,
/// a stop while waiting starts nothing, a stop inside a cycle cancels it and is awaited, a failing wait ends the worker with one sanitized Error while the host lives. The worker, the cycle and the real PostgreSQL stores run under DI with a fake provider: a
/// failure in the middle of a page after a commit is retried from the same cursor and the same AsOfUtc, and a host stopped after a commit is replaced by a new host with empty state; neither writes a charge, booking, folio payment or outbox row twice and
/// no first observation moves. Fake gateway, fake merchants, synthetic data: no provider, credential or network; the shutdown timeout is set by this fixture, not assumed.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed partial class PaymentReconciliationWorkerHostTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory), IDisposable
{
    private const string Merchant = "merchant-synthetic";
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);
    private static DateTimeOffset Base => FixedUtc;
    private static DateTimeOffset At => Base.AddHours(2);
    private static DateTimeOffset Paid => Base.AddMinutes(4).AddTicks(1_234_567);
    private static readonly string WorkerCategory = typeof(PaymentReconciliationWorker).FullName!;
    private readonly DateTimeOffset _clockWas = factory.Clock.UtcNow;

    /// <summary>The collection shares one clock: leave it as this test found it.</summary>
    public void Dispose() => Factory.Clock.UtcNow = _clockWas;

    private sealed class Merchants : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) => Task.FromResult<string?>(Merchant);
    }

    private sealed class NoOtherMerchant : IPaymentKnownMerchants
    {
        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    /// <summary>Throws on the n-th command whose text contains the needle: a failure injected right at one write step.</summary>
    private sealed class FailOnNth(string needle, int nth) : DbCommandInterceptor
    {
        private int _seen;

        public bool Fired { get; private set; }

        private void Check(DbCommand command)
        {
            if (command.CommandText.Contains(needle, StringComparison.Ordinal) && Interlocked.Increment(ref _seen) == nth)
            {
                Fired = true;
                throw new InvalidOperationException("Injected failure at one write step.");
            }
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>What a caller registered for the reader (the extension must keep it): the real reader, and what every page read was asked.</summary>
    private sealed class Reads
    {
        public ConcurrentQueue<(DateTimeOffset AsOf, PaymentReconciliationCandidateKey? After, int Limit)> Seen { get; } = new();
    }

    private sealed class SpyReader(Reads reads, IPaymentReconciliationCandidateReader inner) : IPaymentReconciliationCandidateReader
    {
        public Task<IReadOnlyList<PaymentReconciliationCandidate>> ReadAsync(DateTimeOffset asOfUtc, PaymentReconciliationCandidateKey? after, int limit, CancellationToken cancellationToken)
        {
            reads.Seen.Enqueue((asOfUtc, after, limit));
            return inner.ReadAsync(asOfUtc, after, limit, cancellationToken);
        }

        public Task<PaymentReconciliationCandidate?> FindAsync(Guid attemptId, CancellationToken cancellationToken) => inner.FindAsync(attemptId, cancellationToken);
    }

    private sealed class Logs : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public (string Category, LogLevel Level, string Message, Exception? Exception)[] Worker => [.. _entries.Where(entry => entry.Category == WorkerCategory)];

        public ILogger CreateLogger(string categoryName) => new Capture(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class Capture(string category, ConcurrentQueue<(string, LogLevel, string, Exception?)> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                sink.Enqueue((category, logLevel, formatter(state, exception), exception));
        }
    }

    // ---------- fixtures ----------

    /// <summary>A seeded database and one attempt per entry of <paramref name="statuses"/> (each its own room type, night and e-mail), created one minute apart; Expired the way the one real path makes it, the others written here. The clock ends inside every window.</summary>
    private async Task<List<PaymentAttemptView>> AttemptsAsync(params string[] statuses)
    {
        await SeedAsync();
        var attempts = new List<PaymentAttemptView>();
        for (var i = 0; i < statuses.Length; i++)
        {
            Factory.Clock.UtcNow = Base.AddMinutes(i);
            attempts.Add(Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 3 + i / 2, roomType: i % 2 == 0 ? DeluxeId : FamilyId, email: $"page{i}@example.com"), NewKey(), NewToken())).Attempt));
        }

        for (var i = 0; i < statuses.Length; i++)
        {
            if (statuses[i] == "Expired")
            {
                Factory.Clock.UtcNow = attempts[i].ExpiresAtUtc;
                await using var context = NewContext();
                Assert.Equal(PaymentAttemptStatus.Expired, (await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(attempts[i].AttemptId, "fsess_1", null, CancellationToken.None)).Attempt!.Status);
            }
            else
            {
                await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{statuses[i]}', "Version" = "Version" + 1 WHERE "Id" = '{attempts[i].AttemptId}' """);
            }
        }

        Factory.Clock.UtcNow = At;
        return attempts;
    }

    private static string Txn(int index) => $"txn_{index + 1}";

    /// <summary>A fake provider that knows every attempt's reference: a Paid charge (<c>txn_n</c>, the attempt's own amount) for the indexes in <paramref name="paid"/>, none for the others.</summary>
    private FakeReferenceLookupGateway Gateway(List<PaymentAttemptView> attempts, params int[] paid) =>
        new(
            Factory.ConnectionString,
            attempts.Select((attempt, index) => (attempt, index)).ToDictionary(
                pair => pair.attempt.ProviderReference,
                pair => new GatewayReferenceStatus(pair.attempt.ProviderReference, paid.Contains(pair.index) ? [new GatewayCharge(Txn(pair.index), GatewayChargeState.Paid, pair.attempt.PayableAmount, "VND", Merchant, Paid)] : [], null)));

    /// <summary>A host from the real composition. Only the seams with no runtime implementation are registered here (each only when asked), the wait, and what a test needs to look at; scope validation is explicit.</summary>
    private WebApplicationFactory<Program> ReconHost(
        IPaymentGateway? gateway,
        WorkerTicks? ticks = null,
        bool merchants = true,
        bool knownMerchants = true,
        int registrations = 1,
        Logs? logs = null,
        FailOnNth? fail = null,
        Reads? reads = null,
        Func<TimeSpan, CancellationToken, Task>? pause = null,
        PaymentReconciliationSchedulerSettings? scheduler = null,
        params (string Key, string Value)[] settings) =>
        Host(
            enableDirect: false,
            configure: builder =>
            {
                builder.UseDefaultServiceProvider(options => options.ValidateScopes = true);
                foreach (var (key, value) in settings)
                {
                    builder.UseSetting(key, value);
                }

                if (logs is not null)
                {
                    builder.ConfigureLogging(logging => logging.AddProvider(logs));
                }

                builder.ConfigureServices(services =>
                {
                    services.Configure<HostOptions>(options => options.ShutdownTimeout = FailSafe); // set here, never the default: StopAsync waits for a cycle that is told to stop
                    if (gateway is not null)
                    {
                        services.AddSingleton(gateway);
                    }

                    if (merchants)
                    {
                        services.AddSingleton<IPaymentExpectedMerchants, Merchants>();
                    }

                    if (knownMerchants)
                    {
                        services.AddSingleton<IPaymentKnownMerchants, NoOtherMerchant>();
                    }

                    if (fail is not null)
                    {
                        services.RemoveAll<DbContextOptions<TheBhaDbContext>>();
                        services.AddDbContext<TheBhaDbContext>(options => options
                            .UseNpgsql(Factory.ConnectionString, npgsql => npgsql.MigrationsAssembly("TheBha.Infrastructure"))
                            .AddInterceptors(fail));
                    }

                    if (reads is not null)
                    {
                        services.AddScoped<IPaymentReconciliationCandidateReader>(provider => new SpyReader(reads, new PaymentReconciliationCandidateReader(provider.GetRequiredService<TheBhaDbContext>())));
                    }

                    Func<TimeSpan, CancellationToken, Task>? wait = pause ?? (ticks is null ? null : ticks.Pause);
                    if (wait is not null)
                    {
                        services.AddSingleton(new PaymentReconciliationWorkerPause(wait));
                    }

                    if (scheduler is not null)
                    {
                        services.AddSingleton(scheduler);
                    }

                    for (var i = 0; i < registrations; i++)
                    {
                        services.AddPaymentReconciliationWorker();
                    }
                });
            });

    private static ValueTask Stop(WebApplicationFactory<Program> host) => new(host.DisposeAsync().AsTask().WaitAsync(FailSafe));

    private async Task<string> SnapshotAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[] { "PaymentTransactions", "PaymentChargeEvidence", "PaymentAttempts", "InventoryHolds", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents", "AdminActivities" })
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts);
    }

    private Task<string> ChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("WaitReason", '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> AttemptStatusAsync(PaymentAttemptView attempt) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);

    private Task<string> FirstObservedAsync(string txn) =>
        ScalarAsync<string>($"""SELECT to_char("FirstObservedAtUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{txn}' """);

    /// <summary>The xmin and a hash of every row of these transactions' Charge and evidence and of these attempts: whatever moves a version, a stamp or a value shows.</summary>
    private Task<string> RowsAsync(IEnumerable<string> txns, IEnumerable<PaymentAttemptView> attempts)
    {
        var list = string.Join(",", txns.Select(txn => $"'{txn}'"));
        var ids = string.Join(",", attempts.Select(attempt => $"'{attempt.AttemptId}'"));
        return ScalarAsync<string>(
            $"""
             SELECT coalesce((SELECT string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)) FROM "PaymentTransactions" t WHERE "ProviderTransactionId" IN ({list})), '') || ';' ||
                    coalesce((SELECT string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)) FROM "PaymentChargeEvidence" t WHERE "ProviderTransactionId" IN ({list})), '') || ';' ||
                    coalesce((SELECT string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)) FROM "PaymentAttempts" t WHERE "Id" IN ({ids})), '') AS "Value"
             """);
    }

    /// <summary>
    /// No advisory lock and no transaction left open by any backend of this database: nothing of the worker is still holding anything. <paramref name="schedulerSessions"/> is how many scheduler sessions (the one session lock of the right to run, held by a worker whose host is still up) may exist.
    /// </summary>
    private async Task AssertQuietAsync(long schedulerSessions = 0)
    {
        var locks = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""") - schedulerSessions;
        var open = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");
        Assert.Equal((0L, 0L), (locks, open));
    }

    /// <summary>Exactly <paramref name="bookings"/> bookings: that many reservations, folio Payments, room charges and confirmation e-mails, and one Calendar event per unit.</summary>
    private async Task AssertBookingsAsync(int bookings)
    {
        Assert.Equal(bookings, await CountAsync("Reservations"));
        Assert.Equal(bookings, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'Payment' """));
        Assert.Equal(bookings, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'RoomCharge' """));
        Assert.Equal(bookings, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = 'ReservationConfirmed' """));
        Assert.Equal(await CountAsync("ReservationUnits"), await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
    }

    private static string FlattenedMessages(Exception exception)
    {
        var parts = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            parts.Add(current.Message);
        }

        return string.Join(" | ", parts);
    }

    private static readonly TimeSpan Minute = TimeSpan.FromSeconds(60);

    // ---------- H1: off by default, one worker when asked ----------

    [Fact]
    public async Task The_default_host_has_no_reconciliation_worker_and_no_reconciliation_only_registration_even_with_a_gateway_and_makes_no_lookup()
    {
        var attempts = await AttemptsAsync("Expired");
        var gateway = Gateway(attempts, 0);
        var before = await SnapshotAsync();
        using var host = ReconHost(gateway, registrations: 0);
        _ = host.Services;

        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<PaymentReconciliationWorker>());
        Assert.Null(host.Services.GetService<PaymentReconciliationWorker>());
        Assert.Null(host.Services.GetService<PaymentReconciliationCycle>());
        Assert.Null(host.Services.GetService<PaymentReconciliationScanCycle>());
        Assert.Null(host.Services.GetService<PaymentReconciliationRetryFirstPhase>());
        Assert.Null(host.Services.GetService<PaymentReconciliationWorkerPause>());
        using var scope = host.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<IPaymentReconciliationCandidateReader>());
        Assert.Null(scope.ServiceProvider.GetService<PaymentReconciliationLookup>());
        Assert.Null(scope.ServiceProvider.GetService<PaymentReconciliationPageRunner>());
        Assert.Null(scope.ServiceProvider.GetService<PaymentChargeProcessing>()); // the money path is composed by the inbox switch or by this extension, nothing else
        Assert.Empty(gateway.Calls);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_host_that_opted_in_has_one_worker_and_one_hosted_registration_however_often_the_extension_was_called(int calls)
    {
        var attempts = await AttemptsAsync("Expired");
        var gateway = Gateway(attempts, 0);
        var ticks = new WorkerTicks();
        using var host = ReconHost(gateway, ticks, registrations: calls);
        _ = host.Services;
        await ticks.ArriveAsync();

        var worker = Assert.Single(host.Services.GetServices<IHostedService>().OfType<PaymentReconciliationWorker>());
        Assert.Same(worker, host.Services.GetRequiredService<PaymentReconciliationWorker>());
        Assert.Single(host.Services.GetServices<PaymentReconciliationWorker>());
        await ticks.PassAsync();
        Assert.Equal([Minute, Minute], ticks.Delays); // a second worker would have waited a second time at the start
        Assert.Single(gateway.Calls);
    }

    [Theory]
    [InlineData("no-gateway", "IPaymentGateway")]
    [InlineData("no-expected-merchants", "IPaymentExpectedMerchants")]
    [InlineData("no-known-merchants", "IPaymentKnownMerchants")]
    public async Task A_host_that_opted_in_without_a_seam_does_not_start_names_it_and_waits_asks_and_writes_nothing(string kind, string named)
    {
        var attempts = await AttemptsAsync("Expired");
        var gateway = Gateway(attempts, 0);
        var ticks = new WorkerTicks();
        var before = await SnapshotAsync();

        var started = false;
        var failure = Record.Exception(() =>
        {
            using var host = kind switch
            {
                "no-gateway" => ReconHost(null, ticks),
                "no-expected-merchants" => ReconHost(gateway, ticks, merchants: false),
                _ => ReconHost(gateway, ticks, knownMerchants: false)
            };
            _ = host.Services;
            started = true;
        });

        Assert.False(started);
        Assert.NotNull(failure);
        Assert.Contains(named, FlattenedMessages(failure));
        Assert.Empty(ticks.Delays); // not even a first wait was reached
        Assert.Empty(gateway.Calls);
        Assert.Equal(before, await SnapshotAsync());
        await AssertQuietAsync();
    }

    // ---------- H2: shared registrations, lifetimes ----------

    [Fact]
    public async Task With_the_inbox_worker_on_in_the_same_host_both_run_one_worker_each_the_shared_registrations_stay_and_the_lookup_timeouts_are_not_mixed()
    {
        var attempts = await AttemptsAsync("Expired");
        var gateway = Gateway(attempts, 0);
        var ticks = new WorkerTicks();
        using var host = ReconHost(gateway, ticks, settings: [("Booking:OnlinePayment:InboxWorker:Enabled", "true"), ("Booking:OnlinePayment:InboxWorker:LookupTimeout", "00:00:02")]);
        _ = host.Services;
        await ticks.ArriveAsync();

        Assert.Single(host.Services.GetServices<IHostedService>().OfType<PaymentInboxRecoveryWorker>());
        Assert.Single(host.Services.GetServices<IHostedService>().OfType<PaymentReconciliationWorker>());
        Assert.Equal(TimeSpan.FromSeconds(2), host.Services.GetRequiredService<PaymentInboxRecoveryWorkerOptions>().LookupTimeout);
        using var scope = host.Services.CreateScope();
        var lookup = scope.ServiceProvider.GetRequiredService<PaymentReconciliationLookup>();
        Assert.Equal((TimeSpan?)TimeSpan.FromSeconds(5), typeof(PaymentReconciliationLookup).GetField("_lookupTimeout", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(lookup));
        Assert.Equal(PaymentReconciliationWorkerRegistration.LookupTimeout, TimeSpan.FromSeconds(5));
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<PaymentInboxRecovery>()); // the inbox path still composes from the shared stores
        Assert.Same(scope.ServiceProvider.GetRequiredService<PaymentChargeProcessing>(), scope.ServiceProvider.GetRequiredService<PaymentChargeProcessing>());

        await ticks.PassAsync(); // the reconciliation worker, behind its own seam, runs one cycle over the shared processing
        Assert.Single(gateway.Calls);
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0])));
        await AssertBookingsAsync(1);
    }

    [Fact]
    public async Task A_registration_a_caller_made_is_kept_scoped_services_cannot_be_taken_from_the_root_and_each_scope_gets_its_own()
    {
        var attempts = await AttemptsAsync("Expired");
        var gateway = Gateway(attempts, 0);
        var reads = new Reads();
        using var host = ReconHost(gateway, new WorkerTicks(), reads: reads);
        _ = host.Services;

        Assert.Throws<InvalidOperationException>(() => host.Services.GetService<PaymentReconciliationLookup>()); // scoped: not from the root
        Assert.Throws<InvalidOperationException>(() => host.Services.GetService<PaymentReconciliationPageRunner>());
        Assert.NotNull(host.Services.GetService<PaymentReconciliationCycle>()); // singletons that hold only the scope factory and the clock
        Assert.NotNull(host.Services.GetService<PaymentReconciliationScanCycle>());
        Assert.NotNull(host.Services.GetService<PaymentReconciliationRetryFirstPhase>());
        using var one = host.Services.CreateScope();
        using var two = host.Services.CreateScope();
        Assert.IsType<SpyReader>(one.ServiceProvider.GetRequiredService<IPaymentReconciliationCandidateReader>()); // the caller's, not the extension's
        Assert.NotSame(one.ServiceProvider.GetRequiredService<PaymentReconciliationLookup>(), two.ServiceProvider.GetRequiredService<PaymentReconciliationLookup>());
        Assert.NotSame(one.ServiceProvider.GetRequiredService<TheBhaDbContext>(), two.ServiceProvider.GetRequiredService<TheBhaDbContext>());
        Assert.Same(one.ServiceProvider.GetRequiredService<TheBhaDbContext>(), one.ServiceProvider.GetRequiredService<TheBhaDbContext>());
        Assert.Empty(gateway.Calls);
    }

    // ---------- H3: the loop under the host ----------

    [Fact]
    public async Task The_first_cycle_waits_a_minute_cycles_never_overlap_and_the_next_wait_starts_only_after_the_cycle()
    {
        var attempts = await AttemptsAsync("Expired");
        var gateway = Gateway(attempts, 0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int inFlight = 0, most = 0;
        gateway.BeforeAnswer = async (_, token) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref inFlight));
            started.TrySetResult();
            await proceed.Task.WaitAsync(token);
            Interlocked.Decrement(ref inFlight);
        };
        var ticks = new WorkerTicks();
        var before = await SnapshotAsync();
        using var host = ReconHost(gateway, ticks);
        _ = host.Services;
        await ticks.ArriveAsync();

        Assert.Equal([Minute], ticks.Delays); // the first cycle waits before it starts
        Assert.Empty(gateway.Calls);
        Assert.Equal(before, await SnapshotAsync());

        ticks.Release();
        await started.Task.WaitAsync(FailSafe); // the cycle is under way, inside a lookup
        Assert.Equal([Minute], ticks.Delays); // and the worker did not ask for another wait: nothing overlaps
        Assert.Single(gateway.Calls);

        proceed.SetResult();
        await ticks.ArriveAsync();

        Assert.Equal([Minute, Minute], ticks.Delays);
        Assert.Equal((1, 1), (most, gateway.Calls.Length));
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0])));
        await AssertBookingsAsync(1);
        await AssertQuietAsync(schedulerSessions: 1);
    }

    [Fact]
    public async Task Stopping_the_host_while_the_worker_waits_starts_no_cycle_and_writes_nothing()
    {
        var attempts = await AttemptsAsync("Expired");
        var gateway = Gateway(attempts, 0);
        var ticks = new WorkerTicks();
        var before = await SnapshotAsync();
        var host = ReconHost(gateway, ticks);
        var worker = host.Services.GetRequiredService<PaymentReconciliationWorker>();
        await ticks.ArriveAsync();

        await Stop(host);

        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal([Minute], ticks.Delays);
        Assert.Empty(gateway.Calls);
        Assert.Equal(before, await SnapshotAsync());
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_pause_that_fails_while_the_host_runs_ends_the_worker_with_one_sanitized_Error_and_no_more_cycles_while_the_host_lives()
    {
        var attempts = await AttemptsAsync("Expired");
        var gateway = Gateway(attempts, 0);
        var ticks = new WorkerTicks();
        var logs = new Logs();
        var waits = 0;
        using var host = ReconHost(gateway, ticks, logs: logs, pause: (delay, token) => ++waits == 2 ? throw new InvalidOperationException("SECRET-wait-detail") : ticks.Pause(delay, token));
        var worker = host.Services.GetRequiredService<PaymentReconciliationWorker>();
        await ticks.ArriveAsync();

        ticks.Release();
        await worker.ExecuteTask!.WaitAsync(FailSafe); // the cycle ran, the second wait failed and the worker is over

        var errors = logs.Worker.Where(entry => entry.Level >= LogLevel.Warning).ToArray();
        var error = Assert.Single(errors);
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Contains(nameof(InvalidOperationException), error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.Null(error.Exception);
        Assert.Equal(2, waits);
        Assert.Single(gateway.Calls); // no cycle after the failure
        Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested); // the host is alive
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0])));
    }

    // ---------- H4: the money path under the host, with a fault and a stop after a commit ----------

    [Fact]
    public async Task A_failure_in_the_middle_of_a_page_after_a_commit_is_tried_again_from_the_same_cursor_and_AsOfUtc_and_writes_nothing_twice()
    {
        var attempts = await AttemptsAsync("Cancelled", "Expired", "Expired");
        var gateway = Gateway(attempts, 0, 1, 2);
        var fail = new FailOnNth("INSERT INTO \"Reservations\"", 2); // the first booking (candidate two) goes through, the second (candidate three) fails
        var reads = new Reads();
        var logs = new Logs();
        var ticks = new WorkerTicks();
        var host = ReconHost(gateway, ticks, logs: logs, fail: fail, reads: reads);
        _ = host.Services;
        await ticks.ArriveAsync();

        await ticks.PassAsync(); // cycle one: the fault; the worker is waiting again

        Assert.True(fail.Fired);
        Assert.Equal([.. attempts.Select(attempt => attempt.ProviderReference)], gateway.Calls);
        Assert.Equal("UnderReview|AttemptTerminal|-", await ChargeAsync(Txn(0))); // the first candidate's commit
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(1)), await AttemptStatusAsync(attempts[1]))); // the second candidate's commit
        Assert.Equal("Expired", await AttemptStatusAsync(attempts[2])); // the third one's Tx D rolled back
        await AssertBookingsAsync(1);
        var kept = await RowsAsync([Txn(0), Txn(1)], attempts.Take(2));
        var observed = (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)), await FirstObservedAsync(Txn(2))); // the third one's Capture had committed already
        Assert.Equal([Minute, Minute], ticks.Delays); // the first fault in a row: the usual wait

        Factory.Clock.UtcNow = At.AddHours(1); // the clock moves; the cycle that tries again keeps the AsOfUtc of the page that failed
        await ticks.PassAsync(); // cycle two

        Assert.Equal([(At, (PaymentReconciliationCandidateKey?)null, 50), (At, null, 50)], reads.Seen); // same AsOfUtc, same input cursor
        Assert.Equal([.. attempts.Select(attempt => attempt.ProviderReference), attempts[0].ProviderReference, attempts[2].ProviderReference], gateway.Calls); // the settled second candidate is not a candidate any more
        Assert.Equal(("UnderReview|AttemptTerminal|-", "Applied|-|-"), (await ChargeAsync(Txn(0)), await ChargeAsync(Txn(2))));
        Assert.Equal("Confirmed", await AttemptStatusAsync(attempts[2]));
        Assert.Equal(3, await CountAsync("PaymentTransactions"));
        Assert.Equal(3, await CountAsync("PaymentChargeEvidence"));
        await AssertBookingsAsync(2); // one for each Expired attempt, none for the transaction handled twice
        Assert.Equal(kept, await RowsAsync([Txn(0), Txn(1)], attempts.Take(2))); // not one row, version or stamp of the already handled ones moved
        Assert.Equal(observed, (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)), await FirstObservedAsync(Txn(2)))); // no first observation moved
        Assert.Equal([Minute, Minute, Minute], ticks.Delays);
        var warning = Assert.Single(logs.Worker.Where(entry => entry.Level >= LogLevel.Warning));
        Assert.DoesNotContain("Injected", warning.Message); // a type, never the message
        Assert.All(logs.Worker, entry => Assert.Null(entry.Exception));
        await Stop(host);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task Stopping_the_host_inside_a_cycle_after_a_commit_cancels_it_waits_for_its_scope_and_a_new_host_with_empty_state_replays_without_writing_twice()
    {
        var attempts = await AttemptsAsync("Cancelled", "Expired", "Expired");
        var first = Gateway(attempts, 0, 1, 2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.BeforeAnswer = async (reference, token) =>
        {
            if (reference != attempts[2].ProviderReference)
            {
                return;
            }

            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token); // only the host's stopping token ends this lookup
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult(); // the lookup saw the host's stopping token
                throw;
            }
        };
        var ticks = new WorkerTicks();
        var host = ReconHost(first, ticks);
        var worker = host.Services.GetRequiredService<PaymentReconciliationWorker>();
        await ticks.ArriveAsync();
        ticks.Release();
        await started.Task.WaitAsync(FailSafe); // candidates one and two are committed, candidate three is being asked
        var kept = await RowsAsync([Txn(0), Txn(1)], attempts.Take(2));
        var observed = (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)));

        await Stop(host); // StopAsync, with the shutdown timeout this fixture set: the worker is told to stop and the cycle is awaited

        await cancelled.Task.WaitAsync(FailSafe);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal([Minute], ticks.Delays); // no second wait and so no new cycle
        Assert.Equal([.. attempts.Select(attempt => attempt.ProviderReference)], first.Calls);
        Assert.Equal(2, await CountAsync("PaymentTransactions")); // the commits stay, the candidate that was being asked wrote nothing
        Assert.Equal("Expired", await AttemptStatusAsync(attempts[2]));
        await AssertBookingsAsync(1);
        Assert.Equal(kept, await RowsAsync([Txn(0), Txn(1)], attempts.Take(2)));
        await AssertQuietAsync(); // the scope is gone: no lock, no open transaction

        var second = Gateway(attempts, 0, 1, 2);
        var reads = new Reads();
        var again = new WorkerTicks();
        Factory.Clock.UtcNow = At.AddHours(1);
        var replacement = ReconHost(second, again, reads: reads); // a new host: its worker starts with empty state
        _ = replacement.Services;
        await again.ArriveAsync();
        Assert.Equal([Minute], again.Delays);
        Assert.Empty(reads.Seen);
        await again.PassAsync();

        Assert.Equal([(At.AddHours(1), (PaymentReconciliationCandidateKey?)null, 50)], reads.Seen); // from the beginning, with a fresh AsOfUtc
        Assert.Equal([attempts[0].ProviderReference, attempts[2].ProviderReference], second.Calls); // the settled second candidate is not asked
        Assert.Equal(3, await CountAsync("PaymentTransactions"));
        Assert.Equal(3, await CountAsync("PaymentChargeEvidence"));
        Assert.Equal("Confirmed", await AttemptStatusAsync(attempts[2]));
        await AssertBookingsAsync(2);
        Assert.Equal(kept, await RowsAsync([Txn(0), Txn(1)], attempts.Take(2)));
        Assert.Equal(observed, (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1))));
        await Stop(replacement);
        await AssertQuietAsync();
    }
}
