using Microsoft.Extensions.DependencyInjection;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 PR17 P1A on PostgreSQL: the Property-scoped exception read. A Charge reaches a Property only through its attempt, so a second Property is a real second Property with its own hold and
/// attempt (cloned row for row, so every CHECK and key still holds). The rows are written with the domain types the store writes. Nothing registers the reader and nothing calls it but these tests.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed partial class PaymentExceptionQueueReaderTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Merchant = "merchant-synthetic";
    private const long Amount = 1_500_000;
    private static readonly Guid PropertyB = Guid.Parse("bbbbbbbb-0000-4000-8000-00000000000b");
    private int _next;

    private static DateTimeOffset T(int seconds) => FixedUtc.AddSeconds(seconds);

    // ---------- fixtures ----------

    /// <summary>Property A (the seed's) with one attempt, and Property B with its own hold and attempt cloned from it.</summary>
    private async Task<(Guid AttemptA, Guid AttemptB)> TwoPropertiesAsync()
    {
        await SeedAsync();
        var attemptA = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(), NewKey(), NewToken())).Attempt).AttemptId;
        var holdA = await ScalarAsync<Guid>($"""SELECT "HoldId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptA}' """);
        var (holdB, attemptB) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(
            $$"""
            INSERT INTO "Properties" ("Id","Name","Slug","Description","Address","City","Country","TimeZone","CheckInTime","CheckOutTime","IsActive","CreatedAt","UpdatedAt")
            VALUES ('{{PropertyB}}','Other','other-p1a',NULL,'2 Test St','Hue','Vietnam','Asia/Ho_Chi_Minh','14:00:00','12:00:00',true,now(),now());
            INSERT INTO "InventoryHolds" SELECT (jsonb_populate_record(NULL::"InventoryHolds", to_jsonb(s)
                || jsonb_build_object('Id','{{holdB}}','PropertyId','{{PropertyB}}','IdempotencyKeyHash',repeat('b',64)))).* FROM "InventoryHolds" s WHERE s."Id" = '{{holdA}}';
            INSERT INTO "PaymentAttempts" SELECT (jsonb_populate_record(NULL::"PaymentAttempts", to_jsonb(s)
                || jsonb_build_object('Id','{{attemptB}}','PropertyId','{{PropertyB}}','HoldId','{{holdB}}','ScopeHash',repeat('b',64),'KeyHash',repeat('c',64),'ProviderReference','ref-attempt-b'))).* FROM "PaymentAttempts" s WHERE s."Id" = '{{attemptA}}';
            """);
        Assert.Equal(PropertyB, await ScalarAsync<Guid>($"""SELECT "PropertyId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptB}' """));
        return (attemptA, attemptB);
    }

    private string NewTxn() => $"txn-{++_next}";

    private async Task<Guid> ChargeAsync(Guid? attemptId, DateTimeOffset createdAt, string txn, string? reference = null, PaymentReviewReason? review = null, Action<PaymentTransaction>? change = null)
    {
        await using var context = NewContext();
        var charge = PaymentTransaction.NewCharge(Guid.NewGuid(), FakeProvider, reference ?? $"ref-{txn}", txn, Amount, "VND", attemptId, createdAt);
        if (review is { } reason)
        {
            charge.MarkUnderReview(reason, createdAt.AddSeconds(1));
        }

        change?.Invoke(charge);
        context.PaymentTransactions.Add(charge);
        await context.SaveChangesAsync();
        return charge.Id;
    }

    private async Task EvidenceAsync(string provider, string txn, string reference, bool conflict, DateTimeOffset at)
    {
        await using var context = NewContext();
        var evidence = PaymentChargeEvidence.Record(Guid.NewGuid(), provider, txn, reference, Amount, "VND", Merchant, PaymentChargeReview.None, false, at);
        if (conflict)
        {
            Assert.True(evidence.MarkConflict(at.AddSeconds(2)));
        }

        context.PaymentChargeEvidence.Add(evidence);
        await context.SaveChangesAsync();
    }

    /// <summary>A Charge with its own evidence, which carries a conflict mark when asked.</summary>
    private async Task<Guid> WithEvidenceAsync(Guid? attemptId, DateTimeOffset createdAt, bool conflict, PaymentReviewReason? review = null, Action<PaymentTransaction>? change = null)
    {
        var txn = NewTxn();
        var id = await ChargeAsync(attemptId, createdAt, txn, null, review, change);
        await EvidenceAsync(FakeProvider, txn, $"ref-{txn}", conflict, createdAt);
        return id;
    }

    private async Task<PaymentExceptionPage> ReadAsync(Guid propertyId, int limit = 50, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        return await new PaymentExceptionQueueReader(context).ReadFirstPageAsync(propertyId, limit, CancellationToken.None);
    }

    private Task<string> ExpectedOrderAsync(IEnumerable<Guid> ids) =>
        ScalarAsync<string>($"""SELECT coalesce(string_agg("Id"::text, ',' ORDER BY "CreatedAtUtc", "Id"), '') AS "Value" FROM "PaymentTransactions" WHERE "Id" IN ({string.Join(",", ids.Select(id => $"'{id}'"))})""");

    private static string Order(PaymentExceptionPage page) => string.Join(",", page.Items.Select(item => item.ChargeId));

    private sealed class CommandLog : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { Commands.Add(command.CommandText); return result; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class TransactionLog : DbTransactionInterceptor
    {
        public int Started { get; private set; }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Every row of the three tables a Charge, its evidence or its attempt live in, plus the counts and attempt versions every payment test already watches.</summary>
    private async Task<string> SnapshotAsync() =>
        await ScalarAsync<string>(
            """
            SELECT (SELECT coalesce(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id"), '') FROM "PaymentTransactions" t) || '#'
                || (SELECT coalesce(string_agg(to_jsonb(e)::text, '|' ORDER BY "Id"), '') FROM "PaymentChargeEvidence" e) || '#'
                || (SELECT coalesce(string_agg(to_jsonb(a)::text, '|' ORDER BY "Id"), '') FROM "PaymentAttempts" a) AS "Value"
            """) + await WrittenAsync();

    // ---------- A1: the Property is the boundary ----------

    [Fact]
    public async Task Each_Property_gets_exactly_its_own_exceptions_and_a_charge_with_no_attempt_is_in_no_result()
    {
        var (attemptA, attemptB) = await TwoPropertiesAsync();
        var a1 = await WithEvidenceAsync(attemptA, T(10), conflict: false, PaymentReviewReason.NoStockLate);
        var a2 = await WithEvidenceAsync(attemptA, T(11), conflict: true);
        var b1 = await WithEvidenceAsync(attemptB, T(12), conflict: false, PaymentReviewReason.OutsideWindow);
        var b2 = await WithEvidenceAsync(attemptB, T(13), conflict: true);
        var unlinked = await WithEvidenceAsync(null, T(1), conflict: true, PaymentReviewReason.UnknownReference);

        var a = await ReadAsync(PropertyId);
        var b = await ReadAsync(PropertyB);

        Assert.Equal([a1, a2], a.Items.Select(item => item.ChargeId));
        Assert.All(a.Items, item => Assert.Equal(attemptA, item.AttemptId));
        Assert.Equal([b1, b2], b.Items.Select(item => item.ChargeId));
        Assert.All(b.Items, item => Assert.Equal(attemptB, item.AttemptId));
        Assert.DoesNotContain(unlinked, a.Items.Concat(b.Items).Select(item => item.ChargeId));
        Assert.False(a.HasMore);
        Assert.False(b.HasMore);

        var empty = await ReadAsync(Guid.NewGuid());
        Assert.Empty(empty.Items);
        Assert.False(empty.HasMore);
    }

    [Fact]
    public async Task An_empty_or_default_Property_and_a_limit_out_of_range_are_refused_before_any_command_is_sent()
    {
        var log = new CommandLog();
        var transactions = new TransactionLog();
        await Assert.ThrowsAsync<ArgumentException>(() => ReadAsync(Guid.Empty, 5, log, transactions));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReadAsync(PropertyId, 0, log, transactions));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReadAsync(PropertyId, IPaymentExceptionQueueReader.MaxPageSize + 1, log, transactions));
        Assert.Empty(log.Commands);
        Assert.Equal(0, transactions.Started);
    }

    [Fact]
    public async Task Rows_of_another_Property_and_attemptless_rows_cannot_move_HasMore_even_when_they_sort_first()
    {
        var (attemptA, attemptB) = await TwoPropertiesAsync();
        await WithEvidenceAsync(null, T(0), conflict: false, PaymentReviewReason.UnknownReference);
        foreach (var second in new[] { 1, 2, 3 })
        {
            await WithEvidenceAsync(attemptB, T(second), conflict: false, PaymentReviewReason.Mismatch);
        }

        var first = await WithEvidenceAsync(attemptA, T(10), conflict: false, PaymentReviewReason.SecondCharge);
        var second2 = await WithEvidenceAsync(attemptA, T(11), conflict: true);

        var exact = await ReadAsync(PropertyId, 2);
        Assert.Equal([first, second2], exact.Items.Select(item => item.ChargeId));
        Assert.False(exact.HasMore); // three rows of B and one with no attempt come before these two and still change nothing

        var third = await WithEvidenceAsync(attemptA, T(12), conflict: false, PaymentReviewReason.AttemptTerminal);
        var more = await ReadAsync(PropertyId, 2);
        Assert.Equal([first, second2], more.Items.Select(item => item.ChargeId));
        Assert.True(more.HasMore);
        Assert.Equal([first, second2, third], (await ReadAsync(PropertyId, 3)).Items.Select(item => item.ChargeId));
    }

    // ---------- A2: who is an item ----------

    [Fact]
    public async Task Only_charges_under_review_and_pending_charges_whose_own_evidence_is_marked_become_items_and_each_only_once()
    {
        var (attemptA, _) = await TwoPropertiesAsync();
        var review = await WithEvidenceAsync(attemptA, T(10), conflict: false, PaymentReviewReason.Mismatch);
        var reviewAndConflict = await WithEvidenceAsync(attemptA, T(11), conflict: true, PaymentReviewReason.SecondCharge);
        var pendingConflict = await WithEvidenceAsync(attemptA, T(12), conflict: true);

        // Never items: no mark, no evidence, a mark that belongs to another transaction, and the other dispositions.
        await WithEvidenceAsync(attemptA, T(13), conflict: false);
        await ChargeAsync(attemptA, T(14), NewTxn());
        var sameReference = NewTxn();
        await ChargeAsync(attemptA, T(15), sameReference, "ref-shared");
        await EvidenceAsync(FakeProvider, sameReference, "ref-shared", conflict: false, T(15));
        await EvidenceAsync(FakeProvider, NewTxn(), "ref-shared", conflict: true, T(16)); // evidence only, same reference, another transaction id
        var sameId = NewTxn();
        await ChargeAsync(attemptA, T(17), sameId);
        await EvidenceAsync(FakeProvider, sameId, $"ref-{sameId}", conflict: false, T(17));
        await EvidenceAsync("other-provider", sameId, $"ref-{sameId}", conflict: true, T(17)); // the same transaction id under another provider
        await WithEvidenceAsync(attemptA, T(18), conflict: true, change: charge => charge.MarkApplicable(T(19)));
        await WithEvidenceAsync(attemptA, T(20), conflict: true, change: charge => charge.MarkFailed(T(21)));
        var refunded = await WithEvidenceAsync(attemptA, T(22), conflict: false, PaymentReviewReason.NoStockLate);
        await using (var context = NewContext())
        {
            var charge = await context.PaymentTransactions.FindAsync(refunded);
            context.PaymentTransactions.Add(charge!.RequestRefund(Guid.NewGuid(), "refund-key-1", new string('a', 64), 1000, T(23))); // a Refund row of its own: its AttemptId is NULL, so the join drops it too and the Kind filter is a second guard
            await context.SaveChangesAsync();
        }

        // IPN triage rows (PR17A9-2) are not Charges and carry no Property: one with attempt A's own reference, one with a reference a Charge shares, must change nothing.
        var attemptReference = await ScalarAsync<string>($"""SELECT "ProviderReference" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptA}' """);
        await using (var context = NewContext())
        {
            foreach (var (hashChar, reference) in new[] { ('d', attemptReference), ('e', "ref-shared") })
            {
                context.PaymentIpnObservations.Add(new PaymentIpnObservation(
                    Guid.NewGuid(), FakeProvider, "ipn1:" + new string(hashChar, 64), new string(hashChar, 64), reference, "MERCHANT1", Amount, "00", "00", "14000001", null, PaymentIpnRelation.MerchantMismatch, T(24)));
            }

            await context.SaveChangesAsync();
        }

        var page = await ReadAsync(PropertyId);

        Assert.Equal(
            [
                new PaymentExceptionItem(review, attemptA, PaymentDisposition.UnderReview, PaymentReviewReason.Mismatch, false),
                new PaymentExceptionItem(reviewAndConflict, attemptA, PaymentDisposition.UnderReview, PaymentReviewReason.SecondCharge, true),
                new PaymentExceptionItem(pendingConflict, attemptA, PaymentDisposition.Pending, null, true),
                new PaymentExceptionItem(refunded, attemptA, PaymentDisposition.UnderReview, PaymentReviewReason.NoStockLate, false)
            ],
            page.Items);
        Assert.False(page.HasMore);
    }

    // ---------- A3: order, limit, read only, nothing wired ----------

    [Fact]
    public async Task The_order_is_creation_time_then_the_database_uuid_order_and_the_limit_is_applied_after_the_Property_filter()
    {
        var (attemptA, _) = await TwoPropertiesAsync();
        var ids = new List<Guid>();
        foreach (var second in new[] { 30, 20, 20, 20, 10 }) // inserted out of order, with a three-way tie
        {
            ids.Add(await WithEvidenceAsync(attemptA, T(second), conflict: false, PaymentReviewReason.Mismatch));
        }

        var expected = await ExpectedOrderAsync(ids);
        var all = await ReadAsync(PropertyId);
        Assert.Equal(expected, Order(all));
        Assert.Equal(expected, Order(await ReadAsync(PropertyId))); // stable on a second read

        var firstThree = await ReadAsync(PropertyId, 3);
        Assert.Equal(string.Join(",", expected.Split(',').Take(3)), Order(firstThree));
        Assert.True(firstThree.HasMore);
    }

    [Fact]
    public async Task The_read_sends_only_selects_opens_no_transaction_and_changes_no_row()
    {
        var (attemptA, attemptB) = await TwoPropertiesAsync();
        await WithEvidenceAsync(attemptA, T(10), conflict: false, PaymentReviewReason.NoStockLate);
        await WithEvidenceAsync(attemptA, T(11), conflict: true);
        await WithEvidenceAsync(attemptB, T(12), conflict: true);
        await WithEvidenceAsync(null, T(1), conflict: true, PaymentReviewReason.UnknownReference);
        var before = await SnapshotAsync();
        var log = new CommandLog();
        var transactions = new TransactionLog();

        var page = await ReadAsync(PropertyId, 50, log, transactions);

        Assert.Equal(2, page.Items.Count);
        Assert.NotEmpty(log.Commands);
        Assert.All(log.Commands, command => Assert.StartsWith("SELECT", command.TrimStart(), StringComparison.Ordinal));
        Assert.Equal(0, transactions.Started);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public void Only_the_one_Admin_route_resolves_the_reader_and_only_four_source_files_name_it_and_the_reader_stays_read_only()
    {
        // PR17 HTTP: the P1A "nothing registers it" invariant is replaced by "one registration, one caller". The reader is resolved as its port, per request scope, and nothing else registers the class itself.
        using (var scope = Factory.Services.CreateScope())
        {
            Assert.IsType<PaymentExceptionQueueReader>(scope.ServiceProvider.GetRequiredService<IPaymentExceptionQueueReader>());
        }

        Assert.Null(Factory.Services.GetService<PaymentExceptionQueueReader>());

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "Back_End", "src")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var sources = Directory.EnumerateFiles(Path.Combine(root.FullName, "Back_End", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToDictionary(path => path, File.ReadAllText);
        List<string> Naming(string text) => [.. sources.Where(source => source.Value.Contains(text, StringComparison.Ordinal)).Select(source => Path.GetFileName(source.Key)).Order(StringComparer.Ordinal)];
        // The port, the reader, the one DI line and the one controller: no worker, hosted service, recovery, reconciliation or second route names it. (The port name contains the class name, so both lists are alike.)
        string[] expected = ["AdminPaymentExceptionQueueController.cs", "InfrastructureServiceCollectionExtensions.cs", "PaymentExceptionQueue.cs", "PaymentExceptionQueueReader.cs"];
        Assert.Equal(expected, Naming("IPaymentExceptionQueueReader"));
        Assert.Equal(expected, Naming("PaymentExceptionQueueReader"));
        Assert.Equal(["AdminPaymentExceptionQueueController.cs", "StaffAccessEvaluator.cs"], Naming("StaffPermission.PaymentExceptionQueueRead")); // the attribute and the Manager mapping, nowhere else

        var reader = sources.Single(source => Path.GetFileName(source.Key) == "PaymentExceptionQueueReader.cs").Value;
        Assert.DoesNotContain("PaymentIpnObservations", reader, StringComparison.Ordinal);
        Assert.DoesNotContain("PaymentProviderEvents", reader, StringComparison.Ordinal);
        Assert.DoesNotContain("SaveChanges", reader, StringComparison.Ordinal);
    }
}
