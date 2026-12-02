using Microsoft.EntityFrameworkCore;
using Npgsql;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR12E Phase A: the same disposable-database harness for "AddArrivalRequestDecisions" (migration 39): the real chain up to migration 38 with synthetic reservations and Pending requests. Up keeps every
/// Pending row (its old columns byte-for-byte) and adds only three NULL columns, a widened status check, a shape check and an FK to the Staff table; the database itself refuses a terminal row without its actor, time and
/// (for an approval) deadline, a Pending row that carries them, an EarlyCheckIn decision, a decision at or after the requested instant and an unknown actor. Down is refused while any decision exists (schema and data untouched, also
/// with a writer that has not committed), and when only Pending rows are left it keeps them as they are, restores the old status check and lets the chain go forward again. Nothing is deleted to make Down pass.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string OldColumns = "'DecidedByStaffId' - 'DecidedAtUtc' - 'ApprovedNoShowDeadlineUtc'";

    private static string DecidedSql(Guid reservation, Guid property, string status, string? actor, string? decidedAt = "2026-12-20 15:30:00+00", string? deadline = null, string kind = "AfterHoursArrival", string arrival = "2026-12-20 16:30:00+00") =>
        $"""
        INSERT INTO "ReservationArrivalRequests" ("Id","PropertyId","ReservationId","Kind","ArrivalDate","ArrivalTime","TimeZoneId","ArrivalAtUtc","SubmittedAtUtc","Status","DecidedByStaffId","DecidedAtUtc","ApprovedNoShowDeadlineUtc")
        VALUES ('{Guid.NewGuid()}','{property}','{reservation}','{kind}','2026-12-20','23:30:00','Asia/Ho_Chi_Minh','{arrival}','2026-12-19 02:00:00+00','{status}',{Quote(actor)},{Quote(decidedAt)},{Quote(deadline)})
        """;

    private static string Quote(string? value) => value is null ? "NULL" : $"'{value}'";

    private Task<string> OldColumnsFingerprintAsync() =>
        ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg((to_jsonb(t) - {OldColumns})::text, '|' ORDER BY "Id")), '') FROM "ReservationArrivalRequests" t""");

    [Fact]
    public async Task ArrivalRequestDecisions_Up_keeps_every_Pending_row_and_adds_only_NULL_columns_and_today_s_model_agrees()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(ArrivalRequestsMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {ArrivalRequestsMigration}");
        var seed = await SeedAsync(CreateContext);
        Assert.Null(await RawAsync(_connectionString, RequestSql(seed.DirectId, seed.PropertyId)));
        Assert.Null(await RawAsync(_connectionString, RequestSql(seed.DirectId, seed.PropertyId, "AfterHoursArrival", "23:30:00", arrival: "2026-12-20 16:30:00+00")));
        Assert.Null(await RawAsync(_connectionString, RequestSql(seed.UsdDirectId, seed.PropertyId)));
        var before = await ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")), '') FROM "ReservationArrivalRequests" t""");
        var reservations = await ReservationSideFingerprintAsync();

        await Migrator(context).MigrateAsync(DecisionsMigration);

        Assert.StartsWith("3:", await OldColumnsFingerprintAsync());
        Assert.Equal(before, await ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg((to_jsonb(t) - {OldColumns})::text, '|' ORDER BY "Id")), '') FROM "ReservationArrivalRequests" t""")); // every old column of every row, as it was
        Assert.Equal(3, await ScalarAsync<long>("""SELECT count(*) FROM "ReservationArrivalRequests" WHERE "Status" = 'Pending' AND "DecidedByStaffId" IS NULL AND "DecidedAtUtc" IS NULL AND "ApprovedNoShowDeadlineUtc" IS NULL"""));
        Assert.Equal(reservations, await ReservationSideFingerprintAsync());
        Assert.Equal("23505", (await RawAsync(_connectionString, RequestSql(seed.DirectId, seed.PropertyId, time: "08:00:00")))?.SqlState); // the Pending-only unique index is still there
        await context.Database.MigrateAsync(); // the whole chain, and today's model agrees with it
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    public async Task ArrivalRequestDecisions_the_database_refuses_every_malformed_decision_and_accepts_the_two_valid_shapes()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        var seed = await SeedAsync(CreateContext);
        Guid property = seed.PropertyId, staff = seed.StaffId;
        var staffText = staff.ToString();

        foreach (var (name, code, sql) in new (string Name, string Code, string Sql)[]
        {
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Archived", staffText, deadline: "2026-12-20 16:30:00+00")), // an unknown status also breaks the status check; PostgreSQL names the first violated check alphabetically
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Pending", staffText, decidedAt: null)), // Pending carrying an actor
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Pending", null, deadline: "2026-12-20 16:30:00+00")), // Pending carrying a deadline
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Approved", null, deadline: "2026-12-20 16:30:00+00")), // no actor
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Approved", Guid.Empty.ToString(), deadline: "2026-12-20 16:30:00+00")),
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Approved", staffText, decidedAt: null, deadline: "2026-12-20 16:30:00+00")), // no time
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Approved", staffText)), // an approval without the deadline it set
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Approved", staffText, deadline: "2026-12-20 16:29:59+00")), // a deadline shorter than the requested arrival
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Declined", staffText, deadline: "2026-12-20 16:30:00+00")), // a decline never carries one
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Approved", staffText, kind: "EarlyCheckIn", deadline: "2026-12-20 16:30:00+00")), // EarlyCheckIn is not decided here
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Declined", staffText, decidedAt: "2026-12-20 16:30:00+00")), // at the requested instant
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Declined", staffText, decidedAt: "2026-12-21 00:00:00+00")), // after it
            ("CK_ReservationArrivalRequests_Decision", "23514", DecidedSql(seed.DirectId, property, "Declined", staffText, decidedAt: "2026-12-19 01:59:59+00")), // before it was submitted
            ("FK_ReservationArrivalRequests_StaffAccounts_DecidedByStaffId", "23503", DecidedSql(seed.DirectId, property, "Declined", Guid.NewGuid().ToString())) // an actor that is no Staff account
        })
        {
            var refused = await RawAsync(_connectionString, sql);
            Assert.Equal(code, refused?.SqlState);
            Assert.Equal(name, refused?.Constraint);
        }

        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM "ReservationArrivalRequests" """));
        Assert.Null(await RawAsync(_connectionString, DecidedSql(seed.DirectId, property, "Approved", staffText, deadline: "2026-12-20 16:30:00+00")));
        Assert.Null(await RawAsync(_connectionString, DecidedSql(seed.DirectId, property, "Approved", staffText, deadline: "2026-12-21 06:00:00+00"))); // a longer one is fine, and several terminal rows of a kind can coexist
        Assert.Null(await RawAsync(_connectionString, DecidedSql(seed.UsdDirectId, property, "Declined", staffText)));
        Assert.Null(await RawAsync(_connectionString, RequestSql(seed.DirectId, property, "AfterHoursArrival", "23:30:00", arrival: "2026-12-20 16:30:00+00"))); // and a new Pending one beside them
        Assert.Equal("23001", (await RawAsync(_connectionString, $"""DELETE FROM "StaffAccounts" WHERE "Id" = '{staff}'"""))?.SqlState); // the actor of a decision cannot be deleted (Restrict)
    }

    [Fact]
    public async Task ArrivalRequestDecisions_Down_is_refused_while_a_decision_exists_cannot_pass_an_open_writer_and_keeps_every_Pending_row_when_none_is_left()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(DecisionsMigration); // this migration's own head: a later migration's Down would otherwise run (and commit) first
        var seed = await SeedAsync(CreateContext);
        var staff = seed.StaffId.ToString();
        Assert.Null(await RawAsync(_connectionString, RequestSql(seed.DirectId, seed.PropertyId, "AfterHoursArrival", "23:30:00", arrival: "2026-12-20 16:30:00+00")));
        Assert.Null(await RawAsync(_connectionString, DecidedSql(seed.UsdDirectId, seed.PropertyId, "Approved", staff, deadline: "2026-12-20 16:30:00+00")));
        Assert.Null(await RawAsync(_connectionString, DecidedSql(seed.HoldSourcedId, seed.PropertyId, "Declined", staff)));
        async Task<(string Schema, string Rows)> StateAsync() => (await CatalogAsync(), await ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")), '') FROM "ReservationArrivalRequests" t"""));

        var before = await StateAsync();
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(ArrivalRequestsMigration));
        Assert.Contains("Cannot downgrade AddArrivalRequestDecisions", refused.MessageText);
        Assert.Equal(before, await StateAsync()); // schema and data untouched
        Assert.Contains(DecisionsMigration, await context.Database.GetAppliedMigrationsAsync());

        // Only Pending rows left (the decided ones made Pending again, without deleting any): a writer that has not committed still makes Down fail at once, whatever the data says.
        Assert.Null(await RawAsync(_connectionString, """UPDATE "ReservationArrivalRequests" SET "Status" = 'Pending', "DecidedByStaffId" = NULL, "DecidedAtUtc" = NULL, "ApprovedNoShowDeadlineUtc" = NULL"""));
        await using (var writer = new NpgsqlConnection(_connectionString))
        {
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(RequestSql(seed.DirectId, seed.PropertyId), writer, transaction)) await command.ExecuteNonQueryAsync();
            var schema = await CatalogAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(ArrivalRequestsMigration));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(schema, await CatalogAsync());
            await transaction.RollbackAsync();
        }

        var pending = await OldColumnsFingerprintAsync();
        Assert.StartsWith("3:", pending);
        await Migrator(context).MigrateAsync(ArrivalRequestsMigration);
        Assert.DoesNotContain(DecisionsMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(pending, await ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")), '') FROM "ReservationArrivalRequests" t""")); // every Pending row kept, as it was
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.columns WHERE table_name = 'ReservationArrivalRequests' AND column_name IN ('DecidedByStaffId', 'DecidedAtUtc', 'ApprovedNoShowDeadlineUtc')"""));
        Assert.Equal("23514", (await RawAsync(_connectionString, RequestSql(seed.OtherPropertyDirectId, seed.OtherPropertyId, status: "Approved")))?.SqlState); // the old status check is back
        await Migrator(context).MigrateAsync(DecisionsMigration);
        Assert.Contains(DecisionsMigration, await context.Database.GetAppliedMigrationsAsync());
    }
}
