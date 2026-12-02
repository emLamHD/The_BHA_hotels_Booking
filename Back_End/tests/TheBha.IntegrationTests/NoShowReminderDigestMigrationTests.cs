using Microsoft.EntityFrameworkCore;
using Npgsql;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR11F: the same disposable-database harness for "AddNoShowReminderDigest": the real chain up to migration 36 with outbox events and deliveries, Up keeps every row and adds only the empty members table, and
/// Down is refused while a member row OR a digest outbox event exists (schema and data untouched, also with a writer that has not committed, on either table) and succeeds when none does. Nothing is deleted to make Down pass.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string DigestMigration = "20261130131059_AddNoShowReminderDigest";
    private const string ArrivalRequestsMigration = "20261202081640_AddReservationArrivalRequests";
    private const string DecisionsMigration = "20261202205401_AddArrivalRequestDecisions";

    private static string DigestEventSql(Guid id, string type, Guid property, string status = "Pending") =>
        $"""INSERT INTO "EmailOutboxEvents" ("Id","EventType","SchemaVersion","PropertyId","Payload","Status","FanoutAttempts","NextAttemptAtUtc","CreatedAtUtc"{(status == "Completed" ? ",\"CompletedAtUtc\"" : string.Empty)}) VALUES ('{id}','{type}',1,'{property}',jsonb_build_object('x',1),'{status}',0,now(),now(){(status == "Completed" ? ",now()" : string.Empty)})""";

    private static string DigestMemberSql(Guid source, Guid digest, Guid property) =>
        $"""INSERT INTO "NoShowReminderDigestMembers" ("SourceEventId","DigestEventId","PropertyId","ReservationId","DeadlineUtc","CreatedAtUtc") VALUES ('{source}','{digest}','{property}','{Guid.NewGuid()}',now(),now())""";

    private async Task<string> OutboxFingerprintAsync() =>
        await ScalarAsync<string>("""SELECT (SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")), '') FROM "EmailOutboxEvents" t) || '/' || (SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(d)::text, '|' ORDER BY "Id")), '') FROM "EmailOutboxDeliveries" d)""");

    [Fact]
    public async Task Digest_Up_keeps_every_outbox_row_and_adds_only_the_empty_members_table_and_today_s_model_agrees()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(CancellationMigration);
        var seed = await SeedAsync(CreateContext);
        Guid source = Guid.NewGuid(), done = Guid.NewGuid(), other = Guid.NewGuid();
        Assert.Null(await RawAsync(_connectionString, DigestEventSql(source, "ReservationNoShowReviewDue", seed.PropertyId)));
        Assert.Null(await RawAsync(_connectionString, DigestEventSql(done, "ReservationNoShowReviewDue", seed.PropertyId, "Completed")));
        Assert.Null(await RawAsync(_connectionString, DigestEventSql(other, "ReservationConfirmed", seed.OtherPropertyId)));
        var before = await OutboxFingerprintAsync();
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_name = 'NoShowReminderDigestMembers'"""));

        await Migrator(context).MigrateAsync(DigestMigration);

        Assert.Equal(before, await OutboxFingerprintAsync()); // every outbox row is as it was
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_name = 'NoShowReminderDigestMembers'"""));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM "NoShowReminderDigestMembers" """));
        await context.Database.MigrateAsync(); // the whole chain, and today's model agrees with it
        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        // The constraints are the migration's own: a second digest for a source and another Property's scope are refused by the database.
        Guid digest = Guid.NewGuid(), digestTwo = Guid.NewGuid();
        Assert.Null(await RawAsync(_connectionString, DigestEventSql(digest, "ReservationNoShowReviewDigest", seed.PropertyId)));
        Assert.Null(await RawAsync(_connectionString, DigestEventSql(digestTwo, "ReservationNoShowReviewDigest", seed.PropertyId)));
        Assert.Null(await RawAsync(_connectionString, DigestMemberSql(source, digest, seed.PropertyId)));
        Assert.Equal("23505", (await RawAsync(_connectionString, DigestMemberSql(source, digestTwo, seed.PropertyId)))?.SqlState);
        Assert.Equal("23503", (await RawAsync(_connectionString, DigestMemberSql(done, digest, seed.OtherPropertyId)))?.SqlState);
    }

    [Fact]
    public async Task Digest_Down_is_refused_while_a_member_or_a_digest_event_exists_cannot_pass_an_open_writer_on_either_table_and_succeeds_when_clean()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(DigestMigration); // the digest is the latest migration under test: a later migration's own Down would otherwise run (and commit) before the one that refuses
        var seed = await SeedAsync(CreateContext);
        async Task<(string Schema, string Outbox)> StateAsync() => (await CatalogAsync(), await OutboxFingerprintAsync());
        async Task RefusedAsync()
        {
            var before = await StateAsync();
            var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(CancellationMigration));
            Assert.Contains("Cannot downgrade AddNoShowReminderDigest", refused.MessageText);
            Assert.Equal(before, await StateAsync()); // schema and data untouched
            Assert.Contains(DigestMigration, await context.Database.GetAppliedMigrationsAsync());
        }

        // A member (and so, necessarily, its digest event).
        Guid source = Guid.NewGuid(), digest = Guid.NewGuid();
        Assert.Null(await RawAsync(_connectionString, DigestEventSql(source, "ReservationNoShowReviewDue", seed.PropertyId, "Completed")));
        Assert.Null(await RawAsync(_connectionString, DigestEventSql(digest, "ReservationNoShowReviewDigest", seed.PropertyId)));
        Assert.Null(await RawAsync(_connectionString, DigestMemberSql(source, digest, seed.PropertyId)));
        await RefusedAsync();

        // Only a digest outbox event, no member (a digest the collector made whose members are gone, or one written by hand).
        Assert.Null(await RawAsync(_connectionString, """DELETE FROM "NoShowReminderDigestMembers" """));
        await RefusedAsync();
        Assert.Null(await RawAsync(_connectionString, $"""DELETE FROM "EmailOutboxEvents" WHERE "Id" = '{digest}'"""));

        // A writer that has not committed makes Down fail at once (both tables are locked NOWAIT, the members table first), whatever the data says.
        foreach (var (table, insert) in new[]
        {
            ("EmailOutboxEvents", DigestEventSql(Guid.NewGuid(), "ReservationConfirmed", seed.PropertyId)),
            ("NoShowReminderDigestMembers", string.Empty)
        })
        {
            if (table == "NoShowReminderDigestMembers")
            {
                // A member needs a digest event to point at: write that first (committed), then hold an uncommitted member.
                var other = Guid.NewGuid();
                Assert.Null(await RawAsync(_connectionString, DigestEventSql(other, "ReservationNoShowReviewDigest", seed.PropertyId)));
                await using var memberWriter = new NpgsqlConnection(_connectionString);
                await memberWriter.OpenAsync();
                await using var memberTransaction = await memberWriter.BeginTransactionAsync();
                await using (var command = new NpgsqlCommand(DigestMemberSql(source, other, seed.PropertyId), memberWriter, memberTransaction)) await command.ExecuteNonQueryAsync();
                var memberSchema = await CatalogAsync();
                var memberBlocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(CancellationMigration));
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, memberBlocked.SqlState);
                Assert.Equal(memberSchema, await CatalogAsync());
                await memberTransaction.RollbackAsync();
                Assert.Null(await RawAsync(_connectionString, $"""DELETE FROM "EmailOutboxEvents" WHERE "Id" = '{other}'"""));
                continue;
            }

            await using var writer = new NpgsqlConnection(_connectionString);
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(insert, writer, transaction)) await command.ExecuteNonQueryAsync();
            var schemaBefore = await CatalogAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(CancellationMigration));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(schemaBefore, await CatalogAsync());
            await transaction.RollbackAsync();
        }

        // Clean now: Down succeeds, the table is gone, every outbox row is as it is, and the chain goes forward again.
        var outbox = await OutboxFingerprintAsync();
        await Migrator(context).MigrateAsync(CancellationMigration);
        Assert.DoesNotContain(DigestMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_name = 'NoShowReminderDigestMembers'"""));
        Assert.Equal(outbox, await OutboxFingerprintAsync());
        await Migrator(context).MigrateAsync(DigestMigration);
        Assert.Contains(DigestMigration, await context.Database.GetAppliedMigrationsAsync());
    }
}
