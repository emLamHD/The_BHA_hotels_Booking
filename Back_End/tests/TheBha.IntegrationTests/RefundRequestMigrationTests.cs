using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TheBha.IntegrationTests;

/// <summary>
/// PR17 P1 ("AddRefundRequestApproval", migration 53), on the same disposable-database harness. Up adds three empty tables (no grant, request or approval is created for anything that exists) and changes no existing table or row;
/// Down removes exactly that, refuses while any of the three holds a row, and Up runs again. Synthetic rows only.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string RefundRequestMigration = "20261226063119_AddRefundRequestApproval";

    private Task<string> PaymentRowsAsync() =>
        ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")), '') FROM "PaymentTransactions" t""");

    private Task<long> RefundTablesAsync() =>
        ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('StaffRefundGrants', 'RefundRequests', 'RefundApprovals')""");

    private Task<long> RefundFunctionsAsync() => ScalarAsync<long>("""SELECT count(*) FROM pg_proc WHERE proname LIKE 'thebha_refund%'""");

    [Fact]
    public async Task Refunds_Up_adds_three_empty_tables_keeps_old_charge_and_refund_rows_and_Down_and_Up_again_restore_the_same_schema()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(EventSourceMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {EventSourceMigration}");
        var charge = Guid.NewGuid();
        var refund = Guid.NewGuid();
        await ExecuteOnAsync(_connectionString,
            $"""
            INSERT INTO "PaymentTransactions" ("Id", "Provider", "ProviderReference", "Kind", "Amount", "CurrencyCode", "ProviderTransactionId", "Disposition", "ReviewReason", "VerifiedAtUtc", "RefundReservedTotal", "RefundedTotal", "CreatedAtUtc", "UpdatedAtUtc", "Version")
            VALUES ('{charge}', 'vnpay', 'bha_legacy', 'Charge', 100000, 'VND', 'txn_legacy', 'UnderReview', 'UnknownReference', now(), 40000, 0, now(), now(), 1);
            INSERT INTO "PaymentTransactions" ("Id", "Provider", "ProviderReference", "Kind", "Amount", "CurrencyCode", "OriginalTransactionId", "OriginalKind", "RefundStatus", "RefundRequestKey", "RequestFingerprint", "CreatedAtUtc", "UpdatedAtUtc", "Version")
            VALUES ('{refund}', 'vnpay', 'bha_legacy', 'Refund', 40000, 'VND', '{charge}', 'Charge', 'Requested', '{Guid.NewGuid()}', '{new string('a', 64)}', now(), now(), 0);
            """);
        var rows = await PaymentRowsAsync();
        var catalogBefore = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(RefundRequestMigration);

        Assert.Equal((3L, 3L), (await RefundTablesAsync(), await RefundFunctionsAsync()));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT (SELECT count(*) FROM "StaffRefundGrants") + (SELECT count(*) FROM "RefundRequests") + (SELECT count(*) FROM "RefundApprovals")"""));
        Assert.Equal(rows, await PaymentRowsAsync());
        Assert.Equal(RefundRequestMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.False(context.Database.HasPendingModelChanges());
        var catalogUp = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(EventSourceMigration);

        Assert.Equal((0L, 0L), (await RefundTablesAsync(), await RefundFunctionsAsync()));
        Assert.Equal(catalogBefore, await CatalogItemsAsync());
        Assert.Equal(EventSourceMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.Equal(rows, await PaymentRowsAsync());

        await Migrator(context).MigrateAsync(RefundRequestMigration);

        Assert.Equal(catalogUp, await CatalogItemsAsync());
        Assert.Equal(rows, await PaymentRowsAsync());

        // One row in any one of the three is enough. The fixtures skip triggers and foreign keys (replication role) so each table can be filled alone.
        foreach (var (table, sql) in new[]
                 {
                     ("StaffRefundGrants", $"""INSERT INTO "StaffRefundGrants" ("Id", "StaffAccountId", "PropertyId", "Action", "GrantedAtUtc") VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', '{Guid.NewGuid()}', 'Approve', now())"""),
                     ("RefundRequests", $"""INSERT INTO "RefundRequests" ("RefundId", "RefundKind", "ChargeId", "ChargeKind", "PropertyId", "Amount", "CurrencyCode", "Reason", "RequesterStaffId", "ContentDigest", "CreatedAtUtc") VALUES ('{refund}', 'Refund', '{charge}', 'Charge', '{Guid.NewGuid()}', 40000, 'VND', 'r', '{Guid.NewGuid()}', '{new string('a', 64)}', now())"""),
                     ("RefundApprovals", $"""INSERT INTO "RefundApprovals" ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest", "ApproverStaffId", "GrantId", "GrantAction", "Basis", "ApprovedAtUtc") VALUES ('{refund}', '{Guid.NewGuid()}', '{Guid.NewGuid()}', '{new string('a', 64)}', '{Guid.NewGuid()}', '{Guid.NewGuid()}', 'Approve', 'b', now())""")
                 })
        {
            await ExecuteOnAsync(_connectionString, "SET session_replication_role = replica; " + sql);

            var refused = await Assert.ThrowsAnyAsync<PostgresException>(() => Migrator(context).MigrateAsync(EventSourceMigration));
            Assert.Contains("Cannot downgrade AddRefundRequestApproval", refused.MessageText, StringComparison.Ordinal);
            Assert.Equal(3, await RefundTablesAsync());
            await ExecuteOnAsync(_connectionString, $"TRUNCATE \"{table}\" CASCADE");
        }

        await Migrator(context).MigrateAsync(EventSourceMigration); // and empty again, it goes
        Assert.Equal(0, await RefundTablesAsync());
    }
}
