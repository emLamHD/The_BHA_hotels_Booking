using Microsoft.EntityFrameworkCore;
using Npgsql;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16J: the same disposable-database harness for "AddPaymentSettlementWaitReason" (migration 47). Up adds exactly one nullable column and two CHECKs to PaymentTransactions and widens the review-reason set,
/// keeps every existing row as it was (no backfill) and agrees with the model. The CHECKs let a wait reason exist only on a Charge that is Pending, or held for WaitExpired (which cannot exist without one). Down refuses, changing
/// nothing, while any row carries a wait reason or a review reason the earlier schema cannot express, cannot pass an open writer (the lock is taken before the count) and, with none, restores the earlier schema.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private static readonly string[] NewReviewReasons = ["StopSell", "CheckInPassed", "InconsistentHold", "SnapshotMismatch", "PaidAtOutOfRange"];

    private static string ReviewedCharge(string reason, params (string, string)[] more) =>
        ChargeRow([("Disposition", "'UnderReview'"), ("ReviewReason", Txt(reason)), ("VerifiedAtUtc", At), .. more]);

    private Task<string> PaymentCoreRowsAsync() =>
        ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg((to_jsonb(t) - 'WaitReason')::text, '|' ORDER BY "Id")), '') FROM "PaymentTransactions" t""");

    [Fact]
    public async Task WaitReason_Up_adds_one_nullable_column_and_two_checks_widens_the_reason_set_and_keeps_every_row_without_a_backfill()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(OnlineReviewMigration);
        Assert.Null(await RawAsync(_connectionString, ChargeRow()));
        Assert.Null(await RawAsync(_connectionString, ReviewedCharge("NoStockLate")));
        var before = await CatalogItemsAsync();
        var rows = await PaymentCoreRowsAsync();

        await Migrator(context).MigrateAsync(WaitReasonMigration);

        var after = await CatalogItemsAsync();
        var removed = before.Except(after).ToArray();
        var added = after.Except(before).ToArray();
        Assert.Single(removed); // only the old review-reason set was replaced
        Assert.Contains("CK_PaymentTransactions_ReviewReasonSet", removed[0]);
        Assert.Contains("col|PaymentTransactions|WaitReason|character varying|YES", added);
        Assert.Equal(4, added.Length); // the column, the widened set and the two new checks
        Assert.Contains(added, item => item.Contains("|CK_PaymentTransactions_Wait|", StringComparison.Ordinal));
        Assert.Contains(added, item => item.Contains("|CK_PaymentTransactions_WaitReasonSet|", StringComparison.Ordinal));
        Assert.Equal(rows, await PaymentCoreRowsAsync());
        Assert.Equal(2L, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentTransactions" WHERE "WaitReason" IS NULL"""));
        Assert.Equal("none", await ScalarAsync<string>("""SELECT coalesce(column_default, 'none') FROM information_schema.columns WHERE table_name = 'PaymentTransactions' AND column_name = 'WaitReason'"""));
        Assert.False(context.Database.HasPendingModelChanges()); // the migration and the model agree
    }

    [Fact]
    public async Task WaitReason_checks_let_only_a_pending_charge_or_a_wait_that_expired_carry_one_and_accept_the_new_reasons()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(WaitReasonMigration);

        foreach (var reason in NewReviewReasons) Assert.Null(await RawAsync(_connectionString, ReviewedCharge(reason)));
        Assert.Equal(("23514", "CK_PaymentTransactions_ReviewReasonSet"), await RawAsync(_connectionString, ReviewedCharge("Odd")));
        Assert.Equal(("23514", "CK_PaymentTransactions_ReviewReasonSet"), await RawAsync(_connectionString, ReviewedCharge("PaidAtMissing")));

        foreach (var wait in new[] { "GatewayTimeMissing", "HoldValidStockShort", "PropertyInactive", "RoomTypeInactive" })
        {
            Assert.Null(await RawAsync(_connectionString, ChargeRow(("WaitReason", Txt(wait))))); // Pending
            Assert.Null(await RawAsync(_connectionString, ReviewedCharge("WaitExpired", ("WaitReason", Txt(wait))))); // the wait that expired keeps its cause
        }

        Assert.Equal(("23514", "CK_PaymentTransactions_WaitReasonSet"), await RawAsync(_connectionString, ChargeRow(("WaitReason", "'Odd'"))));
        Assert.Equal(("23514", "CK_PaymentTransactions_WaitReasonSet"), await RawAsync(_connectionString, ChargeRow(("WaitReason", "''"))));
        Assert.Equal(("23514", "CK_PaymentTransactions_Wait"), await RawAsync(_connectionString, ReviewedCharge("WaitExpired"))); // WaitExpired never without its cause
        Assert.Equal(("23514", "CK_PaymentTransactions_Wait"), await RawAsync(_connectionString, ReviewedCharge("NoStockLate", ("WaitReason", "'PropertyInactive'")))); // any other review forgets the wait
        Assert.Equal(("23514", "CK_PaymentTransactions_Wait"), await RawAsync(_connectionString, ChargeRow(("Disposition", "'Failed'"), ("WaitReason", "'PropertyInactive'"))));
        Assert.Equal(("23514", "CK_PaymentTransactions_Wait"), await RawAsync(_connectionString, ChargeRow(("Disposition", "'Applicable'"), ("VerifiedAtUtc", At), ("WaitReason", "'PropertyInactive'"))));

        var charge = Guid.NewGuid();
        Assert.Null(await RawAsync(_connectionString, ChargeRow(("Id", Txt(charge.ToString())))));
        Assert.Equal(("23514", "CK_PaymentTransactions_Wait"), await RawAsync(_connectionString, RefundRow(charge, "Charge", ("WaitReason", "'PropertyInactive'")))); // a refund never waits
        Assert.Null(await RawAsync(_connectionString, RefundRow(charge)));
    }

    [Fact]
    public async Task WaitReason_Down_is_refused_while_a_wait_or_a_new_reason_is_stored_cannot_pass_an_open_writer_and_otherwise_restores_the_earlier_schema()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(OnlineReviewMigration);
        Assert.Null(await RawAsync(_connectionString, ReviewedCharge("NoStockLate")));
        var earlierSchema = await CatalogAsync();
        await Migrator(context).MigrateAsync(WaitReasonMigration);

        // A wait reason alone, then each new review reason alone, refuses Down and changes nothing.
        var cases = new List<(string Sql, string Cleanup)>
        {
            (ChargeRow(("Id", "'00000000-0000-0000-0000-0000000000a1'"), ("WaitReason", "'PropertyInactive'")), """DELETE FROM "PaymentTransactions" WHERE "Id" = '00000000-0000-0000-0000-0000000000a1'""")
        };
        cases.AddRange(NewReviewReasons.Append("WaitExpired").Select((reason, index) =>
        {
            var id = $"00000000-0000-0000-0000-0000000001{index:00}";
            var sql = reason == "WaitExpired" ? ReviewedCharge(reason, ("Id", Txt(id)), ("WaitReason", "'GatewayTimeMissing'")) : ReviewedCharge(reason, ("Id", Txt(id)));
            return (sql, $"""DELETE FROM "PaymentTransactions" WHERE "Id" = '{id}'""");
        }));

        foreach (var (sql, cleanup) in cases)
        {
            Assert.Null(await RawAsync(_connectionString, sql));
            var withRow = (Catalog: await CatalogAsync(), Rows: await PaymentCoreRowsAsync());

            var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(OnlineReviewMigration));

            Assert.Contains("Cannot downgrade AddPaymentSettlementWaitReason", refused.MessageText);
            Assert.Equal(withRow, (await CatalogAsync(), await PaymentCoreRowsAsync())); // schema and data untouched
            Assert.Contains(WaitReasonMigration, await context.Database.GetAppliedMigrationsAsync());
            Assert.Null(await RawAsync(_connectionString, cleanup));
        }

        await using (var writer = new NpgsqlConnection(_connectionString))
        {
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand("""UPDATE "PaymentTransactions" SET "Amount" = "Amount" """, writer, transaction)) await command.ExecuteNonQueryAsync();
            var schema = await CatalogAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(OnlineReviewMigration));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(schema, await CatalogAsync());
            await transaction.RollbackAsync();
        }

        var kept = await PaymentCoreRowsAsync();
        await Migrator(context).MigrateAsync(OnlineReviewMigration);

        Assert.DoesNotContain(WaitReasonMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(earlierSchema, await CatalogAsync()); // the schema after Down is the schema before Up
        Assert.Equal(kept, await PaymentCoreRowsAsync());

        await Migrator(context).MigrateAsync(WaitReasonMigration); // and the chain goes forward again, with no wait stored
        Assert.Equal(kept, await PaymentCoreRowsAsync());
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentTransactions" WHERE "WaitReason" IS NOT NULL"""));
    }
}
