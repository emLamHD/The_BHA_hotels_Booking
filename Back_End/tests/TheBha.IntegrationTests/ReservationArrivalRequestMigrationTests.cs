using Microsoft.EntityFrameworkCore;
using Npgsql;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR12C Phase A: the same disposable-database harness for "AddReservationArrivalRequests" (migration 38): the real chain up to migration 37 with synthetic reservations, Up keeps every existing row and adds only
/// the empty requests table, the database itself refuses a request for another Property's reservation, a second Pending request of one kind, an unknown kind or status, a wall time that is not a whole minute, an empty zone and an
/// instant that is not after the submission; Down is refused while any request exists (schema and data untouched, also with a writer that has not committed) and succeeds on the empty table. Nothing is deleted to make Down pass.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private static string RequestSql(Guid reservation, Guid property, string kind = "EarlyCheckIn", string time = "09:00:00", string zone = "Asia/Ho_Chi_Minh", string arrival = "2026-12-20 02:00:00+00", string submitted = "2026-12-19 02:00:00+00", string status = "Pending") =>
        $"""INSERT INTO "ReservationArrivalRequests" ("Id","PropertyId","ReservationId","Kind","ArrivalDate","ArrivalTime","TimeZoneId","ArrivalAtUtc","SubmittedAtUtc","Status") VALUES ('{Guid.NewGuid()}','{property}','{reservation}','{kind}','2026-12-20','{time}','{zone}','{arrival}','{submitted}','{status}')""";

    private async Task<string> ReservationSideFingerprintAsync() =>
        await ScalarAsync<string>("""SELECT (SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")), '') FROM "Reservations" t) || '/' || (SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(u)::text, '|' ORDER BY "Id")), '') FROM "ReservationUnits" u) || '/' || (SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(e)::text, '|' ORDER BY "ReservationId")), '') FROM "ReservationArrivalEstimates" e) || '/' || (SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(o)::text, '|' ORDER BY "Id")), '') FROM "EmailOutboxEvents" o)""");

    [Fact]
    public async Task ArrivalRequests_Up_keeps_every_existing_row_and_adds_only_the_empty_table_and_today_s_model_agrees()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(DigestMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {DigestMigration}");
        await SeedAsync(CreateContext);
        var before = await ReservationSideFingerprintAsync();
        Assert.True(await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" """) >= 4);
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_name = 'ReservationArrivalRequests'"""));

        await Migrator(context).MigrateAsync(ArrivalRequestsMigration);

        Assert.Equal(before, await ReservationSideFingerprintAsync()); // every row is as it was
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_name = 'ReservationArrivalRequests'"""));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM "ReservationArrivalRequests" """));
        await context.Database.MigrateAsync(); // the whole chain, and today's model agrees with it
        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    public async Task ArrivalRequests_the_database_refuses_another_property_a_second_pending_of_a_kind_and_every_malformed_row()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        var seed = await SeedAsync(CreateContext);
        Guid direct = seed.DirectId, property = seed.PropertyId;

        Assert.Null(await RawAsync(_connectionString, RequestSql(direct, property)));
        Assert.Equal("23505", (await RawAsync(_connectionString, RequestSql(direct, property, time: "08:00:00")))?.SqlState); // at most one Pending of a kind per reservation
        Assert.Null(await RawAsync(_connectionString, RequestSql(direct, property, "AfterHoursArrival", "23:30:00", arrival: "2026-12-20 16:30:00+00")));
        Assert.Equal("23505", (await RawAsync(_connectionString, RequestSql(direct, property, "AfterHoursArrival", "23:45:00", arrival: "2026-12-20 16:45:00+00")))?.SqlState);
        Assert.Equal("23503", (await RawAsync(_connectionString, RequestSql(seed.OtherPropertyDirectId, property)))?.SqlState); // another Property's reservation: the composite foreign key
        Assert.Equal("23503", (await RawAsync(_connectionString, RequestSql(Guid.NewGuid(), property)))?.SqlState); // no such reservation
        Assert.Null(await RawAsync(_connectionString, RequestSql(seed.OtherPropertyDirectId, seed.OtherPropertyId))); // its own Property is fine

        foreach (var (name, sql) in new[]
        {
            ("CK_ReservationArrivalRequests_Kind", RequestSql(seed.UsdDirectId, property, kind: "LateCheckOut")),
            ("CK_ReservationArrivalRequests_Decision", RequestSql(seed.UsdDirectId, property, status: "Archived")), // an unknown status also breaks the status check; PostgreSQL names the first violated check alphabetically, PR12E's shape check. // PR12E widened the set to Approved/Declined: those need a decision (its own migration test)
            ("CK_ReservationArrivalRequests_WholeMinute", RequestSql(seed.UsdDirectId, property, time: "09:00:30")),
            ("CK_ReservationArrivalRequests_TimeZone", RequestSql(seed.UsdDirectId, property, zone: "  ")),
            ("CK_ReservationArrivalRequests_Times", RequestSql(seed.UsdDirectId, property, arrival: "2026-12-19 02:00:00+00")), // not after the submission
            ("CK_ReservationArrivalRequests_Times", RequestSql(seed.UsdDirectId, property, arrival: "2026-12-18 02:00:00+00")),
            ("CK_ReservationArrivalRequests_Ids", RequestSql(seed.UsdDirectId, Guid.Empty))
        })
        {
            var refused = await RawAsync(_connectionString, sql);
            Assert.Equal("23514", refused?.SqlState);
            Assert.Equal(name, refused?.Constraint);
        }

        Assert.Equal(3, await ScalarAsync<long>("""SELECT count(*) FROM "ReservationArrivalRequests" """));
    }

    [Fact]
    public async Task ArrivalRequests_Down_is_refused_while_a_request_exists_cannot_pass_an_open_writer_and_succeeds_on_the_empty_table()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(ArrivalRequestsMigration); // this migration's own head: a later migration's Down would otherwise run (and commit) first
        var seed = await SeedAsync(CreateContext);
        async Task<(string Schema, string Rows)> StateAsync() => (await CatalogAsync(), await ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")), '') FROM "ReservationArrivalRequests" t"""));

        Assert.Null(await RawAsync(_connectionString, RequestSql(seed.DirectId, seed.PropertyId)));
        var before = await StateAsync();
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(DigestMigration));
        Assert.Contains("Cannot downgrade AddReservationArrivalRequests", refused.MessageText);
        Assert.Equal(before, await StateAsync()); // schema and data untouched
        Assert.Contains(ArrivalRequestsMigration, await context.Database.GetAppliedMigrationsAsync());

        // A writer that has not committed makes Down fail at once (the table is locked NOWAIT), whatever the data says.
        Assert.Null(await RawAsync(_connectionString, """DELETE FROM "ReservationArrivalRequests" """));
        await using (var writer = new NpgsqlConnection(_connectionString))
        {
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(RequestSql(seed.DirectId, seed.PropertyId), writer, transaction)) await command.ExecuteNonQueryAsync();
            var schema = await CatalogAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(DigestMigration));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(schema, await CatalogAsync());
            await transaction.RollbackAsync();
        }

        // Empty now: Down succeeds, the table is gone, every other row is as it is, and the chain goes forward again.
        var reservations = await ReservationSideFingerprintAsync();
        await Migrator(context).MigrateAsync(DigestMigration);
        Assert.DoesNotContain(ArrivalRequestsMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_name = 'ReservationArrivalRequests'"""));
        Assert.Equal(reservations, await ReservationSideFingerprintAsync());
        await Migrator(context).MigrateAsync(ArrivalRequestsMigration);
        Assert.Contains(ArrivalRequestsMigration, await context.Database.GetAppliedMigrationsAsync());
    }
}
