using System.Data.Common;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16H on PostgreSQL: Tx D settles ONE Pending Charge into exactly one Direct reservation and its ledger in one transaction, or nothing. Full and rounded-deposit payments, a promotion, the cancellation cutoff and the owner
/// (account kept, guest gets a fresh hash), a valid Hold and late money on an expired or cancelled Hold (exactly at the expiry too), the 168-hour cutoff, no stock after the money, stop-sell and a short valid Hold (reported, nothing written), a
/// Hold, attempt and Charge that disagree, the provider's paid-at moment missing or out of order, a clock behind a stored row, replay (and replay over a damaged chain), a second Charge for the same attempt, two writers for one Charge, a real
/// Direct booking racing for the last room, a failure injected after every write step (nothing half done, no hint before commit), and the lock order from the attempt to the folio.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentChargeSettlementStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Merchant = "merchant-synthetic";
    // The seed fixes the clock at FixedUtc and dates the stays from it: an attempt is created at Base and its Hold expires at Base + 15 minutes.
    private static DateTimeOffset Base => FixedUtc;
    private static DateTimeOffset Observed => Base.AddMinutes(5);
    private static DateTimeOffset Late => Base.AddMinutes(20);
    // Between the attempt's creation and the first Paid observation, with a sub-microsecond tail the store cuts off.
    private static DateTimeOffset Paid => Base.AddMinutes(4).AddTicks(1_234_567);
    private static readonly TimeSpan Window = TimeSpan.FromHours(168);

    private sealed class FixedIds : IReservationIdGenerator
    {
        public Guid Generate() => Guid.NewGuid();
    }

    /// <summary>Records every Calendar hint and, at that moment, what a different connection can see: a hint sent before COMMIT would see no reservation.</summary>
    private sealed class RecordingHint(Func<Task<long>> probe) : IAdminActivityHint
    {
        public List<long> ReservationsSeen { get; } = [];

        public async Task PublishAsync(string menuKey, Guid? propertyId, CancellationToken cancellationToken)
        {
            lock (ReservationsSeen) { ReservationsSeen.Add(-1); }
            var seen = await probe();
            lock (ReservationsSeen) { ReservationsSeen[^1] = seen; }
        }
    }

    // ---------- fixtures ----------

    /// <summary>A seeded database, an attempt (Initiated) and a Charge that matches it, first observed at <paramref name="observed"/> and paid, says the provider, at <paramref name="paidAt"/>.</summary>
    private async Task<PaymentAttemptView> ReadyAsync(
        string txn = "txn_1", int nights = 1, PaymentOption option = PaymentOption.Full, DateTimeOffset? observed = null, DateTimeOffset? paidAt = null, bool noPaidAt = false, bool reseed = true, int offset = 3,
        long? total = null, Customer? customer = null, string? token = null, string email = ContactEmail)
    {
        if (reseed)
        {
            await SeedAsync();
        }

        var attempt = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: offset, nights: nights, option: option, total: total, email: email), NewKey(), customer is null ? token ?? NewToken() : null, customer)).Attempt);
        await RecordAsync(attempt.ProviderReference, txn, attempt.PayableAmount, attempt.AttemptId, observed ?? Observed, noPaidAt ? null : paidAt ?? Paid);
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
            default: await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{status}', "Version" = "Version" + 1, "UpdatedAtUtc" = '{Sql(Base.AddSeconds(30))}' WHERE "Id" = '{attempt.AttemptId}' """); break;
        }
    }

    private async Task RecordAsync(string reference, string id, long amount, Guid? attemptId, DateTimeOffset at, DateTimeOffset? paidAt = null, bool conflicting = false)
    {
        await using var context = NewContext();
        await new PaymentChargeStore(context).RecordAsync(
            new PaymentChargeObservation(FakeProvider, reference, id, amount, "VND", Merchant, attemptId, true, PaymentChargeReview.None, conflicting, at, paidAt), CancellationToken.None);
    }

    private Task<Guid> HoldIdAsync(Guid attemptId) => ScalarAsync<Guid>($"""SELECT "HoldId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptId}' """);

    private Task ControlAsync(int nightOffset, int? limit, bool stopSell = false) =>
        ExecuteAsync(
            $"""
            DELETE FROM "DailyInventoryControls" WHERE "PropertyId" = '{PropertyId}' AND "RoomTypeId" = '{DeluxeId}' AND "StayDate" = '{CheckIn.AddDays(nightOffset):yyyy-MM-dd}';
            """ + (limit is null && !stopSell ? "" : $"""
            INSERT INTO "DailyInventoryControls" ("Id", "PropertyId", "RoomTypeId", "StayDate", "SellableLimit", "IsStopSell", "CreatedAt", "UpdatedAt")
            VALUES ('{Guid.NewGuid()}', '{PropertyId}', '{DeluxeId}', '{CheckIn.AddDays(nightOffset):yyyy-MM-dd}', {(limit is { } value ? value.ToString() : "NULL")}, {(stopSell ? "true" : "false")}, '{Sql(Base)}', '{Sql(Base)}')
            """));

    private PaymentChargeSettlementStore Store(TheBhaDbContext context, TimeProvider clock, RecordingHint? hint = null, bool pilot = false) =>
        new(context, clock, new FixedIds(), pilot ? new CancellationPilot(new HashSet<Guid> { PropertyId }) : CancellationPilot.Default, hint ?? new RecordingHint(() => CountAsync("Reservations")));

    private async Task<PaymentChargeSettlementResult> SettleAsync(string txn, DateTimeOffset at, RecordingHint? hint = null, bool pilot = false, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        return await Store(context, new PostgreSqlWebApplicationFactory.MutableTimeProvider(at), hint, pilot).SettleAsync(FakeProvider, txn, CancellationToken.None);
    }

    /// <summary>The answer, with every row of every table Tx D could touch (content and xmin) and every lock and open transaction exactly as before.</summary>
    private async Task<PaymentChargeSettlementResult> SettleQuietlyAsync(string txn, DateTimeOffset at, RecordingHint? hint = null)
    {
        var before = await RowsAsync();
        var result = await SettleAsync(txn, at, hint);
        Assert.Equal(before, await RowsAsync());
        await AssertQuietAsync();
        return result;
    }

    private async Task<string> RowsAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[]
                 {
                     "PaymentTransactions", "PaymentChargeEvidence", "PaymentAttempts", "PaymentProviderEvents", "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "BookingPromotionApplications",
                     "Reservations", "ReservationUnits", "ReservationUnitNights", "FolioEntries", "EmailOutboxEvents", "DailyInventoryControls", "AdminActivities", "MenuActivityStreams"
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

    private static string Sql(DateTimeOffset at) => at.ToString("O");

    private Task<string> ChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("FolioEntryId"::text, '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> AttemptRowAsync(Guid attemptId) =>
        ScalarAsync<string>($"""SELECT "Status" || '|' || coalesce("ReservationId"::text, '-') AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptId}' """);

    private Task<string> HoldStatusAsync(Guid holdId) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "InventoryHolds" WHERE "Id" = '{holdId}' """);

    private async Task AssertNothingBookedAsync()
    {
        Assert.Equal(0, await CountAsync("Reservations"));
        Assert.Equal(0, await CountAsync("FolioEntries"));
        Assert.Equal(0, await CountAsync("EmailOutboxEvents"));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
    }

    private async Task<(Reservation Reservation, List<FolioEntry> Entries)> BookedAsync()
    {
        await using var context = NewContext();
        var reservation = await context.Reservations.AsNoTracking().Include(item => item.Units).ThenInclude(unit => unit.Nights).Include(item => item.PromotionApplication).SingleAsync();
        var entries = await context.FolioEntries.AsNoTracking().Where(entry => entry.ReservationId == reservation.Id).OrderBy(entry => entry.PostingKey).ToListAsync();
        return (reservation, entries);
    }

    private static long ScopeKey => BookingAdvisoryLockKeys.ForRoomTypeInventoryScope(PropertyId, DeluxeId);

    private long NightKey(int offset) => BookingAdvisoryLockKeys.ForInventory(PropertyId, DeluxeId, CheckIn.AddDays(offset));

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

    /// <summary>Throws on the n-th command whose text contains the needle: a failure injected right at one write step.</summary>
    private sealed class FailOnNth(string needle, int nth = 1) : DbCommandInterceptor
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

    // ---------- the settlement ----------

    [Fact]
    public async Task A_valid_Hold_and_a_full_payment_become_one_Direct_reservation_with_a_ledger_that_balances_and_one_hint_after_commit()
    {
        var attempt = await ReadyAsync();
        var holdId = await HoldIdAsync(attempt.AttemptId);
        var hint = new RecordingHint(() => CountAsync("Reservations"));

        var result = await SettleAsync("txn_1", Observed.AddMinutes(1), hint);

        Assert.Equal(PaymentChargeSettlementStatus.Settled, result.Status);
        var (reservation, entries) = await BookedAsync();
        Assert.Equal(((Guid?)reservation.Id, ReservationSource.Direct, ReservationStatus.Confirmed, (Guid?)null, 1_500_000m, Observed.AddMinutes(1)), (result.ReservationId, reservation.Source, reservation.Status, reservation.SourceHoldId, reservation.TotalAmount, reservation.ConfirmedAtUtc));
        Assert.Equal((1, 1), (reservation.Units.Count, reservation.Units.Single().Nights.Count));
        Assert.Null(reservation.CancellationCutoffUtc);
        var payment = Assert.Single(entries, entry => entry.Kind == FolioEntryKind.Payment);
        var charge = Assert.Single(entries, entry => entry.Kind == FolioEntryKind.RoomCharge);
        Assert.Equal(("charge:initial", 1_500_000L), (charge.PostingKey, charge.Amount));
        Assert.Equal((PaymentSettlementRules.PostingKey(FakeProvider, "txn_1"), attempt.PayableAmount, FolioActorKind.Gateway, PaymentChargeEvidence.NormalizeInstant(Paid), (Guid?)payment.Id), (payment.PostingKey, payment.Amount, payment.ActorKind, payment.OccurredAtUtc, result.FolioEntryId));
        var balance = ReservationBalance.From(entries);
        Assert.Equal(1_500_000L, balance.ReceivableAmount);
        Assert.Equal(1_500_000L, balance.CollectedAmount);
        Assert.Equal(0L, balance.BalanceDueAmount);
        Assert.Equal($"Applied|-|{payment.Id}", await ChargeAsync("txn_1"));
        Assert.Equal($"Confirmed|{reservation.Id}", await AttemptRowAsync(attempt.AttemptId));
        Assert.Equal("Cancelled", await HoldStatusAsync(holdId));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = 'ReservationConfirmed' """));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
        Assert.Equal([1L], hint.ReservationsSeen); // one hint, and the reservation was already visible to another connection when it was sent
        // A guest gets a hash made for the reservation: neither the Hold's nor the attempt's.
        Assert.NotNull(reservation.GuestAccessTokenHash);
        Assert.DoesNotContain(reservation.GuestAccessTokenHash, [
            await ScalarAsync<string>($"""SELECT "GuestAccessTokenHash" AS "Value" FROM "InventoryHolds" WHERE "Id" = '{holdId}' """),
            await ScalarAsync<string>($"""SELECT "GuestAccessTokenHash" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """)]);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_rounded_deposit_leaves_the_rest_of_the_room_total_as_the_balance_and_posts_no_refund_or_extra_entry()
    {
        await SeedAsync();
        await ExecuteAsync($"""UPDATE "DailyRoomRates" SET "Amount" = 1000001 WHERE "RoomTypeId" = '{DeluxeId}' AND "StayDate" = '{CheckIn:yyyy-MM-dd}' """);
        var attempt = await ReadyAsync(reseed: false, option: PaymentOption.Deposit30, total: 1_000_001);
        Assert.Equal(300_001, attempt.PayableAmount); // ceil(30% of 1 000 001)

        var result = await SettleAsync("txn_1", Observed);

        Assert.Equal(PaymentChargeSettlementStatus.Settled, result.Status);
        var (_, entries) = await BookedAsync();
        Assert.Equal(2, entries.Count);
        var balance = ReservationBalance.From(entries);
        Assert.Equal(1_000_001L, balance.ReceivableAmount);
        Assert.Equal(300_001L, balance.CollectedAmount);
        Assert.Equal(700_000L, balance.BalanceDueAmount);
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "Kind" = 'Refund' """));
    }

    [Fact]
    public async Task The_promotion_of_the_Hold_is_copied_to_the_reservation_and_the_Holds_own_row_stays()
    {
        await SeedAsync(ActivePromotion("twenty", 20m));
        await ReadyAsync(reseed: false, total: 1_200_000);

        Assert.Equal(PaymentChargeSettlementStatus.Settled, (await SettleAsync("txn_1", Observed)).Status);

        var (reservation, entries) = await BookedAsync();
        Assert.Equal((1_200_000m, 300_000m), (reservation.TotalAmount, reservation.PromotionApplication!.DiscountTotalAmount));
        Assert.Equal(1_200_000L, entries.Single(entry => entry.Kind == FolioEntryKind.RoomCharge).Amount);
        Assert.Equal(2, await CountAsync("BookingPromotionApplications")); // the Hold's (HoldId) and the reservation's (ReservationId)
    }

    [Fact]
    public async Task The_cancellation_cutoff_is_taken_only_where_the_pilot_allows_it_the_way_Direct_takes_it()
    {
        await ReadyAsync();
        Assert.Equal(PaymentChargeSettlementStatus.Settled, (await SettleAsync("txn_1", Observed, pilot: true)).Status);

        var zone = await ScalarAsync<string>($"""SELECT "TimeZone" AS "Value" FROM "Properties" WHERE "Id" = '{PropertyId}' """);
        Assert.Equal(ReservationCancellationRules.CutoffUtc(CheckIn, TimeZoneInfo.FindSystemTimeZoneById(zone)), (await BookedAsync()).Reservation.CancellationCutoffUtc);
    }

    [Fact]
    public async Task An_account_owner_is_kept_from_the_attempt_and_gets_no_guest_hash()
    {
        await SeedAsync();
        var account = await AccountAsync("owner@example.com");
        await ReadyAsync(reseed: false, customer: Account(account));

        Assert.Equal(PaymentChargeSettlementStatus.Settled, (await SettleAsync("txn_1", Observed)).Status);

        var (reservation, _) = await BookedAsync();
        Assert.Equal(((Guid?)account, (string?)null), (reservation.CustomerAccountId, reservation.GuestAccessTokenHash));
    }

    // ---------- late money ----------

    [Theory]
    [InlineData("Initiated")]
    [InlineData("AwaitingPayment")]
    [InlineData("Expired")]
    public async Task Late_money_on_an_expired_Hold_with_stock_settles_whatever_status_the_attempt_carries(string status)
    {
        var attempt = await ReadyAsync(observed: Late);
        await AttemptInAsync(attempt, status);
        var holdId = await HoldIdAsync(attempt.AttemptId);

        var result = await SettleAsync("txn_1", Late.AddMinutes(1));

        Assert.Equal(PaymentChargeSettlementStatus.Settled, result.Status);
        Assert.Equal("Cancelled", await HoldStatusAsync(holdId));
        Assert.Equal($"Confirmed|{result.ReservationId}", await AttemptRowAsync(attempt.AttemptId));
        Assert.Equal(1, await CountAsync("Reservations"));
    }

    [Fact]
    public async Task A_Hold_cancelled_on_the_internal_path_is_settled_without_cancelling_it_again_and_the_expiry_edge_is_exact()
    {
        var attempt = await ReadyAsync();
        var holdId = await HoldIdAsync(attempt.AttemptId);
        await ExecuteAsync($"""UPDATE "InventoryHolds" SET "Status" = 'Cancelled' WHERE "Id" = '{holdId}' """);

        Assert.Equal(PaymentChargeSettlementStatus.Settled, (await SettleAsync("txn_1", Observed)).Status);
        Assert.Equal("Cancelled", await HoldStatusAsync(holdId));

        // The edge: with no stock, the last instant the Hold is valid is a case for review; the instant it expires is "no stock".
        var edge = await ReadyAsync("txn_edge");
        await ControlAsync(0, limit: 0);
        var valid = await SettleAsync("txn_edge", edge.ExpiresAtUtc.AddTicks(-10)); // PR16J: a case that waits for the Hold to end, written as a wait
        Assert.Equal((PaymentChargeSettlementStatus.Waiting, PaymentWaitReason.HoldValidStockShort), (valid.Status, valid.Wait));
        Assert.Equal(PaymentChargeSettlementStatus.NoStockLate, (await SettleAsync("txn_edge", edge.ExpiresAtUtc)).Status);
    }

    [Fact]
    public async Task Late_money_with_no_stock_writes_NoStockLate_and_NeedsReview_together_and_no_booking()
    {
        var attempt = await ReadyAsync(observed: Late);
        var holdId = await HoldIdAsync(attempt.AttemptId);
        await ControlAsync(0, limit: 0);
        var attemptBefore = await AttemptRowAsync(attempt.AttemptId);

        var result = await SettleAsync("txn_1", Late.AddMinutes(1));

        Assert.Equal(PaymentChargeSettlementStatus.NoStockLate, result.Status);
        Assert.Equal("UnderReview|NoStockLate|-", await ChargeAsync("txn_1"));
        Assert.Equal(("NeedsReview|-", "Initiated|-"), (await AttemptRowAsync(attempt.AttemptId), attemptBefore));
        Assert.Equal("Active", await HoldStatusAsync(holdId)); // the Hold is untouched: it is already past its expiry and counts for nothing
        await AssertNothingBookedAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_failure_while_the_attempt_moves_to_review_leaves_the_Charge_pending_too()
    {
        var attempt = await ReadyAsync(observed: Late);
        await ControlAsync(0, limit: 0);
        var before = await RowsAsync();
        var fail = new FailOnNth("UPDATE \"PaymentAttempts\"");

        await Assert.ThrowsAnyAsync<Exception>(() => SettleAsync("txn_1", Late.AddMinutes(1), null, false, fail));

        Assert.True(fail.Fired);
        Assert.Equal(before, await RowsAsync());
        Assert.Equal("Pending|-|-", await ChargeAsync("txn_1"));
        Assert.Equal("Initiated|-", await AttemptRowAsync(attempt.AttemptId));
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("Initiated", -10, false)]
    [InlineData("Initiated", 0, true)]
    [InlineData("AwaitingPayment", -10, false)]
    [InlineData("AwaitingPayment", 0, true)]
    [InlineData("Expired", -10, false)]
    [InlineData("Expired", 0, true)]
    public async Task The_168_hour_cutoff_comes_from_the_stored_first_observed_moment_and_outside_it_only_the_Charge_goes_to_review(string status, int offset, bool outside)
    {
        await SeedAsync();
        var attempt = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 12), NewKey(), NewToken())).Attempt); // a stay far enough out to still qualify a week later
        await AttemptInAsync(attempt, status);
        var cutoff = attempt.ExpiresAtUtc + Window;
        var observed = offset < 0 ? cutoff.AddTicks(offset) : cutoff;
        await RecordAsync(attempt.ProviderReference, "txn_cut", attempt.PayableAmount, attempt.AttemptId, observed, Base.AddMinutes(4));
        var attemptBefore = await AttemptRowAsync(attempt.AttemptId);

        var result = await SettleAsync("txn_cut", observed.AddHours(1));

        if (outside)
        {
            Assert.Equal(PaymentChargeSettlementStatus.OutsideWindow, result.Status);
            Assert.Equal("UnderReview|OutsideWindow|-", await ChargeAsync("txn_cut"));
            Assert.Equal(attemptBefore, await AttemptRowAsync(attempt.AttemptId)); // the attempt keeps whatever it had
            await AssertNothingBookedAsync();
        }
        else
        {
            Assert.Equal(PaymentChargeSettlementStatus.Settled, result.Status);
        }

        await AssertQuietAsync();
    }

    // ---------- PR16J: what Tx D does not settle is written down ----------

    private Task<string> WaitChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("WaitReason", '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<long> ChargeVersionAsync(string txn) => ScalarAsync<long>($"""SELECT "Version" AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<long> AttemptVersionAsync(Guid attemptId) => ScalarAsync<long>($"""SELECT "Version" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptId}' """);

    /// <summary>A review branch makes no booking, no ledger entry, no email and no Calendar event, no refund row and no reserved refund money (PR18 owns refunds).</summary>
    private async Task AssertNoMoneyEffectsAsync()
    {
        await AssertNothingBookedAsync();
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "Kind" = 'Refund' """));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT coalesce(sum("RefundReservedTotal"), 0) AS "Value" FROM "PaymentTransactions" """));
    }

    private Task SetActiveAsync(string which, bool active) => which == "Property"
        ? ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = {(active ? "true" : "false")} WHERE "Id" = '{PropertyId}' """)
        : ExecuteAsync($"""UPDATE "RoomTypes" SET "IsActive" = {(active ? "true" : "false")} WHERE "Id" = '{DeluxeId}' """);

    private static DateTimeOffset Deadline => Observed.AddMinutes(30); // first Paid observation + 30 minutes (the 168-hour cap is far away for the default fixture)

    [Theory]
    [InlineData("stop_sell_valid_hold", PaymentSettlementReview.StopSell, "StopSell")]
    [InlineData("stop_sell_late_money", PaymentSettlementReview.StopSell, "StopSell")]
    [InlineData("check_in_passed", PaymentSettlementReview.CheckInPassed, "CheckInPassed")]
    [InlineData("inconsistent_hold", PaymentSettlementReview.InconsistentHold, "InconsistentHold")]
    [InlineData("snapshot_hold_total", PaymentSettlementReview.SnapshotMismatch, "SnapshotMismatch")]
    [InlineData("snapshot_attempt_and_charge", PaymentSettlementReview.SnapshotMismatch, "SnapshotMismatch")]
    [InlineData("paid_before_attempt", PaymentSettlementReview.PaidAtOutOfRange, "PaidAtOutOfRange")]
    [InlineData("paid_after_first_observed", PaymentSettlementReview.PaidAtOutOfRange, "PaidAtOutOfRange")]
    public async Task A_reason_that_cannot_recover_is_written_at_once_with_the_attempt_in_NeedsReview_and_nothing_is_booked(string kind, PaymentSettlementReview review, string reason)
    {
        var attempt = await ReadyAsync(
            observed: kind == "stop_sell_late_money" ? Late : Observed,
            paidAt: kind switch { "paid_before_attempt" => Base.AddSeconds(-1), "paid_after_first_observed" => Observed.AddSeconds(1), _ => Paid });
        var holdId = await HoldIdAsync(attempt.AttemptId);
        var holdBefore = await HoldStatusAsync(holdId);
        switch (kind)
        {
            case "stop_sell_valid_hold" or "stop_sell_late_money": await ControlAsync(0, limit: null, stopSell: true); break;
            case "inconsistent_hold": await ExecuteAsync($"""UPDATE "InventoryHolds" SET "CurrencyCode" = 'USD' WHERE "Id" = '{holdId}' """); break;
            case "snapshot_hold_total": await ExecuteAsync($"""UPDATE "InventoryHolds" SET "TotalAmount" = "TotalAmount" + 1000 WHERE "Id" = '{holdId}' """); break;
            case "snapshot_attempt_and_charge":
                await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "TotalAmount" = "TotalAmount" + 1000, "PayableAmount" = "PayableAmount" + 1000 WHERE "Id" = '{attempt.AttemptId}' """);
                await ExecuteAsync("""UPDATE "PaymentTransactions" SET "Amount" = "Amount" + 1000 WHERE "ProviderTransactionId" = 'txn_1' """);
                await ExecuteAsync("""UPDATE "PaymentChargeEvidence" SET "ReportedAmount" = "ReportedAmount" + 1000 WHERE "ProviderTransactionId" = 'txn_1' """);
                break;
        }

        var at = kind switch { "stop_sell_late_money" => Late.AddMinutes(1), "check_in_passed" => Base.AddDays(4), _ => Observed.AddMinutes(1) };
        var result = await SettleAsync("txn_1", at);

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, review), (result.Status, result.Review));
        Assert.Equal($"UnderReview|{reason}|-", await WaitChargeAsync("txn_1"));
        Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
        Assert.Equal(holdBefore, await HoldStatusAsync(holdId)); // the Hold is neither cancelled nor confirmed
        await AssertNoMoneyEffectsAsync();
        await AssertQuietAsync();

        var replay = await SettleQuietlyAsync("txn_1", at.AddMinutes(1)); // the PR16E gate stops a Charge that is no longer Pending: nothing more is written
        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, replay.Status);
    }

    [Fact]
    public async Task Evidence_the_gate_does_not_accept_keeps_every_reason_unwritten_even_when_the_Charge_already_waits()
    {
        var attempt = await ReadyAsync(noPaidAt: true);
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleAsync("txn_1", Observed.AddMinutes(1))).Status);

        await ExecuteAsync($"""UPDATE "PaymentChargeEvidence" SET "ConflictObservedAtUtc" = '{Sql(Observed.AddMinutes(2))}' WHERE "ProviderTransactionId" = 'txn_1' """);
        var conflict = await SettleQuietlyAsync("txn_1", Deadline.AddMinutes(1)); // past the deadline: the contradiction of the evidence still wins, nothing is written
        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, conflict.Status);
        Assert.NotNull(conflict.Eligibility!.Gate);
        Assert.Equal("Pending|-|GatewayTimeMissing", await WaitChargeAsync("txn_1"));

        // Evidence that does not reconcile with the Charge: a damaged Hold is not written either.
        await ExecuteAsync("""UPDATE "PaymentChargeEvidence" SET "ConflictObservedAtUtc" = NULL, "ReviewReasons" = 1 WHERE "ProviderTransactionId" = 'txn_1' """);
        await ExecuteAsync($"""UPDATE "InventoryHolds" SET "CurrencyCode" = 'USD' WHERE "Id" = '{await HoldIdAsync(attempt.AttemptId)}' """);
        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, (await SettleQuietlyAsync("txn_1", Observed.AddMinutes(3))).Status);
        Assert.Equal("Initiated|-", await AttemptRowAsync(attempt.AttemptId));
    }

    [Fact]
    public async Task A_missing_paid_moment_waits_stores_its_reason_once_and_settles_after_the_evidence_brings_it()
    {
        var attempt = await ReadyAsync(noPaidAt: true);

        var first = await SettleAsync("txn_1", Observed.AddMinutes(1));

        Assert.Equal((PaymentChargeSettlementStatus.Waiting, PaymentWaitReason.GatewayTimeMissing, (DateTimeOffset?)Deadline), (first.Status, first.Wait, first.WaitDeadlineUtc));
        Assert.Equal("Pending|-|GatewayTimeMissing", await WaitChargeAsync("txn_1"));
        Assert.Equal((1L, "Initiated|-"), (await ChargeVersionAsync("txn_1"), await AttemptRowAsync(attempt.AttemptId))); // one write on the Charge, the attempt untouched while the Charge waits
        await AssertNoMoneyEffectsAsync();

        var replay = await SettleQuietlyAsync("txn_1", Observed.AddMinutes(2)); // a replay writes nothing and never moves the deadline
        Assert.Equal((PaymentChargeSettlementStatus.Waiting, (DateTimeOffset?)Deadline), (replay.Status, replay.WaitDeadlineUtc));

        await RecordAsync(attempt.ProviderReference, "txn_1", attempt.PayableAmount, attempt.AttemptId, Observed.AddMinutes(3), Paid); // PR16G: the same data now brings the paid moment
        var settled = await SettleAsync("txn_1", Observed.AddMinutes(4));

        Assert.Equal(PaymentChargeSettlementStatus.Settled, settled.Status);
        Assert.Equal("Applied|-|-", await WaitChargeAsync("txn_1")); // the wait is forgotten with the settlement
        Assert.Equal($"Confirmed|{settled.ReservationId}", await AttemptRowAsync(attempt.AttemptId));
    }

    [Theory]
    [InlineData(-10, false)]
    [InlineData(0, true)]
    [InlineData(10, true)]
    public async Task A_wait_ends_exactly_thirty_minutes_after_the_first_observation(int ticks, bool expired)
    {
        var attempt = await ReadyAsync(noPaidAt: true);

        var result = await SettleAsync("txn_1", Deadline.AddTicks(ticks));

        if (expired)
        {
            Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.WaitExpired), (result.Status, result.Review));
            Assert.Equal("UnderReview|WaitExpired|GatewayTimeMissing", await WaitChargeAsync("txn_1")); // first met at or after the deadline: recorded with its cause at once
            Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
        }
        else
        {
            Assert.Equal(PaymentChargeSettlementStatus.Waiting, result.Status);
            Assert.Equal("Pending|-|GatewayTimeMissing", await WaitChargeAsync("txn_1"));
            Assert.Equal("Initiated|-", await AttemptRowAsync(attempt.AttemptId));
        }

        await AssertNoMoneyEffectsAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_Charge_that_already_waits_expires_at_the_deadline_even_when_everything_has_recovered_and_a_Charge_that_never_waited_settles_late()
    {
        var attempt = await ReadyAsync(noPaidAt: true);
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleAsync("txn_1", Observed.AddMinutes(1))).Status);
        await RecordAsync(attempt.ProviderReference, "txn_1", attempt.PayableAmount, attempt.AttemptId, Observed.AddMinutes(3), Paid); // recovered before the deadline

        var expired = await SettleAsync("txn_1", Deadline);

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.WaitExpired), (expired.Status, expired.Review));
        Assert.Equal("UnderReview|WaitExpired|GatewayTimeMissing", await WaitChargeAsync("txn_1")); // the cause that was waited for is kept
        Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
        await AssertNoMoneyEffectsAsync();
        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, (await SettleQuietlyAsync("txn_1", Deadline.AddMinutes(1))).Status); // replay: nothing more

        // D5: a Charge that never waited and is eligible at its first look settles, however late the call is.
        var never = await ReadyAsync("txn_never", observed: Observed);
        Assert.NotNull(never);
        Assert.Equal(PaymentChargeSettlementStatus.Settled, (await SettleAsync("txn_never", Deadline.AddHours(1))).Status);
    }

    [Theory]
    [InlineData(-10, false)]
    [InlineData(0, true)]
    [InlineData(10, true)]
    public async Task A_stored_wait_that_has_reached_its_deadline_is_expired_with_its_cause_even_when_the_Hold_has_become_inconsistent(int ticks, bool expired)
    {
        var attempt = await ReadyAsync(noPaidAt: true);
        var holdId = await HoldIdAsync(attempt.AttemptId);
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleAsync("txn_1", Observed.AddMinutes(1))).Status); // the wait is stored by a valid Tx D call
        Assert.Equal("Pending|-|GatewayTimeMissing", await WaitChargeAsync("txn_1"));
        await ExecuteAsync($"""UPDATE "InventoryHolds" SET "CurrencyCode" = 'USD' WHERE "Id" = '{holdId}' """); // the evidence stays clean and linked; only the Hold is damaged
        var holdBefore = await HoldStatusAsync(holdId);

        var result = await SettleAsync("txn_1", Deadline.AddTicks(ticks));

        var review = expired ? PaymentSettlementReview.WaitExpired : PaymentSettlementReview.InconsistentHold;
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, review), (result.Status, result.Review));
        Assert.Equal(expired ? "UnderReview|WaitExpired|GatewayTimeMissing" : "UnderReview|InconsistentHold|-", await WaitChargeAsync("txn_1")); // before the deadline the wait is forgotten as in V6; at it, the stored cause stays
        Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
        Assert.Equal(holdBefore, await HoldStatusAsync(holdId));
        await AssertNoMoneyEffectsAsync();
        await AssertQuietAsync();

        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, (await SettleQuietlyAsync("txn_1", Deadline.AddHours(1))).Status); // replay: the gate stops it and nothing is written again
    }

    // ---------- PR16J-C2: what can never recover is written before any wait ----------

    private static DateTimeOffset? PaidFor(string defect) => defect switch
    {
        "paid_before_attempt" => Base.AddSeconds(-1),
        "paid_after_first_observed" => Observed.AddSeconds(1),
        _ => null // the default paid moment, which is in range
    };

    private Task InjectSnapshotDefectAsync(string defect, Guid holdId) =>
        defect == "snapshot" ? ExecuteAsync($"""UPDATE "InventoryHolds" SET "TotalAmount" = "TotalAmount" + 1000 WHERE "Id" = '{holdId}' """) : Task.CompletedTask;

    private Task CauseWaitAsync(string setup) => setup switch
    {
        "Property" or "RoomType" => SetActiveAsync(setup, false),
        _ => ControlAsync(0, limit: 0) // a valid Hold with no stock
    };

    private static PaymentWaitReason WaitFor(string setup) => setup switch
    {
        "Property" => PaymentWaitReason.PropertyInactive,
        "RoomType" => PaymentWaitReason.RoomTypeInactive,
        _ => PaymentWaitReason.HoldValidStockShort
    };

    private static (PaymentSettlementReview Review, string Reason) FixedFor(string defect) =>
        defect == "snapshot" ? (PaymentSettlementReview.SnapshotMismatch, "SnapshotMismatch") : (PaymentSettlementReview.PaidAtOutOfRange, "PaidAtOutOfRange");

    [Theory]
    [InlineData("Property", "snapshot")]
    [InlineData("Property", "paid_before_attempt")]
    [InlineData("Property", "paid_after_first_observed")]
    [InlineData("RoomType", "snapshot")]
    [InlineData("RoomType", "paid_before_attempt")]
    [InlineData("RoomType", "paid_after_first_observed")]
    [InlineData("Hold", "snapshot")]
    [InlineData("Hold", "paid_before_attempt")]
    [InlineData("Hold", "paid_after_first_observed")]
    public async Task A_fixed_defect_is_written_at_once_instead_of_a_first_wait(string setup, string defect)
    {
        var attempt = await ReadyAsync(paidAt: PaidFor(defect));
        var holdId = await HoldIdAsync(attempt.AttemptId);
        await InjectSnapshotDefectAsync(defect, holdId);
        await CauseWaitAsync(setup);
        var holdBefore = await HoldStatusAsync(holdId);

        var result = await SettleAsync("txn_1", Observed.AddMinutes(1));

        var (review, reason) = FixedFor(defect);
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, review), (result.Status, result.Review));
        Assert.Equal($"UnderReview|{reason}|-", await WaitChargeAsync("txn_1")); // no wait is stored with it
        Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
        Assert.Equal(holdBefore, await HoldStatusAsync(holdId));
        await AssertNoMoneyEffectsAsync();
        await AssertQuietAsync();
        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, (await SettleQuietlyAsync("txn_1", Observed.AddMinutes(2))).Status); // replay writes nothing
    }

    [Fact]
    public async Task A_fixed_defect_snapshot_wins_over_a_paid_moment_out_of_range_when_both_are_wrong_before_a_wait()
    {
        var attempt = await ReadyAsync(paidAt: PaidFor("paid_before_attempt"));
        await InjectSnapshotDefectAsync("snapshot", await HoldIdAsync(attempt.AttemptId));
        await CauseWaitAsync("Property");

        var result = await SettleAsync("txn_1", Observed.AddMinutes(1));

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.SnapshotMismatch), (result.Status, result.Review)); // the order the settle path uses
        Assert.Equal("UnderReview|SnapshotMismatch|-", await WaitChargeAsync("txn_1"));
    }

    [Fact]
    public async Task A_fixed_defect_that_shows_up_on_a_Charge_that_already_waits_ends_the_wait_with_its_own_reason_and_clears_the_wait()
    {
        // A wait for the Hold to end, kept even though the stock came back, until a defect of the price snapshot shows.
        var attempt = await ReadyAsync();
        await ControlAsync(0, limit: 0);
        Assert.Equal(PaymentWaitReason.HoldValidStockShort, (await SettleAsync("txn_1", Observed.AddMinutes(1))).Wait);
        await ControlAsync(0, limit: null);
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleQuietlyAsync("txn_1", Observed.AddMinutes(2))).Status); // control: no defect, the wait for the Hold stays
        await InjectSnapshotDefectAsync("snapshot", await HoldIdAsync(attempt.AttemptId));

        var snapshot = await SettleAsync("txn_1", Observed.AddMinutes(3));

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.SnapshotMismatch), (snapshot.Status, snapshot.Review));
        Assert.Equal("UnderReview|SnapshotMismatch|-", await WaitChargeAsync("txn_1"));
        Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
        await AssertNoMoneyEffectsAsync();

        // A wait for a missing paid moment while the Property is inactive: the evidence then brings a paid moment outside the attempt's life.
        var second = await ReadyAsync("txn_2", noPaidAt: true);
        await SetActiveAsync("Property", false);
        var waiting = await SettleAsync("txn_2", Observed.AddMinutes(1));
        Assert.Equal((PaymentChargeSettlementStatus.Waiting, PaymentWaitReason.PropertyInactive), (waiting.Status, waiting.Wait)); // control: a missing paid moment is no defect, the operational reason is kept
        await RecordAsync(second.ProviderReference, "txn_2", second.PayableAmount, second.AttemptId, Observed.AddMinutes(2), PaidFor("paid_before_attempt"));
        var paid = await SettleAsync("txn_2", Observed.AddMinutes(3));
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.PaidAtOutOfRange), (paid.Status, paid.Review));
        Assert.Equal("UnderReview|PaidAtOutOfRange|-", await WaitChargeAsync("txn_2"));
        Assert.Equal("NeedsReview|-", await AttemptRowAsync(second.AttemptId));
        await AssertNoMoneyEffectsAsync();
    }

    [Theory]
    [InlineData("snapshot", 0)]
    [InlineData("snapshot", 10)]
    [InlineData("paid_before_attempt", 0)]
    [InlineData("paid_after_first_observed", 10)]
    public async Task A_fixed_defect_beats_a_first_wait_that_would_end_at_or_after_the_deadline(string defect, int ticks)
    {
        var attempt = await ReadyAsync(paidAt: PaidFor(defect));
        await InjectSnapshotDefectAsync(defect, await HoldIdAsync(attempt.AttemptId));
        await SetActiveAsync("Property", false);

        var result = await SettleAsync("txn_1", Deadline.AddTicks(ticks));

        var (review, reason) = FixedFor(defect);
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, review), (result.Status, result.Review)); // not WaitExpired
        Assert.Equal($"UnderReview|{reason}|-", await WaitChargeAsync("txn_1"));
        Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
        await AssertNoMoneyEffectsAsync();
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("paid_before_attempt")]
    [InlineData("paid_after_first_observed")]
    public async Task A_fixed_defect_in_a_paid_moment_that_arrives_after_a_stored_Hold_wait_ends_it_with_its_own_reason(string defect)
    {
        var attempt = await ReadyAsync(noPaidAt: true);
        await ControlAsync(0, limit: 0);
        var waiting = await SettleAsync("txn_1", Observed.AddMinutes(1));
        Assert.Equal((PaymentChargeSettlementStatus.Waiting, PaymentWaitReason.HoldValidStockShort), (waiting.Status, waiting.Wait)); // a missing paid moment is no defect: the wait for the Hold is stored
        await ControlAsync(0, limit: null); // the stock is back: the Hold wait is kept while the Hold is valid
        await RecordAsync(attempt.ProviderReference, "txn_1", attempt.PayableAmount, attempt.AttemptId, Observed.AddMinutes(2), PaidFor(defect));

        var result = await SettleAsync("txn_1", Observed.AddMinutes(3));

        var (review, reason) = FixedFor(defect);
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, review), (result.Status, result.Review));
        Assert.Equal($"UnderReview|{reason}|-", await WaitChargeAsync("txn_1")); // the stored wait is cleared
        Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
        await AssertNoMoneyEffectsAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_fixed_defect_seen_after_a_stored_wait_reached_its_deadline_does_not_change_WaitExpired_and_the_clock_guard_stands_before_every_write()
    {
        var attempt = await ReadyAsync();
        await SetActiveAsync("Property", false);
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleAsync("txn_1", Observed.AddMinutes(1))).Status);
        await InjectSnapshotDefectAsync("snapshot", await HoldIdAsync(attempt.AttemptId));

        var expired = await SettleAsync("txn_1", Deadline);

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.WaitExpired), (expired.Status, expired.Review)); // V1: the stored wait is not reclassified
        Assert.Equal("UnderReview|WaitExpired|PropertyInactive", await WaitChargeAsync("txn_1"));
        Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
        await AssertNoMoneyEffectsAsync();
        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, (await SettleQuietlyAsync("txn_1", Deadline.AddHours(1))).Status);

        // The guard: a defect that would move an attempt whose row is ahead of the clock writes nothing.
        var behind = await ReadyAsync("txn_2");
        await InjectSnapshotDefectAsync("snapshot", await HoldIdAsync(behind.AttemptId));
        await SetActiveAsync("Property", false);
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "UpdatedAtUtc" = '{Sql(Observed.AddHours(1))}', "Version" = "Version" + 1 WHERE "Id" = '{behind.AttemptId}' """);
        var before = await RowsAsync();
        var guarded = await SettleAsync("txn_2", Observed.AddMinutes(1));
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.ClockBehindStoredRow), (guarded.Status, guarded.Review));
        Assert.Equal(before, await RowsAsync());
    }

    [Fact]
    public async Task The_168_hour_window_caps_the_wait_and_a_first_observation_at_the_window_is_still_OutsideWindow()
    {
        await SeedAsync();
        var attempt = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 12), NewKey(), NewToken())).Attempt);
        var cap = attempt.ExpiresAtUtc + Window;
        await RecordAsync(attempt.ProviderReference, "txn_cap", attempt.PayableAmount, attempt.AttemptId, cap.AddMinutes(-10), null); // 10 minutes before the window ends: the 30-minute rule would end it later

        var before = await SettleAsync("txn_cap", cap.AddTicks(-10));
        Assert.Equal((PaymentChargeSettlementStatus.Waiting, (DateTimeOffset?)cap), (before.Status, before.WaitDeadlineUtc));
        var at = await SettleAsync("txn_cap", cap);
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.WaitExpired), (at.Status, at.Review));
        Assert.Equal("UnderReview|WaitExpired|GatewayTimeMissing", await WaitChargeAsync("txn_cap"));

        // Seen at the window itself the Charge is OutsideWindow (ADR D5), not an expired wait, whatever it waits for.
        // It has its own attempt and Hold: txn_cap moved the first attempt to NeedsReview, and the PR16E gate stops a Pending Charge on such an attempt (AwaitingReview).
        var other = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 12), NewKey(), NewToken())).Attempt);
        Assert.NotEqual(attempt.AttemptId, other.AttemptId);
        var otherCap = other.ExpiresAtUtc + Window;
        await RecordAsync(other.ProviderReference, "txn_out", other.PayableAmount, other.AttemptId, otherCap, null);
        var otherBefore = await AttemptRowAsync(other.AttemptId);
        Assert.Equal("Initiated|-", otherBefore);
        var outside = await SettleAsync("txn_out", otherCap.AddHours(1));
        Assert.Equal(PaymentChargeSettlementStatus.OutsideWindow, outside.Status);
        Assert.Equal("UnderReview|OutsideWindow|-", await WaitChargeAsync("txn_out"));
        Assert.Equal(otherBefore, await AttemptRowAsync(other.AttemptId)); // OutsideWindow leaves the attempt as it was
        await AssertNoMoneyEffectsAsync();
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("Property", PaymentWaitReason.PropertyInactive)]
    [InlineData("RoomType", PaymentWaitReason.RoomTypeInactive)]
    public async Task An_inactive_Property_or_RoomType_waits_and_settles_once_it_is_active_again_and_the_deadline_closes_the_wait_for_good(string which, PaymentWaitReason wait)
    {
        var attempt = await ReadyAsync();
        await SetActiveAsync(which, false);

        var first = await SettleAsync("txn_1", Observed.AddMinutes(1));

        Assert.Equal((PaymentChargeSettlementStatus.Waiting, wait), (first.Status, first.Wait));
        Assert.Equal($"Pending|-|{wait}", await WaitChargeAsync("txn_1"));
        Assert.Equal("Initiated|-", await AttemptRowAsync(attempt.AttemptId));
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleQuietlyAsync("txn_1", Observed.AddMinutes(2))).Status); // still inactive: a replay, nothing written

        await SetActiveAsync(which, true);
        Assert.Equal(PaymentChargeSettlementStatus.Settled, (await SettleAsync("txn_1", Observed.AddMinutes(3))).Status);
        Assert.Equal("Applied|-|-", await WaitChargeAsync("txn_1"));

        // The same wait that is still inactive at the deadline ends there; being active again afterwards reopens nothing.
        await ReadyAsync("txn_2");
        await SetActiveAsync(which, false);
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleAsync("txn_2", Observed.AddMinutes(1))).Status);
        var expired = await SettleAsync("txn_2", Deadline);
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.WaitExpired), (expired.Status, expired.Review));
        Assert.Equal($"UnderReview|WaitExpired|{wait}", await WaitChargeAsync("txn_2"));
        await SetActiveAsync(which, true);
        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, (await SettleQuietlyAsync("txn_2", Deadline.AddMinutes(1))).Status);
    }

    [Theory]
    [InlineData("Property")]
    [InlineData("RoomType")]
    public async Task A_check_in_that_has_passed_is_written_at_once_even_when_the_Property_or_RoomType_is_inactive_and_a_stop_sell_shows_only_once_the_stay_can_be_checked(string which)
    {
        await ReadyAsync();
        await SetActiveAsync(which, false);
        await ControlAsync(0, limit: null, stopSell: true);

        // Inactive comes before stock: the stop-sell is not seen while the stay cannot qualify.
        Assert.Equal(which == "Property" ? PaymentWaitReason.PropertyInactive : PaymentWaitReason.RoomTypeInactive, (await SettleAsync("txn_1", Observed.AddMinutes(1))).Wait);

        // Once it is active, the stock is read again under the locks and a stop-sell is written at once.
        await SetActiveAsync(which, true);
        var stop = await SettleAsync("txn_1", Observed.AddMinutes(2));
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.StopSell), (stop.Status, stop.Review));
        Assert.Equal("UnderReview|StopSell|-", await WaitChargeAsync("txn_1")); // the wait that was stored is forgotten
        await AssertNoMoneyEffectsAsync();

        // A check-in already behind the Property's local date wins over an inactive Property or RoomType.
        await ReadyAsync("txn_2");
        await ControlAsync(0, limit: null);
        await SetActiveAsync(which, false);
        var passed = await SettleAsync("txn_2", Base.AddDays(4));
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.CheckInPassed), (passed.Status, passed.Review));
        Assert.Equal("UnderReview|CheckInPassed|-", await WaitChargeAsync("txn_2"));
    }

    [Fact]
    public async Task A_short_Hold_that_is_still_valid_waits_for_the_Hold_to_end_even_when_the_stock_is_back_and_then_settles_or_goes_to_NoStockLate()
    {
        var attempt = await ReadyAsync();
        await ControlAsync(0, limit: 0);

        var waiting = await SettleAsync("txn_1", Base.AddMinutes(6));
        Assert.Equal((PaymentChargeSettlementStatus.Waiting, PaymentWaitReason.HoldValidStockShort), (waiting.Status, waiting.Wait));
        Assert.Equal("Pending|-|HoldValidStockShort", await WaitChargeAsync("txn_1"));

        await ControlAsync(0, limit: null); // the stock recovers while the Hold is still valid: the Charge still waits for the Hold to end
        Assert.Equal(PaymentWaitReason.HoldValidStockShort, (await SettleQuietlyAsync("txn_1", Base.AddMinutes(10))).Wait);
        await SetActiveAsync("Property", false); // another waiting reason does not replace it while the Hold is valid
        Assert.Equal(PaymentWaitReason.HoldValidStockShort, (await SettleQuietlyAsync("txn_1", Base.AddMinutes(11))).Wait);
        await SetActiveAsync("Property", true);
        await AssertNoMoneyEffectsAsync();

        var settled = await SettleAsync("txn_1", attempt.ExpiresAtUtc); // the Hold has ended: the stay and the stock are read again and are fine
        Assert.Equal(PaymentChargeSettlementStatus.Settled, settled.Status);
        Assert.Equal("Applied|-|-", await WaitChargeAsync("txn_1"));

        await ReadyAsync("txn_2");
        await ControlAsync(0, limit: 0);
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleAsync("txn_2", Base.AddMinutes(6))).Status);
        var late = await SettleAsync("txn_2", attempt.ExpiresAtUtc); // the Hold has ended and there is really no stock: the existing NoStockLate path (D5)
        Assert.Equal(PaymentChargeSettlementStatus.NoStockLate, late.Status);
        Assert.Equal("UnderReview|NoStockLate|-", await WaitChargeAsync("txn_2"));
    }

    [Fact]
    public async Task A_paid_moment_ahead_of_the_clock_and_a_clock_behind_a_row_are_guards_that_write_nothing_and_move_no_deadline()
    {
        // The paid moment lies inside the attempt's life (before the first observation) but the clock of the call is behind it: a guard, not a review.
        await ReadyAsync(paidAt: Base.AddMinutes(4));
        var ahead = await SettleQuietlyAsync("txn_1", Base.AddMinutes(3));
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.ClockBehindStoredRow), (ahead.Status, ahead.Review));
        Assert.Equal("Pending|-|-", await WaitChargeAsync("txn_1"));

        // Every new write is behind the same guard: a wait, an immediate reason and an expiry.
        await ReadyAsync("txn_2", noPaidAt: true);
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "UpdatedAtUtc" = '{Sql(Observed.AddHours(1))}' WHERE "ProviderTransactionId" = 'txn_2' """);
        Assert.Equal(PaymentSettlementReview.ClockBehindStoredRow, (await SettleQuietlyAsync("txn_2", Observed.AddMinutes(1))).Review);

        await ReadyAsync("txn_3");
        await ControlAsync(0, limit: null, stopSell: true);
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "UpdatedAtUtc" = '{Sql(Observed.AddHours(1))}', "Version" = "Version" + 1 WHERE "Id" = (SELECT "AttemptId" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_3') """);
        Assert.Equal(PaymentSettlementReview.ClockBehindStoredRow, (await SettleQuietlyAsync("txn_3", Observed.AddMinutes(1))).Review);

        await ReadyAsync("txn_4", noPaidAt: true);
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleAsync("txn_4", Observed.AddMinutes(1))).Status);
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "UpdatedAtUtc" = '{Sql(Deadline.AddHours(1))}' WHERE "ProviderTransactionId" = 'txn_4' """);
        Assert.Equal(PaymentSettlementReview.ClockBehindStoredRow, (await SettleQuietlyAsync("txn_4", Deadline)).Review); // at the deadline but unable to write: nothing moves
        var later = await SettleAsync("txn_4", Deadline.AddHours(2));
        Assert.Equal(PaymentSettlementReview.WaitExpired, later.Review); // the deadline was never extended
    }

    [Fact]
    public async Task Two_calls_for_one_waiting_Charge_write_its_reason_once_and_two_for_a_stop_sell_write_the_review_once()
    {
        var attempt = await ReadyAsync(noPaidAt: true);
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        await using (var connection = new NpgsqlConnection(Factory.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", connection, transaction)) await hold.ExecuteNonQueryAsync();
            var first = SettleAsync("txn_1", Observed.AddMinutes(1));
            var second = SettleAsync("txn_1", Observed.AddMinutes(2));
            await WaitForWaitersAsync(key, 2);
            await transaction.CommitAsync();
            var results = await Task.WhenAll(first, second);
            Assert.All(results, result => Assert.Equal((PaymentChargeSettlementStatus.Waiting, (DateTimeOffset?)Deadline), (result.Status, result.WaitDeadlineUtc)));
        }

        Assert.Equal(1L, await ChargeVersionAsync("txn_1")); // one write, the other call only read
        await AssertQuietAsync();

        var stopped = await ReadyAsync("txn_2");
        await ControlAsync(0, limit: null, stopSell: true);
        var stopKey = BookingAdvisoryLockKeys.ForPaymentAttempt(stopped.AttemptId);
        await using (var connection = new NpgsqlConnection(Factory.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({stopKey})", connection, transaction)) await hold.ExecuteNonQueryAsync();
            var first = SettleAsync("txn_2", Observed.AddMinutes(1));
            var second = SettleAsync("txn_2", Observed.AddMinutes(2));
            await WaitForWaitersAsync(stopKey, 2);
            await transaction.CommitAsync();
            var results = await Task.WhenAll(first, second);
            Assert.Equal(
                new[] { PaymentChargeSettlementStatus.NotEligible, PaymentChargeSettlementStatus.ReviewRecorded }.Order(),
                results.Select(result => result.Status).Order());
        }

        Assert.Equal("UnderReview|StopSell|-", await WaitChargeAsync("txn_2"));
        Assert.Equal((1L, "NeedsReview|-"), (await AttemptVersionAsync(stopped.AttemptId), await AttemptRowAsync(stopped.AttemptId))); // the attempt moved once
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_call_racing_the_evidence_that_brings_the_paid_moment_ends_in_one_settlement_whichever_goes_first()
    {
        var attempt = await ReadyAsync(noPaidAt: true);
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        await using (var connection = new NpgsqlConnection(Factory.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", connection, transaction)) await hold.ExecuteNonQueryAsync();
            var settle = SettleAsync("txn_1", Observed.AddMinutes(1));
            var evidence = RecordAsync(attempt.ProviderReference, "txn_1", attempt.PayableAmount, attempt.AttemptId, Observed.AddMinutes(2), Paid);
            await WaitForWaitersAsync(key, 2);
            await transaction.CommitAsync();
            await Task.WhenAll(settle, evidence);
            Assert.Contains((await settle).Status, new[] { PaymentChargeSettlementStatus.Waiting, PaymentChargeSettlementStatus.Settled });
        }

        var final = await SettleAsync("txn_1", Observed.AddMinutes(3));
        Assert.Contains(final.Status, new[] { PaymentChargeSettlementStatus.Settled, PaymentChargeSettlementStatus.AlreadySettled });
        Assert.Equal((1L, "Applied|-|-"), (await CountAsync("Reservations"), await WaitChargeAsync("txn_1")));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task The_clock_that_decides_a_wait_is_read_after_the_locks_not_before_them()
    {
        var attempt = await ReadyAsync(noPaidAt: true);
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        var clock = new PostgreSqlWebApplicationFactory.MutableTimeProvider(Deadline.AddTicks(-10));
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", connection, transaction)) await hold.ExecuteNonQueryAsync();
        await using var context = NewContext();
        var call = Store(context, clock).SettleAsync(FakeProvider, "txn_1", CancellationToken.None);
        await WaitForWaitersAsync(key, 1);

        clock.UtcNow = Deadline; // time passes while the call waits for the lock
        await transaction.CommitAsync();
        var result = await call;

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.WaitExpired), (result.Status, result.Review));
        Assert.Equal("UnderReview|WaitExpired|GatewayTimeMissing", await WaitChargeAsync("txn_1"));
    }

    [Theory]
    [InlineData("wait", "UPDATE \"PaymentTransactions\"")]
    [InlineData("stop_sell", "UPDATE \"PaymentTransactions\"")]
    [InlineData("stop_sell", "UPDATE \"PaymentAttempts\"")]
    [InlineData("expired", "UPDATE \"PaymentTransactions\"")]
    [InlineData("expired", "UPDATE \"PaymentAttempts\"")]
    public async Task A_failure_while_a_wait_or_a_review_is_written_leaves_neither_the_Charge_nor_the_attempt_half_done_and_a_retry_writes_it(string kind, string needle)
    {
        var attempt = await ReadyAsync(noPaidAt: kind != "stop_sell");
        if (kind == "stop_sell") await ControlAsync(0, limit: null, stopSell: true);
        if (kind == "expired") Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleAsync("txn_1", Observed.AddMinutes(1))).Status);
        var at = kind == "expired" ? Deadline : Observed.AddMinutes(1);
        var before = await RowsAsync();
        var chargeBefore = await WaitChargeAsync("txn_1");
        var fail = new FailOnNth(needle);

        await Assert.ThrowsAnyAsync<Exception>(() => SettleAsync("txn_1", at, null, false, fail));

        Assert.True(fail.Fired);
        Assert.Equal(before, await RowsAsync()); // every row of every table, content and version, exactly as it was
        Assert.Equal(chargeBefore, await WaitChargeAsync("txn_1"));
        Assert.Equal("Initiated|-", await AttemptRowAsync(attempt.AttemptId));
        await AssertQuietAsync();

        var retry = await SettleAsync("txn_1", at.AddTicks(10));
        Assert.Equal(kind == "wait" ? PaymentChargeSettlementStatus.Waiting : PaymentChargeSettlementStatus.ReviewRecorded, retry.Status);
        await AssertNoMoneyEffectsAsync();
    }

    [Fact]
    public async Task The_locks_of_a_written_review_or_wait_end_at_the_last_one_the_check_needed_with_no_folio_lock_and_a_replayed_wait_ends_in_a_rollback()
    {
        var wait = await ReadyAsync(noPaidAt: true);
        var holdId = await HoldIdAsync(wait.AttemptId);
        var log = new LockLog();
        Assert.Equal(PaymentChargeSettlementStatus.Waiting, (await SettleAsync("txn_1", Observed.AddMinutes(1), null, false, log, new EndLog(log))).Status);
        Assert.Equal(
            [$"lock:{BookingAdvisoryLockKeys.ForPaymentAttempt(wait.AttemptId)}", $"lock:{BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1")}", $"lock:{BookingAdvisoryLockKeys.ForHoldTransition(holdId)}", $"lock:{ScopeKey}", $"lock:{NightKey(0)}", "commit"],
            log.Events);

        var replay = new LockLog();
        await SettleAsync("txn_1", Observed.AddMinutes(2), null, false, replay, new EndLog(replay));
        Assert.Equal("rollback", replay.Events[^1]); // nothing to write: the transaction ends without a commit

        var broken = await ReadyAsync("txn_2");
        var brokenHold = await HoldIdAsync(broken.AttemptId);
        await ExecuteAsync($"""UPDATE "InventoryHolds" SET "CurrencyCode" = 'USD' WHERE "Id" = '{brokenHold}' """);
        var logTwo = new LockLog();
        Assert.Equal(PaymentSettlementReview.InconsistentHold, (await SettleAsync("txn_2", Observed.AddMinutes(1), null, false, logTwo, new EndLog(logTwo))).Review);
        Assert.Equal(
            [$"lock:{BookingAdvisoryLockKeys.ForPaymentAttempt(broken.AttemptId)}", $"lock:{BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_2")}", $"lock:{BookingAdvisoryLockKeys.ForHoldTransition(brokenHold)}", "commit"],
            logTwo.Events); // a damaged Hold is written before the stay's own locks are taken
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    public async Task A_paid_moment_exactly_at_the_attempts_creation_or_the_first_observation_settles(int secondsAfterCreation)
    {
        await ReadyAsync(paidAt: Base.AddSeconds(secondsAfterCreation));

        Assert.Equal(PaymentChargeSettlementStatus.Settled, (await SettleAsync("txn_1", Observed)).Status);
        Assert.Equal(PaymentChargeEvidence.NormalizeInstant(Base.AddSeconds(secondsAfterCreation)), (await BookedAsync()).Entries.Single(entry => entry.Kind == FolioEntryKind.Payment).OccurredAtUtc);
    }

    [Fact]
    public async Task A_clock_behind_a_row_that_would_be_updated_is_reported_and_nothing_is_written()
    {
        await ReadyAsync();
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "UpdatedAtUtc" = '{Sql(Observed.AddHours(1))}' WHERE "ProviderTransactionId" = 'txn_1' """);

        var result = await SettleQuietlyAsync("txn_1", Observed.AddMinutes(1));

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.ClockBehindStoredRow), (result.Status, result.Review));
    }

    [Theory]
    [InlineData("Cancelled")]
    [InlineData("Failed")]
    [InlineData("NeedsReview")]
    [InlineData("mismatch")]
    [InlineData("conflict")]
    public async Task What_the_PR16E_gate_does_not_pass_is_left_for_the_classifier_and_nothing_is_written(string kind)
    {
        await SeedAsync();
        var attempt = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(), NewKey(), NewToken())).Attempt);
        if (kind is "Cancelled" or "Failed" or "NeedsReview")
        {
            await AttemptInAsync(attempt, kind);
        }

        await RecordAsync(attempt.ProviderReference, "txn_gate", kind == "mismatch" ? attempt.PayableAmount + 1 : attempt.PayableAmount, attempt.AttemptId, Observed, Paid);
        if (kind == "conflict")
        {
            await ExecuteAsync($"""UPDATE "PaymentChargeEvidence" SET "ConflictObservedAtUtc" = '{Sql(Observed.AddMinutes(1))}' WHERE "ProviderTransactionId" = 'txn_gate' """);
        }

        var result = await SettleQuietlyAsync("txn_gate", Observed.AddMinutes(1));

        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, result.Status);
        Assert.NotNull(result.Eligibility!.Gate);
    }

    // ---------- replay and competing writers ----------

    [Fact]
    public async Task Replaying_a_settled_Charge_returns_the_same_reservation_writes_nothing_and_sends_no_second_hint_even_when_the_evidence_is_seen_again()
    {
        await ReadyAsync();
        var first = await SettleAsync("txn_1", Observed.AddMinutes(1));
        var hint = new RecordingHint(() => CountAsync("Reservations"));

        var second = await SettleQuietlyAsync("txn_1", Observed.AddMinutes(30), hint);
        await RecordAsync((await ScalarAsync<string>("""SELECT "ProviderReference" AS "Value" FROM "PaymentChargeEvidence" """)), "txn_1", 1_500_000, null, Observed.AddMinutes(40), Paid); // Tx C1 sees the same Paid transaction again
        var third = await SettleQuietlyAsync("txn_1", Observed.AddMinutes(45), hint);

        Assert.Equal(PaymentChargeSettlementStatus.Settled, first.Status);
        Assert.All(new[] { second, third }, replay => Assert.Equal((PaymentChargeSettlementStatus.AlreadySettled, first.ReservationId, first.FolioEntryId), (replay.Status, replay.ReservationId, replay.FolioEntryId)));
        Assert.Empty(hint.ReservationsSeen);
        Assert.Equal(1, await CountAsync("Reservations"));
    }

    [Fact]
    public async Task A_replay_over_a_damaged_chain_says_so_and_never_repairs_or_writes()
    {
        await ReadyAsync();
        await SettleAsync("txn_1", Observed.AddMinutes(1));
        var (_, entries) = await BookedAsync();
        var roomCharge = entries.Single(entry => entry.Kind == FolioEntryKind.RoomCharge);
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "FolioEntryId" = '{roomCharge.Id}' WHERE "ProviderTransactionId" = 'txn_1' """);

        var result = await SettleQuietlyAsync("txn_1", Observed.AddMinutes(30));

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.ReplayInconsistent), (result.Status, result.Review));
    }

    [Fact]
    public async Task A_second_Charge_for_an_attempt_that_is_already_settled_creates_no_second_reservation_and_stays_pending()
    {
        var attempt = await ReadyAsync();
        await RecordAsync(attempt.ProviderReference, "txn_2", attempt.PayableAmount, attempt.AttemptId, Observed.AddMinutes(2), Paid.AddMinutes(1));

        Assert.Equal(PaymentChargeSettlementStatus.Settled, (await SettleAsync("txn_1", Observed.AddMinutes(3))).Status);
        var second = await SettleQuietlyAsync("txn_2", Observed.AddMinutes(4));

        Assert.Equal(PaymentChargeSettlementStatus.NotEligible, second.Status);
        Assert.Equal(PaymentReviewReason.SecondCharge, second.Eligibility!.Gate!.Reason);
        Assert.Equal("Pending|-|-", await ChargeAsync("txn_2"));
        Assert.Equal(1, await CountAsync("Reservations"));
    }

    [Fact]
    public async Task Two_writers_for_one_Charge_settle_it_once_and_the_other_replays()
    {
        var attempt = await ReadyAsync();
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", connection, transaction)) await hold.ExecuteNonQueryAsync();

        var hint = new RecordingHint(() => CountAsync("Reservations"));
        var first = SettleAsync("txn_1", Observed.AddMinutes(1), hint);
        var second = SettleAsync("txn_1", Observed.AddMinutes(2), hint);
        await WaitForWaitersAsync(key, 2); // both parked on the first key of the path: real contention
        await transaction.CommitAsync();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(
            new[] { PaymentChargeSettlementStatus.AlreadySettled, PaymentChargeSettlementStatus.Settled }.Order(),
            results.Select(result => result.Status).Order());
        Assert.Equal(results[0].ReservationId, results[1].ReservationId);
        Assert.Equal((1L, 2L, 1L), (await CountAsync("Reservations"), await CountAsync("FolioEntries"), (long)hint.ReservationsSeen.Count));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task Two_different_Charges_for_one_attempt_settled_at_once_make_one_reservation()
    {
        var attempt = await ReadyAsync();
        await RecordAsync(attempt.ProviderReference, "txn_2", attempt.PayableAmount, attempt.AttemptId, Observed.AddMinutes(1), Paid);

        var results = await Task.WhenAll(SettleAsync("txn_1", Observed.AddMinutes(2)), SettleAsync("txn_2", Observed.AddMinutes(2)));

        Assert.Equal(1, results.Count(result => result.Status == PaymentChargeSettlementStatus.Settled));
        Assert.Equal(1, results.Count(result => result.Status == PaymentChargeSettlementStatus.NotEligible));
        Assert.Equal((1L, 2L), (await CountAsync("Reservations"), await CountAsync("FolioEntries")));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "Disposition" = 'Pending' """));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_real_Direct_booking_and_the_settlement_of_late_money_never_both_take_the_last_room()
    {
        using var host = Host();
        using var client = host.CreateClient();
        for (var round = 0; round < 4; round++)
        {
            var attempt = await ReadyAsync(observed: Late);
            await ControlAsync(0, limit: 1);
            Factory.Clock.UtcNow = Late.AddMinutes(1);

            var direct = PostAsync(client, $"race-{round}", Body(email: "direct@example.com"), NewToken());
            var settle = SettleAsync("txn_1", Late.AddMinutes(1));
            await Task.WhenAll(direct, settle);

            var (directStatus, settled) = ((await direct).StatusCode, await settle);
            Assert.Equal(1, await CountAsync("Reservations")); // one room, one reservation
            if (settled.Status == PaymentChargeSettlementStatus.Settled)
            {
                Assert.Equal(HttpStatusCode.Conflict, directStatus);
            }
            else
            {
                Assert.Equal((HttpStatusCode.Created, PaymentChargeSettlementStatus.NoStockLate), (directStatus, settled.Status));
                Assert.Equal("NeedsReview|-", await AttemptRowAsync(attempt.AttemptId));
            }

            await AssertQuietAsync();
        }
    }

    // ---------- atomicity ----------

    [Theory]
    [InlineData("UPDATE \"InventoryHolds\"", 1, "the Hold's cancellation")]
    [InlineData("INSERT INTO \"Reservations\"", 1, "the reservation")]
    [InlineData("INSERT INTO \"FolioEntries\"", 1, "the room charge")]
    [InlineData("INSERT INTO \"FolioEntries\"", 2, "the payment")]
    [InlineData("UPDATE \"PaymentTransactions\"", 1, "applying the Charge")]
    [InlineData("INSERT INTO \"EmailOutboxEvents\"", 1, "the outbox event")]
    [InlineData("INSERT INTO \"AdminActivities\"", 1, "the Calendar event")]
    public async Task A_failure_after_any_write_step_rolls_back_everything_and_sends_no_hint_and_a_retry_settles(string needle, int nth, string step)
    {
        var attempt = await ReadyAsync();
        var before = await RowsAsync();
        var hint = new RecordingHint(() => CountAsync("Reservations"));
        var fail = new FailOnNth(needle, nth);

        await Assert.ThrowsAnyAsync<Exception>(() => SettleAsync("txn_1", Observed.AddMinutes(1), hint, false, fail));

        Assert.True(fail.Fired, step);
        Assert.Equal(before, await RowsAsync()); // every row of every table, content and version, as it was: the evidence and the Charge included
        Assert.Equal("Pending|-|-", await ChargeAsync("txn_1"));
        Assert.Equal("Initiated|-", await AttemptRowAsync(attempt.AttemptId));
        Assert.Empty(hint.ReservationsSeen);
        await AssertQuietAsync();

        Assert.Equal(PaymentChargeSettlementStatus.Settled, (await SettleAsync("txn_1", Observed.AddMinutes(2), hint)).Status);
        Assert.Equal([1L], hint.ReservationsSeen);
    }

    [Fact]
    public async Task The_locks_are_taken_attempt_charge_Hold_scope_nights_then_the_folio_and_COMMIT_follows_the_last_one()
    {
        var attempt = await ReadyAsync(nights: 2);
        var holdId = await HoldIdAsync(attempt.AttemptId);
        var log = new LockLog();

        var result = await SettleAsync("txn_1", Observed.AddMinutes(1), null, false, log, new EndLog(log));

        Assert.Equal(PaymentChargeSettlementStatus.Settled, result.Status);
        var folio = BookingAdvisoryLockKeys.ForReservationFolio(result.ReservationId!.Value);
        Assert.Equal(
            [
                $"lock:{BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId)}", $"lock:{BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1")}", $"lock:{BookingAdvisoryLockKeys.ForHoldTransition(holdId)}",
                $"lock:{ScopeKey}", $"lock:{NightKey(0)}", $"lock:{NightKey(1)}", $"lock:{folio}", $"lock:{folio}", "commit"
            ],
            log.Events);
    }

    [Fact]
    public async Task A_Charge_linked_to_an_attempt_after_the_unlocked_read_ends_the_transaction_before_the_attempts_lock_and_then_settles()
    {
        var attempt = await ReadyAsync();
        // Re-stage the Charge as one with no attempt (as Staff's link, S2 step G, will find it) and link it exactly between the unlocked read and the locks.
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "AttemptId" = NULL WHERE "ProviderTransactionId" = 'txn_1' """);
        var link = new AfterFirstRead(Factory.ConnectionString, $"""UPDATE "PaymentTransactions" SET "AttemptId" = '{attempt.AttemptId}', "Version" = "Version" + 1, "UpdatedAtUtc" = '{Sql(Observed.AddMinutes(1))}' WHERE "ProviderTransactionId" = 'txn_1' """);
        var log = new LockLog();

        var result = await SettleAsync("txn_1", Observed.AddMinutes(2), null, false, link, log, new EndLog(log));

        Assert.Equal(PaymentChargeSettlementStatus.Settled, result.Status);
        var charge = $"lock:{BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1")}";
        Assert.Equal([charge, "rollback", $"lock:{BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId)}", charge], log.Events.Take(4)); // the attempt key is never asked for while the charge key is held
        Assert.Equal("commit", log.Events[^1]);
    }

    [Fact]
    public async Task Settling_exactly_at_the_Hold_expiry_with_stock_takes_the_late_money_path_and_settles()
    {
        var attempt = await ReadyAsync();

        var result = await SettleAsync("txn_1", attempt.ExpiresAtUtc);

        Assert.Equal(PaymentChargeSettlementStatus.Settled, result.Status);
        Assert.Equal(PaymentChargeEligibilityStatus.EligibleLateMoney, result.Eligibility!.Status); // at the instant of expiry the Hold is no longer valid
    }

    [Fact]
    public async Task Tx_C1_storing_the_session_after_the_settlement_keeps_the_attempt_Confirmed_and_adds_no_booking()
    {
        var attempt = await ReadyAsync(); // money arrived before the session was stored: the attempt is still Initiated
        var settled = await SettleAsync("txn_1", Observed);
        Assert.Equal(PaymentChargeSettlementStatus.Settled, settled.Status);

        var c1 = await SessionAsync(attempt.AttemptId, Observed.AddMinutes(3), "fsess_late");

        Assert.Equal(PaymentSessionRecordStatus.Recorded, c1.Status);
        Assert.Equal(PaymentAttemptStatus.Confirmed, c1.Attempt!.Status);
        Assert.Equal($"Confirmed|{settled.ReservationId}", await AttemptRowAsync(attempt.AttemptId));
        Assert.Equal("fsess_late", await ScalarAsync<string>($"""SELECT "ProviderSessionRef" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
        Assert.Equal(1, await CountAsync("Reservations"));
        Assert.Equal(2, await CountAsync("FolioEntries"));
        Assert.Equal(1, await CountAsync("EmailOutboxEvents"));
        Assert.Equal(PaymentChargeSettlementStatus.AlreadySettled, (await SettleAsync("txn_1", Observed.AddMinutes(4))).Status);
    }

    [Fact]
    public async Task Tx_C1_and_Tx_D_racing_for_the_same_attempt_lock_end_with_one_reservation_and_a_Confirmed_attempt_whichever_goes_first()
    {
        var attempt = await ReadyAsync();
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", connection, transaction)) await hold.ExecuteNonQueryAsync();

        var settle = SettleAsync("txn_1", Observed.AddMinutes(3));
        var c1 = SessionAsync(attempt.AttemptId, Observed.AddMinutes(3), "fsess_race");
        await WaitForWaitersAsync(key, 2); // both parked on the attempt's lock: real contention
        await transaction.CommitAsync();
        await Task.WhenAll(settle, c1);
        var (settled, session) = (await settle, await c1);

        Assert.Equal(PaymentChargeSettlementStatus.Settled, settled.Status);
        Assert.Equal(PaymentSessionRecordStatus.Recorded, session.Status);
        Assert.Equal($"Confirmed|{settled.ReservationId}", await AttemptRowAsync(attempt.AttemptId));
        Assert.Equal("fsess_race", await ScalarAsync<string>($"""SELECT "ProviderSessionRef" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
        Assert.Equal((1L, 2L, 1L), (await CountAsync("Reservations"), await CountAsync("FolioEntries"), await CountAsync("EmailOutboxEvents")));
        await AssertQuietAsync();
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
}
