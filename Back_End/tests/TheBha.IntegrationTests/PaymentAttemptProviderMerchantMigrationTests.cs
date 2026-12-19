using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8B ("AddPaymentAttemptProviderMerchant", migration 50): the same disposable-database harness. Up adds one nullable column and one CHECK to "PaymentAttempts", changes no existing row, backfills nothing and leaves every index (the unique keys included) as it was; the CHECK
/// accepts a merchant and null and refuses a blank one; Down removes exactly what Up added (and with it every merchant stored since), leaves every older row as it was, and Up can run again. Synthetic rows only.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string MerchantMigration = "20261219013029_AddPaymentAttemptProviderMerchant";
    private const string MerchantCheck = "CK_PaymentAttempts_ProviderMerchant";

    private Task<string> AttemptColumnsWithoutMerchantAsync() =>
        ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg((to_jsonb(t) - 'ProviderMerchant')::text, '|' ORDER BY "Id")), '') FROM "PaymentAttempts" t""");

    private Task<string> MerchantColumnAsync() =>
        ScalarAsync<string>(
            """
            SELECT coalesce(string_agg(column_name || ':' || data_type || ':' || coalesce(character_maximum_length::text, '') || ':' || is_nullable || ':' || coalesce(column_default, ''), ',' ORDER BY column_name), 'none')
            FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'PaymentAttempts' AND column_name = 'ProviderMerchant'
            """);

    private Task<string> AttemptIndexesAsync() =>
        ScalarAsync<string>("""SELECT string_agg(indexdef, ' | ' ORDER BY indexname) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'PaymentAttempts'""");

    private Task<long> MerchantCheckCountAsync() =>
        ScalarAsync<long>($"""SELECT count(*) FROM pg_constraint WHERE conrelid = '"PaymentAttempts"'::regclass AND conname = '{MerchantCheck}'""");

    [Fact]
    public async Task ProviderMerchant_Up_adds_one_nullable_column_and_one_check_changes_no_row_and_no_index_and_Down_removes_exactly_that_and_Up_runs_again()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(StoredLinkMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {StoredLinkMigration}");
        await SeedAttemptsAsync(500);
        var older = await AttemptColumnsWithoutMerchantAsync();
        var indexes = await AttemptIndexesAsync();
        var catalogBefore = await CatalogItemsAsync();
        Assert.Equal("none", await MerchantColumnAsync());
        Assert.Equal(0, await MerchantCheckCountAsync());
        Assert.Contains("(\"Provider\", \"ProviderReference\")", indexes, StringComparison.Ordinal);

        await Migrator(context).MigrateAsync(MerchantMigration);

        Assert.Equal("ProviderMerchant:character varying:128:YES:", await MerchantColumnAsync()); // nullable, no default
        Assert.Equal(1, await MerchantCheckCountAsync());
        Assert.Equal(500, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL""")); // nothing backfilled
        Assert.Equal(older, await AttemptColumnsWithoutMerchantAsync());
        Assert.Equal(indexes, await AttemptIndexesAsync()); // the unique keys, the Provider one included, are untouched
        Assert.Equal(MerchantMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.False(context.Database.HasPendingModelChanges()); // the migration and the model agree

        // The check: a merchant is accepted; a blank one is refused (23514) and nothing changes; the column holds 128.
        var one = "WHERE \"Id\" = (SELECT \"Id\" FROM \"PaymentAttempts\" ORDER BY \"Id\" LIMIT 1)";
        await ExecuteOnAsync(_connectionString, $"UPDATE \"PaymentAttempts\" SET \"ProviderMerchant\" = 'TESTMRC1' {one}");
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentAttempts" WHERE "ProviderMerchant" = 'TESTMRC1'"""));
        foreach (var blank in new[] { "''", "'   '" })
        {
            var refused = await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteOnAsync(_connectionString, $"UPDATE \"PaymentAttempts\" SET \"ProviderMerchant\" = {blank} {one}"));
            Assert.Equal("23514", refused.SqlState);
        }

        var tooLong = await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteOnAsync(_connectionString, $"UPDATE \"PaymentAttempts\" SET \"ProviderMerchant\" = '{new string('a', 129)}' {one}"));
        Assert.Equal("22001", tooLong.SqlState);
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NOT NULL"""));
        var catalogUp = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(StoredLinkMigration); // Down: the merchant of the one row goes with the column

        Assert.Equal("none", await MerchantColumnAsync());
        Assert.Equal(0, await MerchantCheckCountAsync());
        Assert.Equal(catalogBefore, await CatalogItemsAsync()); // the schema is exactly as before
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{MerchantMigration}'"""));
        Assert.Equal(older, await AttemptColumnsWithoutMerchantAsync()); // every older row, as it was

        await Migrator(context).MigrateAsync(MerchantMigration); // and Up again

        Assert.Equal(catalogUp, await CatalogItemsAsync());
        Assert.Equal(500, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL"""));
        Assert.Equal(older, await AttemptColumnsWithoutMerchantAsync());
    }
}
