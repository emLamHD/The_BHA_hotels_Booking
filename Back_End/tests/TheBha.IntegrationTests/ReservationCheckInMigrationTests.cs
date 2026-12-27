using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TheBha.Infrastructure.Persistence;
using Xunit.Abstractions;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR10A: the real migration chain builds the schema immediately before "AddReservationCheckIn" with synthetic reservations, then applies it. Up must keep every existing row (apart from the two new
/// columns, which are NULL: "not checked in") and every other table byte for byte; the database refuses a half-written or cancelled check-in; Down is refused while any Reservation is checked in (and leaves the schema and
/// data untouched), and succeeds when none is. One disposable database per test (the server version is written to the test output).
/// </summary>
public sealed partial class ReservationCheckInMigrationTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string PreMigration = "20261124045303_AddReservationManagementAccess";
    private const string PrMigration = "20261128160749_AddReservationCheckIn";
    private readonly string _administrativeConnectionString = AdministrativeConnectionString();
    private string _connectionString = string.Empty;
    private string _databaseName = string.Empty;

    public async Task InitializeAsync()
    {
        _databaseName = $"thebha_pr10a_{Guid.NewGuid():N}";
        _connectionString = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__TheBhaDatabase")!) { Database = _databaseName, Pooling = false }.ConnectionString;
        await ExecuteOnAsync(_administrativeConnectionString, $"CREATE DATABASE \"{_databaseName}\"");
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await ExecuteOnAsync(_administrativeConnectionString, $"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE)");
    }

    [Fact]
    public async Task Up_marks_every_existing_reservation_as_not_checked_in_and_changes_nothing_else()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PreMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {PreMigration}");
        await SeedAsync(CreateContext);
        var before = await DigestAsync();
        var rows = await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" """);
        Assert.True(rows >= 4);

        await Migrator(context).MigrateAsync(PrMigration);

        Assert.Equal(before, await DigestAsync()); // every row, the two new columns aside
        Assert.Equal(rows, await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" WHERE "CheckedInAtUtc" IS NULL AND "CheckedInByStaffId" IS NULL"""));
        Assert.Equal([NoShowMigration, CancellationMigration, DigestMigration, ArrivalRequestsMigration, DecisionsMigration, PaymentMigration, ReferenceMigration, SweepIndexMigration, EvidenceMigration, UnrecordableMigration, PaidAtMigration, OnlineReviewMigration, WaitReasonMigration, CandidateIndexMigration, StoredLinkMigration, MerchantMigration, IpnObservationsMigration, EventSourceMigration, "20261226063119_AddRefundRequestApproval", "20261227003929_AddRefundCancellation"], await context.Database.GetPendingMigrationsAsync()); // only the later PR10B/PR10C migrations are left; the whole chain and today's model are checked in its own test
    }

    [Fact]
    public async Task The_database_refuses_a_half_written_a_nil_staff_and_a_cancelled_check_in()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PrMigration); // this class is about migration 34: the later one is applied in the partial file
        var seed = await SeedAsync(CreateContext);
        var staff = Guid.NewGuid();

        Assert.Equal(("23514", "CK_Reservations_CheckIn"), await RawAsync(_connectionString, Set(seed.DirectId, "now()", "NULL")));
        Assert.Equal(("23514", "CK_Reservations_CheckIn"), await RawAsync(_connectionString, Set(seed.DirectId, "NULL", $"'{staff}'")));
        Assert.Equal(("23514", "CK_Reservations_CheckIn"), await RawAsync(_connectionString, Set(seed.DirectId, "now()", "'00000000-0000-0000-0000-000000000000'")));
        Assert.Null(await RawAsync(_connectionString, Set(seed.DirectId, "now()", $"'{staff}'")));
        Assert.Equal(
            ("23514", "CK_Reservations_CheckIn"),
            await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "Status" = 'Cancelled', "CancelledAtUtc" = "ConfirmedAtUtc" + interval '1 minute', "CancellationReason" = 'x' WHERE "Id" = '{seed.DirectId}'"""));
    }

    [Fact]
    public async Task Down_is_refused_while_a_reservation_is_checked_in_leaving_everything_as_it_was_and_succeeds_when_none_is()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PrMigration); // this class is about migration 34: the later one is applied in the partial file
        var seed = await SeedAsync(CreateContext);
        Assert.Null(await RawAsync(_connectionString, Set(seed.DirectId, "now()", $"'{Guid.NewGuid()}'")));
        var schema = await CatalogAsync();
        var data = await DigestAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PreMigration));

        Assert.Contains("Cannot downgrade AddReservationCheckIn", error.MessageText);
        Assert.Equal(schema, await CatalogAsync());
        Assert.Equal(data, await DigestAsync());
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" WHERE "CheckedInAtUtc" IS NOT NULL"""));
        Assert.Contains(PrMigration, await context.Database.GetAppliedMigrationsAsync());
        output.WriteLine($"Down with a checked-in row: refused ({error.SqlState}): {error.MessageText}");

        await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "CheckedInAtUtc" = NULL, "CheckedInByStaffId" = NULL WHERE "Id" = '{seed.DirectId}'""");
        await Migrator(context).MigrateAsync(PreMigration);
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.columns WHERE table_name = 'Reservations' AND column_name IN ('CheckedInAtUtc','CheckedInByStaffId')"""));
        Assert.DoesNotContain(PrMigration, await context.Database.GetAppliedMigrationsAsync());
        await Migrator(context).MigrateAsync(PrMigration); // and the chain can go forward again
    }

    [Fact]
    public async Task Down_cannot_pass_a_writer_that_has_not_committed_yet_and_then_sees_its_row()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PrMigration); // this class is about migration 34: the later one is applied in the partial file
        var seed = await SeedAsync(CreateContext);

        await using var writer = new NpgsqlConnection(_connectionString);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var update = new NpgsqlCommand(Set(seed.DirectId, "now()", $"'{Guid.NewGuid()}'"), writer, transaction)) await update.ExecuteNonQueryAsync();

        // Other connections still see the old row, so this baseline is stable while the writer is open.
        var schema = await CatalogAsync();
        var data = await DigestAsync();
        var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PreMigration));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
        Assert.Contains(PrMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(schema, await CatalogAsync());
        Assert.Equal(data, await DigestAsync());

        await transaction.CommitAsync();
        var committed = await DigestAsync();
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PreMigration));
        Assert.Contains("1 checked-in Reservation(s)", refused.MessageText);
        Assert.Contains(PrMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(schema, await CatalogAsync());
        Assert.Equal(committed, await DigestAsync());
    }

    private static string Set(Guid reservationId, string at, string staff) =>
        $"""UPDATE "Reservations" SET "CheckedInAtUtc" = {at}, "CheckedInByStaffId" = {staff} WHERE "Id" = '{reservationId}'""";

    /// <summary>Every Reservation row without the two check-in columns, and every other table the migration must not touch.</summary>
    private async Task<string> DigestAsync()
    {
        var parts = new List<string>
        {
            await ScalarAsync<string>("""SELECT coalesce(md5(string_agg((to_jsonb(t) - 'CheckedInAtUtc' - 'CheckedInByStaffId')::text, '|' ORDER BY "Id")), '') FROM "Reservations" t""")
        };
        foreach (var table in new[] { "ReservationUnits", "ReservationUnitNights", "InventoryHolds", "FolioEntries", "ReservationArrivalEstimates", "Properties" })
        {
            parts.Add(await ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY to_jsonb(t)::text)), '') FROM "{table}" t"""));
        }

        return string.Join('|', parts);
    }

    private async Task<string> CatalogAsync()
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT string_agg(item, E'\n' ORDER BY item) FROM (
                SELECT 'col|' || table_name || '|' || column_name || '|' || data_type || '|' || is_nullable AS item FROM information_schema.columns WHERE table_schema = 'public'
                UNION ALL SELECT 'con|' || conrelid::regclass::text || '|' || conname || '|' || pg_get_constraintdef(oid) FROM pg_constraint WHERE connamespace = 'public'::regnamespace
                UNION ALL SELECT 'idx|' || indexdef FROM pg_indexes WHERE schemaname = 'public'
            ) s
            """, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static string AdministrativeConnectionString()
    {
        var configured = Environment.GetEnvironmentVariable("ConnectionStrings__TheBhaDatabase");
        if (string.IsNullOrWhiteSpace(configured)) throw new InvalidOperationException("ConnectionStrings__TheBhaDatabase must target a real PostgreSQL test server.");
        return new NpgsqlConnectionStringBuilder(configured) { Database = "postgres", Pooling = false }.ConnectionString;
    }

    private TheBhaDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(_connectionString, npgsql => npgsql.MigrationsAssembly("TheBha.Infrastructure")).Options);

    private static IMigrator Migrator(TheBhaDbContext context) => context.GetInfrastructure().GetRequiredService<IMigrator>();

    private static async Task ExecuteOnAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private Task<T> ScalarAsync<T>(string sql) => FolioTestSupport.ScalarAsync<T>(_connectionString, sql);
}
