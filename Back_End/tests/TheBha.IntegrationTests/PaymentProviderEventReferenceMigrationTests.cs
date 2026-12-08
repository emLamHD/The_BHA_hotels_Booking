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
}
