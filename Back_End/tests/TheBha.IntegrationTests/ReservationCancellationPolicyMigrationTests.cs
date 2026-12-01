using Microsoft.EntityFrameworkCore;
using Npgsql;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR10C: the same disposable-database harness (a partial of the migration 34 class) for "AddReservationCancellationPolicy": the real chain up to migration 35 with Hold, Direct, cancelled, checked-in and
/// no-show reservations, Up keeps every row and adds only NULL columns, the database refuses an inconsistent cutoff or Staff cancellation, and Down is refused while a cutoff or a Staff cancellation exists (schema and data
/// untouched, also with a writer that has not committed) and succeeds when none does.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string Refused = "23514";
    private const string StaffA = "'7f1c0000-0000-4000-8000-0000000000a1'";

    private static string CancelledByStaff(Guid id, string staff = StaffA, string reason = "'guest asked by phone'", string status = "'Cancelled'") =>
        $"""
        UPDATE "ReservationUnits" SET "CommitmentStatus" = 'Cancelled' WHERE "ReservationId" = '{id}';
        UPDATE "Reservations" SET "Status" = {status}, "CancelledAtUtc" = "ConfirmedAtUtc" + interval '1 minute', "CancellationReason" = 'The booking was cancelled by the property.',
            "CancelledByStaffId" = {staff}, "StaffCancellationReason" = {reason} WHERE "Id" = '{id}'
        """;

    private async Task<string> CancellationDigestAsync()
    {
        var parts = new List<string>
        {
            await ScalarAsync<string>("""SELECT coalesce(md5(string_agg((to_jsonb(t) - 'CancellationCutoffUtc' - 'CancelledByStaffId' - 'StaffCancellationReason')::text, '|' ORDER BY "Id")), '') FROM "Reservations" t""")
        };
        foreach (var table in new[] { "ReservationUnits", "ReservationUnitNights", "RoomOccupancySegments", "FolioEntries", "ReservationArrivalEstimates" })
        {
            parts.Add(await ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY to_jsonb(t)::text)), '') FROM "{table}" t"""));
        }

        return string.Join('|', parts);
    }

    private Task<string> StatesAsync() => ScalarAsync<string>("""SELECT string_agg("Status" || ':' || ("CheckedInAtUtc" IS NOT NULL)::text || ':' || ("NoShowAtUtc" IS NOT NULL)::text || ':' || ("SourceHoldId" IS NOT NULL)::text, ',' ORDER BY "Id") FROM "Reservations" """);

    [Fact]
    public async Task Cancellation_policy_Up_keeps_every_row_including_checked_in_cancelled_and_no_show_ones_and_adds_only_NULL_columns()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(NoShowMigration);
        var seed = await SeedAsync(CreateContext);
        Assert.Null(await RawAsync(_connectionString, Set(seed.DirectId, "now()", $"'{Guid.NewGuid()}'"))); // a checked-in Direct
        Assert.Null(await RawAsync(_connectionString, EndedByNoShow(seed.UsdDirectId))); // a no-show
        Assert.Null(await RawAsync(_connectionString, $"""
            UPDATE "ReservationUnits" SET "CommitmentStatus" = 'Cancelled' WHERE "ReservationId" = '{seed.HoldSourcedId}';
            UPDATE "Reservations" SET "Status" = 'Cancelled', "CancelledAtUtc" = "ConfirmedAtUtc" + interval '1 minute', "CancellationReason" = 'changed plans' WHERE "Id" = '{seed.HoldSourcedId}'
            """)); // a cancelled Hold-sourced one; the other property's Direct stays Confirmed
        var before = await CancellationDigestAsync();
        var states = await StatesAsync();

        await Migrator(context).MigrateAsync(CancellationMigration);

        Assert.Equal(before, await CancellationDigestAsync());
        Assert.Equal(states, await StatesAsync());
        Assert.Contains("Cancelled:false:false:true", states); // Hold-sourced, cancelled (not a no-show)
        Assert.Contains("Confirmed:true:false:false", states); // Direct, checked in
        Assert.Contains("Cancelled:false:true:false", states); // Direct, no-show
        Assert.Equal(await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" """), await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" WHERE "CancellationCutoffUtc" IS NULL AND "CancelledByStaffId" IS NULL AND "StaffCancellationReason" IS NULL"""));
        await context.Database.MigrateAsync(); // the whole chain, and today's model agrees with it
        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    public async Task The_database_refuses_a_cutoff_on_a_Hold_and_every_inconsistent_Staff_cancellation()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        var seed = await SeedAsync(CreateContext);
        var id = seed.DirectId;

        Assert.Equal((Refused, "CK_Reservations_CancellationCutoff"), await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "CancellationCutoffUtc" = now() WHERE "Id" = '{seed.HoldSourcedId}'"""));
        Assert.Null(await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "CancellationCutoffUtc" = "ConfirmedAtUtc" - interval '1 day' WHERE "Id" = '{id}'""")); // a Direct one passes, even a cutoff already past when it was booked
        Assert.Null(await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "CancellationCutoffUtc" = NULL WHERE "Id" = '{id}'"""));

        Assert.Equal((Refused, "CK_Reservations_StaffCancellation"), await RawAsync(_connectionString, CancelledByStaff(id, staff: "NULL")));
        Assert.Equal((Refused, "CK_Reservations_StaffCancellation"), await RawAsync(_connectionString, CancelledByStaff(id, reason: "NULL")));
        Assert.Equal((Refused, "CK_Reservations_StaffCancellation"), await RawAsync(_connectionString, CancelledByStaff(id, staff: "'00000000-0000-0000-0000-000000000000'")));
        Assert.Equal((Refused, "CK_Reservations_StaffCancellation"), await RawAsync(_connectionString, CancelledByStaff(id, reason: "'   '")));
        Assert.Equal(Refused, (await RawAsync(_connectionString, CancelledByStaff(id, status: "'Confirmed'")))?.SqlState); // refused (the cancellation constraint answers first)
        Assert.Equal(Refused, (await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "CheckedInAtUtc" = now(), "CheckedInByStaffId" = '{Guid.NewGuid()}', "CancelledByStaffId" = {StaffA}, "StaffCancellationReason" = 'x' WHERE "Id" = '{id}'"""))?.SqlState);
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "Reservations" WHERE "CancelledByStaffId" IS NOT NULL OR "StaffCancellationReason" IS NOT NULL"""));
        Assert.Null(await RawAsync(_connectionString, CancelledByStaff(id))); // the consistent one passes
        Assert.Equal((Refused, "CK_Reservations_StaffCancellation"), await RawAsync(_connectionString, EndedByNoShow(seed.UsdDirectId) + $""";UPDATE "Reservations" SET "CancelledByStaffId" = {StaffA}, "StaffCancellationReason" = 'x' WHERE "Id" = '{seed.UsdDirectId}'""")); // never both a no-show and a Staff cancellation
    }

    [Fact]
    public async Task Cancellation_policy_Down_is_refused_while_a_cutoff_or_a_Staff_cancellation_exists_and_cannot_pass_an_open_writer()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(CancellationMigration); // the migration under test is the latest here: a later migration's own Down would otherwise run (and commit) first
        var seed = await SeedAsync(CreateContext);
        async Task<(string Schema, string Data)> StateAsync() => (await CatalogAsync(), await ScalarAsync<string>("""SELECT md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")) FROM "Reservations" t"""));
        async Task RefusedAsync()
        {
            var before = await StateAsync();
            var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(NoShowMigration));
            Assert.Contains("Cannot downgrade AddReservationCancellationPolicy", refused.MessageText);
            Assert.Equal(before, await StateAsync()); // schema and data untouched
            Assert.Contains(CancellationMigration, await context.Database.GetAppliedMigrationsAsync());
        }

        // Only a snapshot.
        Assert.Null(await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "CancellationCutoffUtc" = now() WHERE "Id" = '{seed.DirectId}'"""));
        await RefusedAsync();
        Assert.Null(await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "CancellationCutoffUtc" = NULL WHERE "Id" = '{seed.DirectId}'"""));

        // Only a Staff cancellation.
        Assert.Null(await RawAsync(_connectionString, CancelledByStaff(seed.DirectId)));
        await RefusedAsync();
        Assert.Null(await RawAsync(_connectionString, $"""
            UPDATE "Reservations" SET "Status" = 'Confirmed', "CancelledAtUtc" = NULL, "CancellationReason" = NULL, "CancelledByStaffId" = NULL, "StaffCancellationReason" = NULL WHERE "Id" = '{seed.DirectId}';
            UPDATE "ReservationUnits" SET "CommitmentStatus" = 'Committed' WHERE "ReservationId" = '{seed.DirectId}'
            """));

        // A writer that has not committed makes Down fail at once (the table lock is NOWAIT), whatever the data says.
        await using var writer = new NpgsqlConnection(_connectionString);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var update = new NpgsqlCommand($"""UPDATE "Reservations" SET "CancellationCutoffUtc" = now() WHERE "Id" = '{seed.DirectId}'""", writer, transaction)) await update.ExecuteNonQueryAsync();
        var schemaBefore = await CatalogAsync();
        var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(NoShowMigration));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
        Assert.Equal(schemaBefore, await CatalogAsync());
        await transaction.CommitAsync();
        await RefusedAsync(); // the writer's row is now committed: refused for the data

        Assert.Null(await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "CancellationCutoffUtc" = NULL WHERE "Id" = '{seed.DirectId}'"""));
        await Migrator(context).MigrateAsync(NoShowMigration);
        Assert.DoesNotContain(CancellationMigration, await context.Database.GetAppliedMigrationsAsync());
        await Migrator(context).MigrateAsync(CancellationMigration); // and the chain goes forward again
    }
}
