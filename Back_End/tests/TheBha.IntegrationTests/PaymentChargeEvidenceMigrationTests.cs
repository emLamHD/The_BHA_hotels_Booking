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
}
