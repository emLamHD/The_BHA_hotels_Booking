using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 reconciliation candidate index ("AddPaymentReconciliationCandidateIndex", migration 48): the same disposable-database harness. Up adds exactly one partial B-tree on ("ExpiresAtUtc", "Id") over the reader's five statuses, in the
/// migration's own transaction, and changes no row; the reader pages the same before and after and can use the index for both of its statements; Down drops exactly that index and Up can run again; a failure after CREATE INDEX has run and before COMMIT leaves
/// neither the index nor the history row, and the same Up then succeeds; a same-named index that already exists makes Up fail closed. The last test records what Up does to writers (the deployment gate's input). Synthetic rows only; the foreign keys are skipped
/// for the seed (no Properties or Holds here), the CHECKs still run.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string CandidateIndexMigration = "20261216071239_AddPaymentReconciliationCandidateIndex";
    private const string CandidateIndexName = "IX_PaymentAttempts_ExpiresAtUtc_Id_Candidates";
    private static readonly DateTimeOffset CandidateAsOf = DateTimeOffset.Parse("2026-12-16T09:00:00Z");
    private static readonly string[] CandidateStatuses = ["Initiated", "AwaitingPayment", "Expired", "Cancelled", "Failed"];

    /// <summary>Attempts numbered <paramref name="from"/>..<paramref name="to"/>: the seven statuses in turn, expiries sharing values in pairs, some before the 168 h window and some after the instant asked about.</summary>
    private static string SeedAttemptsSql(int from, int to) =>
        $"""
        SET session_replication_role = replica;
        INSERT INTO "PaymentAttempts" ("Id","PropertyId","HoldId","ReservationId","CustomerAccountId","GuestAccessTokenHash","ScopeHash","KeyHash","RequestFingerprint","Option","CurrencyCode","TotalAmount","PayableAmount","RulesVersion","Provider","ProviderReference","ProviderSessionRef","Status","ObservedPaidTotal","ObservedAtUtc","ExpiresAtUtc","CreatedAtUtc","UpdatedAtUtc","Version")
        SELECT md5('a' || i)::uuid, '10000000-0000-0000-0000-000000000001', md5('h' || i)::uuid, CASE WHEN st = 'Confirmed' THEN md5('r' || i)::uuid END, NULL, md5('g1' || i) || md5('g2' || i),
               md5('s1' || i) || md5('s2' || i), md5('k1' || i) || md5('k2' || i), md5('f1' || i) || md5('f2' || i), 'Full', 'VND', 1000000, 1000000, 1, 'synthetic', 'ref_' || i, CASE WHEN st = 'Initiated' THEN NULL ELSE 'sess_' || i END,
               st, NULL, NULL, ex, ex - interval '15 minutes', ex - interval '14 minutes', 0
        FROM (SELECT i, (ARRAY['Initiated','AwaitingPayment','Confirmed','Expired','Cancelled','Failed','NeedsReview'])[1 + i % 7] AS st,
                      timestamptz '2026-12-16 09:00:00+00' - ((i / 2) % 1500) * interval '1 minute' - CASE WHEN i % 5 = 0 THEN interval '200 hours' ELSE interval '0' END + CASE WHEN i % 11 = 0 THEN interval '30 hours' ELSE interval '0' END AS ex
              FROM generate_series({from}, {to}) i) q
        """;

    private Task SeedAttemptsAsync(int count) => ExecuteOnAsync(_connectionString, SeedAttemptsSql(1, count));

    private Task<string> AttemptRowsAsync() =>
        ScalarAsync<string>("""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")), '') FROM "PaymentAttempts" t""");

    /// <summary>The candidate index as the catalog describes it (one line), or "absent": name, access method, valid, ready, live, unique, key columns in order, predicate.</summary>
    private static string CandidateIndexSql =>
        $"""
        SELECT coalesce((SELECT c.relname || '|' || am.amname || '|' || i.indisvalid::text || '|' || i.indisready::text || '|' || i.indislive::text || '|' || i.indisunique::text || '|' || i.indnkeyatts || '|'
                                || (SELECT string_agg(a.attname, ',' ORDER BY k.ord) FROM unnest(i.indkey::int2[]) WITH ORDINALITY k(attnum, ord) JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum) || '|'
                                || coalesce(pg_get_expr(i.indpred, i.indrelid), '')
                         FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_am am ON am.oid = c.relam
                         WHERE i.indrelid = '"PaymentAttempts"'::regclass AND c.relname = '{CandidateIndexName}'), 'absent')
        """;

    private Task<string> CandidateIndexAsync() => ScalarAsync<string>(CandidateIndexSql);

    private Task<long> HistoryCountAsync() => ScalarAsync<long>($"""SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{CandidateIndexMigration}'""");

    private Task<long> CandidateIndexCountAsync() =>
        ScalarAsync<long>($"""SELECT count(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'PaymentAttempts' AND indexname = '{CandidateIndexName}'""");

    /// <summary>Every page of one pass through the real reader (the pages are the ids and expiries in the order read).</summary>
    private async Task<List<string>> ReaderPassAsync(int limit)
    {
        var pages = new List<string>();
        PaymentReconciliationCandidateKey? after = null;
        while (true)
        {
            await using var context = CreateContext();
            var page = await new PaymentReconciliationCandidateReader(context).ReadAsync(CandidateAsOf, after, limit, CancellationToken.None);
            pages.Add(string.Join(';', page.Select(candidate => $"{candidate.AttemptId}@{candidate.ExpiresAtUtc:O}")));
            if (page.Count < limit) return pages;
            after = page[^1].Key;
        }
    }

    [Fact]
    public async Task CandidateIndex_Up_adds_exactly_one_valid_partial_btree_in_order_keeps_every_row_and_the_reader_pages_stay_the_same()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(WaitReasonMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {WaitReasonMigration}");
        await SeedAttemptsAsync(3000);
        var rows = await AttemptRowsAsync();
        var catalogBefore = await CatalogItemsAsync();
        var pagesBefore = await ReaderPassAsync(7);
        Assert.True(pagesBefore.Count > 50 && pagesBefore.Sum(page => page.Length == 0 ? 0 : page.Split(';').Length) > 300); // a real pass: many pages, hundreds of candidates, ties on one expiry
        Assert.Equal("absent", await CandidateIndexAsync());

        await Migrator(context).MigrateAsync(CandidateIndexMigration);

        var catalogAfter = await CatalogItemsAsync();
        Assert.Empty(catalogBefore.Except(catalogAfter)); // nothing was removed or changed
        var added = catalogAfter.Except(catalogBefore).ToArray();
        var item = Assert.Single(added); // exactly one new catalog entry: the index
        Assert.StartsWith($"idx|CREATE INDEX \"{CandidateIndexName}\" ON public.\"PaymentAttempts\" USING btree (\"ExpiresAtUtc\", \"Id\") WHERE ", item);
        var index = (await CandidateIndexAsync()).Split('|');
        Assert.Equal([CandidateIndexName, "btree", "true", "true", "true", "false", "2", "ExpiresAtUtc,Id"], index[..8]); // valid, ready, live, not unique, two key columns in this order
        foreach (var status in CandidateStatuses) Assert.Contains($"'{status}'", index[8]);
        Assert.DoesNotContain("Confirmed", index[8]);
        Assert.DoesNotContain("NeedsReview", index[8]);
        Assert.Equal(1, await HistoryCountAsync());
        Assert.Equal(CandidateIndexMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.Equal(rows, await AttemptRowsAsync());
        Assert.Equal(pagesBefore, await ReaderPassAsync(7)); // the same pages, in the same order, with the same cursors
        Assert.False(context.Database.HasPendingModelChanges()); // the migration and the model agree
    }

    [Fact]
    public async Task CandidateIndex_can_serve_both_statements_of_the_reader()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(CandidateIndexMigration);
        await SeedAttemptsAsync(3000);
        await ExecuteOnAsync(_connectionString, """ANALYZE "PaymentAttempts" """);
        const string Select = """SELECT t."Id", t."Provider", t."ProviderReference", t."Status", t."ExpiresAtUtc" FROM (SELECT * FROM "PaymentAttempts" WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed') AND "ExpiresAtUtc" <= timestamptz '2026-12-16 09:00:00+00' AND "ExpiresAtUtc" > timestamptz '2026-12-09 09:00:00+00'""";
        const string Order = """) AS t ORDER BY t."ExpiresAtUtc", t."Id" LIMIT 50""";
        var first = $"{Select}{Order}";
        var cursor = $"{Select} AND (\"ExpiresAtUtc\", \"Id\") > (timestamptz '2026-12-15 09:00:00+00', '00000000-0000-0000-0000-000000000000'::uuid){Order}";

        foreach (var statement in new[] { first, cursor })
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"SET enable_seqscan = off; SET enable_bitmapscan = off; EXPLAIN {statement}", connection);
            var lines = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync()) while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
            Assert.Contains(lines, line => line.Contains($"Index Scan using \"{CandidateIndexName}\"", StringComparison.Ordinal)); // the reader's WHERE implies the index predicate, for the first page and for a page after a cursor
        }
    }

    [Fact]
    public async Task CandidateIndex_Down_drops_exactly_that_index_and_Up_runs_again()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(WaitReasonMigration);
        await SeedAttemptsAsync(3000);
        var catalogBefore = await CatalogItemsAsync();
        var rows = await AttemptRowsAsync();
        var pages = await ReaderPassAsync(7);
        await Migrator(context).MigrateAsync(CandidateIndexMigration);
        var catalogUp = await CatalogItemsAsync();
        var indexUp = await CandidateIndexAsync();

        await Migrator(context).MigrateAsync(WaitReasonMigration); // Down

        Assert.Equal(catalogBefore, await CatalogItemsAsync()); // the schema is exactly as before
        Assert.Equal("absent", await CandidateIndexAsync());
        Assert.Equal(0, await HistoryCountAsync());
        Assert.Equal(WaitReasonMigration, (await context.Database.GetAppliedMigrationsAsync()).Last());
        Assert.Equal(rows, await AttemptRowsAsync());
        Assert.Equal(pages, await ReaderPassAsync(7));

        await Migrator(context).MigrateAsync(CandidateIndexMigration); // and Up again

        Assert.Equal(catalogUp, await CatalogItemsAsync());
        Assert.Equal(indexUp, await CandidateIndexAsync());
        Assert.Equal(1, await HistoryCountAsync());
        Assert.Equal(rows, await AttemptRowsAsync());
        Assert.Equal(pages, await ReaderPassAsync(7));
    }

    [Fact]
    public async Task CandidateIndex_a_failure_after_CREATE_INDEX_and_before_COMMIT_leaves_neither_the_index_nor_the_history_row_and_the_same_Up_then_succeeds()
    {
        await using var setup = CreateContext();
        await Migrator(setup).MigrateAsync(WaitReasonMigration);
        await SeedAttemptsAsync(3000);
        var catalogBefore = await CatalogItemsAsync();
        var rows = await AttemptRowsAsync();
        var pages = await ReaderPassAsync(7);

        // The fault is injected at the history INSERT, which the migrator runs in the same transaction right after the DDL: the probe below runs on that very transaction, so it proves the CREATE INDEX had executed when the failure came.
        var fault = new FailAtHistoryInsert();
        await using (var failing = new TheBhaDbContext(new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(_connectionString, npgsql => npgsql.MigrationsAssembly("TheBha.Infrastructure")).AddInterceptors(fault).Options))
        {
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => Migrator(failing).MigrateAsync(CandidateIndexMigration));
            Assert.Contains("injected failure", failure.ToString());
        }

        Assert.True(fault.Injected);
        Assert.StartsWith($"{CandidateIndexName}|btree|true|true|true|false|2|ExpiresAtUtc,Id|", fault.IndexInsideTransaction); // the DDL had run, inside the open transaction
        // From an independent connection, after the failed attempt:
        Assert.Equal("absent", await CandidateIndexAsync());
        Assert.Equal(0, await CandidateIndexCountAsync());
        Assert.Equal(0, await HistoryCountAsync());
        Assert.Equal(WaitReasonMigration, (await setup.Database.GetAppliedMigrationsAsync()).Last());
        Assert.Equal(catalogBefore, await CatalogItemsAsync()); // the baseline indexes and everything else, untouched
        Assert.Equal(rows, await AttemptRowsAsync());
        Assert.Equal(pages, await ReaderPassAsync(7));

        await using var rerun = CreateContext();
        await Migrator(rerun).MigrateAsync(CandidateIndexMigration); // the same Up, the approved path, no cleanup in between

        Assert.Equal(1, await CandidateIndexCountAsync());
        Assert.StartsWith($"{CandidateIndexName}|btree|true|true|true|false|2|ExpiresAtUtc,Id|", await CandidateIndexAsync());
        Assert.Equal(1, await HistoryCountAsync());
        Assert.Equal(rows, await AttemptRowsAsync());
        Assert.Equal(pages, await ReaderPassAsync(7));
    }

    [Fact]
    public async Task CandidateIndex_a_same_named_index_that_already_exists_makes_Up_fail_closed_and_stays_as_it_was()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(WaitReasonMigration);
        await ExecuteOnAsync(_connectionString, $"""CREATE INDEX "{CandidateIndexName}" ON "PaymentAttempts" ("CreatedAtUtc")""");
        var catalogBefore = await CatalogItemsAsync();

        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(CandidateIndexMigration));

        Assert.Equal("42P07", refused.SqlState); // relation already exists: nothing was skipped and nothing was recorded
        Assert.Equal(0, await HistoryCountAsync());
        Assert.Equal(catalogBefore, await CatalogItemsAsync()); // the existing index is untouched
        Assert.StartsWith($"{CandidateIndexName}|btree|true|true|true|false|1|CreatedAtUtc|", await CandidateIndexAsync());
    }

    [Fact]
    public async Task CandidateIndex_Up_waits_for_an_open_writer_and_a_writer_that_arrives_meanwhile_waits_behind_it()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(WaitReasonMigration);
        await SeedAttemptsAsync(100);

        await using var open = new NpgsqlConnection(_connectionString);
        await open.OpenAsync();
        await using var transaction = await open.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand(SeedAttemptsSql(900_001, 900_001).Replace("SET session_replication_role", "SET LOCAL session_replication_role"), open, transaction)) await insert.ExecuteNonQueryAsync();

        var up = Task.Run(async () => { await using var migrating = CreateContext(); await Migrator(migrating).MigrateAsync(CandidateIndexMigration); });
        await WaitForAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND query LIKE 'CREATE INDEX%' AND wait_event_type = 'Lock'", 1); // the build waits for the writer that has the table open
        Assert.False(up.IsCompleted);

        var arriving = Task.Run(() => ExecuteOnAsync(_connectionString, SeedAttemptsSql(900_002, 900_002)));
        await WaitForAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND query LIKE '%INSERT INTO \"PaymentAttempts\"%' AND wait_event_type = 'Lock'", 1); // and a new writer queues behind the waiting build
        Assert.False(arriving.IsCompleted);
        Assert.Equal("absent", await CandidateIndexAsync());

        await transaction.CommitAsync(); // the open writer finishes: the build runs, then the queued writer goes through
        await up;
        await arriving;

        Assert.StartsWith($"{CandidateIndexName}|btree|true|true|true|false|2|ExpiresAtUtc,Id|", await CandidateIndexAsync());
        Assert.Equal(1, await HistoryCountAsync());
        Assert.Equal(102L, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentAttempts" """));
    }

    private async Task WaitForAsync(string countSql, long atLeast)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await ScalarAsync<long>(countSql) < atLeast)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Not reached within 30 s: {countSql}");
            await Task.Delay(100);
        }
    }

    /// <summary>Throws at the migration history INSERT of the candidate index, after reading the index through the same transaction the DDL ran in.</summary>
    private sealed class FailAtHistoryInsert : DbCommandInterceptor
    {
        public bool Injected { get; private set; }
        public string? IndexInsideTransaction { get; private set; }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Inject(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Inject(command);
            return new ValueTask<InterceptionResult<int>>(result);
        }

        private void Inject(DbCommand command)
        {
            if (!command.CommandText.Contains("INSERT INTO \"__EFMigrationsHistory\"", StringComparison.Ordinal) || !command.CommandText.Contains(CandidateIndexMigration, StringComparison.Ordinal)) return;
            using var probe = command.Connection!.CreateCommand();
            probe.Transaction = command.Transaction;
            probe.CommandText = CandidateIndexSql;
            IndexInsideTransaction = (string?)probe.ExecuteScalar();
            Injected = true;
            throw new InvalidOperationException("injected failure after CREATE INDEX, before COMMIT");
        }
    }
}
