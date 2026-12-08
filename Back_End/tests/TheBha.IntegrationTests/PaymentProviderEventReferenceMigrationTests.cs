using Microsoft.EntityFrameworkCore;
using Npgsql;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16B P1: the same disposable-database harness for "AddPaymentProviderEventReference" (migration 41). Up adds exactly one nullable column and one check to PaymentProviderEvents and backfills nothing: rows written before it
/// are as they were, with no reference, and the unique (Provider, ProviderEventId) index is as it was. Down is refused while any row holds a reference (nothing is changed), passes when none does (the old rows survive), and cannot pass an
/// open writer: the lock is taken before the check, so no row can be recorded between the check and the DROP COLUMN.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string ReferenceMigration = "20261208131102_AddPaymentProviderEventReference";
    private const string SweepIndexMigration = "20261208175038_AddPaymentProviderEventSweepIndex";

    private const string EventColumns = "\"Id\", \"Provider\", \"ProviderEventId\", \"ReceivedAtUtc\", \"SignatureValid\", \"PayloadHash\", \"ProcessingStatus\", \"AttemptId\"";

    private Task<string> EventRowsAsync() =>
        ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY to_jsonb(t)::text)), '') FROM (SELECT {EventColumns} FROM "PaymentProviderEvents") t""");

    [Fact]
    public async Task Reference_Up_adds_one_nullable_column_and_one_check_keeps_old_events_and_the_unique_index_and_backfills_nothing()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PaymentMigration);
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("old-1")))));
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("old-2")), ("SignatureValid", "false"), ("ProcessingStatus", "'Rejected'"))));
        var rows = await EventRowsAsync();
        var before = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(ReferenceMigration);

        var after = await CatalogItemsAsync();
        Assert.Empty(before.Except(after));
        Assert.Equal(
            [
                "col|PaymentProviderEvents|ProviderReference|character varying|YES",
                "con|\"PaymentProviderEvents\"|CK_PaymentProviderEvents_Reference|CHECK (((\"ProviderReference\" IS NULL) OR (((\"ProviderReference\")::text <> ''::text) AND ((\"ProviderReference\")::text = btrim((\"ProviderReference\")::text)))))"
            ],
            after.Except(before).Order().ToArray());
        Assert.Equal(rows, await EventRowsAsync());
        Assert.Equal(2L, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentProviderEvents" WHERE "ProviderReference" IS NULL"""));
        Assert.Equal(("23505", "IX_PaymentProviderEvents_Provider_ProviderEventId"), await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("old-1")))));

        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderReference", Txt("Mixed.Case_ref-1")))));
        foreach (var refused in new[] { "''", "' '", "' ref'", "'ref '" })
        {
            Assert.Equal(("23514", "CK_PaymentProviderEvents_Reference"), await RawAsync(_connectionString, EventRow(("ProviderReference", refused))));
        }

        Assert.Equal("22001", (await RawAsync(_connectionString, EventRow(("ProviderReference", Txt(new string('r', 65))))))!.Value.SqlState);
    }

    [Fact]
    public async Task Reference_Down_is_refused_while_a_row_holds_a_reference_passes_when_none_does_and_cannot_pass_an_open_writer()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(ReferenceMigration);
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("with-ref")), ("ProviderReference", Txt("ref-1")))));
        var withReference = (Catalog: await CatalogAsync(), Rows: await EventRowsAsync());

        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PaymentMigration));

        Assert.Contains("Cannot downgrade AddPaymentProviderEventReference", refused.MessageText);
        Assert.Equal(withReference, (await CatalogAsync(), await EventRowsAsync())); // schema and data untouched
        Assert.Contains(ReferenceMigration, await context.Database.GetAppliedMigrationsAsync());

        // The test's own row goes; an old-style row (no reference) stays, and a writer that has not committed makes Down fail at once, whatever the data says.
        Assert.Null(await RawAsync(_connectionString, """DELETE FROM "PaymentProviderEvents" """));
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("old-style")))));
        await using (var writer = new NpgsqlConnection(_connectionString))
        {
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(EventRow(("ProviderEventId", Txt("racing")), ("ProviderReference", Txt("ref-2"))), writer, transaction)) await command.ExecuteNonQueryAsync();
            var schema = await CatalogAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PaymentMigration));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(schema, await CatalogAsync());
            await transaction.RollbackAsync();
        }

        var oldRows = await EventRowsAsync();
        await Migrator(context).MigrateAsync(PaymentMigration);
        Assert.DoesNotContain(ReferenceMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.columns WHERE table_name = 'PaymentProviderEvents' AND column_name = 'ProviderReference'"""));
        Assert.Equal(oldRows, await EventRowsAsync()); // the old row survived the Down

        await Migrator(context).MigrateAsync(ReferenceMigration); // and the chain goes forward again, still without a backfill
        Assert.Equal((oldRows, 1L), (await EventRowsAsync(), await ScalarAsync<long>("""SELECT count(*) FROM "PaymentProviderEvents" WHERE "ProviderReference" IS NULL""")));
    }

    // BHA-CHECKOUT-001-PR16B CORRECTION-P2-INBOX-SWEEP-INDEX: "AddPaymentProviderEventSweepIndex" (migration 42) only creates one partial non-unique index; the earlier migration is untouched.
    private const string SweepIndexName = "IX_PaymentProviderEvents_ReceivedAtUtc_Id_Received";

    private Task<string> MigrationHistoryAsync() =>
        ScalarAsync<string>("""SELECT coalesce(string_agg("MigrationId", ',' ORDER BY "MigrationId"), '') FROM "__EFMigrationsHistory" WHERE "MigrationId" >= '20261204' """);

    private static bool IsSweepIndex(string item) =>
        item.StartsWith("idx|CREATE INDEX \"" + SweepIndexName + "\" ON public.\"PaymentProviderEvents\" USING btree (\"ReceivedAtUtc\", \"Id\") WHERE ", StringComparison.Ordinal)
        && item.Contains("'Received'::text", StringComparison.Ordinal) && item.EndsWith("\"SignatureValid\")", StringComparison.Ordinal) && !item.Contains("UNIQUE", StringComparison.Ordinal);

    [Fact]
    public async Task Sweep_index_chain_from_the_payment_baseline_adds_the_reference_column_and_the_partial_index_and_keeps_old_events_and_the_unique_index()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PaymentMigration);
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("old-1")))));
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("old-2")), ("SignatureValid", "false"), ("ProcessingStatus", "'Rejected'"))));
        var rows = await EventRowsAsync();
        var before = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(SweepIndexMigration); // both migrations, in order

        var after = await CatalogItemsAsync();
        Assert.Empty(before.Except(after));
        var added = after.Except(before).Order().ToArray();
        Assert.Equal(3, added.Length);
        Assert.StartsWith("col|PaymentProviderEvents|ProviderReference|", added[0]);
        Assert.StartsWith("con|\"PaymentProviderEvents\"|CK_PaymentProviderEvents_Reference|", added[1]);
        Assert.True(IsSweepIndex(added[2]), added[2]);
        Assert.Contains(after, item => item.StartsWith("idx|CREATE UNIQUE INDEX \"IX_PaymentProviderEvents_Provider_ProviderEventId\" ON public.\"PaymentProviderEvents\"", StringComparison.Ordinal));
        Assert.Equal(rows, await EventRowsAsync());
        Assert.Equal("20261204190533_AddOnlinePaymentFoundation,20261208131102_AddPaymentProviderEventReference,20261208175038_AddPaymentProviderEventSweepIndex", await MigrationHistoryAsync());
    }

    [Fact]
    public async Task Sweep_index_Up_on_a_database_that_already_recorded_the_reference_migration_adds_only_the_index_and_keeps_every_row()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(ReferenceMigration);
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("with-ref-1")), ("ProviderReference", Txt("ref-1")))));
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("with-ref-2")), ("ProviderReference", Txt("ref-2")), ("ProcessingStatus", "'Processed'"))));
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("no-ref")))));
        var rows = await EventRowsAsync();
        var before = await CatalogItemsAsync();
        Assert.Equal("20261204190533_AddOnlinePaymentFoundation,20261208131102_AddPaymentProviderEventReference", await MigrationHistoryAsync());

        await Migrator(context).MigrateAsync(SweepIndexMigration);

        var after = await CatalogItemsAsync();
        Assert.Empty(before.Except(after));
        Assert.True(IsSweepIndex(Assert.Single(after.Except(before))));
        Assert.Equal(rows, await EventRowsAsync());
        Assert.Equal(2L, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentProviderEvents" WHERE "ProviderReference" IS NOT NULL"""));
        Assert.Equal("20261204190533_AddOnlinePaymentFoundation,20261208131102_AddPaymentProviderEventReference,20261208175038_AddPaymentProviderEventSweepIndex", await MigrationHistoryAsync()); // each recorded exactly once
    }

    [Fact]
    public async Task Sweep_index_Down_drops_only_the_index_while_references_exist_the_older_Down_still_refuses_and_Up_brings_the_index_back()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(SweepIndexMigration);
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("with-ref")), ("ProviderReference", Txt("ref-1")))));
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt("no-ref")))));
        var rows = await EventRowsAsync();
        var full = await CatalogItemsAsync();
        var fullText = await CatalogAsync();

        await Migrator(context).MigrateAsync(ReferenceMigration); // one step down, with a row that holds a reference

        var down = await CatalogItemsAsync();
        Assert.True(IsSweepIndex(Assert.Single(full.Except(down))));
        Assert.Empty(down.Except(full)); // the column, its check and the unique index stay
        Assert.Equal(rows, await EventRowsAsync());
        Assert.Equal("20261204190533_AddOnlinePaymentFoundation,20261208131102_AddPaymentProviderEventReference", await MigrationHistoryAsync());

        var downText = await CatalogAsync();
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PaymentMigration)); // the older Down's guard is untouched
        Assert.Contains("Cannot downgrade AddPaymentProviderEventReference", refused.MessageText);
        Assert.Equal((downText, rows), (await CatalogAsync(), await EventRowsAsync()));
        Assert.Equal("20261204190533_AddOnlinePaymentFoundation,20261208131102_AddPaymentProviderEventReference", await MigrationHistoryAsync());

        await Migrator(context).MigrateAsync(SweepIndexMigration);

        Assert.Equal(fullText, await CatalogAsync());
        Assert.Equal(rows, await EventRowsAsync());
        Assert.Equal("20261204190533_AddOnlinePaymentFoundation,20261208131102_AddPaymentProviderEventReference,20261208175038_AddPaymentProviderEventSweepIndex", await MigrationHistoryAsync());
    }
}
