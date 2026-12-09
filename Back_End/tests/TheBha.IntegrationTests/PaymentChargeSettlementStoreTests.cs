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
        return await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(attemptId, reference, CancellationToken.None);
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
        Assert.Equal(PaymentSettlementReview.HoldValidStockShort, (await SettleQuietlyAsync("txn_edge", edge.ExpiresAtUtc.AddTicks(-10))).Review);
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

    // ---------- reported, nothing written ----------

    [Fact]
    public async Task Stop_sell_a_short_valid_Hold_a_stay_that_no_longer_qualifies_and_an_inconsistent_Hold_are_reported_and_nothing_is_written()
    {
        var attempt = await ReadyAsync(observed: Late);

        await ControlAsync(0, limit: null, stopSell: true);
        var stop = await SettleQuietlyAsync("txn_1", Late.AddMinutes(1));
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.StopSell), (stop.Status, stop.Review));
        await ControlAsync(0, limit: null);

        var valid = await ReadyAsync("txn_valid", reseed: false, email: "other@example.com"); // another guest's attempt: its Hold is still valid
        Assert.NotNull(valid);
        await ControlAsync(0, limit: 0);
        var short1 = await SettleQuietlyAsync("txn_valid", Observed);
        Assert.Equal(PaymentSettlementReview.HoldValidStockShort, short1.Review);
        await ControlAsync(0, limit: null);

        Assert.Equal(PaymentSettlementReview.StayNotQualifying, (await SettleQuietlyAsync("txn_1", Base.AddDays(4))).Review); // the check-in is before the Property's local date
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}' """);
        var inactive = await SettleQuietlyAsync("txn_1", Late.AddMinutes(1));
        Assert.Equal(PaymentChargeSettlementStatus.ReviewRequired, inactive.Status);
        Assert.Equal(PaymentSettlementReview.StayNotQualifying, inactive.Review);
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = true WHERE "Id" = '{PropertyId}' """);

        await ExecuteAsync($"""UPDATE "InventoryHolds" SET "CurrencyCode" = 'USD' WHERE "Id" = '{await HoldIdAsync(attempt.AttemptId)}' """);
        var inconsistent = await SettleQuietlyAsync("txn_1", Late.AddMinutes(1));
        Assert.Equal((PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.InconsistentHold), (inconsistent.Status, inconsistent.Review));
        Assert.Equal(PaymentHoldDataIssue.HoldDiffersFromAttempt, inconsistent.Eligibility!.HoldIssue);
    }

    [Fact]
    public async Task A_Hold_whose_total_differs_from_the_attempt_is_a_snapshot_mismatch_and_nothing_is_written()
    {
        var attempt = await ReadyAsync();
        await ExecuteAsync($"""UPDATE "InventoryHolds" SET "TotalAmount" = "TotalAmount" + 1000 WHERE "Id" = '{await HoldIdAsync(attempt.AttemptId)}' """);

        var result = await SettleQuietlyAsync("txn_1", Observed);

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.SnapshotMismatch), (result.Status, result.Review));
    }

    [Fact]
    public async Task An_attempt_and_a_Charge_that_agree_with_each_other_but_not_with_the_Hold_are_a_snapshot_mismatch_and_nothing_is_written()
    {
        var attempt = await ReadyAsync();
        // The PR16E gate compares the Charge with the attempt, never the attempt with the Hold: only Tx D's own check can see this.
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "TotalAmount" = "TotalAmount" + 1000, "PayableAmount" = "PayableAmount" + 1000 WHERE "Id" = '{attempt.AttemptId}' """);
        await ExecuteAsync("""UPDATE "PaymentTransactions" SET "Amount" = "Amount" + 1000 WHERE "ProviderTransactionId" = 'txn_1' """);
        await ExecuteAsync("""UPDATE "PaymentChargeEvidence" SET "ReportedAmount" = "ReportedAmount" + 1000 WHERE "ProviderTransactionId" = 'txn_1' """);

        var result = await SettleQuietlyAsync("txn_1", Observed);

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRequired, PaymentSettlementReview.SnapshotMismatch), (result.Status, result.Review));
    }

    [Theory]
    [InlineData("missing", PaymentSettlementReview.GatewayTimeMissing)]
    [InlineData("before_attempt", PaymentSettlementReview.GatewayTimeOutOfRange)]
    [InlineData("after_first_observed", PaymentSettlementReview.GatewayTimeOutOfRange)]
    [InlineData("after_clock", PaymentSettlementReview.GatewayTimeOutOfRange)]
    public async Task A_missing_or_out_of_order_provider_paid_moment_keeps_the_Charge_pending_and_server_time_never_takes_its_place(string kind, PaymentSettlementReview expected)
    {
        await ReadyAsync(
            noPaidAt: kind == "missing",
            paidAt: kind switch { "before_attempt" => Base.AddSeconds(-1), "after_first_observed" => Observed.AddSeconds(1), _ => Base.AddMinutes(4) });

        var result = await SettleQuietlyAsync("txn_1", kind == "after_clock" ? Base.AddMinutes(3) : Observed.AddMinutes(1));

        Assert.Equal((PaymentChargeSettlementStatus.ReviewRequired, expected), (result.Status, result.Review));
        Assert.Equal("Pending|-|-", await ChargeAsync("txn_1"));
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
