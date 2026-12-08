using System.Collections.Concurrent;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16B CORRECTION-P2-INBOX-SWEEP-INDEX: the SQL that EF/Npgsql really emits for the sweep (the upper bound, the first page and a page deep behind a cursor) is run under EXPLAIN (ANALYZE, BUFFERS) with the same parameters, on a table
/// with many rows outside the predicate and many valid Received rows (some sharing one ReceivedAtUtc), after ANALYZE and with the planner's default settings. A bounded page must bound the work too: the order comes from the index, nothing is sorted or
/// scanned wide, no row is read and then filtered away, and a deep page does not read the stretch before its cursor. When <c>BHA_PLAN_EVIDENCE_DIR</c> is set the plans are also written there (text and a filtered summary), whatever the verdict.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentInboxSweepPlanTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string IndexName = "IX_PaymentProviderEvents_ReceivedAtUtc_Id_Received";
    private const int Processed = 60_000;
    private const int Rejected = 20_000;
    private const int Received = 30_000;
    private const int PageSize = 50;
    private const int DeepOffset = 20_000;

    private sealed record Captured(string Sql, NpgsqlParameter[] Parameters);

    private sealed class CaptureSelects : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<Captured> _commands = new();

        public Captured[] Commands => [.. _commands];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"PaymentProviderEvents\"", StringComparison.Ordinal))
            {
                _commands.Enqueue(new Captured(command.CommandText, [.. command.Parameters.Cast<NpgsqlParameter>().Select(parameter => parameter.Clone())]));
            }

            return ValueTask.FromResult(result);
        }
    }

    private async Task SeedAsync()
    {
        await Factory.ResetDatabaseAsync();
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        // Received rows come in groups of ten that share one instant, so the cursor has to be placed among equal timestamps.
        await using var insert = new NpgsqlCommand(
            $"""
            INSERT INTO "PaymentProviderEvents" ("Id", "Provider", "ProviderEventId", "ReceivedAtUtc", "SignatureValid", "PayloadHash", "ProcessingStatus", "ProviderReference")
            SELECT gen_random_uuid(), 'fake-test', 'p-' || n, timestamptz '2026-01-01 00:00:00+00' + (n * interval '7 seconds'), true, repeat('a', 64), 'Processed', 'ref-p-' || n FROM generate_series(1, {Processed}) n
            UNION ALL
            SELECT gen_random_uuid(), 'fake-test', 'x-' || n, timestamptz '2026-01-01 00:00:00+00' + (n * interval '11 seconds'), false, repeat('b', 64), 'Rejected', NULL FROM generate_series(1, {Rejected}) n
            UNION ALL
            SELECT gen_random_uuid(), 'fake-test', 'r-' || n, timestamptz '2026-01-01 00:00:00+00' + ((n / 10) * interval '13 seconds'), true, repeat('c', 64), 'Received', 'ref-r-' || n FROM generate_series(1, {Received}) n
            """, connection);
        insert.CommandTimeout = 120;
        await insert.ExecuteNonQueryAsync();
        await using var analyze = new NpgsqlCommand("""ANALYZE "PaymentProviderEvents" """, connection);
        await analyze.ExecuteNonQueryAsync();
    }

    private async Task<(string Name, string Text, JsonElement Plan)> ExplainAsync(string name, Captured captured)
    {
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        async Task<string> RunAsync(string options)
        {
            await using var command = new NpgsqlCommand($"EXPLAIN ({options}) {captured.Sql}", connection);
            foreach (var parameter in captured.Parameters)
            {
                command.Parameters.Add(parameter.Clone());
            }

            var text = new StringBuilder();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                text.AppendLine(reader.GetString(0));
            }

            return text.ToString();
        }

        var plain = await RunAsync("ANALYZE, BUFFERS");
        var json = await RunAsync("ANALYZE, BUFFERS, FORMAT JSON");
        return (name, plain, JsonDocument.Parse(json).RootElement[0]);
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement node)
    {
        yield return node;
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                foreach (var inner in Nodes(child))
                {
                    yield return inner;
                }
            }
        }
    }

    private static string Summary(string name, JsonElement root)
    {
        var plan = root.GetProperty("Plan");
        var builder = new StringBuilder($"== {name}: execution {root.GetProperty("Execution Time").GetDouble():F1} ms (informative only); planning buffers excluded{Environment.NewLine}");
        foreach (var node in Nodes(plan))
        {
            string Text(string property) => node.TryGetProperty(property, out var value) ? value.ToString() : "-";
            builder.AppendLine(
                $"  {Text("Node Type")} | index={Text("Index Name")} | cond={Text("Index Cond")} | filter={Text("Filter")} | removedByFilter={Text("Rows Removed by Filter")} | actualRows={Text("Actual Rows")} | sortKey={Text("Sort Key")} | hit={Text("Shared Hit Blocks")} read={Text("Shared Read Blocks")}");
        }

        return builder.ToString();
    }

    private static long Buffers(JsonElement root)
    {
        var plan = root.GetProperty("Plan");
        return plan.GetProperty("Shared Hit Blocks").GetInt64() + plan.GetProperty("Shared Read Blocks").GetInt64();
    }

    [Fact]
    public async Task The_sweep_queries_take_their_order_from_a_partial_index_and_a_deep_page_does_not_read_the_stretch_before_its_cursor()
    {
        await SeedAsync();
        var capture = new CaptureSelects();
        PaymentInboxKey bound;
        PaymentInboxKey deep;
        await using (var context = NewContext(capture))
        {
            var store = new PaymentProviderEventStore(context);
            bound = (await store.ReadUpperBoundAsync(CancellationToken.None))!;
            _ = await store.ReadReceivedAsync(null, bound, PageSize, CancellationToken.None);
        }

        await using (var cursorContext = NewContext())
        {
            await using var connection = new NpgsqlConnection(Factory.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"""SELECT "ReceivedAtUtc", "Id" FROM "PaymentProviderEvents" WHERE "ProcessingStatus" = 'Received' AND "SignatureValid" ORDER BY "ReceivedAtUtc", "Id" OFFSET {DeepOffset} LIMIT 1""", connection);
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            deep = new PaymentInboxKey(new DateTimeOffset(reader.GetFieldValue<DateTime>(0), TimeSpan.Zero), reader.GetGuid(1));
        }

        await using (var context = NewContext(capture))
        {
            _ = await new PaymentProviderEventStore(context).ReadReceivedAsync(deep, bound, PageSize, CancellationToken.None);
        }

        Assert.Equal(3, capture.Commands.Length);
        var plans = new[] { await ExplainAsync("upper bound", capture.Commands[0]), await ExplainAsync("first page", capture.Commands[1]), await ExplainAsync("deep page", capture.Commands[2]) };

        var counts = await ScalarAsync<string>(
            """SELECT string_agg("ProcessingStatus" || '/' || "SignatureValid" || '=' || c, ', ' ORDER BY "ProcessingStatus") AS "Value" FROM (SELECT "ProcessingStatus", "SignatureValid", count(*) c FROM "PaymentProviderEvents" GROUP BY 1, 2) t""");
        var summary = new StringBuilder($"rows by group: {counts}; page size {PageSize}; deep cursor after {DeepOffset} Received rows{Environment.NewLine}");
        foreach (var (name, text, plan) in plans)
        {
            summary.AppendLine(Summary(name, plan));
            summary.AppendLine($"  total buffers (hit+read) = {Buffers(plan)}");
            if (Environment.GetEnvironmentVariable("BHA_PLAN_EVIDENCE_DIR") is { Length: > 0 } directory)
            {
                await File.WriteAllTextAsync(Path.Combine(directory, $"plan-{name.Replace(' ', '-')}.txt"), "-- SQL emitted by EF/Npgsql:\n" + capture.Commands[Array.IndexOf(plans, (name, text, plan))].Sql + "\n\n" + text);
            }
        }

        if (Environment.GetEnvironmentVariable("BHA_PLAN_EVIDENCE_DIR") is { Length: > 0 } evidence)
        {
            await File.WriteAllTextAsync(Path.Combine(evidence, "plan-summary.txt"), summary.ToString());
        }

        foreach (var (name, _, plan) in plans)
        {
            var nodes = Nodes(plan.GetProperty("Plan")).ToArray();
            var types = nodes.Select(node => node.GetProperty("Node Type").GetString()).ToArray();
            Assert.True(types.All(type => type is not ("Sort" or "Incremental Sort" or "Seq Scan" or "Bitmap Heap Scan")), $"{name}: sorted or scanned wide: {string.Join(", ", types)}\n{summary}");
            var scan = Assert.Single(nodes, node => node.TryGetProperty("Index Name", out var index) && index.GetString() == IndexName);
            Assert.True(!scan.TryGetProperty("Rows Removed by Filter", out var removed) || removed.GetInt64() == 0, $"{name}: rows were read and filtered away\n{summary}");
        }

        var (first, deepBuffers) = (Buffers(plans[1].Plan), Buffers(plans[2].Plan));
        Assert.True(deepBuffers <= first * 2 + 10, $"a deep page touched {deepBuffers} buffers against {first} for the first\n{summary}");
        Assert.InRange(first, 1, 200);
        Assert.True(Nodes(plans[2].Plan.GetProperty("Plan")).Any(node => node.TryGetProperty("Index Cond", out var cond) && cond.GetString()!.Contains("Id", StringComparison.Ordinal) && cond.GetString()!.Contains("ReceivedAtUtc", StringComparison.Ordinal)), $"the deep page's index condition does not carry the cursor\n{summary}");
    }
}
