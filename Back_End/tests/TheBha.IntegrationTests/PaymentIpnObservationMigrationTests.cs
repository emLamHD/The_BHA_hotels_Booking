using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-2 ("AddPaymentIpnObservations", migration 51): the same disposable-database harness. Up adds one standalone table (no foreign key, one unique key) and changes nothing that existed; the CHECKs accept an authentic observation and refuse what the verifier would never
/// have accepted (and the one relation this table does not keep); Down drops the table and with it EVERY observation kept since, and leaves every other table as it was; Up can run again, on an empty table. Synthetic rows only.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string IpnObservationsMigration = "20261219084025_AddPaymentIpnObservations";

    private Task<long> IpnObservationTableCountAsync() =>
        ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'PaymentIpnObservations'""");

    private static string IpnRow(string hash, string? eventId = null, string amount = "15000", string response = "'00'", string status = "'00'", string number = "'14098765'", string payDate = "'20261219235812'", string relation = "NoAttempt", string? id = null) =>
        $"""
        INSERT INTO "PaymentIpnObservations" ("Id", "Provider", "ProviderEventId", "PayloadHash", "ProviderReference", "TmnCode", "AmountVnd", "ResponseCode", "TransactionStatus", "TransactionNo", "PayDate", "Relation", "ReceivedAtUtc")
        VALUES ('{id ?? Guid.NewGuid().ToString()}', 'vnpay', '{eventId ?? "ipn1:" + hash}', '{hash}', 'bha_0123456789abcdef0123456789abcdef', 'TESTMRC1', {amount}, {response}, {status}, {number}, {payDate}, '{relation}', now())
        """;

    private async Task<string> RefusedWithAsync(string sql) => (await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteOnAsync(_connectionString, sql))).SqlState;

    [Fact]
    public async Task IpnObservations_Up_adds_one_standalone_table_changes_nothing_else_the_checks_hold_and_Down_drops_the_table_with_every_observation_and_Up_runs_again_empty()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(MerchantMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {MerchantMigration}");
        await SeedAttemptsAsync(500);
        var older = await AttemptColumnsWithoutMerchantAsync();
        var catalogBefore = await CatalogItemsAsync();
        Assert.Equal(0, await IpnObservationTableCountAsync());

        await Migrator(context).MigrateAsync(IpnObservationsMigration);

        Assert.Equal(1, await IpnObservationTableCountAsync());
        Assert.Equal(IpnObservationsMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.False(context.Database.HasPendingModelChanges()); // the migration and the model agree
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentIpnObservations" """));
        Assert.Equal(older, await AttemptColumnsWithoutMerchantAsync()); // no existing row changed
        Assert.Equal(
            "AmountVnd:bigint:NO|Id:uuid:NO|PayDate:character:YES|PayloadHash:character:NO|Provider:character varying:NO|ProviderEventId:character varying:NO|ProviderReference:character varying:NO|ReceivedAtUtc:timestamp with time zone:NO|Relation:character varying:NO|ResponseCode:character:NO|TmnCode:character varying:NO|TransactionNo:character varying:NO|TransactionStatus:character:NO",
            await ScalarAsync<string>("""SELECT string_agg(column_name || ':' || data_type || ':' || is_nullable, '|' ORDER BY column_name) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'PaymentIpnObservations'"""));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM pg_constraint WHERE contype = 'f' AND (conrelid = '"PaymentIpnObservations"'::regclass OR confrelid = '"PaymentIpnObservations"'::regclass)""")); // no foreign key either way: a reference may name no attempt
        Assert.Equal(
            "CK_PaymentIpnObservations_Fields,CK_PaymentIpnObservations_Ids,CK_PaymentIpnObservations_Relation,CK_PaymentIpnObservations_Text",
            await ScalarAsync<string>("""SELECT string_agg(conname, ',' ORDER BY conname) FROM pg_constraint WHERE conrelid = '"PaymentIpnObservations"'::regclass AND contype = 'c'"""));
        Assert.Equal(
            "IX_PaymentIpnObservations_Provider_ProviderEventId:true,PK_PaymentIpnObservations:true",
            await ScalarAsync<string>("""SELECT string_agg(c.relname || ':' || i.indisunique::text, ',' ORDER BY c.relname) FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE i.indrelid = '"PaymentIpnObservations"'::regclass"""));

        // What is accepted: an authentic observation of each relation kept here, a number of only zeros, an absent payment date.
        foreach (var (relation, digit) in new[] { ("NoAttempt", 'a'), ("MerchantNotBound", 'b'), ("MerchantMismatch", 'c') })
        {
            await ExecuteOnAsync(_connectionString, IpnRow(new string(digit, 64), relation: relation));
        }

        await ExecuteOnAsync(_connectionString, IpnRow(new string('d', 64), number: "'000000000000000'", payDate: "NULL"));
        Assert.Equal(4, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentIpnObservations" """));
        Assert.Equal("000000000000000", await ScalarAsync<string>("""SELECT "TransactionNo" FROM "PaymentIpnObservations" WHERE "PayDate" IS NULL"""));

        // What is refused: the key twice (23505), an event id that is not ipn1: + the hash, a bad hash, an amount of 0, a code or status or number or date the verifier would never accept, and the relation that belongs to the inbox.
        Assert.Equal("23505", await RefusedWithAsync(IpnRow(new string('a', 64))));
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('f', 64), eventId: "ipn1:" + new string('e', 64))));
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('A', 64), eventId: "ipn1:" + new string('A', 64))));
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('1', 64), amount: "0")));
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('2', 64), response: "'0'")));
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('3', 64), status: "'0x'")));
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('4', 64), number: "''")));
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('5', 64), number: "'12a'")));
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('6', 64), payDate: "'2026121923581'")));
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('7', 64), relation: "Matched"))); // a value the CHECK does not list
        Assert.Equal("22001", await RefusedWithAsync(IpnRow(new string('7', 64), relation: "BoundMerchantMatched"))); // the inbox's relation does not even fit the column
        Assert.Equal("23514", await RefusedWithAsync(IpnRow(new string('8', 64), id: "00000000-0000-0000-0000-000000000000")));
        Assert.Equal("22001", await RefusedWithAsync(IpnRow(new string('9', 64), number: "'1234567890123456'"))); // 16 digits do not fit
        Assert.Equal(4, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentIpnObservations" """)); // every refusal left the table as it was
        var catalogUp = await CatalogItemsAsync();

        await Migrator(context).MigrateAsync(MerchantMigration); // Down: the four observations go with the table. That is the whole of what Down deletes.

        Assert.Equal(0, await IpnObservationTableCountAsync());
        Assert.Equal(catalogBefore, await CatalogItemsAsync()); // the schema is exactly as before
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{IpnObservationsMigration}'"""));
        Assert.Equal(older, await AttemptColumnsWithoutMerchantAsync()); // every older row, as it was

        await Migrator(context).MigrateAsync(IpnObservationsMigration); // and Up again: an empty table, the dropped observations are not back

        Assert.Equal(catalogUp, await CatalogItemsAsync());
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentIpnObservations" """));
        Assert.Equal(older, await AttemptColumnsWithoutMerchantAsync());
    }
}
