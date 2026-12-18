using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A4 ("AddPaymentAttemptStoredCheckoutLink", migration 49): the same disposable-database harness. Up adds exactly two nullable columns and one CHECK to "PaymentAttempts", changes no existing row and backfills nothing; the CHECK accepts a whole pair with a session
/// reference and refuses half a pair, a bad date and a pair without a reference; Down removes exactly what Up added (and with it any link stored since), leaves every older row as it was, and Up can run again. Synthetic rows only.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string StoredLinkMigration = "20261218050405_AddPaymentAttemptStoredCheckoutLink";
    private const string StoredLinkCheck = "CK_PaymentAttempts_StoredLink";

    /// <summary>The rows of PaymentAttempts without the two columns this migration adds: what must stay the same across Up and Down.</summary>
    private Task<string> OlderAttemptColumnsAsync() =>
        ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg((to_jsonb(t) - 'CheckoutUrl' - 'CheckoutTransactionDate')::text, '|' ORDER BY "Id")), '') FROM "PaymentAttempts" t""");

    private Task<string> StoredLinkColumnsAsync() =>
        ScalarAsync<string>(
            """
            SELECT coalesce(string_agg(column_name || ':' || data_type || ':' || coalesce(character_maximum_length::text, '') || ':' || is_nullable || ':' || coalesce(column_default, ''), ',' ORDER BY column_name), 'none')
            FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'PaymentAttempts' AND column_name IN ('CheckoutUrl', 'CheckoutTransactionDate')
            """);

    private Task<long> StoredLinkCheckCountAsync() =>
        ScalarAsync<long>($"""SELECT count(*) FROM pg_constraint WHERE conrelid = '"PaymentAttempts"'::regclass AND conname = '{StoredLinkCheck}'""");

    private async Task<string> RefusedAsync(string sql)
    {
        var failure = await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteOnAsync(_connectionString, sql));
        return failure.SqlState!;
    }

    [Fact]
    public async Task StoredLink_Up_adds_two_nullable_columns_and_one_pair_check_changes_no_row_and_Down_removes_exactly_that_and_Up_runs_again()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(CandidateIndexMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {CandidateIndexMigration}");
        await SeedAttemptsAsync(500);
        var older = await OlderAttemptColumnsAsync();
        var catalogBefore = await CatalogItemsAsync();
        Assert.Equal("none", await StoredLinkColumnsAsync());
        Assert.Equal(0, await StoredLinkCheckCountAsync());

        await Migrator(context).MigrateAsync(StoredLinkMigration);

        Assert.Equal("CheckoutTransactionDate:character:14:YES:,CheckoutUrl:character varying:2048:YES:", await StoredLinkColumnsAsync()); // nullable, no default
        Assert.Equal(1, await StoredLinkCheckCountAsync());
        Assert.Equal(500, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentAttempts" WHERE "CheckoutUrl" IS NULL AND "CheckoutTransactionDate" IS NULL""")); // nothing backfilled
        Assert.Equal(older, await OlderAttemptColumnsAsync());
        Assert.Equal(StoredLinkMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.False(context.Database.HasPendingModelChanges()); // the migration and the model agree

        // The check: a whole pair on a row with a session is accepted; every other shape is refused (23514), and nothing changes.
        const string Pair = "\"CheckoutUrl\" = 'https://pay.example/pay?x=1', \"CheckoutTransactionDate\" = '20250102030405'";
        var withSession = "WHERE \"Status\" = 'AwaitingPayment' AND \"Id\" = (SELECT \"Id\" FROM \"PaymentAttempts\" WHERE \"Status\" = 'AwaitingPayment' ORDER BY \"Id\" LIMIT 1)";
        await ExecuteOnAsync(_connectionString, $"UPDATE \"PaymentAttempts\" SET {Pair} {withSession}");
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentAttempts" WHERE "CheckoutUrl" IS NOT NULL"""));
        foreach (var set in new[]
                 {
                     "\"CheckoutUrl\" = NULL", "\"CheckoutTransactionDate\" = NULL", "\"CheckoutTransactionDate\" = '2025010203040a'", "\"CheckoutTransactionDate\" = '20251302030405'",
                     "\"CheckoutTransactionDate\" = '20250102250405'", "\"CheckoutTransactionDate\" = '20250102030460'", "\"CheckoutUrl\" = '   '"
                 })
        {
            Assert.Equal("23514", await RefusedAsync($"UPDATE \"PaymentAttempts\" SET {set} {withSession}"));
        }

        Assert.Equal("23514", await RefusedAsync($"UPDATE \"PaymentAttempts\" SET {Pair} WHERE \"Status\" = 'Initiated' AND \"Id\" = (SELECT \"Id\" FROM \"PaymentAttempts\" WHERE \"Status\" = 'Initiated' ORDER BY \"Id\" LIMIT 1)")); // a pair without a session reference
        Assert.Equal("22001", await RefusedAsync($"UPDATE \"PaymentAttempts\" SET \"CheckoutUrl\" = '{new string('a', 2049)}', \"CheckoutTransactionDate\" = '20250102030405' {withSession}")); // string_data_right_truncation: the column holds 2048
        var catalogUp = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(CandidateIndexMigration); // Down: the stored link and date of the one row go with the columns

        Assert.Equal("none", await StoredLinkColumnsAsync());
        Assert.Equal(0, await StoredLinkCheckCountAsync());
        Assert.Equal(catalogBefore, await CatalogItemsAsync()); // the schema is exactly as before
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{StoredLinkMigration}'"""));
        Assert.Equal(older, await OlderAttemptColumnsAsync()); // every older row, as it was

        await Migrator(context).MigrateAsync(StoredLinkMigration); // and Up again

        Assert.Equal(catalogUp, await CatalogItemsAsync());
        Assert.Equal(500, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentAttempts" WHERE "CheckoutUrl" IS NULL AND "CheckoutTransactionDate" IS NULL"""));
        Assert.Equal(older, await OlderAttemptColumnsAsync());
    }
}
