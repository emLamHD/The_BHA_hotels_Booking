using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-5 ("AddPaymentProviderEventSource", migration 52): the same disposable-database harness. Up adds one nullable column and one CHECK to "PaymentProviderEvents", changes no existing row (a legacy row, even one that looks like an IPN row, keeps a NULL source: nothing is
/// backfilled from provider, event id, hash or status) and leaves every index, the unique key included, as it was; the CHECK accepts NULL and the one granted source and refuses any other text; Down removes exactly what Up added, and with it the source of every row stored since, and Up again does NOT give
/// that source back. Synthetic rows only.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string EventSourceMigration = "20261220065354_AddPaymentProviderEventSource";
    private const string EventSourceCheck = "CK_PaymentProviderEvents_Source";
    private static readonly string LegacyHash = new('a', 64);

    private Task<string> InboxRowsWithoutSourceAsync() =>
        ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg((to_jsonb(t) - 'Source')::text, '|' ORDER BY "Id")), '') FROM "PaymentProviderEvents" t""");

    private Task<string> EventSourceColumnAsync() =>
        ScalarAsync<string>(
            """
            SELECT coalesce(string_agg(column_name || ':' || data_type || ':' || coalesce(character_maximum_length::text, '') || ':' || is_nullable || ':' || coalesce(column_default, ''), ',' ORDER BY column_name), 'none')
            FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'PaymentProviderEvents' AND column_name = 'Source'
            """);

    private Task<string> InboxIndexesAsync() =>
        ScalarAsync<string>("""SELECT string_agg(indexdef, ' | ' ORDER BY indexname) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'PaymentProviderEvents'""");

    private Task<long> EventSourceCheckCountAsync() =>
        ScalarAsync<long>($"""SELECT count(*) FROM pg_constraint WHERE conrelid = '"PaymentProviderEvents"'::regclass AND conname = '{EventSourceCheck}'""");

    private static string LegacyInboxRow(string eventId, string status = "Received", bool signatureValid = true) =>
        $"""
        INSERT INTO "PaymentProviderEvents" ("Id", "Provider", "ProviderEventId", "SignatureValid", "PayloadHash", "ReceivedAtUtc", "ProviderReference", "ProcessingStatus")
        VALUES ('{Guid.NewGuid()}', 'vnpay', '{eventId}', {(signatureValid ? "true" : "false")}, '{LegacyHash}', now(), 'bha_0123456789abcdef0123456789abcdef', '{status}')
        """;

    [Fact]
    public async Task EventSource_Up_adds_one_nullable_column_and_one_check_backfills_nothing_changes_no_row_and_no_index_and_Down_removes_exactly_that_and_Up_again_does_not_give_the_source_back()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(IpnObservationsMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {IpnObservationsMigration}");
        // Rows from before the column: one that looks exactly like what the internal IPN intake writes (ipn1: id equal to its hash, Received), and two others.
        await ExecuteOnAsync(_connectionString, LegacyInboxRow("ipn1:" + LegacyHash));
        await ExecuteOnAsync(_connectionString, LegacyInboxRow("gw-event-2"));
        await ExecuteOnAsync(_connectionString, LegacyInboxRow("gw-event-3", status: "Rejected", signatureValid: false));
        var older = await InboxRowsWithoutSourceAsync();
        var indexes = await InboxIndexesAsync();
        var catalogBefore = await CatalogItemsAsync();
        Assert.Equal("none", await EventSourceColumnAsync());
        Assert.Equal(0, await EventSourceCheckCountAsync());
        Assert.Contains("(\"Provider\", \"ProviderEventId\")", indexes, StringComparison.Ordinal);

        await Migrator(context).MigrateAsync(EventSourceMigration);

        Assert.Equal("Source:character varying:32:YES:", await EventSourceColumnAsync()); // nullable, no default
        Assert.Equal(1, await EventSourceCheckCountAsync());
        Assert.Equal(3, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentProviderEvents" WHERE "Source" IS NULL""")); // nothing backfilled, not even the row that looks like an authenticated IPN
        Assert.Equal(older, await InboxRowsWithoutSourceAsync());
        Assert.Equal(indexes, await InboxIndexesAsync()); // the unique (Provider, ProviderEventId) and the sweep index are untouched
        Assert.Equal(EventSourceMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.False(context.Database.HasPendingModelChanges()); // the migration and the model agree

        // The check: NULL and the one granted source are accepted; any other text is refused (23514) and nothing changes; the column holds 32.
        var one = "WHERE \"ProviderEventId\" = 'gw-event-2'";
        await ExecuteOnAsync(_connectionString, $"UPDATE \"PaymentProviderEvents\" SET \"Source\" = 'VnpayAuthenticatedIpn' {one}");
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentProviderEvents" WHERE "Source" = 'VnpayAuthenticatedIpn'"""));
        foreach (var refusedText in new[] { "''", "'vnpay'", "'vnpayauthenticatedipn'", "'Other'" })
        {
            var refused = await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteOnAsync(_connectionString, $"UPDATE \"PaymentProviderEvents\" SET \"Source\" = {refusedText} {one}"));
            Assert.Equal("23514", refused.SqlState);
        }

        var tooLong = await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteOnAsync(_connectionString, $"UPDATE \"PaymentProviderEvents\" SET \"Source\" = '{new string('a', 33)}' {one}"));
        Assert.Equal("22001", tooLong.SqlState);
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentProviderEvents" WHERE "Source" IS NOT NULL"""));
        var catalogUp = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(IpnObservationsMigration); // Down: the source of the one row goes with the column

        Assert.Equal("none", await EventSourceColumnAsync());
        Assert.Equal(0, await EventSourceCheckCountAsync());
        Assert.Equal(catalogBefore, await CatalogItemsAsync()); // the schema is exactly as before
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{EventSourceMigration}'"""));
        Assert.Equal(older, await InboxRowsWithoutSourceAsync()); // every row, as it was

        await Migrator(context).MigrateAsync(EventSourceMigration); // and Up again

        Assert.Equal(catalogUp, await CatalogItemsAsync());
        Assert.Equal(3, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentProviderEvents" WHERE "Source" IS NULL""")); // the lost source is not restored
        Assert.Equal(older, await InboxRowsWithoutSourceAsync());
    }
}
