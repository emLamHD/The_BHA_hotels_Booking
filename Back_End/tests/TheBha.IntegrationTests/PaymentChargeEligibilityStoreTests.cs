using System.Data.Common;
using System.Net;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16F on PostgreSQL: the part of Tx D that only asks. Under the attempt, charge, Hold-transition, RoomType-scope and inventory locks (in that order) it reads the Charge, evidence, attempt, Hold and stock
/// again and answers whether the stay could be settled, without writing a thing: every answer leaves every row, version, time and count as it was. The Hold valid or expired or cancelled, the stock with the attempt's own
/// Hold left out and every other Hold and Reservation counted, stop-sell against a shortage, the stay qualifying, the 168-hour cutoff whatever status the attempt carries, the lock order, a stock writer racing the check and the
/// clock read after the locks.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentChargeEligibilityStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Merchant = "merchant-synthetic";
    // The seed fixes the clock at FixedUtc and dates the stays from it: an attempt is created at Base and its Hold expires at Base + 15 minutes.
    private static DateTimeOffset Base => FixedUtc;
    private static DateTimeOffset Observed => Base.AddMinutes(5);
    private static DateTimeOffset Late => Base.AddMinutes(20);
    private static readonly TimeSpan Window = TimeSpan.FromHours(168);

    // ---------- fixtures ----------

    /// <summary>A seeded database, an attempt (Initiated) and a Charge that matches it, first observed at <paramref name="observed"/>.</summary>
    private async Task<PaymentAttemptView> ReadyAsync(string txn = "txn_1", int nights = 1, DateTimeOffset? observed = null, string email = ContactEmail, bool reseed = true, long? amount = null)
    {
        if (reseed)
        {
            await SeedAsync();
        }

        var attempt = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(nights: nights, email: email), NewKey(), NewToken())).Attempt);
        await RecordAsync(attempt.ProviderReference, txn, amount ?? attempt.PayableAmount, attempt.AttemptId, observed ?? Observed);
        return attempt;
    }

    private async Task<PaymentSessionRecordResult> SessionAsync(Guid attemptId, DateTimeOffset at, string reference = "fsess_1")
    {
        Factory.Clock.UtcNow = at;
        await using var context = NewContext();
        return await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(attemptId, reference, null, CancellationToken.None);
    }

    private async Task AttemptInAsync(PaymentAttemptView attempt, string status)
    {
        switch (status)
        {
            case "AwaitingPayment": Assert.Equal(PaymentAttemptStatus.AwaitingPayment, (await SessionAsync(attempt.AttemptId, Base.AddMinutes(1))).Attempt!.Status); break;
            case "Expired": Assert.Equal(PaymentAttemptStatus.Expired, (await SessionAsync(attempt.AttemptId, attempt.ExpiresAtUtc)).Attempt!.Status); break;
            case "Initiated": break;
            default: await SetAttemptAsync(attempt.AttemptId, status); break; // Tx C2 does not exist yet: the other states are written by the fixture
        }
    }

    private Task SetAttemptAsync(Guid attemptId, string status) =>
        ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{status}', "Version" = "Version" + 1, "UpdatedAtUtc" = '{Sql(Base.AddSeconds(30))}' WHERE "Id" = '{attemptId}' """);

    private async Task RecordAsync(string reference, string id, long amount, Guid? attemptId, DateTimeOffset at, bool conflicting = false, bool grounded = true)
    {
        await using var context = NewContext();
        await new PaymentChargeStore(context).RecordAsync(
            new PaymentChargeObservation(FakeProvider, reference, id, amount, "VND", Merchant, attemptId, grounded, PaymentChargeReview.None, conflicting, at), CancellationToken.None);
    }

    private Task<Guid> HoldIdAsync(Guid attemptId) => ScalarAsync<Guid>($"""SELECT "HoldId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptId}' """);

    /// <summary>The control of one night of the Deluxe room type: a sellable limit, a stop-sell, or both. Neither (what the table forbids) means no row at all.</summary>
    private Task ControlAsync(int nightOffset, int? limit, bool stopSell = false) =>
        ExecuteAsync(
            $"""
            DELETE FROM "DailyInventoryControls" WHERE "PropertyId" = '{PropertyId}' AND "RoomTypeId" = '{DeluxeId}' AND "StayDate" = '{CheckIn.AddDays(nightOffset):yyyy-MM-dd}';
            """ + (limit is null && !stopSell ? "" : $"""
            INSERT INTO "DailyInventoryControls" ("Id", "PropertyId", "RoomTypeId", "StayDate", "SellableLimit", "IsStopSell", "CreatedAt", "UpdatedAt")
            VALUES ('{Guid.NewGuid()}', '{PropertyId}', '{DeluxeId}', '{CheckIn.AddDays(nightOffset):yyyy-MM-dd}', {(limit is { } value ? value.ToString() : "NULL")}, {(stopSell ? "true" : "false")}, '{Sql(Base)}', '{Sql(Base)}')
            """));

    private static void Expect(PaymentChargeEligibilityResult result, PaymentChargeEligibilityStatus status, params DateOnly[] nights)
    {
        Assert.Equal(status, result.Status);
        Assert.Equal(nights, result.Nights?.ToArray() ?? []);
    }

    private async Task<PaymentChargeEligibilityResult> CheckAsync(string txn, TimeProvider clock, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        return await new PaymentChargeEligibilityStore(context, clock).CheckAsync(FakeProvider, txn, CancellationToken.None);
    }

    private Task<PaymentChargeEligibilityResult> CheckAsync(string txn, DateTimeOffset at, params IInterceptor[] interceptors) =>
        CheckAsync(txn, new PostgreSqlWebApplicationFactory.MutableTimeProvider(at), interceptors);

    /// <summary>The answer, with every row of every table the check or the booking could touch (content and xmin) and every lock and open transaction exactly as before.</summary>
    private async Task<PaymentChargeEligibilityResult> CheckQuietlyAsync(string txn, DateTimeOffset at)
    {
        var before = await RowsAsync();
        var result = await CheckAsync(txn, at);
        Assert.Equal(before, await RowsAsync());
        await AssertQuietAsync();
        return result;
    }

    private async Task<string> RowsAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[]
                 {
                     "PaymentTransactions", "PaymentChargeEvidence", "PaymentAttempts", "PaymentProviderEvents", "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "Reservations", "ReservationUnits",
                     "FolioEntries", "EmailOutboxEvents", "DailyInventoryControls"
                 })
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts) + ";" + await WrittenAsync();
    }

    private Task<long> HeldLocksAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");

    private Task<long> OpenTransactionsAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");

    private async Task AssertQuietAsync() => Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));

    private static string Sql(DateTimeOffset at) => at.ToString("O");

    private static long ScopeKey => BookingAdvisoryLockKeys.ForRoomTypeInventoryScope(PropertyId, DeluxeId);

    private long NightKey(int offset) => BookingAdvisoryLockKeys.ForInventory(PropertyId, DeluxeId, CheckIn.AddDays(offset));

    private async Task<long> PhysicalRoomsAsync() => await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "PhysicalRooms" WHERE "RoomTypeId" = '{DeluxeId}' """);

    /// <summary>The advisory-lock keys a call asked for, in order, with the end of each transaction between them.</summary>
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

    /// <summary>Runs the given SQL, once, right after the first read of PaymentTransactions: the moment between the unlocked read of a Charge's attempt and the locks.</summary>
    private sealed class AfterFirstRead(string connectionString, string sql) : DbCommandInterceptor
    {
        private int _done;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"PaymentTransactions\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _done, 1) == 0)
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                await using var run = new NpgsqlCommand(sql, connection);
                await run.ExecuteNonQueryAsync(cancellationToken);
            }

            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> HoldAsync(params long[] keys)
    {
        var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync();
        foreach (var key in keys)
        {
            await using var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", connection, transaction);
            await hold.ExecuteNonQueryAsync();
        }

        return (connection, transaction);
    }

    private async Task WaitForWaitersAsync(long key, long waiters)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var sql = $"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND objsubid = 1 AND NOT granted""";
        while (await ScalarAsync<long>(sql) < waiters)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private Task<long> GrantedAsync(long key) =>
        ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND objsubid = 1 AND granted""");

    private Task<long> WaitingAsync(long key) =>
        ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND objsubid = 1 AND NOT granted""");

    // ---------- the Hold is valid ----------

    [Fact]
    public async Task A_valid_Hold_with_stock_is_eligible_and_asking_twice_changes_nothing_at_all()
    {
        var attempt = await ReadyAsync();

        var first = await CheckQuietlyAsync("txn_1", Observed);
        var second = await CheckQuietlyAsync("txn_1", Observed.AddMinutes(1));

        Assert.Equal(PaymentChargeEligibilityStatus.EligibleHoldValid, first.Status);
        Assert.True(first.IsEligibleAtLockedRead);
        Assert.Equal(first, second);
        // The edge of the Hold: the last instant it is valid, then the instant it expires.
        Assert.Equal(PaymentChargeEligibilityStatus.EligibleHoldValid, (await CheckQuietlyAsync("txn_1", attempt.ExpiresAtUtc.AddTicks(-10))).Status);
        Assert.Equal(PaymentChargeEligibilityStatus.EligibleLateMoney, (await CheckQuietlyAsync("txn_1", attempt.ExpiresAtUtc)).Status);
    }

    [Fact]
    public async Task The_attempts_own_Hold_is_left_out_by_id_and_every_other_Hold_is_still_counted()
    {
        await ReadyAsync(); // the attempt under test (its Hold is Active and counts as demand for the night)
        Assert.Equal(2, await PhysicalRoomsAsync()); // the two seeded Deluxe rooms
        await ReadyAsync("txn_other", reseed: false, email: "other@example.com"); // another guest's attempt: another Active Hold on the same night
        Assert.Equal(2, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "InventoryHolds" WHERE "Status" = 'Active' """));

        // Two Holds on the night. A limit of 2 leaves one room for this stay only if its own Hold is left out; a limit of 1 leaves none because the other Hold counts.
        await ControlAsync(0, limit: 2);
        Assert.Equal(PaymentChargeEligibilityStatus.EligibleHoldValid, (await CheckQuietlyAsync("txn_1", Observed)).Status);
        await ControlAsync(0, limit: 1);
        var short1 = await CheckQuietlyAsync("txn_1", Observed);
        Expect(short1, PaymentChargeEligibilityStatus.HoldValidStockShort, CheckIn);
        Assert.False(short1.IsEligibleAtLockedRead);
    }

    [Fact]
    public async Task A_valid_Hold_that_fails_the_stock_check_is_a_case_for_review_never_no_stock_and_late_money_inside_the_window_is_no_stock()
    {
        var attempt = await ReadyAsync();
        await ControlAsync(0, limit: 0);

        var valid = await CheckQuietlyAsync("txn_1", Observed);
        var late = await CheckQuietlyAsync("txn_1", attempt.ExpiresAtUtc);

        Expect(valid, PaymentChargeEligibilityStatus.HoldValidStockShort, CheckIn);
        Expect(late, PaymentChargeEligibilityStatus.NoStockLate, CheckIn);
    }

    // ---------- late money ----------

    [Fact]
    public async Task A_Hold_cancelled_on_the_internal_path_takes_the_late_money_path_even_before_its_expiry()
    {
        var attempt = await ReadyAsync();
        await ExecuteAsync($"""UPDATE "InventoryHolds" SET "Status" = 'Cancelled' WHERE "Id" = '{await HoldIdAsync(attempt.AttemptId)}' """);

        Assert.Equal(PaymentChargeEligibilityStatus.EligibleLateMoney, (await CheckQuietlyAsync("txn_1", Observed)).Status);
        await ControlAsync(0, limit: 0);
        Assert.Equal(PaymentChargeEligibilityStatus.NoStockLate, (await CheckQuietlyAsync("txn_1", Observed)).Status);
    }

    [Fact]
    public async Task A_committed_Reservation_counts_against_the_stay_and_the_expired_own_Hold_is_not_counted_twice()
    {
        await ReadyAsync();
        Assert.Equal(2, await PhysicalRoomsAsync()); // the two seeded Deluxe rooms
        using (var host = Host())
        using (var client = host.CreateClient())
        {
            Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "direct-fixture", Body(email: "direct@example.com"), NewToken())).StatusCode);
        }

        // One Reservation on the night; the own Hold has expired and is not demand any more. Limit 2: one room is left. Limit 1: none.
        await ControlAsync(0, limit: 2);
        Assert.Equal(PaymentChargeEligibilityStatus.EligibleLateMoney, (await CheckQuietlyAsync("txn_1", Late)).Status);
        await ControlAsync(0, limit: 1);
        Assert.Equal(PaymentChargeEligibilityStatus.NoStockLate, (await CheckQuietlyAsync("txn_1", Late)).Status);
    }

    [Theory]
    [InlineData("Initiated", -10, false)]
    [InlineData("Initiated", 0, true)]
    [InlineData("Initiated", 3_600, true)]
    [InlineData("AwaitingPayment", -10, false)]
    [InlineData("AwaitingPayment", 0, true)]
    [InlineData("AwaitingPayment", 3_600, true)]
    [InlineData("Expired", -10, false)]
    [InlineData("Expired", 0, true)]
    [InlineData("Expired", 3_600, true)]
    public async Task The_168_hour_cutoff_is_decided_by_the_stored_first_observed_moment_whatever_status_the_attempt_carries(string status, int offset, bool outside)
    {
        await SeedAsync();
        var attempt = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 12), NewKey(), NewToken())).Attempt); // a stay far enough out to still qualify a week later
        await AttemptInAsync(attempt, status);
        // offset is ticks before the cutoff when negative, otherwise seconds after it.
        var cutoff = attempt.ExpiresAtUtc + Window;
        var observed = offset < 0 ? cutoff.AddTicks(offset) : cutoff.AddSeconds(offset);
        await RecordAsync(attempt.ProviderReference, "txn_cut", attempt.PayableAmount, attempt.AttemptId, observed);

        var result = await CheckQuietlyAsync("txn_cut", observed.AddHours(1));

        Assert.Equal(outside ? PaymentChargeEligibilityStatus.OutsideWindow : PaymentChargeEligibilityStatus.EligibleLateMoney, result.Status);
        Assert.False(result.IsEligibleAtLockedRead && outside);
        // A retry long after the cutoff still uses the moment that was stored, never the time of the call.
        var retry = await CheckQuietlyAsync("txn_cut", cutoff.AddDays(3));
        Assert.Equal(outside ? PaymentChargeEligibilityStatus.OutsideWindow : PaymentChargeEligibilityStatus.EligibleLateMoney, retry.Status);
    }

    // ---------- stop-sell and shortage ----------

    [Fact]
    public async Task A_stop_sell_night_is_its_own_answer_and_wins_over_a_shortage_on_another_night()
    {
        var attempt = await ReadyAsync(nights: 2);

        await ControlAsync(1, limit: null, stopSell: true);
        var stopOnly = await CheckQuietlyAsync("txn_1", attempt.ExpiresAtUtc);
        await ControlAsync(0, limit: 0); // night 0 short, night 1 stop-sell
        var both = await CheckQuietlyAsync("txn_1", attempt.ExpiresAtUtc);
        await ControlAsync(1, limit: null); // stop-sell lifted: only the shortage on night 0 is left
        var shortOnly = await CheckQuietlyAsync("txn_1", attempt.ExpiresAtUtc);

        Expect(stopOnly, PaymentChargeEligibilityStatus.StopSell, CheckIn.AddDays(1));
        Expect(both, PaymentChargeEligibilityStatus.StopSell, CheckIn.AddDays(1));
        Expect(shortOnly, PaymentChargeEligibilityStatus.NoStockLate, CheckIn);
        // A valid Hold does not turn a stop-sell into something else.
        Assert.Equal(PaymentChargeEligibilityStatus.HoldValidStockShort, (await CheckQuietlyAsync("txn_1", Observed)).Status);
        await ControlAsync(1, limit: null, stopSell: true);
        Assert.Equal(PaymentChargeEligibilityStatus.StopSell, (await CheckQuietlyAsync("txn_1", Observed)).Status);
    }

    // ---------- the stay ----------

    [Theory]
    [InlineData("property")]
    [InlineData("roomtype")]
    [InlineData("checkin")]
    public async Task A_stay_that_no_longer_qualifies_has_its_own_answer_and_is_never_called_no_stock(string reason)
    {
        await ReadyAsync();
        var at = Late;
        switch (reason)
        {
            case "property": await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}' """); break;
            case "roomtype": await ExecuteAsync($"""UPDATE "RoomTypes" SET "IsActive" = false WHERE "Id" = '{DeluxeId}' """); break;
            default: at = Base.AddDays(4); break; // the Property's local date is then after the check-in (a stay three days out)
        }

        var result = await CheckQuietlyAsync("txn_1", at);

        var expected = reason switch { "property" => PaymentStayIssue.PropertyInactive, "roomtype" => PaymentStayIssue.RoomTypeInactive, _ => PaymentStayIssue.CheckInPassed };
        Assert.Equal((PaymentChargeEligibilityStatus.StayNotQualifying, expected), (result.Status, result.StayIssue));
    }

    [Fact]
    public async Task The_snapshot_is_never_repriced_and_a_rate_plan_or_a_missing_rate_does_not_stop_the_check()
    {
        await ReadyAsync();
        await ExecuteAsync($"""UPDATE "RatePlans" SET "IsActive" = false WHERE "Id" = '{RatePlanId}' """);
        await ExecuteAsync("""DELETE FROM "DailyRoomRates" """);

        Assert.Equal(PaymentChargeEligibilityStatus.EligibleHoldValid, (await CheckQuietlyAsync("txn_1", Observed)).Status);
        Assert.Equal(PaymentChargeEligibilityStatus.EligibleLateMoney, (await CheckQuietlyAsync("txn_1", Late)).Status);
    }

    // ---------- inconsistent data ----------

    [Theory]
    [InlineData("confirmed", PaymentHoldDataIssue.HoldConfirmed)]
    [InlineData("currency", PaymentHoldDataIssue.HoldDiffersFromAttempt)]
    [InlineData("night", PaymentHoldDataIssue.HoldItemsDiffer)]
    public async Task A_Hold_that_does_not_fit_its_attempt_is_inconsistent_data_and_nothing_is_written(string defect, PaymentHoldDataIssue expected)
    {
        var attempt = await ReadyAsync(nights: 2);
        var holdId = await HoldIdAsync(attempt.AttemptId);
        switch (defect)
        {
            case "confirmed": await ExecuteAsync($"""UPDATE "InventoryHolds" SET "Status" = 'Confirmed' WHERE "Id" = '{holdId}' """); break;
            case "currency": await ExecuteAsync($"""UPDATE "InventoryHolds" SET "CurrencyCode" = 'USD' WHERE "Id" = '{holdId}' """); break;
            default: await ExecuteAsync($"""DELETE FROM "InventoryHoldItemNights" WHERE "StayDate" = '{CheckIn.AddDays(1):yyyy-MM-dd}' """); break;
        }

        var result = await CheckQuietlyAsync("txn_1", Observed);

        Assert.Equal((PaymentChargeEligibilityStatus.InconsistentData, expected), (result.Status, result.HoldIssue));
    }

    // ---------- the PR16E gate ----------

    [Fact]
    public async Task Anything_but_wait_for_Tx_D_stops_at_the_gate_with_the_PR16E_result_and_writes_nothing_not_even_the_Mismatch_hold_of_the_attempt()
    {
        // A wrong amount: PR16E would classify it as a Mismatch and hold the attempt; asking does neither.
        var mismatch = await ReadyAsync(amount: 1);
        var result = await CheckQuietlyAsync("txn_1", Observed);
        Assert.Equal(PaymentChargeEligibilityStatus.NotEligible, result.Status);
        Assert.Equal((PaymentChargeTriageStatus.Classified, PaymentReviewReason.Mismatch, true), (result.Gate!.Status, result.Gate.Reason, result.Gate.AttemptMovedToReview));
        Assert.Equal("Initiated", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{mismatch.AttemptId}' """));

        // A terminal attempt, an attempt already in review, a conflict mark.
        foreach (var (status, triage, reason) in new[] { ("Cancelled", PaymentChargeTriageStatus.Classified, PaymentReviewReason.AttemptTerminal), ("NeedsReview", PaymentChargeTriageStatus.AwaitingReview, (PaymentReviewReason?)null) })
        {
            var attempt = await ReadyAsync();
            await AttemptInAsync(attempt, status);
            var gated = await CheckQuietlyAsync("txn_1", Observed);
            Assert.Equal((PaymentChargeEligibilityStatus.NotEligible, triage, reason), (gated.Status, gated.Gate!.Status, gated.Gate.Reason));
        }

        var marked = await ReadyAsync();
        await RecordAsync(marked.ProviderReference, "txn_1", marked.PayableAmount + 1, marked.AttemptId, Observed.AddMinutes(1)); // the same transaction again with another amount: the evidence gets its conflict mark
        var conflict = await CheckQuietlyAsync("txn_1", Observed);
        Assert.Equal((PaymentChargeEligibilityStatus.NotEligible, PaymentChargeTriageStatus.ReviewRequired, true), (conflict.Status, conflict.Gate!.Status, conflict.Gate.ConflictMarked));
    }

    [Fact]
    public async Task A_Charge_already_classified_or_not_linked_and_a_missing_or_evidence_only_identity_are_answered_without_a_write()
    {
        // Already classified by the real PR16E triage: the stored reason comes back inside the gate.
        await ReadyAsync(amount: 2);
        await using (var context = NewContext())
        {
            Assert.Equal(PaymentChargeTriageStatus.Classified, (await new PaymentChargeTriageStore(context, new PostgreSqlWebApplicationFactory.MutableTimeProvider(Observed.AddMinutes(2))).TriageAsync(FakeProvider, "txn_1", CancellationToken.None)).Status);
        }

        var classified = await CheckQuietlyAsync("txn_1", Observed.AddMinutes(3));
        Assert.Equal((PaymentChargeEligibilityStatus.NotEligible, PaymentChargeTriageStatus.AlreadyClassified, PaymentReviewReason.Mismatch), (classified.Status, classified.Gate!.Status, classified.Gate.Reason));

        // A Charge with no attempt whose reference nobody owns, evidence with no Charge, an identity nobody recorded.
        await RecordAsync("bha_nobody", "txn_unlinked", 5, null, Observed);
        await RecordAsync("bha_nobody2", "txn_evidence", 5, null, Observed, grounded: false);
        var unlinked = await CheckQuietlyAsync("txn_unlinked", Observed);
        Assert.Equal((PaymentChargeEligibilityStatus.NotEligible, PaymentChargeTriageStatus.Classified, PaymentReviewReason.UnknownReference), (unlinked.Status, unlinked.Gate!.Status, unlinked.Gate.Reason));
        Assert.Equal(PaymentChargeEligibilityStatus.EvidenceOnly, (await CheckQuietlyAsync("txn_evidence", Observed)).Status);
        Assert.Equal(PaymentChargeEligibilityStatus.NotFound, (await CheckQuietlyAsync("txn_nobody", Observed)).Status);

        // An identity that cannot be stored never reaches the database: no lock, no query.
        var log = new LockLog();
        Assert.Equal(PaymentChargeEligibilityStatus.NotFound, (await CheckAsync(new string('p', 500), Observed, log)).Status);
        Assert.Empty(log.Events);
    }

    // ---------- lock order ----------

    [Fact]
    public async Task The_locks_are_taken_attempt_then_charge_then_hold_then_scope_then_each_night_and_the_transaction_only_ever_rolls_back()
    {
        var attempt = await ReadyAsync(nights: 2);
        var holdId = await HoldIdAsync(attempt.AttemptId);
        var log = new LockLog();

        var result = await CheckAsync("txn_1", Observed, log, new EndLog(log));

        Assert.Equal(PaymentChargeEligibilityStatus.EligibleHoldValid, result.Status);
        Assert.Equal(
            [
                $"lock:{BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId)}",
                $"lock:{BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1")}",
                $"lock:{BookingAdvisoryLockKeys.ForHoldTransition(holdId)}",
                $"lock:{ScopeKey}",
                $"lock:{NightKey(0)}",
                $"lock:{NightKey(1)}",
                "rollback"
            ],
            log.Events);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_check_that_stops_at_the_gate_never_asks_for_the_hold_or_the_stock_locks()
    {
        var attempt = await ReadyAsync(amount: 1);
        var log = new LockLog();

        Assert.Equal(PaymentChargeEligibilityStatus.NotEligible, (await CheckAsync("txn_1", Observed, log, new EndLog(log))).Status);

        Assert.Equal([$"lock:{BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId)}", $"lock:{BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1")}", "rollback"], log.Events);
    }

    [Fact]
    public async Task A_busy_hold_key_is_waited_for_with_the_attempt_and_charge_keys_already_held_and_no_stock_key_asked_for()
    {
        var attempt = await ReadyAsync();
        var holdKey = BookingAdvisoryLockKeys.ForHoldTransition(await HoldIdAsync(attempt.AttemptId));
        var (connection, transaction) = await HoldAsync(holdKey);
        await using var _ = connection;

        var call = CheckAsync("txn_1", Observed);
        await WaitForWaitersAsync(holdKey, 1);

        Assert.Equal((1L, 1L), (await GrantedAsync(BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId)), await GrantedAsync(BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1"))));
        Assert.Equal((0L, 0L, 0L), (await GrantedAsync(ScopeKey) + await WaitingAsync(ScopeKey), await GrantedAsync(NightKey(0)) + await WaitingAsync(NightKey(0)), 0L));
        await transaction.CommitAsync();
        Assert.Equal(PaymentChargeEligibilityStatus.EligibleHoldValid, (await call).Status);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_busy_scope_key_is_waited_for_with_the_hold_key_already_held_and_no_night_key_asked_for()
    {
        var attempt = await ReadyAsync();
        var holdKey = BookingAdvisoryLockKeys.ForHoldTransition(await HoldIdAsync(attempt.AttemptId));
        var (connection, transaction) = await HoldAsync(ScopeKey);
        await using var _ = connection;

        var call = CheckAsync("txn_1", Observed);
        await WaitForWaitersAsync(ScopeKey, 1);

        Assert.Equal(1L, await GrantedAsync(holdKey));
        Assert.Equal(0L, await GrantedAsync(NightKey(0)) + await WaitingAsync(NightKey(0)));
        await transaction.CommitAsync();
        Assert.Equal(PaymentChargeEligibilityStatus.EligibleHoldValid, (await call).Status);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_Charge_linked_between_the_unlocked_read_and_the_locks_ends_its_transaction_and_retries_in_the_right_order()
    {
        var attempt = await ReadyAsync();
        var holdId = await HoldIdAsync(attempt.AttemptId);
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "ProviderReference" = 'bha_staged_away' WHERE "Id" = '{attempt.AttemptId}' """);
        await RecordAsync(attempt.ProviderReference, "txn_link", attempt.PayableAmount, null, Observed);
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "ProviderReference" = '{attempt.ProviderReference}' WHERE "Id" = '{attempt.AttemptId}' """);
        var (attemptKey, chargeKey) = (BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId), BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_link"));
        var log = new LockLog();
        var link = new AfterFirstRead(Factory.ConnectionString, $"""UPDATE "PaymentTransactions" SET "AttemptId" = '{attempt.AttemptId}', "Version" = "Version" + 1, "UpdatedAtUtc" = '{Sql(Observed.AddMinutes(1))}' WHERE "ProviderTransactionId" = 'txn_link' """);

        var result = await CheckAsync("txn_link", Observed.AddMinutes(2), link, log, new EndLog(log));

        Assert.Equal(PaymentChargeEligibilityStatus.EligibleHoldValid, result.Status);
        Assert.Equal(
            [$"lock:{chargeKey}", "rollback", $"lock:{attemptKey}", $"lock:{chargeKey}", $"lock:{BookingAdvisoryLockKeys.ForHoldTransition(holdId)}", $"lock:{ScopeKey}", $"lock:{NightKey(0)}", "rollback"],
            log.Events); // the attempt key is never asked for while the charge key is held
        await AssertQuietAsync();
    }

    // ---------- a stock writer racing the check, and the clock ----------

    [Fact]
    public async Task A_stock_writer_holding_the_shared_locks_is_waited_for_and_its_committed_change_and_the_later_clock_are_what_the_check_sees()
    {
        var attempt = await ReadyAsync();
        await ControlAsync(0, limit: 2);
        // The check starts a tick before the Hold expires. A writer (the daily-inventory control path takes the same plan) holds the scope and the night, sets the limit to 0 and commits only after the check waits.
        var clock = new PostgreSqlWebApplicationFactory.MutableTimeProvider(attempt.ExpiresAtUtc.AddTicks(-10));
        var (connection, transaction) = await HoldAsync(ScopeKey, NightKey(0));
        await using var _ = connection;
        await using (var write = new NpgsqlCommand($"""UPDATE "DailyInventoryControls" SET "SellableLimit" = 0 WHERE "PropertyId" = '{PropertyId}' AND "RoomTypeId" = '{DeluxeId}' AND "StayDate" = '{CheckIn:yyyy-MM-dd}' """, connection, transaction))
        {
            await write.ExecuteNonQueryAsync();
        }

        var call = CheckAsync("txn_1", clock);
        await WaitForWaitersAsync(ScopeKey, 1);
        clock.UtcNow = attempt.ExpiresAtUtc.AddMinutes(1); // the Hold expires while the check waits
        await transaction.CommitAsync();
        var result = await call;

        // Fresh stock (the limit of 0) read after the lock, and the clock read after the lock (an expired Hold, so late money: no stock). A clock read before the lock would have said "valid Hold".
        Expect(result, PaymentChargeEligibilityStatus.NoStockLate, CheckIn);
        await AssertQuietAsync();
    }
}
