using System.Data.Common;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16L, Tx C2 (<see cref="IPaymentAttemptTerminationStore"/>) on PostgreSQL, below the HTTP layer: the edge matrix and the expiry boundaries, the Hold released or left alone, the outcomes that write nothing (money already recorded, an
/// inconsistent Hold, a clock behind the attempt), atomic rollback and retry, the lock order, and the interleavings with Capture and Triage, Tx D, Tx C1 and Direct. Order is decided by a lock held by a second connection, by <c>pg_locks</c> and by a command
/// paused after its locks, never by sleeps. Synthetic data, the fake provider only. NOT covered: refund and Staff-link paths (they do not exist yet), so this is a subset of T-L1.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentAttemptTerminationStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Merchant = "merchant-synthetic";
    private static DateTimeOffset Base => FixedUtc; // an attempt is created at Base and its Hold expires at Base + 15 minutes
    private static DateTimeOffset Observed => Base.AddMinutes(5);
    private static DateTimeOffset Paid => Base.AddMinutes(4);
    private static readonly TimeSpan Window = TimeSpan.FromHours(168);

    private sealed class FixedIds : IReservationIdGenerator
    {
        public Guid Generate() => Guid.NewGuid();
    }

    private sealed class NoHint : IAdminActivityHint
    {
        public Task PublishAsync(string menuKey, Guid? propertyId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // ---------- fixtures ----------

    private async Task<PaymentAttemptView> NewAttemptAsync(string status = "Initiated", int nights = 1)
    {
        await SeedAsync();
        var attempt = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(nights: nights), NewKey(), NewToken())).Attempt);
        switch (status)
        {
            case "Initiated": break;
            case "AwaitingPayment": Assert.Equal(PaymentAttemptStatus.AwaitingPayment, (await SessionAsync(attempt.AttemptId, Base.AddMinutes(1))).Attempt!.Status); break;
            case "Expired": Assert.Equal(PaymentAttemptStatus.Expired, (await SessionAsync(attempt.AttemptId, attempt.ExpiresAtUtc)).Attempt!.Status); break;
            default: await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{status}', "Version" = "Version" + 1, "UpdatedAtUtc" = '{Sql(Base.AddSeconds(30))}' WHERE "Id" = '{attempt.AttemptId}' """); break;
        }

        return attempt;
    }

    private async Task<PaymentSessionRecordResult> SessionAsync(Guid attemptId, DateTimeOffset at, string reference = "fsess_1")
    {
        Factory.Clock.UtcNow = at;
        await using var context = NewContext();
        return await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(attemptId, reference, null, CancellationToken.None);
    }

    private async Task<PaymentAttemptTerminationResult> TerminateAsync(
        Guid attemptId, PaymentAttemptTerminationIntent intent, DateTimeOffset at, CancellationToken cancellationToken = default, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        return await new PaymentAttemptTerminationStore(context, new PostgreSqlWebApplicationFactory.MutableTimeProvider(at)).TerminateAsync(attemptId, intent, cancellationToken);
    }

    private async Task CaptureAsync(PaymentAttemptView attempt, string txn, DateTimeOffset at, bool grounded = true, bool conflicting = false, string? reference = null, bool unlinked = false, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        await new PaymentChargeStore(context).RecordAsync(
            new PaymentChargeObservation(FakeProvider, reference ?? attempt.ProviderReference, txn, attempt.PayableAmount, "VND", Merchant, unlinked ? null : attempt.AttemptId, grounded, PaymentChargeReview.None, conflicting, at, Paid),
            CancellationToken.None);
    }

    private async Task<PaymentChargeTriageResult> TriageAsync(string txn, DateTimeOffset at)
    {
        await using var context = NewContext();
        return await new PaymentChargeTriageStore(context, new PostgreSqlWebApplicationFactory.MutableTimeProvider(at)).TriageAsync(FakeProvider, txn, CancellationToken.None);
    }

    private async Task<PaymentChargeSettlementResult> SettleAsync(string txn, DateTimeOffset at)
    {
        await using var context = NewContext();
        return await new PaymentChargeSettlementStore(context, new PostgreSqlWebApplicationFactory.MutableTimeProvider(at), new FixedIds(), CancellationPilot.Default, new NoHint()).SettleAsync(FakeProvider, txn, CancellationToken.None);
    }

    private Task<Guid> HoldIdAsync(Guid attemptId) => ScalarAsync<Guid>($"""SELECT "HoldId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptId}' """);

    private Task<string> HoldStatusAsync(Guid holdId) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "InventoryHolds" WHERE "Id" = '{holdId}' """);

    private Task<string> HoldXminAsync(Guid holdId) => ScalarAsync<string>($"""SELECT xmin::text AS "Value" FROM "InventoryHolds" WHERE "Id" = '{holdId}' """);

    private Task<string> AttemptAsync(Guid id) =>
        ScalarAsync<string>($"""SELECT "Status" || '|v' || "Version"::text || '|' || "UpdatedAtUtc"::text AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{id}' """);

    private Task<string> StatusAsync(Guid id) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{id}' """);

    private Task<string> ChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("FolioEntryId"::text, '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task ControlAsync(int nightOffset, int limit) =>
        ExecuteAsync(
            $"""
            DELETE FROM "DailyInventoryControls" WHERE "PropertyId" = '{PropertyId}' AND "RoomTypeId" = '{DeluxeId}' AND "StayDate" = '{CheckIn.AddDays(nightOffset):yyyy-MM-dd}';
            INSERT INTO "DailyInventoryControls" ("Id", "PropertyId", "RoomTypeId", "StayDate", "SellableLimit", "IsStopSell", "CreatedAt", "UpdatedAt")
            VALUES ('{Guid.NewGuid()}', '{PropertyId}', '{DeluxeId}', '{CheckIn.AddDays(nightOffset):yyyy-MM-dd}', {limit}, false, '{Sql(Base)}', '{Sql(Base)}')
            """);

    private static string Sql(DateTimeOffset at) => at.ToString("O");

    /// <summary>Every row of every table C2 could touch (content and xmin), so "writes nothing" is exact.</summary>
    private async Task<string> RowsAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[]
                 {
                     "PaymentTransactions", "PaymentChargeEvidence", "PaymentAttempts", "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents",
                     "AdminActivities", "MenuActivityStreams"
                 })
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts);
    }

    private Task<long> HeldLocksAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");

    private Task<long> OpenTransactionsAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");

    private async Task AssertQuietAsync() => Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));

    private async Task AssertNothingBookedAsync()
    {
        Assert.Equal((0L, 0L, 0L, 0L), (await CountAsync("Reservations"), await CountAsync("FolioEntries"), await CountAsync("EmailOutboxEvents"), await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """)));
    }

    private static long ScopeKey => BookingAdvisoryLockKeys.ForRoomTypeInventoryScope(PropertyId, DeluxeId);

    private long NightKey(int offset) => BookingAdvisoryLockKeys.ForInventory(PropertyId, DeluxeId, CheckIn.AddDays(offset));

    private async Task WaitForWaitersAsync(long key, long waiters)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var sql = $"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND objsubid = 1 AND NOT granted""";
        while (await ScalarAsync<long>(sql) < waiters)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    /// <summary>A second connection that holds one advisory lock until committed: whoever asks for it parks, and <c>pg_locks</c> shows that.</summary>
    private sealed class LockHolder : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction _transaction;

        private LockHolder(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static async Task<LockHolder> TakeAsync(string connectionString, long key)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync();
            await using var take = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", connection, transaction);
            await take.ExecuteNonQueryAsync();
            return new LockHolder(connection, transaction);
        }

        public Task ReleaseAsync() => _transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    /// <summary>Pauses the first command whose text contains the needle, right before it runs: the transaction behind it holds every lock it took so far, so a rival can only wait.</summary>
    private sealed class PauseAt(string needle) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _tripped;

        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(60));

        public void Release() => _released.TrySetResult();

        private async Task PauseAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains(needle, StringComparison.Ordinal) && Interlocked.Exchange(ref _tripped, 1) == 0)
            {
                _reached.TrySetResult();
                await _released.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await PauseAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await PauseAsync(command, cancellationToken);
            return result;
        }
    }

    /// <summary>At the first command with the needle: throws, or cancels the call's token (the command then runs with a cancelled token). Either way the call ends before COMMIT.</summary>
    private sealed class FaultAt(string needle, CancellationTokenSource? cancel) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        private void Check(DbCommand command)
        {
            if (!Fired && command.CommandText.Contains(needle, StringComparison.Ordinal))
            {
                Fired = true;
                if (cancel is null)
                {
                    throw new InvalidOperationException("Injected failure at one write step.");
                }

                cancel.Cancel();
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

    private sealed class LockLog : DbCommandInterceptor
    {
        public List<string> Events { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal)) Events.Add("lock:" + command.Parameters[0].Value);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class EndLog(LockLog log) : DbTransactionInterceptor
    {
        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            log.Events.Add("rollback");
            return base.TransactionRolledBackAsync(transaction, eventData, cancellationToken);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            log.Events.Add("commit");
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    // ---------- the edge matrix ----------

    [Theory]
    [InlineData("Initiated", PaymentAttemptTerminationIntent.Failure, PaymentAttemptTerminationStatus.Applied, "Failed")]
    [InlineData("Initiated", PaymentAttemptTerminationIntent.Cancellation, PaymentAttemptTerminationStatus.StatusNotAllowed, "Initiated")]
    [InlineData("AwaitingPayment", PaymentAttemptTerminationIntent.Failure, PaymentAttemptTerminationStatus.Applied, "Failed")]
    [InlineData("AwaitingPayment", PaymentAttemptTerminationIntent.Cancellation, PaymentAttemptTerminationStatus.Applied, "Cancelled")]
    [InlineData("Expired", PaymentAttemptTerminationIntent.Failure, PaymentAttemptTerminationStatus.StatusNotAllowed, "Expired")]
    [InlineData("Expired", PaymentAttemptTerminationIntent.Cancellation, PaymentAttemptTerminationStatus.StatusNotAllowed, "Expired")]
    [InlineData("NeedsReview", PaymentAttemptTerminationIntent.Failure, PaymentAttemptTerminationStatus.StatusNotAllowed, "NeedsReview")]
    [InlineData("NeedsReview", PaymentAttemptTerminationIntent.Cancellation, PaymentAttemptTerminationStatus.StatusNotAllowed, "NeedsReview")]
    [InlineData("Failed", PaymentAttemptTerminationIntent.Failure, PaymentAttemptTerminationStatus.Replayed, "Failed")]
    [InlineData("Failed", PaymentAttemptTerminationIntent.Cancellation, PaymentAttemptTerminationStatus.StatusNotAllowed, "Failed")]
    [InlineData("Cancelled", PaymentAttemptTerminationIntent.Cancellation, PaymentAttemptTerminationStatus.Replayed, "Cancelled")]
    [InlineData("Cancelled", PaymentAttemptTerminationIntent.Failure, PaymentAttemptTerminationStatus.StatusNotAllowed, "Cancelled")]
    public async Task The_edge_matrix_applies_only_the_three_edges_and_every_other_pair_writes_nothing(
        string status, PaymentAttemptTerminationIntent intent, PaymentAttemptTerminationStatus expected, string expectedStatus)
    {
        var attempt = await NewAttemptAsync(status);
        var holdId = await HoldIdAsync(attempt.AttemptId);
        var before = await RowsAsync();
        var versionBefore = await ScalarAsync<string>($"""SELECT "Version"::text AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);
        var at = Base.AddMinutes(16); // past the Hold's expiry for every row: a valid command still applies there (T)

        var result = await TerminateAsync(attempt.AttemptId, intent, at);

        Assert.Equal((expected, expectedStatus), (result.Status, result.AttemptStatus.ToString()));
        Assert.Equal(expectedStatus, await StatusAsync(attempt.AttemptId));
        if (expected == PaymentAttemptTerminationStatus.Applied)
        {
            Assert.True(result.HoldReleased);
            Assert.Equal("Cancelled", await HoldStatusAsync(holdId));
            Assert.Equal((long.Parse(versionBefore) + 1).ToString(), await ScalarAsync<string>($"""SELECT "Version"::text AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
            Assert.True(await ScalarAsync<bool>($"""SELECT "UpdatedAtUtc" = '{Sql(at)}'::timestamptz AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
            Assert.Equal((1L, 1L, 0L, 0L), (await CountAsync("PaymentAttempts"), await CountAsync("InventoryHolds"), await CountAsync("PaymentTransactions"), await CountAsync("PaymentChargeEvidence")));
            await AssertNothingBookedAsync();
        }
        else
        {
            Assert.False(result.HoldReleased);
            Assert.Equal(before, await RowsAsync()); // the Hold included: an earlier decision is never changed
        }

        await AssertQuietAsync();
    }

    [Fact]
    public async Task An_unknown_attempt_is_not_found_and_an_undefined_intent_is_refused_before_any_lock()
    {
        await NewAttemptAsync();
        var before = await RowsAsync();

        Assert.Equal(PaymentAttemptTerminationStatus.NotFound, (await TerminateAsync(Guid.NewGuid(), PaymentAttemptTerminationIntent.Failure, Observed)).Status);
        Assert.Equal(PaymentAttemptTerminationStatus.NotFound, (await TerminateAsync(Guid.Empty, PaymentAttemptTerminationIntent.Cancellation, Observed)).Status);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => TerminateAsync(Guid.NewGuid(), (PaymentAttemptTerminationIntent)42, Observed));

        Assert.Equal(before, await RowsAsync());
        await AssertQuietAsync();
    }

    // ---------- the expiry boundaries (T) ----------

    [Theory]
    [InlineData("Initiated", PaymentAttemptTerminationIntent.Failure, -1)]
    [InlineData("Initiated", PaymentAttemptTerminationIntent.Failure, 0)]
    [InlineData("Initiated", PaymentAttemptTerminationIntent.Failure, 1)]
    [InlineData("AwaitingPayment", PaymentAttemptTerminationIntent.Cancellation, -1)]
    [InlineData("AwaitingPayment", PaymentAttemptTerminationIntent.Cancellation, 0)]
    [InlineData("AwaitingPayment", PaymentAttemptTerminationIntent.Cancellation, 1)]
    public async Task A_valid_command_applies_before_at_and_after_the_expiry_and_releases_the_Active_Hold_each_time(string status, PaymentAttemptTerminationIntent intent, int secondsFromExpiry)
    {
        var attempt = await NewAttemptAsync(status);
        var holdId = await HoldIdAsync(attempt.AttemptId);
        Assert.Equal("Active", await HoldStatusAsync(holdId));

        var result = await TerminateAsync(attempt.AttemptId, intent, attempt.ExpiresAtUtc.AddSeconds(secondsFromExpiry));

        Assert.Equal((PaymentAttemptTerminationStatus.Applied, true), (result.Status, result.HoldReleased));
        Assert.Equal((intent == PaymentAttemptTerminationIntent.Failure ? "Failed" : "Cancelled", "Cancelled"), (await StatusAsync(attempt.AttemptId), await HoldStatusAsync(holdId)));
        await AssertQuietAsync();
    }

    // ---------- the Hold ----------

    [Fact]
    public async Task A_Hold_already_Cancelled_on_the_right_snapshot_is_left_untouched_while_the_attempt_ends()
    {
        var attempt = await NewAttemptAsync("AwaitingPayment");
        var holdId = await HoldIdAsync(attempt.AttemptId);
        await ExecuteAsync($"""UPDATE "InventoryHolds" SET "Status" = 'Cancelled' WHERE "Id" = '{holdId}' """);
        var xmin = await HoldXminAsync(holdId);

        var result = await TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Cancellation, Base.AddMinutes(2));

        Assert.Equal((PaymentAttemptTerminationStatus.Applied, false), (result.Status, result.HoldReleased));
        Assert.Equal(("Cancelled", xmin), (await StatusAsync(attempt.AttemptId), await HoldXminAsync(holdId)));
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("confirmed", PaymentHoldDataIssue.HoldConfirmed)]
    [InlineData("currency", PaymentHoldDataIssue.HoldDiffersFromAttempt)]
    [InlineData("night", PaymentHoldDataIssue.HoldItemsDiffer)]
    public async Task A_Hold_that_does_not_fit_its_attempt_blocks_before_any_write(string defect, PaymentHoldDataIssue expected)
    {
        var attempt = await NewAttemptAsync("AwaitingPayment", nights: 2);
        var holdId = await HoldIdAsync(attempt.AttemptId);
        switch (defect)
        {
            case "confirmed": await ExecuteAsync($"""UPDATE "InventoryHolds" SET "Status" = 'Confirmed' WHERE "Id" = '{holdId}' """); break;
            case "currency": await ExecuteAsync($"""UPDATE "InventoryHolds" SET "CurrencyCode" = 'USD' WHERE "Id" = '{holdId}' """); break;
            default: await ExecuteAsync($"""DELETE FROM "InventoryHoldItemNights" WHERE "StayDate" = '{CheckIn.AddDays(1):yyyy-MM-dd}' """); break;
        }

        var before = await RowsAsync();
        var result = await TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Base.AddMinutes(2));

        Assert.Equal((PaymentAttemptTerminationStatus.InconsistentHold, expected, PaymentAttemptStatus.AwaitingPayment), (result.Status, result.HoldIssue, result.AttemptStatus));
        Assert.Equal(before, await RowsAsync());
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_clock_behind_the_attempt_is_answered_not_thrown_and_the_same_instant_is_enough()
    {
        var attempt = await NewAttemptAsync("AwaitingPayment"); // last updated at Base + 1 minute
        var before = await RowsAsync();

        var behind = await TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Base);

        Assert.Equal((PaymentAttemptTerminationStatus.ClockBehindStoredRow, PaymentAttemptStatus.AwaitingPayment), (behind.Status, behind.AttemptStatus));
        Assert.Equal(before, await RowsAsync());
        await AssertQuietAsync();
        Assert.Equal(PaymentAttemptTerminationStatus.Applied, (await TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Base.AddMinutes(1))).Status);
    }

    // ---------- money already recorded (E) ----------

    [Theory]
    [InlineData("Initiated", "mark")]
    [InlineData("Initiated", "charge")]
    [InlineData("Initiated", "evidence-only")]
    [InlineData("Initiated", "conflicting-evidence")]
    [InlineData("AwaitingPayment", "mark")]
    [InlineData("AwaitingPayment", "charge")]
    [InlineData("AwaitingPayment", "evidence-only")]
    [InlineData("AwaitingPayment", "conflicting-evidence")]
    public async Task Money_recorded_before_C2_blocks_it_with_every_row_kept_and_nothing_judged(string status, string kind)
    {
        var attempt = await NewAttemptAsync(status);
        switch (kind)
        {
            case "mark":
                await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "ObservedPaidTotal" = 1000, "ObservedAtUtc" = '{Sql(Base.AddMinutes(2))}', "Version" = "Version" + 1, "UpdatedAtUtc" = '{Sql(Base.AddMinutes(2))}' WHERE "Id" = '{attempt.AttemptId}' """);
                break;
            case "charge": await CaptureAsync(attempt, "txn_1", Observed); break;
            case "evidence-only": await CaptureAsync(attempt, "txn_1", Observed, grounded: false); break;
            default: await CaptureAsync(attempt, "txn_1", Observed, conflicting: true); break;
        }

        var before = await RowsAsync();
        var charges = await CountAsync("PaymentTransactions");
        var evidence = await CountAsync("PaymentChargeEvidence");
        var holdId = await HoldIdAsync(attempt.AttemptId);

        var result = await TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Base.AddMinutes(20));

        Assert.Equal(PaymentAttemptTerminationStatus.PaidEvidencePresent, result.Status);
        Assert.Equal((kind == "charge" ? 1L : 0L, kind == "mark" ? 0L : 1L), (charges, evidence));
        Assert.Equal(before, await RowsAsync()); // the Charge and the evidence both kept, the attempt and the Hold as they were
        Assert.Equal("Active", await HoldStatusAsync(holdId));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task Evidence_of_another_reference_does_not_block_C2()
    {
        var attempt = await NewAttemptAsync("AwaitingPayment");
        // The observation must be unlinked (AttemptId null): a linked one with a reference the attempt does not own is refused by Capture (AttemptChanged) and writes nothing, so nothing would be there to prove C2 ignores it.
        await CaptureAsync(attempt, "txn_other", Observed, reference: "bha_some_other_attempt", unlinked: true);
        Assert.Equal((1L, 1L, 0L), (await CountAsync("PaymentChargeEvidence"), await CountAsync("PaymentTransactions"), await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "AttemptId" IS NOT NULL""")));
        var holdId = await HoldIdAsync(attempt.AttemptId);
        var strangers = await StrangerRowsAsync();

        var result = await TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Cancellation, Base.AddMinutes(20));

        Assert.Equal((PaymentAttemptTerminationStatus.Applied, true), (result.Status, result.HoldReleased));
        Assert.Equal(("Cancelled", "Cancelled"), (await StatusAsync(attempt.AttemptId), await HoldStatusAsync(holdId)));
        Assert.Equal(strangers, await StrangerRowsAsync()); // the other reference's evidence and Charge are not touched
    }

    private Task<string> StrangerRowsAsync() =>
        ScalarAsync<string>(
            """
            SELECT (SELECT coalesce(string_agg(md5(to_jsonb(e)::text), ',' ORDER BY md5(to_jsonb(e)::text)), '') FROM "PaymentChargeEvidence" e) || '|'
                || (SELECT coalesce(string_agg(md5(to_jsonb(c)::text), ',' ORDER BY md5(to_jsonb(c)::text)), '') FROM "PaymentTransactions" c) AS "Value"
            """);

    // ---------- atomicity ----------

    [Theory]
    [InlineData("UPDATE \"InventoryHolds\"", false)]
    [InlineData("UPDATE \"PaymentAttempts\"", false)]
    [InlineData("UPDATE \"InventoryHolds\"", true)]
    [InlineData("UPDATE \"PaymentAttempts\"", true)]
    public async Task A_failure_or_a_cancellation_before_COMMIT_rolls_back_the_attempt_and_the_Hold_together_frees_the_locks_and_a_retry_applies(string needle, bool cancel)
    {
        var attempt = await NewAttemptAsync("AwaitingPayment");
        var holdId = await HoldIdAsync(attempt.AttemptId);
        var before = await RowsAsync();
        using var cts = new CancellationTokenSource();
        var fault = new FaultAt(needle, cancel ? cts : null);

        await Assert.ThrowsAnyAsync<Exception>(() => TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Base.AddMinutes(2), cts.Token, fault));

        Assert.True(fault.Fired);
        Assert.Equal(before, await RowsAsync()); // a different scope sees neither change
        Assert.Equal(("AwaitingPayment", "Active"), (await StatusAsync(attempt.AttemptId), await HoldStatusAsync(holdId)));
        await AssertQuietAsync();

        var retry = await TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Base.AddMinutes(3));

        Assert.Equal((PaymentAttemptTerminationStatus.Applied, true), (retry.Status, retry.HoldReleased));
        Assert.Equal(("Failed", "Cancelled"), (await StatusAsync(attempt.AttemptId), await HoldStatusAsync(holdId)));
    }

    // ---------- the locks (L) ----------

    [Theory]
    [InlineData("applied")]
    [InlineData("hold-cancelled")]
    [InlineData("replay")]
    [InlineData("status-not-allowed")]
    [InlineData("paid")]
    [InlineData("inconsistent")]
    [InlineData("clock-behind")]
    [InlineData("not-found")]
    public async Task The_locks_run_attempt_then_Hold_then_scope_then_nights_only_as_far_as_the_answer_needs_and_never_a_transaction_or_folio_lock(string scenario)
    {
        var attempt = await NewAttemptAsync(scenario is "replay" ? "Failed" : scenario is "status-not-allowed" ? "NeedsReview" : "AwaitingPayment", nights: 2);
        var holdId = await HoldIdAsync(attempt.AttemptId);
        var id = attempt.AttemptId;
        var at = Base.AddMinutes(2);
        switch (scenario)
        {
            case "hold-cancelled": await ExecuteAsync($"""UPDATE "InventoryHolds" SET "Status" = 'Cancelled' WHERE "Id" = '{holdId}' """); break;
            case "paid": await CaptureAsync(attempt, "txn_1", Observed, grounded: false); break;
            case "inconsistent": await ExecuteAsync($"""UPDATE "InventoryHolds" SET "CurrencyCode" = 'USD' WHERE "Id" = '{holdId}' """); break;
            case "clock-behind": at = Base; break;
            case "not-found": id = Guid.NewGuid(); break;
        }

        var log = new LockLog();
        await TerminateAsync(id, PaymentAttemptTerminationIntent.Failure, at, default, log, new EndLog(log));

        var attemptLock = $"lock:{BookingAdvisoryLockKeys.ForPaymentAttempt(id)}";
        var holdLock = $"lock:{BookingAdvisoryLockKeys.ForHoldTransition(holdId)}";
        string[] plan = [$"lock:{ScopeKey}", $"lock:{NightKey(0)}", $"lock:{NightKey(1)}"];
        string[] expected = scenario switch
        {
            "applied" => [attemptLock, holdLock, .. plan, "commit"],
            "hold-cancelled" => [attemptLock, holdLock, "commit"],
            "inconsistent" => [attemptLock, holdLock, "rollback"],
            "clock-behind" => [attemptLock, holdLock, .. plan, "rollback"],
            _ => [attemptLock, "rollback"]
        };
        Assert.Equal(expected, log.Events);
    }

    // ---------- concurrent terminal commands ----------

    [Theory]
    [InlineData(PaymentAttemptTerminationIntent.Failure, PaymentAttemptTerminationIntent.Failure)]
    [InlineData(PaymentAttemptTerminationIntent.Failure, PaymentAttemptTerminationIntent.Cancellation)]
    [InlineData(PaymentAttemptTerminationIntent.Cancellation, PaymentAttemptTerminationIntent.Failure)]
    public async Task Two_terminal_commands_for_one_attempt_write_once_and_the_loser_changes_no_decision(PaymentAttemptTerminationIntent first, PaymentAttemptTerminationIntent second)
    {
        var attempt = await NewAttemptAsync("AwaitingPayment");
        var holdId = await HoldIdAsync(attempt.AttemptId);
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        var versionBefore = long.Parse(await ScalarAsync<string>($"""SELECT "Version"::text AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
        await using var holder = await LockHolder.TakeAsync(Factory.ConnectionString, key);

        var a = TerminateAsync(attempt.AttemptId, first, Base.AddMinutes(2));
        var b = TerminateAsync(attempt.AttemptId, second, Base.AddMinutes(3));
        await WaitForWaitersAsync(key, 2); // both parked on the attempt's lock: real contention
        await holder.ReleaseAsync();
        var results = await Task.WhenAll(a, b);

        var applied = Assert.Single(results, result => result.Status == PaymentAttemptTerminationStatus.Applied);
        var other = Assert.Single(results, result => result.Status != PaymentAttemptTerminationStatus.Applied);
        Assert.Equal(first == second ? PaymentAttemptTerminationStatus.Replayed : PaymentAttemptTerminationStatus.StatusNotAllowed, other.Status);
        Assert.Equal(applied.AttemptStatus, other.AttemptStatus); // the loser reports the winner's terminal
        Assert.Equal(applied.AttemptStatus.ToString(), await StatusAsync(attempt.AttemptId));
        Assert.Equal(versionBefore + 1, long.Parse(await ScalarAsync<string>($"""SELECT "Version"::text AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """))); // one write
        Assert.Equal("Cancelled", await HoldStatusAsync(holdId));
        await AssertQuietAsync();
    }

    // ---------- Capture and Triage ----------

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task When_C2_commits_first_money_that_follows_is_AttemptTerminal_exactly_once_inside_and_outside_168_hours_and_books_nothing(int secondsFromWindowEnd)
    {
        var attempt = await NewAttemptAsync("AwaitingPayment");
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        var pause = new PauseAt("FROM \"InventoryHolds\"");
        var observed = attempt.ExpiresAtUtc + Window + TimeSpan.FromSeconds(secondsFromWindowEnd);

        var c2 = TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Base.AddMinutes(2), default, pause);
        await pause.Reached; // C2 holds the attempt's lock and has seen no money
        var capture = CaptureAsync(attempt, "txn_1", observed);
        await WaitForWaitersAsync(key, 1); // Capture is parked behind C2 on the same lock
        pause.Release();
        Assert.Equal(PaymentAttemptTerminationStatus.Applied, (await c2).Status);
        await capture;

        var failedRow = await AttemptAsync(attempt.AttemptId);
        var triage = await TriageAsync("txn_1", observed);
        Assert.Equal(PaymentChargeTriageStatus.Classified, triage.Status);
        Assert.Equal("UnderReview|AttemptTerminal|-", await ChargeAsync("txn_1"));
        var chargeRow = await ScalarAsync<string>("""SELECT md5(to_jsonb(t)::text) AS "Value" FROM "PaymentTransactions" t""");
        await TriageAsync("txn_1", observed.AddMinutes(1)); // a second look classifies nothing again
        Assert.Equal(chargeRow, await ScalarAsync<string>("""SELECT md5(to_jsonb(t)::text) AS "Value" FROM "PaymentTransactions" t"""));
        Assert.Equal(failedRow, await AttemptAsync(attempt.AttemptId)); // still Failed: money never moves a terminal attempt
        Assert.Equal((1L, 1L), (await CountAsync("PaymentTransactions"), await CountAsync("PaymentChargeEvidence")));
        await AssertNothingBookedAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task When_Capture_commits_first_C2_finds_the_money_and_leaves_the_attempt_and_the_Hold_alone()
    {
        var attempt = await NewAttemptAsync("AwaitingPayment");
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        var pause = new PauseAt("FROM \"PaymentAttempts\"");

        var capture = CaptureAsync(attempt, "txn_1", Observed, interceptors: pause);
        await pause.Reached; // Capture holds the attempt's lock and has written nothing yet
        var c2 = TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Cancellation, Base.AddMinutes(6));
        await WaitForWaitersAsync(key, 1);
        pause.Release();
        await capture;
        var result = await c2;

        Assert.Equal(PaymentAttemptTerminationStatus.PaidEvidencePresent, result.Status);
        Assert.Equal("AwaitingPayment", await StatusAsync(attempt.AttemptId));
        Assert.Equal("Active", await HoldStatusAsync(await HoldIdAsync(attempt.AttemptId)));
        Assert.Equal((1L, 1L), (await CountAsync("PaymentTransactions"), await CountAsync("PaymentChargeEvidence"))); // both rows kept
        Assert.Equal("Pending|-|-", await ChargeAsync("txn_1"));
        await AssertQuietAsync();
    }

    // ---------- Tx D ----------

    [Fact]
    public async Task When_Tx_D_committed_first_C2_sees_Confirmed_and_keeps_the_reservation_and_the_ledger()
    {
        var attempt = await NewAttemptAsync();
        await CaptureAsync(attempt, "txn_1", Observed);
        var settled = await SettleAsync("txn_1", Observed.AddMinutes(1));
        Assert.Equal(PaymentChargeSettlementStatus.Settled, settled.Status);
        var before = await RowsAsync();

        foreach (var intent in new[] { PaymentAttemptTerminationIntent.Failure, PaymentAttemptTerminationIntent.Cancellation })
        {
            var result = await TerminateAsync(attempt.AttemptId, intent, Observed.AddMinutes(2));
            Assert.Equal((PaymentAttemptTerminationStatus.StatusNotAllowed, PaymentAttemptStatus.Confirmed), (result.Status, result.AttemptStatus));
        }

        Assert.Equal(before, await RowsAsync());
        Assert.Equal((1L, 2L), (await CountAsync("Reservations"), await CountAsync("FolioEntries")));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task C2_and_Tx_D_racing_for_one_attempt_never_downgrade_a_booking_whichever_goes_first()
    {
        var attempt = await NewAttemptAsync();
        await CaptureAsync(attempt, "txn_1", Observed); // a Charge is committed and Tx D has not run: E decides for C2
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        await using var holder = await LockHolder.TakeAsync(Factory.ConnectionString, key);

        var settle = SettleAsync("txn_1", Observed.AddMinutes(1));
        var c2 = TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Observed.AddMinutes(1));
        await WaitForWaitersAsync(key, 2);
        await holder.ReleaseAsync();
        var (settled, terminated) = (await settle, await c2);

        Assert.Equal(PaymentChargeSettlementStatus.Settled, settled.Status);
        Assert.Contains(terminated.Status, new[] { PaymentAttemptTerminationStatus.PaidEvidencePresent, PaymentAttemptTerminationStatus.StatusNotAllowed });
        Assert.Equal($"Confirmed|{settled.ReservationId}", await ScalarAsync<string>($"""SELECT "Status" || '|' || "ReservationId"::text AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
        Assert.Equal((1L, 2L), (await CountAsync("Reservations"), await CountAsync("FolioEntries")));
        await AssertQuietAsync();
    }

    // ---------- Tx C1 ----------

    [Fact]
    public async Task Tx_C1_arriving_after_a_terminal_keeps_the_terminal_status_and_the_released_Hold()
    {
        var attempt = await NewAttemptAsync();
        Assert.Equal(PaymentAttemptTerminationStatus.Applied, (await TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Base.AddMinutes(1))).Status);

        var c1 = await SessionAsync(attempt.AttemptId, Base.AddMinutes(2), "fsess_late");

        Assert.Equal((PaymentSessionRecordStatus.Recorded, PaymentAttemptStatus.Failed), (c1.Status, c1.Attempt!.Status)); // status only: C1 may still store the reference
        Assert.Equal(("Failed", "Cancelled"), (await StatusAsync(attempt.AttemptId), await HoldStatusAsync(await HoldIdAsync(attempt.AttemptId))));
        await AssertNothingBookedAsync();
    }

    // ---------- Direct ----------

    [Fact]
    public async Task A_Direct_booking_waiting_on_the_released_scope_reads_the_committed_release_and_takes_the_room()
    {
        var attempt = await NewAttemptAsync("AwaitingPayment");
        await ControlAsync(0, limit: 1); // the attempt's Hold has the only sellable room of the night
        Factory.Clock.UtcNow = Base.AddMinutes(2);
        var pause = new PauseAt("UPDATE \"InventoryHolds\"");
        using var host = Host();
        using var client = host.CreateClient();

        var c2 = TerminateAsync(attempt.AttemptId, PaymentAttemptTerminationIntent.Failure, Base.AddMinutes(2), default, pause);
        await pause.Reached; // C2 holds the attempt, the Hold, the scope and every night
        var direct = PostAsync(client, "after-c2", Body(email: "direct@example.com"), NewToken());
        await WaitForWaitersAsync(ScopeKey, 1);
        Assert.False(direct.IsCompleted); // Direct cannot decide from a room count the lock holder is still changing
        pause.Release();

        Assert.Equal(PaymentAttemptTerminationStatus.Applied, (await c2).Status);
        Assert.Equal(HttpStatusCode.Created, (await direct).StatusCode);
        Assert.Equal(1L, await CountAsync("Reservations"));
        await AssertQuietAsync();
    }
}
