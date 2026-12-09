using Microsoft.EntityFrameworkCore;
using Npgsql;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16D: the same disposable-database harness for "AddPaymentChargeEvidence" (migration 43). Up adds exactly one table, with its unique <c>(Provider, ProviderTransactionId)</c> index and its checks, and touches no existing row. Down is refused while the table holds a row
/// (what the provider reported and when it was first observed would be erased: nothing is changed), cannot pass an open writer (the lock is taken before the count) and, with the table empty, drops it and leaves the earlier migrations and their data.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string EvidenceMigration = "20261208202348_AddPaymentChargeEvidence";
    private const string UnrecordableMigration = "20261208214635_AllowUnrecordablePaymentChargeEvidenceFields";

    private static string EvidenceRow(string transactionId, string currency = "VND", string review = "0", string firstObserved = "'2026-12-09T03:00:00Z'", string conflict = "NULL") =>
        $"""
        INSERT INTO "PaymentChargeEvidence" ("Id", "Provider", "ProviderTransactionId", "ProviderReference", "ReportedAmount", "ReportedCurrency", "ReportedMerchant", "ReviewReasons", "FirstObservedAtUtc", "ConflictObservedAtUtc")
        VALUES (gen_random_uuid(), 'fake-test', '{transactionId}', 'ref-1', 1000000, '{currency}', 'merchant-synthetic', {review}, {firstObserved}, {conflict})
        """;

    [Fact]
    public async Task Evidence_Up_adds_one_table_with_its_unique_index_and_checks_and_keeps_every_existing_row()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(SweepIndexMigration);
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("old-1")), ("ProviderReference", Txt("ref-1")))));
        var rows = await EventRowsAsync();
        var before = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(EvidenceMigration);

        var after = await CatalogItemsAsync();
        Assert.Empty(before.Except(after));
        var added = after.Except(before).ToArray();
        Assert.All(added, item => Assert.Contains("PaymentChargeEvidence", item));
        Assert.Equal(10, added.Count(item => item.StartsWith("col|PaymentChargeEvidence|", StringComparison.Ordinal)));
        foreach (var check in new[] { "CK_PaymentChargeEvidence_Ids", "CK_PaymentChargeEvidence_Text", "CK_PaymentChargeEvidence_Review", "CK_PaymentChargeEvidence_Times" })
        {
            Assert.Contains(added, item => item.Contains("|" + check + "|", StringComparison.Ordinal));
        }

        Assert.Contains(added, item => item.StartsWith("idx|CREATE UNIQUE INDEX \"IX_PaymentChargeEvidence_Provider_ProviderTransactionId\" ON public.\"PaymentChargeEvidence\" USING btree (\"Provider\", \"ProviderTransactionId\")", StringComparison.Ordinal));
        Assert.Equal(rows, await EventRowsAsync());
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentChargeEvidence" """));

        Assert.Null(await RawAsync(_connectionString, EvidenceRow("txn-1", currency: "USD", review: "1")));
        Assert.Equal(("23505", "IX_PaymentChargeEvidence_Provider_ProviderTransactionId"), await RawAsync(_connectionString, EvidenceRow("txn-1")));
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Review"), await RawAsync(_connectionString, EvidenceRow("txn-2", review: "16")));
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Review"), await RawAsync(_connectionString, EvidenceRow("txn-3", review: "-1")));
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Text"), await RawAsync(_connectionString, EvidenceRow("txn-4", currency: "")));
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Times"), await RawAsync(_connectionString, EvidenceRow("txn-5", conflict: "'2026-12-09T02:59:59Z'")));
        Assert.Null(await RawAsync(_connectionString, EvidenceRow("txn-6", conflict: "'2026-12-09T03:00:00Z'")));
    }

    [Fact]
    public async Task Evidence_Down_is_refused_while_a_row_exists_cannot_pass_an_open_writer_and_with_the_table_empty_drops_it_and_keeps_the_earlier_migrations()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(EvidenceMigration);
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("old-1")), ("ProviderReference", Txt("ref-1")))));
        Assert.Null(await RawAsync(_connectionString, EvidenceRow("txn-1")));
        var withEvidence = (Catalog: await CatalogAsync(), Rows: await EventRowsAsync(), Evidence: await ScalarAsync<string>("""SELECT coalesce(string_agg(to_jsonb(e)::text, '|' ORDER BY "Id"), '') FROM "PaymentChargeEvidence" e"""));

        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(SweepIndexMigration));

        Assert.Contains("Cannot downgrade AddPaymentChargeEvidence", refused.MessageText);
        Assert.Equal(withEvidence, (await CatalogAsync(), await EventRowsAsync(), await ScalarAsync<string>("""SELECT coalesce(string_agg(to_jsonb(e)::text, '|' ORDER BY "Id"), '') FROM "PaymentChargeEvidence" e""")));
        Assert.Contains(EvidenceMigration, await context.Database.GetAppliedMigrationsAsync());

        // The test's own row goes; a writer that has not committed makes Down fail at once, whatever the data says.
        Assert.Null(await RawAsync(_connectionString, """DELETE FROM "PaymentChargeEvidence" """));
        await using (var writer = new NpgsqlConnection(_connectionString))
        {
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(EvidenceRow("racing"), writer, transaction)) await command.ExecuteNonQueryAsync();
            var schema = await CatalogAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(SweepIndexMigration));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(schema, await CatalogAsync());
            await transaction.RollbackAsync();
        }

        var oldRows = await EventRowsAsync();
        await Migrator(context).MigrateAsync(SweepIndexMigration);
        Assert.DoesNotContain(EvidenceMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Contains(SweepIndexMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_name = 'PaymentChargeEvidence'"""));
        Assert.Equal(oldRows, await EventRowsAsync());

        await Migrator(context).MigrateAsync(EvidenceMigration); // and the chain goes forward again
        Assert.Equal(oldRows, await EventRowsAsync());
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentChargeEvidence" """));
    }

    private static string EvidenceRowSql(string transactionId, string currencySql, string merchantSql, string review) =>
        $"""
        INSERT INTO "PaymentChargeEvidence" ("Id", "Provider", "ProviderTransactionId", "ProviderReference", "ReportedAmount", "ReportedCurrency", "ReportedMerchant", "ReviewReasons", "FirstObservedAtUtc", "ConflictObservedAtUtc")
        VALUES (gen_random_uuid(), 'fake-test', '{transactionId}', 'ref-1', 1000000, {currencySql}, {merchantSql}, {review}, '2026-12-09T03:00:00Z', NULL)
        """;

    private Task<string> EvidenceRowsAsync() =>
        ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(e)::text, '|' ORDER BY "ProviderTransactionId")), '') FROM "PaymentChargeEvidence" e""");

    [Fact]
    public async Task Unrecordable_Up_keeps_every_old_row_including_padded_and_white_space_only_values_and_allows_NULL_only_together_with_its_flag()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(EvidenceMigration);
        Assert.Null(await RawAsync(_connectionString, EvidenceRow("old-1")));
        Assert.Null(await RawAsync(_connectionString, EvidenceRow("old-padded", currency: " VND", review: "1")));
        Assert.Null(await RawAsync(_connectionString, EvidenceRow("old-spaces", currency: "   ", review: "1")));
        Assert.Null(await RawAsync(_connectionString, EvidenceRow("old-all-flags", review: "15", conflict: "'2026-12-09T03:00:00Z'")));
        var rows = await EvidenceRowsAsync();

        await Migrator(context).MigrateAsync(UnrecordableMigration);

        Assert.Equal(rows, await EvidenceRowsAsync());
        Assert.Equal("YES,YES", await ScalarAsync<string>("""SELECT string_agg(is_nullable, ',' ORDER BY column_name) FROM information_schema.columns WHERE table_name = 'PaymentChargeEvidence' AND column_name IN ('ReportedCurrency', 'ReportedMerchant')"""));
        Assert.Equal(5L, await ScalarAsync<long>("""SELECT count(*) FROM pg_constraint WHERE conrelid = '"PaymentChargeEvidence"'::regclass AND contype = 'c'"""));
        Assert.Contains("<= 63", await ScalarAsync<string>("""SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'CK_PaymentChargeEvidence_Review'"""));

        Assert.Null(await RawAsync(_connectionString, EvidenceRowSql("new-cur", "NULL", "'m'", "16")));
        Assert.Null(await RawAsync(_connectionString, EvidenceRowSql("new-mer", "'VND'", "NULL", "32")));
        Assert.Null(await RawAsync(_connectionString, EvidenceRowSql("new-both", "NULL", "NULL", "48")));
        Assert.Null(await RawAsync(_connectionString, EvidenceRowSql("new-flags", "NULL", "NULL", "56"))); // other flags combine with the Unrecordable ones
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Unrecordable"), await RawAsync(_connectionString, EvidenceRowSql("bad-null-no-flag", "NULL", "'m'", "0")));
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Unrecordable"), await RawAsync(_connectionString, EvidenceRowSql("bad-flag-with-value", "'VND'", "'m'", "16")));
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Unrecordable"), await RawAsync(_connectionString, EvidenceRowSql("bad-merchant-null-wrong-flag", "'VND'", "NULL", "16")));
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Review"), await RawAsync(_connectionString, EvidenceRowSql("bad-review-64", "'VND'", "'m'", "64")));
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Text"), await RawAsync(_connectionString, EvidenceRowSql("bad-empty-currency", "''", "'m'", "0")));
        Assert.Equal(("23514", "CK_PaymentChargeEvidence_Text"), await RawAsync(_connectionString, EvidenceRowSql("bad-empty-merchant", "'VND'", "''", "0")));
        Assert.Equal("22001", (await RawAsync(_connectionString, EvidenceRowSql("bad-long-currency", $"'{new string('c', 17)}'", "'m'", "0")))!.Value.SqlState);
        Assert.Equal("22001", (await RawAsync(_connectionString, EvidenceRowSql("bad-long-merchant", "'VND'", $"'{new string('m', 129)}'", "0")))!.Value.SqlState);
    }

    [Fact]
    public async Task Unrecordable_Down_is_refused_while_a_row_with_a_dropped_value_exists_cannot_pass_an_open_writer_and_otherwise_restores_the_earlier_schema_exactly()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(EvidenceMigration);
        var earlierSchema = await CatalogAsync();
        Assert.Null(await RawAsync(_connectionString, EvidenceRow("old-1")));
        await Migrator(context).MigrateAsync(UnrecordableMigration);
        Assert.Null(await RawAsync(_connectionString, EvidenceRowSql("dropped", "NULL", "'m'", "16")));
        var withDropped = (Catalog: await CatalogAsync(), Rows: await EvidenceRowsAsync());

        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(EvidenceMigration));

        Assert.Contains("Cannot downgrade AllowUnrecordablePaymentChargeEvidenceFields", refused.MessageText);
        Assert.Equal(withDropped, (await CatalogAsync(), await EvidenceRowsAsync())); // schema and data untouched: nothing was invented for the NULL
        Assert.Contains(UnrecordableMigration, await context.Database.GetAppliedMigrationsAsync());

        Assert.Null(await RawAsync(_connectionString, """DELETE FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'dropped' """)); // the test's own row goes
        await using (var writer = new NpgsqlConnection(_connectionString))
        {
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(EvidenceRowSql("racing", "'VND'", "'m'", "0"), writer, transaction)) await command.ExecuteNonQueryAsync();
            var schema = await CatalogAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(EvidenceMigration));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(schema, await CatalogAsync());
            await transaction.RollbackAsync();
        }

        var kept = await EvidenceRowsAsync();
        await Migrator(context).MigrateAsync(EvidenceMigration);

        Assert.DoesNotContain(UnrecordableMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(earlierSchema, await CatalogAsync()); // the schema after Down is the schema before Up
        Assert.Equal(kept, await EvidenceRowsAsync());
        Assert.Equal("NO,NO", await ScalarAsync<string>("""SELECT string_agg(is_nullable, ',' ORDER BY column_name) FROM information_schema.columns WHERE table_name = 'PaymentChargeEvidence' AND column_name IN ('ReportedCurrency', 'ReportedMerchant')"""));

        await Migrator(context).MigrateAsync(UnrecordableMigration); // and the chain goes forward again
        Assert.Equal(kept, await EvidenceRowsAsync());
    }
}
