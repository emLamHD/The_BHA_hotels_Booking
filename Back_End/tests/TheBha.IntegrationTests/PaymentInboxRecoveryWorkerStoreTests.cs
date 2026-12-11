using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16M on PostgreSQL: a test host that adds <see cref="PaymentInboxRecoveryWorker"/> with a fake gateway and the real stores of PR16A to PR16L. The worker, its scopes, Recovery, the processor and every store are real; a test releases one pass at a time (no sleep
/// orders anything). The provider is asked from a second connection's point of view with no advisory lock and no open transaction. After a settlement the inbox row is still Received and the next sweep asks again and changes nothing; a lookup that cannot answer, a limit that runs out on
/// one row and a shutdown in the middle of a lookup do not turn into money, a Failed or Cancelled attempt, or a booking; a Charge that has to be met again (a real <c>ClockBehindStoredRow</c>) is settled by a later sweep. The default host starts no worker and registers no gateway.
/// Limits: the link-changed answer cannot be forced here (the Staff link does not exist) and is covered with doubles in <c>PaymentInboxRecoveryWorkerTests</c>; one worker only (no lease), and nothing here claims the whole of T-L1 or an active reconciliation of events that never reached the inbox.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentInboxRecoveryWorkerStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory), IDisposable
{
    private readonly DateTimeOffset _clockWas = factory.Clock.UtcNow;

    /// <summary>The collection shares one clock: leave it as this test found it.</summary>
    public void Dispose() => Factory.Clock.UtcNow = _clockWas;

    private const string Merchant = "merchant-synthetic";
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);
    private static DateTimeOffset Base => FixedUtc;
    private static DateTimeOffset Observed => Base.AddMinutes(5);
    private static DateTimeOffset Paid => Base.AddMinutes(4).AddTicks(1_234_567);

    private sealed class Merchants : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) => Task.FromResult<string?>(Merchant);
    }

    private sealed class NoOtherMerchant : IPaymentKnownMerchants
    {
        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class NewIds : IReservationIdGenerator
    {
        public Guid Generate() => Guid.NewGuid();
    }

    private sealed class NoHint : IAdminActivityHint
    {
        public Task PublishAsync(string menuKey, Guid? propertyId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // ---------- fixtures ----------

    private async Task<PaymentAttemptView> AttemptAsync()
    {
        await SeedAsync();
        return Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(), NewKey(), NewToken())).Attempt);
    }

    /// <summary>A notification taken in by the real intake at <paramref name="at"/>.</summary>
    private async Task ReceiveAsync(string eventId, string reference, DateTimeOffset at)
    {
        Factory.Clock.UtcNow = at;
        var intake = new FakeNotificationGateway();
        var (body, headers) = intake.Signed(eventId, reference);
        await using var context = NewContext();
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock).ReceiveAsync(body, headers, CancellationToken.None));
    }

    /// <summary>An authenticated Received row written directly: one without a reference, or one of another provider.</summary>
    private async Task InsertAsync(int n, string eventId, string? reference, DateTimeOffset at, string provider = "fake-test")
    {
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO "PaymentProviderEvents" ("Id", "Provider", "ProviderEventId", "ReceivedAtUtc", "SignatureValid", "PayloadHash", "ProcessingStatus", "ProviderReference")
            VALUES (@id, @provider, @event, @at, true, repeat('a', 64), 'Received', @reference)
            """, connection);
        command.Parameters.AddWithValue("id", Guid.Parse($"00000000-0000-0000-0000-{n:D12}"));
        command.Parameters.AddWithValue("provider", provider);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("at", at);
        command.Parameters.AddWithValue("reference", (object?)reference ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static GatewayCharge Tx(string id, long amount) => new(id, GatewayChargeState.Paid, amount, "VND", Merchant, Paid);

    private FakeReferenceLookupGateway Gateway(string reference, params GatewayCharge[] charges) =>
        new(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus> { [reference] = new(reference, charges, null) });

    private static PaymentChargeProcessing Processor(TheBhaDbContext context, TimeProvider clock) =>
        new(
            new PaymentChargeCapture(new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new Merchants()), new NoOtherMerchant(), new PaymentChargeStore(context), clock),
            new PaymentChargeTriageStore(context, clock),
            new PaymentChargeSettlementStore(context, clock, new NewIds(), CancellationPilot.Default, new NoHint()));

    /// <summary>A host that adds the worker, the fake gateway and what its scopes resolve, and nothing else. With <paramref name="run"/> false the worker is not hosted, so a test calls its passes by hand.</summary>
    private (WebApplicationFactory<Program> Host, PaymentInboxRecoveryWorker Worker, WorkerTicks Ticks) WorkerHost(FakeReferenceLookupGateway gateway, PaymentInboxRecoveryWorkerOptions? options = null, bool run = true)
    {
        var ticks = new WorkerTicks();
        options ??= new PaymentInboxRecoveryWorkerOptions();
        var host = Host(
            enableDirect: false,
            configure: builder => builder.ConfigureServices(services =>
            {
                services.AddSingleton<IPaymentGateway>(gateway);
                services.AddScoped(provider => new PaymentInboxRecovery(new PaymentProviderEventStore(provider.GetRequiredService<TheBhaDbContext>()), provider.GetServices<IPaymentGateway>(), options.LookupTimeout));
                services.AddScoped(provider => Processor(provider.GetRequiredService<TheBhaDbContext>(), provider.GetRequiredService<TimeProvider>()));
                services.AddSingleton(provider => new PaymentInboxRecoveryWorker(provider.GetRequiredService<IServiceScopeFactory>(), options, provider.GetRequiredService<ILogger<PaymentInboxRecoveryWorker>>(), ticks.Pause));
                if (run)
                {
                    services.AddHostedService(provider => provider.GetRequiredService<PaymentInboxRecoveryWorker>());
                }
            }));
        return (host, host.Services.GetRequiredService<PaymentInboxRecoveryWorker>(), ticks);
    }

    private static async Task StopAsync(PaymentInboxRecoveryWorker worker) => await worker.StopAsync(CancellationToken.None).WaitAsync(FailSafe);

    /// <summary>A host with the worker running: waits for its first wait, then lets one pass run for each step (with the clock set to the step's time) and calls the step's check when that pass is over; the host is stopped at the end.</summary>
    private async Task RunAsync(FakeReferenceLookupGateway gateway, params (DateTimeOffset At, Func<Task> Check)[] steps)
    {
        var (host, worker, ticks) = WorkerHost(gateway);
        using (host)
        {
            try
            {
                await ticks.ArriveAsync();
                foreach (var (at, check) in steps)
                {
                    Factory.Clock.UtcNow = at;
                    await ticks.PassAsync();
                    await check();
                }
            }
            finally
            {
                await StopAsync(worker);
            }
        }
    }

    private Task<long> HeldLocksAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");

    private Task<long> OpenTransactionsAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");

    private async Task AssertQuietAsync() => Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));

    private async Task<string> RowsAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[]
                 {
                     "PaymentTransactions", "PaymentChargeEvidence", "PaymentAttempts", "PaymentProviderEvents", "InventoryHolds", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents", "AdminActivities"
                 })
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts);
    }

    private Task<long> ReceivedAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentProviderEvents" WHERE "ProcessingStatus" = 'Received' """);

    private Task<string> ChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("WaitReason", '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> AttemptStatusAsync(Guid attemptId) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptId}' """);

    private async Task AssertNothingBookedAsync()
    {
        Assert.Equal(0, await CountAsync("Reservations"));
        Assert.Equal(0, await CountAsync("FolioEntries"));
        Assert.Equal(0, await CountAsync("EmailOutboxEvents"));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
    }

    /// <summary>Exactly one booking: one reservation, one folio Payment and one RoomCharge, one confirmation e-mail and one Calendar event per unit.</summary>
    private async Task AssertOneBookingAsync()
    {
        Assert.Equal(1, await CountAsync("Reservations"));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'Payment' """));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'RoomCharge' """));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = 'ReservationConfirmed' """));
        Assert.Equal(await CountAsync("ReservationUnits"), await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
    }

    // ---------- restart, replay, no duplicate ----------

    [Fact]
    public async Task After_a_restart_a_host_with_the_worker_settles_a_committed_event_with_no_notification_leaves_it_Received_and_every_later_sweep_asks_again_and_changes_nothing()
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference, Base.AddMinutes(1)); // the intake's host is gone; only the database remains
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        string? settled = null;

        await RunAsync(
            gateway,
            (Observed, async () =>
            {
                Assert.Single(gateway.Calls); // the provider was asked by the worker, from the stored reference alone
                await AssertOneBookingAsync();
                Assert.Equal("Applied|-|-", await ChargeAsync("txn_1"));
                Assert.Equal("Confirmed", await AttemptStatusAsync(attempt.AttemptId));
                Assert.Equal(1L, await ReceivedAsync()); // still Received after a successful settlement
                settled = await RowsAsync();
            }),
            (Observed.AddMinutes(2), async () =>
            {
                Assert.Equal(2, gateway.Calls.Length); // the next sweep really asked again...
                Assert.Equal(settled, await RowsAsync()); // ...and not one row, version or stamp moved
                await AssertOneBookingAsync();
            }));

        Assert.All(gateway.Probes, seen => Assert.Equal((0L, 0L), seen)); // no advisory lock and no open transaction while the provider was asked
        await AssertQuietAsync();

        // A second restart: a new host, a new fake gateway, the same database.
        var afterRestart = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        await RunAsync(
            afterRestart,
            (Observed.AddMinutes(3), async () =>
            {
                Assert.Single(afterRestart.Calls);
                Assert.Equal(settled, await RowsAsync());
                await AssertOneBookingAsync();
            }));
        Assert.All(afterRestart.Probes, seen => Assert.Equal((0L, 0L), seen));
        await AssertQuietAsync();
    }

    // ---------- outcomes with no money ----------

    [Fact]
    public async Task A_row_without_a_reference_or_a_gateway_and_a_lookup_that_is_unavailable_or_failed_write_nothing_and_are_not_read_as_paid_or_as_an_end_of_the_attempt()
    {
        var attempt = await AttemptAsync();
        await InsertAsync(1, "evt_none", null, Base.AddMinutes(1)); // written before the reference was kept
        await InsertAsync(2, "evt_other", attempt.ProviderReference, Base.AddMinutes(2), provider: "other-provider"); // no gateway answers to it
        await InsertAsync(3, "evt_unavailable", attempt.ProviderReference, Base.AddMinutes(3));
        await InsertAsync(4, "evt_failed", attempt.ProviderReference, Base.AddMinutes(4));
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount)); // what it WOULD say if it answered
        var asked = 0;
        gateway.BeforeAnswer = (_, _) =>
            throw (Interlocked.Increment(ref asked) == 1 ? new PaymentGatewayUnavailableException() : new InvalidOperationException("provider detail"));
        Factory.Clock.UtcNow = Observed;
        var before = await RowsAsync();
        var (host, worker, _) = WorkerHost(gateway, run: false);
        using (host)
        {
            var pass = await worker.RunPassAsync(CancellationToken.None);

            Assert.Equal((PaymentInboxPassEnd.Finished, 4, 4, 0, 0), (pass.End, pass.Rows, pass.Processed, pass.RowFaults, pass.RetryLaterEntries));
        }

        Assert.Equal(2, gateway.Calls.Length); // the first two rows were not asked
        Assert.Equal(before, await RowsAsync()); // not one row, version or stamp moved
        Assert.Equal("Initiated", await AttemptStatusAsync(attempt.AttemptId)); // no money, and no Failed or Cancelled from silence
        Assert.Equal(4L, await ReceivedAsync());
        await AssertNothingBookedAsync();
        Assert.All(gateway.Probes, seen => Assert.Equal((0L, 0L), seen));
        await AssertQuietAsync();
    }

    // ---------- the limit of one lookup ----------

    [Fact]
    public async Task A_lookup_that_outlives_its_limit_is_Unavailable_and_the_rows_after_it_still_settle()
    {
        var attempt = await AttemptAsync();
        await InsertAsync(1, "evt_slow", "ref_slow", Base.AddMinutes(1));
        await ReceiveAsync("evt_2", attempt.ProviderReference, Base.AddMinutes(2));
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var leftByCancellation = false;
        gateway.BeforeAnswer = async (reference, token) =>
        {
            if (reference != "ref_slow")
            {
                return;
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token); // leaves only when the limit cancels it
            }
            finally
            {
                leftByCancellation = token.IsCancellationRequested;
            }
        };
        Factory.Clock.UtcNow = Observed;

        // The limit is real time, 200 ms: the cancellation it raises is what ends the lookup, and the 30-second fail-safe in the helpers is only a deadline.
        var (host, worker, _) = WorkerHost(gateway, new PaymentInboxRecoveryWorkerOptions { LookupTimeout = TimeSpan.FromMilliseconds(200) }, run: false);
        using (host)
        {
            var pass = await worker.RunPassAsync(CancellationToken.None).WaitAsync(FailSafe);

            Assert.Equal((PaymentInboxPassEnd.Finished, 2, 2, 0), (pass.End, pass.Rows, pass.Processed, pass.RowFaults));
        }

        Assert.True(leftByCancellation);
        Assert.Equal(["ref_slow", attempt.ProviderReference], gateway.Calls);
        await AssertOneBookingAsync(); // the row after the slow one went on to settle
        Assert.Equal("Applied|-|-", await ChargeAsync("txn_1"));
        Assert.Equal(2L, await ReceivedAsync());
        Assert.All(gateway.Probes, seen => Assert.Equal((0L, 0L), seen));
        await AssertQuietAsync();
    }

    // ---------- shutdown ----------

    [Fact]
    public async Task A_shutdown_in_the_middle_of_a_lookup_ends_the_worker_asks_nothing_more_and_changes_nothing()
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference, Base.AddMinutes(1));
        await ReceiveAsync("evt_2", attempt.ProviderReference, Base.AddMinutes(2));
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.BeforeAnswer = async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        Factory.Clock.UtcNow = Observed;
        var before = await RowsAsync();
        var (host, worker, ticks) = WorkerHost(gateway);
        using (host)
        {
            await ticks.ArriveAsync();
            ticks.Release();
            await started.Task.WaitAsync(FailSafe);

            await StopAsync(worker);

            Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        }

        Assert.Single(gateway.Calls); // the second row was not asked
        Assert.Equal(before, await RowsAsync());
        await AssertNothingBookedAsync();
        Assert.Equal(2L, await ReceivedAsync());
        await AssertQuietAsync();
    }

    // ---------- a Charge that has to be met again ----------

    [Fact]
    public async Task A_Charge_that_Tx_D_cannot_write_yet_because_the_clock_is_behind_a_stored_row_is_a_RetryLater_and_a_later_sweep_settles_it()
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference, Base.AddMinutes(1));
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "UpdatedAtUtc" = '{Observed.AddMinutes(1):O}'::timestamptz, "Version" = "Version" + 1 WHERE "Id" = '{attempt.AttemptId}' """);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var (host, worker, _) = WorkerHost(gateway, run: false);
        using (host)
        {
            Factory.Clock.UtcNow = Observed;
            var first = await worker.RunPassAsync(CancellationToken.None);

            Assert.Equal((PaymentInboxPassEnd.Finished, 1, 1, 0, 1), (first.End, first.Rows, first.Processed, first.RowFaults, first.RetryLaterEntries)); // an answer, but one to ask again
            Assert.Equal("Pending|-|-", await ChargeAsync("txn_1")); // Capture and Triage were committed; Tx D wrote nothing
            Assert.Equal("Initiated", await AttemptStatusAsync(attempt.AttemptId));
            await AssertNothingBookedAsync();
            Assert.Equal(1L, await ReceivedAsync());

            Factory.Clock.UtcNow = Observed.AddMinutes(2);
            var second = await worker.RunPassAsync(CancellationToken.None);

            Assert.Equal((PaymentInboxPassEnd.Finished, 1, 1, 0, 0), (second.End, second.Rows, second.Processed, second.RowFaults, second.RetryLaterEntries));
        }

        Assert.Equal(2, gateway.Calls.Length); // the row was met again by the next sweep
        await AssertOneBookingAsync();
        Assert.Equal("Applied|-|-", await ChargeAsync("txn_1"));
        Assert.Equal("Confirmed", await AttemptStatusAsync(attempt.AttemptId));
        Assert.Equal(1L, await ReceivedAsync());
        Assert.All(gateway.Probes, seen => Assert.Equal((0L, 0L), seen));
        await AssertQuietAsync();
    }

    // ---------- the default host ----------

    [Fact]
    public void The_default_host_starts_no_worker_and_registers_no_gateway_or_payment_recovery_service()
    {
        using var host = Host(enableDirect: false);

        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<PaymentInboxRecoveryWorker>());
        Assert.Empty(host.Services.GetServices<IPaymentGateway>());
        Assert.Null(host.Services.GetService<PaymentInboxRecoveryWorker>());
        Assert.Null(host.Services.GetService<PaymentInboxRecoveryWorkerOptions>());
        Assert.Null(host.Services.GetService<PaymentInboxRecovery>());
        Assert.Null(host.Services.GetService<PaymentChargeProcessing>());
        Assert.Null(host.Services.GetService<IPaymentInboxReader>());
    }
}
