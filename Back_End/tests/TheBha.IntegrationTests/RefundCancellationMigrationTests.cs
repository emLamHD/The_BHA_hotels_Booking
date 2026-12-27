using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TheBha.IntegrationTests;

/// <summary>
/// PR17 cancellation P1 ("AddRefundCancellation", migration 54), on the same disposable-database harness. Up adds one empty table and changes no existing table or row;
/// Down removes exactly that, refuses while the table holds a row, and Up runs again. Synthetic rows only.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string RefundCancellationMigration = "20261227003929_AddRefundCancellation";

    private Task<string> RefundEvidenceRowsAsync() => ScalarAsync<string>(
        """
        SELECT (SELECT coalesce(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id"), '') FROM "PaymentTransactions" t) || '#' ||
               (SELECT coalesce(string_agg(to_jsonb(g)::text, '|' ORDER BY "Id"), '') FROM "StaffRefundGrants" g) || '#' ||
               (SELECT coalesce(string_agg(to_jsonb(r)::text, '|' ORDER BY "RefundId"), '') FROM "RefundRequests" r) || '#' ||
               (SELECT coalesce(string_agg(to_jsonb(a)::text, '|' ORDER BY "RefundId"), '') FROM "RefundApprovals" a)
        """);

    private Task<long> CancellationTableAsync() =>
        ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'RefundCancellations'""");

    [Fact]
    public async Task Cancellations_Up_adds_one_empty_table_keeps_old_refund_evidence_and_Down_and_Up_again_restore_the_same_schema()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(RefundRequestMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {RefundRequestMigration}");
        var (charge, refund, staff, property, grant) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var digest = new string('a', 64);
        // An approved request as migration 53 left it. Triggers and foreign keys are skipped (replication role): only the rows matter here.
        await ExecuteOnAsync(_connectionString,
            $"""
            SET session_replication_role = replica;
            INSERT INTO "PaymentTransactions" ("Id", "Provider", "ProviderReference", "Kind", "Amount", "CurrencyCode", "ProviderTransactionId", "Disposition", "ReviewReason", "VerifiedAtUtc", "RefundReservedTotal", "RefundedTotal", "CreatedAtUtc", "UpdatedAtUtc", "Version")
            VALUES ('{charge}', 'vnpay', 'bha_legacy', 'Charge', 100000, 'VND', 'txn_legacy', 'UnderReview', 'UnknownReference', now(), 40000, 0, now(), now(), 1);
            INSERT INTO "PaymentTransactions" ("Id", "Provider", "ProviderReference", "Kind", "Amount", "CurrencyCode", "OriginalTransactionId", "OriginalKind", "RefundStatus", "RefundRequestKey", "RequestFingerprint", "CreatedAtUtc", "UpdatedAtUtc", "Version")
            VALUES ('{refund}', 'vnpay', 'bha_legacy', 'Refund', 40000, 'VND', '{charge}', 'Charge', 'Requested', '{Guid.NewGuid()}', '{digest}', now(), now(), 0);
            INSERT INTO "StaffRefundGrants" ("Id", "StaffAccountId", "PropertyId", "Action", "GrantedAtUtc") VALUES ('{grant}', '{staff}', '{property}', 'Approve', now());
            INSERT INTO "RefundRequests" ("RefundId", "RefundKind", "ChargeId", "ChargeKind", "PropertyId", "Amount", "CurrencyCode", "Reason", "RequesterStaffId", "ContentDigest", "CreatedAtUtc") VALUES ('{refund}', 'Refund', '{charge}', 'Charge', '{property}', 40000, 'VND', 'r', '{Guid.NewGuid()}', '{digest}', now());
            INSERT INTO "RefundApprovals" ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest", "ApproverStaffId", "GrantId", "GrantAction", "Basis", "ApprovedAtUtc") SELECT "RefundId", "PropertyId", "RequesterStaffId", "ContentDigest", '{staff}', '{grant}', 'Approve', 'b', now() FROM "RefundRequests";
            """);
        var rows = await RefundEvidenceRowsAsync();
        var catalogBefore = await CatalogItemsAsync();
        Assert.Equal((0L, 3L), (await CancellationTableAsync(), await RefundFunctionsAsync()));

        await Migrator(context).MigrateAsync(RefundCancellationMigration);

        Assert.Equal((1L, 4L), (await CancellationTableAsync(), await RefundFunctionsAsync()));
        Assert.Equal(2, await ScalarAsync<long>("""SELECT count(*) FROM pg_trigger WHERE tgrelid = '"RefundCancellations"'::regclass AND NOT tgisinternal"""));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM "RefundCancellations" """)); // no outcome is invented for anything that exists
        Assert.Equal(rows, await RefundEvidenceRowsAsync());
        Assert.Equal(RefundCancellationMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.False(context.Database.HasPendingModelChanges());
        var catalogUp = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(RefundRequestMigration);

        Assert.Equal((0L, 3L), (await CancellationTableAsync(), await RefundFunctionsAsync())); // the shared append-only function stays
        Assert.Equal(catalogBefore, await CatalogItemsAsync());
        Assert.Equal(RefundRequestMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.Equal(rows, await RefundEvidenceRowsAsync());

        await Migrator(context).MigrateAsync(RefundCancellationMigration);

        Assert.Equal(catalogUp, await CatalogItemsAsync());
        Assert.Equal(rows, await RefundEvidenceRowsAsync());

        await ExecuteOnAsync(_connectionString,
            $"""
            SET session_replication_role = replica;
            INSERT INTO "RefundCancellations" ("RefundId", "ChargeId", "PropertyId", "RequesterStaffId", "ContentDigest", "Action", "ActorStaffId", "GrantId", "GrantAction", "CancellationKey", "ReasonCode", "Note", "CancelledAtUtc")
            VALUES ('{refund}', '{charge}', '{property}', '{Guid.NewGuid()}', '{digest}', 'Cancel', '{staff}', '{grant}', 'Approve', '{Guid.NewGuid()}', 'R', 'n', now());
            """);
        var refused = await Assert.ThrowsAnyAsync<PostgresException>(() => Migrator(context).MigrateAsync(RefundRequestMigration));
        Assert.Contains("Cannot downgrade AddRefundCancellation", refused.MessageText, StringComparison.Ordinal);
        Assert.Equal(1, await CancellationTableAsync());
        Assert.Equal(RefundCancellationMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());

        await ExecuteOnAsync(_connectionString, "TRUNCATE \"RefundCancellations\"");
        await Migrator(context).MigrateAsync(RefundRequestMigration); // and empty again, it goes
        Assert.Equal(0, await CancellationTableAsync());
    }
}
