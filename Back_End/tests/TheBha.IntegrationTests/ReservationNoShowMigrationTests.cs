using Microsoft.EntityFrameworkCore;
using Npgsql;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR10B: the same disposable-database harness as migration 34 (this is a partial of that class), for "AddReservationNoShow": the real chain up to migration 34 with synthetic reservations (one of them
/// checked in), Up keeps every row and adds only NULL columns, the database refuses every inconsistent no-show, and Down is refused while any no-show or approved deadline exists (schema and data untouched, also with a
/// writer that has not committed) and succeeds when none does.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string NoShowMigration = "20261129020406_AddReservationNoShow";
    private const string CancellationMigration = "20261129112117_AddReservationCancellationPolicy";
    private const string ConfirmedPlusMinute = "\"ConfirmedAtUtc\" + interval '1 minute'";

    private static string EndedByNoShow(Guid id, string status = "'Cancelled'", string at = ConfirmedPlusMinute, string cancelledAt = ConfirmedPlusMinute, string staff = "'7f1c0000-0000-4000-8000-000000000001'", string reason = "'guest unreachable'", string deadline = "\"ConfirmedAtUtc\"") =>
        $"""
        UPDATE "ReservationUnits" SET "CommitmentStatus" = 'Cancelled' WHERE "ReservationId" = '{id}';
        UPDATE "Reservations" SET "Status" = {status}, "CancelledAtUtc" = {cancelledAt}, "CancellationReason" = 'did not arrive',
            "NoShowAtUtc" = {at}, "NoShowByStaffId" = {staff}, "NoShowReason" = {reason}, "NoShowDeadlineUtc" = {deadline} WHERE "Id" = '{id}'
        """;

    private async Task<string> NoShowDigestAsync()
    {
        var parts = new List<string>
        {
            await ScalarAsync<string>("""SELECT coalesce(md5(string_agg((to_jsonb(t) - 'NoShowAtUtc' - 'NoShowByStaffId' - 'NoShowReason' - 'NoShowDeadlineUtc' - 'ArrivalDeadlineExtendedUntilUtc')::text, '|' ORDER BY "Id")), '') FROM "Reservations" t""")
        };
        foreach (var table in new[] { "ReservationUnits", "ReservationUnitNights", "RoomOccupancySegments", "FolioEntries", "ReservationArrivalEstimates" })
        {
            parts.Add(await ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY to_jsonb(t)::text)), '') FROM "{table}" t"""));
        }

        return string.Join('|', parts);
    }

    [Fact]
    public async Task No_show_Up_keeps_every_row_including_a_checked_in_one_and_adds_only_NULL_columns()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PrMigration);
        var seed = await SeedAsync(CreateContext);
        Assert.Null(await RawAsync(_connectionString, Set(seed.DirectId, "now()", $"'{Guid.NewGuid()}'"))); // a checked-in Direct
        Assert.Null(await RawAsync(_connectionString, $"""
            UPDATE "ReservationUnits" SET "CommitmentStatus" = 'Cancelled' WHERE "ReservationId" = '{seed.HoldSourcedId}';
            UPDATE "Reservations" SET "Status" = 'Cancelled', "CancelledAtUtc" = "ConfirmedAtUtc" + interval '1 minute', "CancellationReason" = 'changed plans' WHERE "Id" = '{seed.HoldSourcedId}'
            """)); // a cancelled Hold-sourced one; the others (a USD Direct, another property's) stay Confirmed
        var before = await NoShowDigestAsync();
        var shape = await ScalarAsync<string>("""SELECT string_agg("Status" || ':' || ("CheckedInAtUtc" IS NOT NULL)::text || ':' || ("SourceHoldId" IS NOT NULL)::text, ',' ORDER BY "Id") FROM "Reservations" """);

        await Migrator(context).MigrateAsync(NoShowMigration);

        Assert.Equal(before, await NoShowDigestAsync());
        Assert.Equal(shape, await ScalarAsync<string>("""SELECT string_agg("Status" || ':' || ("CheckedInAtUtc" IS NOT NULL)::text || ':' || ("SourceHoldId" IS NOT NULL)::text, ',' ORDER BY "Id") FROM "Reservations" """));
        Assert.Contains("Cancelled:false:true", shape); // Hold-sourced and cancelled
        Assert.Contains("Confirmed:true:false", shape); // Direct and checked in
        Assert.Equal(await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" """), await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" WHERE "NoShowAtUtc" IS NULL AND "NoShowByStaffId" IS NULL AND "NoShowReason" IS NULL AND "NoShowDeadlineUtc" IS NULL AND "ArrivalDeadlineExtendedUntilUtc" IS NULL"""));
        Assert.Equal([CancellationMigration, DigestMigration, ArrivalRequestsMigration, DecisionsMigration, PaymentMigration, ReferenceMigration, SweepIndexMigration, EvidenceMigration, UnrecordableMigration, PaidAtMigration, OnlineReviewMigration, WaitReasonMigration, CandidateIndexMigration, StoredLinkMigration, MerchantMigration, IpnObservationsMigration, EventSourceMigration, "20261226063119_AddRefundRequestApproval", "20261227003929_AddRefundCancellation"], await context.Database.GetPendingMigrationsAsync()); // only the later PR10C migration is left; the whole chain and today's model are checked in its own test
    }

    [Fact]
    public async Task The_database_refuses_every_inconsistent_no_show_and_a_no_show_beside_a_check_in()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        var seed = await SeedAsync(CreateContext);
        var id = seed.DirectId;
        const string Refused = "23514";

        Assert.Equal((Refused, "CK_Reservations_NoShow"), await RawAsync(_connectionString, EndedByNoShow(id, at: "NULL")));
        Assert.Equal((Refused, "CK_Reservations_NoShow"), await RawAsync(_connectionString, EndedByNoShow(id, staff: "NULL")));
        Assert.Equal((Refused, "CK_Reservations_NoShow"), await RawAsync(_connectionString, EndedByNoShow(id, reason: "NULL")));
        Assert.Equal((Refused, "CK_Reservations_NoShow"), await RawAsync(_connectionString, EndedByNoShow(id, deadline: "NULL")));
        Assert.Equal((Refused, "CK_Reservations_NoShow"), await RawAsync(_connectionString, EndedByNoShow(id, staff: "'00000000-0000-0000-0000-000000000000'")));
        Assert.Equal((Refused, "CK_Reservations_NoShow"), await RawAsync(_connectionString, EndedByNoShow(id, reason: "'   '")));
        Assert.Equal((Refused, "CK_Reservations_NoShow"), await RawAsync(_connectionString, EndedByNoShow(id, deadline: "\"ConfirmedAtUtc\" + interval '2 minutes'"))); // before its own deadline
        Assert.Equal((Refused, "CK_Reservations_NoShow"), await RawAsync(_connectionString, EndedByNoShow(id, cancelledAt: "\"ConfirmedAtUtc\" + interval '3 minutes'"))); // not the cancellation time
        Assert.Equal(Refused, (await RawAsync(_connectionString, EndedByNoShow(id, status: "'Confirmed'")))?.SqlState); // refused (the cancellation constraint answers first)
        Assert.Equal(Refused, (await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "CheckedInAtUtc" = now(), "CheckedInByStaffId" = '{Guid.NewGuid()}', "NoShowAtUtc" = now() WHERE "Id" = '{id}'"""))?.SqlState);
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" WHERE "NoShowAtUtc" IS NOT NULL"""));
        Assert.Null(await RawAsync(_connectionString, EndedByNoShow(id))); // the consistent one passes

        // And a check-in cannot be put on that now-cancelled row.
        Assert.Equal((Refused, "CK_Reservations_CheckIn"), await RawAsync(_connectionString, Set(id, "now()", $"'{Guid.NewGuid()}'")));
    }

    [Fact]
    public async Task No_show_Down_is_refused_while_a_no_show_or_an_approved_deadline_exists_and_cannot_pass_an_open_writer()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(NoShowMigration); // this test is about migration 35: the later one is applied in its own partial file
        var seed = await SeedAsync(CreateContext);
        Assert.Null(await RawAsync(_connectionString, EndedByNoShow(seed.DirectId)));
        var schema = await CatalogAsync();
        var data = await ScalarAsync<string>("""SELECT md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")) FROM "Reservations" t""");

        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PrMigration));
        Assert.Contains("Cannot downgrade AddReservationNoShow", refused.MessageText);
        Assert.Equal(schema, await CatalogAsync());
        Assert.Equal(data, await ScalarAsync<string>("""SELECT md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")) FROM "Reservations" t"""));
        Assert.Contains(NoShowMigration, await context.Database.GetAppliedMigrationsAsync());

        // Only an approved deadline (PR12's column) is just as protected.
        Assert.Null(await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "NoShowAtUtc" = NULL, "NoShowByStaffId" = NULL, "NoShowReason" = NULL, "NoShowDeadlineUtc" = NULL, "Status" = 'Confirmed', "CancelledAtUtc" = NULL, "CancellationReason" = NULL, "ArrivalDeadlineExtendedUntilUtc" = now() WHERE "Id" = '{seed.DirectId}'; UPDATE "ReservationUnits" SET "CommitmentStatus" = 'Committed' WHERE "ReservationId" = '{seed.DirectId}'"""));
        var deadlineSchema = await CatalogAsync();
        var deadlineData = await ScalarAsync<string>("""SELECT md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")) FROM "Reservations" t""");
        Assert.Contains("Cannot downgrade AddReservationNoShow", (await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PrMigration))).MessageText);
        Assert.Equal(deadlineSchema, await CatalogAsync());
        Assert.Equal(deadlineData, await ScalarAsync<string>("""SELECT md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")) FROM "Reservations" t"""));
        Assert.Contains(NoShowMigration, await context.Database.GetAppliedMigrationsAsync());

        // A writer that has not committed makes Down fail at once (the table lock is NOWAIT), whatever the data says.
        Assert.Null(await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = NULL WHERE "Id" = '{seed.DirectId}'"""));
        await using var writer = new NpgsqlConnection(_connectionString);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var update = new NpgsqlCommand($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = now() WHERE "Id" = '{seed.DirectId}'""", writer, transaction)) await update.ExecuteNonQueryAsync();
        var schemaBefore = await CatalogAsync();
        var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PrMigration));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
        Assert.Equal(schemaBefore, await CatalogAsync());
        await transaction.CommitAsync();
        Assert.Contains("Cannot downgrade AddReservationNoShow", (await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(PrMigration))).MessageText);

        Assert.Null(await RawAsync(_connectionString, $"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = NULL WHERE "Id" = '{seed.DirectId}'"""));
        await Migrator(context).MigrateAsync(PrMigration);
        Assert.DoesNotContain(NoShowMigration, await context.Database.GetAppliedMigrationsAsync());
        await Migrator(context).MigrateAsync(NoShowMigration); // and the chain goes forward again
    }
}
