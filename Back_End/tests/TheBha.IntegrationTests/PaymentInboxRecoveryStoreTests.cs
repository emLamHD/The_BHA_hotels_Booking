using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16B P2 on PostgreSQL: the inbox recovery reads only what the database holds. A notification is taken in by one scope (and one fake gateway), then a NEW host, scope and a fake built only from a fixture look up the stored
/// reference with no notification sent again. The lookup happens with no advisory lock and no open transaction, a row that cannot be looked up does not stop the rest, a failure or a cancellation loses nothing, and no row, attempt, charge,
/// booking, folio or outbox row changes whatever the provider says.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentInboxRecoveryStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private static readonly DateTimeOffset FirstAt = DateTimeOffset.Parse("2026-12-09T03:00:00Z");

    private async Task InsertAsync(int n, string eventId, string? reference, DateTimeOffset at, string provider = "fake-test", string status = "Received", bool signatureValid = true)
    {
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await InsertAsync(connection, null, n, eventId, reference, at, provider, status, signatureValid);
    }

    private static async Task InsertAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, int n, string eventId, string? reference, DateTimeOffset at, string provider = "fake-test", string status = "Received", bool signatureValid = true)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO "PaymentProviderEvents" ("Id", "Provider", "ProviderEventId", "ReceivedAtUtc", "SignatureValid", "PayloadHash", "ProcessingStatus", "ProviderReference")
            VALUES (@id, @provider, @event, @at, @valid, repeat('a', 64), @status, @reference)
            """, connection, transaction);
        command.Parameters.AddWithValue("id", Guid.Parse($"00000000-0000-0000-0000-{n:D12}"));
        command.Parameters.AddWithValue("provider", provider);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("at", at);
        command.Parameters.AddWithValue("valid", signatureValid);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("reference", (object?)reference ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private Task<string> InboxAsync() =>
        ScalarAsync<string>(
            """
            SELECT coalesce(string_agg(to_jsonb(e)::text, '|' ORDER BY "Id"), '') AS "Value" FROM "PaymentProviderEvents" e
            """);

    private async Task<PaymentInboxRecoveryBatch> RecoverAsync(FakeReferenceLookupGateway gateway, PaymentInboxCursor? sweep = null, int size = 50, CancellationToken cancellationToken = default)
    {
        await using var context = NewContext();
        return await new PaymentInboxRecovery(new PaymentProviderEventStore(context), [gateway]).RecoverAsync(sweep, size, cancellationToken);
    }

    /// <summary>One whole sweep: starts without a cursor and continues with each batch's cursor until the batch says the sweep is finished.</summary>
    private async Task<List<PaymentInboxLookup>> SweepAsync(FakeReferenceLookupGateway gateway, int size)
    {
        var all = new List<PaymentInboxLookup>();
        PaymentInboxCursor? cursor = null;
        for (var guard = 0; guard < 50; guard++)
        {
            var batch = await RecoverAsync(gateway, cursor, size);
            all.AddRange(batch.Lookups);
            if (batch.Finished)
            {
                return all;
            }

            cursor = batch.Next;
        }

        throw new InvalidOperationException("The sweep never finished.");
    }

    [Fact]
    public async Task After_a_restart_a_new_host_looks_up_the_stored_references_from_the_database_alone_without_a_notification_and_changes_nothing()
    {
        await Factory.ResetDatabaseAsync();
        var intake = new FakeNotificationGateway();
        var (bodyA, headersA) = intake.Signed("evt_a", "Ref.Mixed_A");
        var (bodyB, headersB) = intake.Signed("evt_b", "ref_b");
        var clockBefore = Factory.Clock.UtcNow; // the clock is shared by the whole collection: put back what was there
        Factory.Clock.UtcNow = FirstAt;
        try
        {
            await using var context = NewContext();
            var inbox = new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock);
            Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await inbox.ReceiveAsync(bodyA, headersA, CancellationToken.None));
            Factory.Clock.UtcNow = FirstAt.AddSeconds(1); // two instants: the order of the two rows is the order they arrived in, not a tie broken by a random id
            Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await inbox.ReceiveAsync(bodyB, headersB, CancellationToken.None));
        }
        finally
        {
            Factory.Clock.UtcNow = clockBefore;
        }

        await InsertAsync(9, "evt_old", null, FirstAt.AddDays(-1)); // written before the reference was kept
        var stored = await InboxAsync();
        var written = await WrittenAsync();
        var verifications = intake.Queries;

        // The "restart": nothing of the first scope survives but the database. The fake knows only its own fixture.
        var fixture = new Dictionary<string, GatewayReferenceStatus>
        {
            ["Ref.Mixed_A"] = FakeReferenceLookupGateway.Paid("Ref.Mixed_A", "txn_a"),
            ["ref_b"] = new("ref_b", [], null)
        };
        var lookup = new FakeReferenceLookupGateway(Factory.ConnectionString, fixture);
        using var host = Host(
            enableDirect: false,
            configure: builder => builder.ConfigureServices(services =>
            {
                services.AddSingleton<IPaymentGateway>(lookup);
                services.AddScoped<IPaymentInboxReader>(provider => new PaymentProviderEventStore(provider.GetRequiredService<TheBhaDbContext>()));
                services.AddScoped(provider => new PaymentInboxRecovery(provider.GetRequiredService<IPaymentInboxReader>(), provider.GetServices<IPaymentGateway>()));
            }));
        await using var scope = host.Services.CreateAsyncScope();

        var batch = await scope.ServiceProvider.GetRequiredService<PaymentInboxRecovery>().RecoverAsync(null, 10, CancellationToken.None);

        Assert.Equal(["evt_old", "evt_a", "evt_b"], batch.Lookups.Select(item => item.Entry.ProviderEventId));
        Assert.Equal(
            [PaymentInboxLookupOutcome.MissingReference, PaymentInboxLookupOutcome.Looked, PaymentInboxLookupOutcome.Looked],
            batch.Lookups.Select(item => item.Outcome));
        Assert.Equal(["Ref.Mixed_A", "ref_b"], lookup.Calls); // the reference exactly as the notification named it; nothing guessed for the old row
        Assert.Equal(fixture["Ref.Mixed_A"], batch.Lookups[1].Status);
        Assert.Equal(verifications, intake.Queries);
        Assert.All(lookup.Probes, probe => Assert.Equal((0L, 0L), probe)); // no advisory lock and no open transaction while the provider is asked
        Assert.Equal(stored, await InboxAsync()); // every row, byte for byte: still Received, no attempt
        Assert.Equal(written, await WrittenAsync());
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentAttempts" """));
    }

    [Fact]
    public async Task A_batch_goes_on_past_rows_it_cannot_look_up_visits_every_row_once_in_a_stable_order_and_reads_only_authenticated_Received_rows()
    {
        await Factory.ResetDatabaseAsync();
        await InsertAsync(1, "e1", "ref_1", FirstAt);
        await InsertAsync(2, "e2", null, FirstAt); // same instant as the first: the id breaks the tie
        await InsertAsync(3, "e3", "ref_3", FirstAt, provider: "unknown-provider");
        await InsertAsync(4, "e4", "ref_4", FirstAt.AddSeconds(1));
        await InsertAsync(5, "e5", "ref_5", FirstAt.AddSeconds(2));
        await InsertAsync(6, "processed", "ref_6", FirstAt, status: "Processed");
        await InsertAsync(7, "ignored", "ref_7", FirstAt, status: "Ignored");
        await InsertAsync(8, "rejected", "ref_8", FirstAt, status: "Rejected", signatureValid: false);
        var stored = await InboxAsync();
        var gateway = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>())
        {
            // a row that fails does not stop the ones after it
            BeforeAnswer = (reference, _) => reference == "ref_4" ? throw new PaymentGatewayUnavailableException() : Task.CompletedTask
        };

        var seen = await SweepAsync(gateway, size: 2);

        Assert.Equal(["e1", "e2", "e3", "e4", "e5"], seen.Select(item => item.Entry.ProviderEventId));
        Assert.Equal(
            [
                PaymentInboxLookupOutcome.Looked, PaymentInboxLookupOutcome.MissingReference, PaymentInboxLookupOutcome.NoGateway, PaymentInboxLookupOutcome.Unavailable, PaymentInboxLookupOutcome.Looked
            ],
            seen.Select(item => item.Outcome));
        Assert.Equal(["ref_1", "ref_4", "ref_5"], gateway.Calls);
        Assert.Equal(stored, await InboxAsync());
    }

    [Fact]
    public async Task A_temporary_failure_loses_no_row_and_a_later_run_looks_it_up()
    {
        await Factory.ResetDatabaseAsync();
        await InsertAsync(1, "e1", "ref_1", FirstAt);
        var stored = await InboxAsync();
        var failing = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>()) { BeforeAnswer = (_, _) => throw new TimeoutException() };

        var first = await RecoverAsync(failing);

        Assert.Equal(PaymentInboxLookupOutcome.Unavailable, Assert.Single(first.Lookups).Outcome);
        Assert.Equal(stored, await InboxAsync());

        var healthy = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus> { ["ref_1"] = FakeReferenceLookupGateway.Paid("ref_1", "txn_1") });
        var second = await RecoverAsync(healthy);

        Assert.Equal(PaymentInboxLookupOutcome.Looked, Assert.Single(second.Lookups).Outcome);
        Assert.Equal(stored, await InboxAsync()); // a successful lookup is still only an input: the row stays Received
    }

    [Fact]
    public async Task The_callers_cancellation_during_a_lookup_is_raised_and_leaves_every_row_as_it_was()
    {
        await Factory.ResetDatabaseAsync();
        await InsertAsync(1, "e1", "ref_1", FirstAt);
        await InsertAsync(2, "e2", "ref_2", FirstAt.AddSeconds(1));
        var stored = await InboxAsync();
        using var caller = new CancellationTokenSource();
        var gateway = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>())
        {
            BeforeAnswer = async (_, token) =>
            {
                await caller.CancelAsync();
                await Task.Delay(Timeout.Infinite, token); // an adapter that honours the token
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RecoverAsync(gateway, cancellationToken: caller.Token));

        Assert.Equal(["ref_1"], gateway.Calls); // the second row was never asked
        Assert.Equal(stored, await InboxAsync());
        var again = await RecoverAsync(new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>()));
        Assert.Equal(2, again.Lookups.Count(item => item.Outcome == PaymentInboxLookupOutcome.Looked));
    }

    private FakeReferenceLookupGateway LookupOf() => new(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>());

    private async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> HoldInsertAsync(int n, string eventId, string reference, DateTimeOffset at)
    {
        var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync();
        await InsertAsync(connection, transaction, n, eventId, reference, at);
        return (connection, transaction);
    }

    private static string[] Events(PaymentInboxRecoveryBatch batch) => batch.Lookups.Select(item => item.Entry.ProviderEventId).ToArray();

    /// <summary>
    /// Row A is written by a second connection and stays UNCOMMITTED while the first page is read, so the page ends on B, a key after A's. A is then committed and sits BEHIND the cursor. The running sweep does not read it (its range was fixed at its
    /// start); the next sweep, started with no cursor, looks it up, with no notification sent again, and every row is still Received after all the lookups. Each step awaits the one before it: no sleeps.
    /// </summary>
    private async Task AssertTheNextSweepReadsARowThatCommittedBehindTheCursorAsync(DateTimeOffset aAt, DateTimeOffset bAt, DateTimeOffset cAt)
    {
        await Factory.ResetDatabaseAsync();
        await InsertAsync(2, "e_b", "ref_b", bAt);
        await InsertAsync(3, "e_c", "ref_c", cAt);
        var gateway = LookupOf();
        PaymentInboxRecoveryBatch firstPage;
        var (connection, transaction) = await HoldInsertAsync(1, "e_a", "ref_a", aAt);
        await using (connection)
        {
            await using (transaction)
            {
                Assert.Equal(2L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentProviderEvents" """)); // A is really not visible to another connection yet
                firstPage = await RecoverAsync(gateway, size: 1);
                await transaction.CommitAsync(); // A now exists behind the cursor
            }
        }

        Assert.Equal(["e_b"], Events(firstPage));
        Assert.False(firstPage.Finished);
        var stored = await InboxAsync();

        var secondPage = await RecoverAsync(gateway, firstPage.Next, size: 1); // the same sweep goes on
        Assert.Equal(["e_c"], Events(secondPage));
        Assert.True(secondPage.Finished);
        Assert.Null(secondPage.Next); // no cursor left to hold on to
        Assert.Equal(["ref_b", "ref_c"], gateway.Calls); // the running sweep never saw A

        var nextSweep = await SweepAsync(gateway, size: 1);

        Assert.Equal(["e_a", "e_b", "e_c"], nextSweep.Select(item => item.Entry.ProviderEventId));
        Assert.Equal(["ref_b", "ref_c", "ref_a", "ref_b", "ref_c"], gateway.Calls); // A looked up now; B and C, still Received, looked up again
        Assert.Equal(stored, await InboxAsync()); // every row byte for byte: no sweep changed any row
        Assert.Equal(3L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentProviderEvents" WHERE "ProcessingStatus" = 'Received' """));
    }

    [Fact]
    public async Task A_row_that_commits_behind_the_cursor_with_an_earlier_timestamp_is_looked_up_by_the_next_sweep_and_not_lost() =>
        await AssertTheNextSweepReadsARowThatCommittedBehindTheCursorAsync(FirstAt.AddSeconds(5), FirstAt.AddSeconds(10), FirstAt.AddSeconds(20));

    [Fact]
    public async Task A_row_that_commits_behind_the_cursor_with_the_same_timestamp_and_an_id_before_it_is_looked_up_by_the_next_sweep_and_not_lost() =>
        await AssertTheNextSweepReadsARowThatCommittedBehindTheCursorAsync(FirstAt, FirstAt, FirstAt.AddSeconds(20)); // ids 1 < 2: A sorts before B, and PostgreSQL orders uuids by their bytes

    [Fact]
    public async Task Rows_that_arrive_after_a_sweep_started_do_not_stretch_it_and_the_next_sweep_reads_them_and_asks_again_about_the_rows_still_Received()
    {
        await Factory.ResetDatabaseAsync();
        await InsertAsync(2, "e_b", "ref_b", FirstAt.AddSeconds(10));
        await InsertAsync(3, "e_c", "ref_c", FirstAt.AddSeconds(20));
        var gateway = LookupOf();

        var firstPage = await RecoverAsync(gateway, size: 1);
        await InsertAsync(4, "e_d", "ref_d", FirstAt.AddSeconds(30)); // a key beyond the bound this sweep fixed
        var secondPage = await RecoverAsync(gateway, firstPage.Next, size: 2); // room for D: only the sweep's own bound keeps it out

        Assert.Equal(["e_b"], Events(firstPage));
        Assert.Equal(["e_c"], Events(secondPage));
        Assert.True(secondPage.Finished); // finished at the bound: D is not in this sweep
        Assert.Equal(["ref_b", "ref_c"], gateway.Calls);
        var stored = await InboxAsync();

        var nextSweep = await SweepAsync(gateway, size: 10);

        Assert.Equal(["e_b", "e_c", "e_d"], nextSweep.Select(item => item.Entry.ProviderEventId));
        Assert.Equal(["ref_b", "ref_c", "ref_b", "ref_c", "ref_d"], gateway.Calls);
        Assert.Equal(stored, await InboxAsync());
    }
}
