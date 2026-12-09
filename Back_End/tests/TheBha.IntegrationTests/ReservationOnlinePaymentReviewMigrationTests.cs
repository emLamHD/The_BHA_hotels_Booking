using Microsoft.EntityFrameworkCore;
using Npgsql;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16I: the same disposable-database harness for "AddReservationOnlinePaymentReview" (migration 46). Up adds exactly one nullable column and one CHECK to Reservations, invents no mark for any existing row (cancelled
/// ones included: ended orders are not backfilled) and agrees with the model. The CHECK lets the mark exist only on a Cancelled row, equal to its CancelledAtUtc. Down refuses, changing nothing, while any reservation carries the mark,
/// cannot pass an open writer (the lock is taken before the count) and, with none marked, removes both and leaves the schema as it was.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private static string CancelRow(Guid id) =>
        $"""
        UPDATE "ReservationUnits" SET "CommitmentStatus" = 'Cancelled' WHERE "ReservationId" = '{id}';
        UPDATE "Reservations" SET "Status" = 'Cancelled', "CancelledAtUtc" = "ConfirmedAtUtc" + interval '1 minute', "CancellationReason" = 'changed plans' WHERE "Id" = '{id}'
        """;

    private static string MarkRow(Guid id, string valueSql) => $"""UPDATE "Reservations" SET "OnlinePaymentReviewRequiredAtUtc" = {valueSql} WHERE "Id" = '{id}'""";

    private Task<string> ReservationCoreRowsAsync() =>
        ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg((to_jsonb(t) - 'OnlinePaymentReviewRequiredAtUtc')::text, '|' ORDER BY "Id")), '') FROM "Reservations" t""");

    [Fact]
    public async Task OnlineReview_Up_adds_one_nullable_column_and_one_check_keeps_every_row_and_backfills_nothing()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PaidAtMigration);
        var seed = await SeedAsync(CreateContext);
        Assert.Null(await RawAsync(_connectionString, CancelRow(seed.DirectId))); // an order that ended before this migration
        var before = await CatalogItemsAsync();
        var rows = await ReservationCoreRowsAsync();
        var count = await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" """);
        Assert.True(count >= 4);

        await Migrator(context).MigrateAsync(OnlineReviewMigration);

        var after = await CatalogItemsAsync();
        Assert.Empty(before.Except(after)); // nothing was removed or changed
        var added = after.Except(before).ToArray();
        Assert.Equal(2, added.Length); // exactly one column and one constraint
        Assert.Contains("col|Reservations|OnlinePaymentReviewRequiredAtUtc|timestamp with time zone|YES", added);
        Assert.Contains(added, item => item.Contains("|CK_Reservations_OnlinePaymentReview|", StringComparison.Ordinal));
        Assert.Equal(rows, await ReservationCoreRowsAsync());
        Assert.Equal(count, await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" WHERE "OnlinePaymentReviewRequiredAtUtc" IS NULL""")); // no backfill, the ended order included
        Assert.Equal("none", await ScalarAsync<string>("""SELECT coalesce(column_default, 'none') FROM information_schema.columns WHERE table_name = 'Reservations' AND column_name = 'OnlinePaymentReviewRequiredAtUtc'"""));
        Assert.False(context.Database.HasPendingModelChanges()); // the migration and the model agree

        // The database enforces the rule: never on a Confirmed row, never different from CancelledAtUtc; exactly CancelledAtUtc on a Cancelled one.
        Assert.Equal((Refused, "CK_Reservations_OnlinePaymentReview"), await RawAsync(_connectionString, MarkRow(seed.HoldSourcedId, "now()")));
        Assert.Equal((Refused, "CK_Reservations_OnlinePaymentReview"), await RawAsync(_connectionString, MarkRow(seed.DirectId, "\"CancelledAtUtc\" + interval '1 second'")));
        Assert.Null(await RawAsync(_connectionString, MarkRow(seed.DirectId, "\"CancelledAtUtc\"")));
        Assert.Equal(1L, await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" WHERE "OnlinePaymentReviewRequiredAtUtc" = "CancelledAtUtc" """));
    }

    [Fact]
    public async Task OnlineReview_Down_is_refused_while_a_mark_is_stored_cannot_pass_an_open_writer_and_otherwise_drops_both_and_restores_the_schema()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PaidAtMigration);
        var seed = await SeedAsync(CreateContext);
        var earlierSchema = await CatalogAsync();
        await Migrator(context).MigrateAsync(OnlineReviewMigration);
        Assert.Null(await RawAsync(_connectionString, CancelRow(seed.DirectId)));
        Assert.Null(await RawAsync(_connectionString, MarkRow(seed.DirectId, "\"CancelledAtUtc\"")));
        var withMark = (Catalog: await CatalogAsync(), Rows: await ReservationCoreRowsAsync());

        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PaidAtMigration));

        Assert.Contains("Cannot downgrade AddReservationOnlinePaymentReview", refused.MessageText);
        Assert.Equal(withMark, (await CatalogAsync(), await ReservationCoreRowsAsync())); // schema and data untouched: the stored mark is not lost
        Assert.Contains(OnlineReviewMigration, await context.Database.GetAppliedMigrationsAsync());

        Assert.Null(await RawAsync(_connectionString, MarkRow(seed.DirectId, "NULL"))); // the test clears its own mark
        await using (var writer = new NpgsqlConnection(_connectionString))
        {
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand($"""UPDATE "Reservations" SET "Phone" = "Phone" WHERE "Id" = '{seed.HoldSourcedId}'""", writer, transaction)) await command.ExecuteNonQueryAsync();
            var schema = await CatalogAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PaidAtMigration));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(schema, await CatalogAsync());
            await transaction.RollbackAsync();
        }

        var kept = await ReservationCoreRowsAsync();
        await Migrator(context).MigrateAsync(PaidAtMigration);

        Assert.DoesNotContain(OnlineReviewMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(earlierSchema, await CatalogAsync()); // the schema after Down is the schema before Up: the column and its CHECK are gone
        Assert.Equal(kept, await ReservationCoreRowsAsync());

        await Migrator(context).MigrateAsync(OnlineReviewMigration); // and the chain goes forward again, still with no mark
        Assert.Equal(kept, await ReservationCoreRowsAsync());
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" WHERE "OnlinePaymentReviewRequiredAtUtc" IS NOT NULL"""));
    }
}
