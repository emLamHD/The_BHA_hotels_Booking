using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16A on PostgreSQL: the internal inbox intake (no HTTP) with a test-only gateway. A valid notification is one Received row; a replay and a concurrent pair change nothing and make no second row; a notification that is not
/// authentic, or has no storable id, writes nothing and never opens a connection; a failure that is not the inbox's own unique index is raised, never answered as a duplicate. Observable signals only (the tables, a barrier before the INSERT), no sleeps.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentNotificationIntakeStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string InboxInsert = "INSERT INTO \"PaymentProviderEvents\"";
    private static readonly DateTimeOffset FirstAt = DateTimeOffset.Parse("2026-12-09T03:00:00Z");

    private async Task<PaymentNotificationIntakeStatus> ReceiveAsync(FakeNotificationGateway gateway, byte[] body, IReadOnlyDictionary<string, string> headers, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        return await new PaymentNotificationIntake(gateway, new PaymentProviderEventStore(context), Factory.Clock).ReceiveAsync(body, headers, CancellationToken.None);
    }

    private Task<long> RowsAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentProviderEvents" """);

    private Task<string> RowsTextAsync() =>
        ScalarAsync<string>(
            """
            SELECT coalesce(string_agg("ProviderEventId" || '|' || "PayloadHash" || '|' || to_char("ReceivedAtUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') || '|' || "ProcessingStatus" || '|' || "SignatureValid"::text || '|' || coalesce("AttemptId"::text, 'NULL') || '|' || coalesce("ProviderReference", 'NULL'), ';' ORDER BY "ProviderEventId"), '') AS "Value"
            FROM "PaymentProviderEvents"
            """);

    private static string HashOf(byte[] body) => Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();

    private async Task<T> AtAsync<T>(DateTimeOffset at, Func<Task<T>> run)
    {
        var before = Factory.Clock.UtcNow;
        Factory.Clock.UtcNow = at;
        try
        {
            return await run();
        }
        finally
        {
            Factory.Clock.UtcNow = before;
        }
    }

    [Fact]
    public async Task A_valid_notification_makes_exactly_one_Received_row_with_the_hash_of_its_bytes_and_the_clock_time_and_touches_no_money_booking_folio_or_outbox_table()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var written = await WrittenAsync();

        var status = await AtAsync(FirstAt, () => ReceiveAsync(gateway, body, headers));

        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, status);
        Assert.Equal($"evt_one|{HashOf(body)}|2026-12-09T03:00:00.000000|Received|true|NULL|ref_synthetic", await RowsTextAsync());
        Assert.Equal(written, await WrittenAsync());
        Assert.Equal(0, gateway.Queries);
        var stored = await ScalarAsync<string>("""SELECT to_jsonb(e)::text AS "Value" FROM "PaymentProviderEvents" e""");
        Assert.DoesNotContain(headers[FakeNotificationGateway.SignatureHeader], stored);
        Assert.Contains("ref_synthetic", stored); // the authenticated reference is the one thing of the body that is kept, exactly as received
        Assert.DoesNotContain(System.Text.Encoding.UTF8.GetString(body), stored);
    }

    [Fact]
    public async Task A_wrong_signature_or_an_altered_body_is_rejected_writes_nothing_and_opens_no_connection()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var (otherBody, otherHeaders) = new FakeNotificationGateway().Signed("evt_one"); // signed with another key
        var altered = (byte[])body.Clone();
        altered[^2] ^= 1; // one bit of the signed bytes
        var opens = new CountingConnections();

        Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(gateway, otherBody, otherHeaders, opens));
        Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(gateway, altered, headers, opens));
        Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(gateway, body, new Dictionary<string, string>(), opens));

        Assert.Equal((0L, 0), (await RowsAsync(), opens.Opened));
        Assert.Equal(0, gateway.Queries);
    }

    [Fact]
    public async Task A_signed_notification_with_a_missing_blank_padded_control_or_oversized_event_id_is_rejected_and_writes_nothing()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var opens = new CountingConnections();

        foreach (var eventId in new string?[] { null, "", "   ", " evt_one", "evt_one ", "evt\none", new string('e', 129) })
        {
            var (body, headers) = gateway.Signed(eventId);
            Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(gateway, body, headers, opens));
        }

        Assert.Equal((0L, 0), (await RowsAsync(), opens.Opened));
        var (longest, longestHeaders) = gateway.Signed(new string('e', 128));
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await ReceiveAsync(gateway, longest, longestHeaders));
        Assert.Equal(1L, await RowsAsync());
    }

    [Fact]
    public async Task The_gateway_authenticates_before_any_database_connection_exists()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var opens = new CountingConnections();
        var openedWhenVerified = -1;
        gateway.OnVerify = () => openedWhenVerified = opens.Opened;
        var (body, headers) = gateway.Signed("evt_one");

        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await ReceiveAsync(gateway, body, headers, opens));

        Assert.Equal(0, openedWhenVerified);
        Assert.True(opens.Opened > 0);
    }

    [Fact]
    public async Task A_replay_in_sequence_is_a_duplicate_and_leaves_the_first_row_as_it_was_even_with_another_body_and_a_later_clock()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var (changed, changedHeaders) = gateway.Signed("evt_one", "ref_other"); // valid signature, same id, other bytes and other reference
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await AtAsync(FirstAt, () => ReceiveAsync(gateway, body, headers)));
        var first = await RowsTextAsync();
        var written = await WrittenAsync();

        var same = await AtAsync(FirstAt.AddHours(5), () => ReceiveAsync(gateway, body, headers));
        var other = await AtAsync(FirstAt.AddHours(6), () => ReceiveAsync(gateway, changed, changedHeaders));

        Assert.Equal((PaymentNotificationIntakeStatus.Duplicate, PaymentNotificationIntakeStatus.DuplicateHashAndReferenceDiffer), (same, other));
        Assert.Equal(first, await RowsTextAsync());
        Assert.Equal((1L, written), (await RowsAsync(), await WrittenAsync()));
    }

    [Fact]
    public async Task A_replay_is_classified_by_what_differs_from_the_committed_row_and_never_changes_it()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await AtAsync(FirstAt, () => ReceiveAsync(gateway, body, headers)));
        var first = await RowsTextAsync();
        var (otherBytes, otherBytesHeaders) = gateway.Signed("evt_one", "ref_synthetic", note: "redelivery"); // same reference, other bytes

        var hashOnly = await ReceiveAsync(gateway, otherBytes, otherBytesHeaders);
        gateway.ReferenceOverride = "ref_other";
        var referenceOnly = await ReceiveAsync(gateway, body, headers); // the very same bytes, another authenticated reference
        var both = await ReceiveAsync(gateway, otherBytes, otherBytesHeaders);
        gateway.ReferenceOverride = null;
        var exact = await ReceiveAsync(gateway, body, headers);

        Assert.Equal(
            [PaymentNotificationIntakeStatus.DuplicateHashDiffers, PaymentNotificationIntakeStatus.DuplicateReferenceDiffers, PaymentNotificationIntakeStatus.DuplicateHashAndReferenceDiffer, PaymentNotificationIntakeStatus.Duplicate],
            [hashOnly, referenceOnly, both, exact]);
        Assert.Equal(first, await RowsTextAsync());
        Assert.Equal(1L, await RowsAsync());
    }

    [Fact]
    public async Task Two_requests_with_one_event_id_at_once_make_one_row_one_accepted_and_one_duplicate()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");
        var barrier = new BeforeInsertBarrier(2);

        var outcomes = await Task.WhenAll(ReceiveAsync(gateway, body, headers, barrier), ReceiveAsync(gateway, body, headers, barrier));

        Assert.Equal([PaymentNotificationIntakeStatus.Accepted, PaymentNotificationIntakeStatus.Duplicate], outcomes.Order().ToArray());
        Assert.Equal(2, barrier.Reached);
        var row = await RowsTextAsync();
        Assert.StartsWith($"evt_one|{HashOf(body)}|", row);
        Assert.EndsWith("|Received|true|NULL|ref_synthetic", row);
        Assert.Equal(1L, await RowsAsync());
    }

    [Fact]
    public async Task A_unique_violation_of_another_constraint_is_raised_not_answered_as_a_duplicate()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");

        var raised = await Assert.ThrowsAsync<DbUpdateException>(() => ReceiveAsync(gateway, body, headers, new FailInsert(UniqueViolation("PK_PaymentProviderEvents"))));

        Assert.IsType<PostgresException>(raised.InnerException);
        Assert.Equal(0L, await RowsAsync());
    }

    [Fact]
    public async Task A_violation_of_the_inbox_index_with_no_committed_row_behind_it_is_raised_not_answered_as_a_duplicate()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");

        await Assert.ThrowsAsync<DbUpdateException>(() => ReceiveAsync(gateway, body, headers, new FailInsert(UniqueViolation("IX_PaymentProviderEvents_Provider_ProviderEventId"))));

        Assert.Equal(0L, await RowsAsync());
    }

    [Fact]
    public async Task A_failure_after_the_insert_is_raised_not_answered_as_accepted_and_the_retry_finds_the_committed_row_as_a_duplicate()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_one");

        var raised = await Assert.ThrowsAnyAsync<Exception>(() => ReceiveAsync(gateway, body, headers, new FailAfterInsert()));

        // One statement is its own transaction (EF opens none), so the row is committed although the caller saw an error: the provider's retry is the duplicate.
        Assert.Contains("injected: the answer was lost", raised.ToString());
        Assert.Equal(1L, await RowsAsync());
        Assert.Equal(PaymentNotificationIntakeStatus.Duplicate, await ReceiveAsync(gateway, body, headers));
        Assert.Equal(1L, await RowsAsync());
    }

    [Fact]
    public async Task The_reference_is_kept_exactly_and_a_signed_notification_without_a_storable_reference_is_rejected_and_writes_nothing()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var opens = new CountingConnections();

        foreach (var reference in new string?[] { null, "", "   ", " ref_1", "ref_1 ", "ref\n1", new string('r', 65) })
        {
            var (body, headers) = gateway.Signed("evt_bad", reference);
            Assert.Equal(PaymentNotificationIntakeStatus.Rejected, await ReceiveAsync(gateway, body, headers, opens));
        }

        Assert.Equal((0L, 0), (await RowsAsync(), opens.Opened));
        var exact = "MixedCase.Ref_1-" + new string('Z', 48);
        var (kept, keptHeaders) = gateway.Signed("evt_exact", exact);
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await ReceiveAsync(gateway, kept, keptHeaders));
        Assert.Equal(exact, await ScalarAsync<string>("""SELECT "ProviderReference" AS "Value" FROM "PaymentProviderEvents" """));
    }

    [Fact]
    public async Task A_replay_never_gives_a_row_written_before_the_reference_existed_a_reference()
    {
        await Factory.ResetDatabaseAsync();
        await using (var connection = new NpgsqlConnection(Factory.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO "PaymentProviderEvents" ("Id", "Provider", "ProviderEventId", "ReceivedAtUtc", "SignatureValid", "PayloadHash", "ProcessingStatus")
                VALUES (gen_random_uuid(), 'fake-test', 'evt_old', '2026-12-01T00:00:00Z', true, repeat('a', 64), 'Received')
                """, connection);
            await insert.ExecuteNonQueryAsync();
        }

        var old = await RowsTextAsync();
        var gateway = new FakeNotificationGateway();
        var (body, headers) = gateway.Signed("evt_old", "ref_late");

        Assert.Equal(PaymentNotificationIntakeStatus.DuplicateHashAndReferenceDiffer, await AtAsync(FirstAt, () => ReceiveAsync(gateway, body, headers)));

        Assert.Equal(old, await RowsTextAsync());
        Assert.EndsWith("|Received|true|NULL|NULL", old);
    }

    [Fact]
    public async Task Two_requests_with_one_event_id_and_different_references_at_once_keep_one_row_whole_from_one_of_them()
    {
        await Factory.ResetDatabaseAsync();
        var gateway = new FakeNotificationGateway();
        var (bodyA, headersA) = gateway.Signed("evt_one", "ref_a");
        var (bodyB, headersB) = gateway.Signed("evt_one", "ref_b");
        var barrier = new BeforeInsertBarrier(2);

        var outcomes = await Task.WhenAll(ReceiveAsync(gateway, bodyA, headersA, barrier), ReceiveAsync(gateway, bodyB, headersB, barrier));

        Assert.Equal([PaymentNotificationIntakeStatus.Accepted, PaymentNotificationIntakeStatus.DuplicateHashAndReferenceDiffer], outcomes.Order().ToArray());
        Assert.Equal(1L, await RowsAsync());
        var row = (await RowsTextAsync()).Split('|');
        Assert.Contains((row[1], row[^1]), new[] { (HashOf(bodyA), "ref_a"), (HashOf(bodyB), "ref_b") }); // hash and reference come from the same request
    }

    private static PostgresException UniqueViolation(string constraint) =>
        new("injected: duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: constraint);

    private sealed class CountingConnections : DbConnectionInterceptor
    {
        private int _opened;

        public int Opened => Volatile.Read(ref _opened);

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _opened);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Holds every INSERT of the inbox until all participants have reached theirs, so the two really race for the unique index.</summary>
    private sealed class BeforeInsertBarrier(int participants) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reached;

        public int Reached => Volatile.Read(ref _reached);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith(InboxInsert, StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _reached) == participants)
                {
                    _all.TrySetResult();
                }

                await _all.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }

            return result;
        }
    }

    private sealed class FailInsert(Exception failure) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.StartsWith(InboxInsert, StringComparison.Ordinal) ? throw failure : ValueTask.FromResult(result);
    }

    private sealed class FailAfterInsert : DbCommandInterceptor
    {
        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) =>
            command.CommandText.StartsWith(InboxInsert, StringComparison.Ordinal) ? throw new InvalidOperationException("injected: the answer was lost") : ValueTask.FromResult(result);
    }
}
