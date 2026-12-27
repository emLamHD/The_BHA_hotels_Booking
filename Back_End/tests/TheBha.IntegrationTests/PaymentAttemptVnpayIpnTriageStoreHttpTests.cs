using System.Data.Common;
using System.Net;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-2: the triage store keeps an authentic IPN that did not match an attempt's merchant, on PostgreSQL. Every evidence comes out of the real authenticator (signed by <see cref="VnpayIpnBoundSupport"/>, read through the real reader or, where a relation must change under
/// the same callback, through a counting reader), never from a constructor: nothing outside the assembly can make one. Every call uses a new database scope. Rows are read back from a new scope. Two request that race are held at the INSERT by a barrier; a writer that has not committed holds the
/// index, and the store must wait for it. The store is built here and nowhere else: no host resolves it. Every code, key, host and address is made up.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string OrphanTxnRef = "bha0123456789abcdef0123456789abcdef";
    private const string OrphanReference = "bha_0123456789abcdef0123456789abcdef";
    private static DateTimeOffset T1 => FixedUtc.AddHours(1);
    private static DateTimeOffset T2 => FixedUtc.AddHours(2);

    /// <summary>A callback for a reference no attempt has: A's merchant, signed with A's key, edited before it is signed.</summary>
    private static string OrphanRaw(Action<List<KeyValuePair<string, string>>>? change = null, string key = KeyA, string tmnCode = MerchantA)
    {
        var fields = VnpayIpnBoundSupport.Fields(tmnCode, OrphanTxnRef, "1500000");
        change?.Invoke(fields);
        return VnpayIpnBoundSupport.Raw(fields, key);
    }

    private static void SetField(List<KeyValuePair<string, string>> fields, string name, string value)
    {
        fields.RemoveAll(field => field.Key == name);
        fields.Add(new(name, value));
    }

    private async Task<VnpayIpnAuthenticEvidence> AuthenticEvidenceAsync(string raw)
    {
        var (result, _) = await IpnAsync(BoundMerchants(), raw);
        return Assert.IsType<VnpayIpnAuthenticEvidence>(result.Evidence);
    }

    private async Task<PaymentIpnObservationOutcome> KeepAsync(VnpayIpnAuthenticEvidence? evidence, DateTimeOffset? at = null, params IInterceptor[] interceptors)
    {
        if (at is { } instant)
        {
            Factory.Clock.UtcNow = instant;
        }

        await using var context = NewContext(interceptors); // a new scope for every call
        return await new PaymentIpnObservationStore(context, Factory.Clock).RecordAsync(IpnProvider, evidence!, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
    }

    /// <summary>Every row as the database holds it, plus its xmin: a row that was updated, even to the same values, is a different row here.</summary>
    private Task<string> ObservationRowsAsync() =>
        ScalarAsync<string>("""SELECT coalesce(string_agg(to_jsonb(o)::text || ' xmin=' || o.xmin::text, ' | ' ORDER BY o."ProviderEventId"), '') AS "Value" FROM "PaymentIpnObservations" o""");

    private async Task<List<PaymentIpnObservation>> ObservationsAsync()
    {
        await using var context = NewContext();
        return await context.PaymentIpnObservations.AsNoTracking().OrderBy(row => row.ProviderEventId).ToListAsync();
    }

    private sealed class BothAtInsert(int parties, string table = "PaymentIpnObservations") : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public int Arrived => Volatile.Read(ref _arrived);

        private async Task GateAsync(DbCommand command)
        {
            if (command.CommandText.Contains($"INSERT INTO \"{table}\"", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _arrived) == parties)
                {
                    _all.TrySetResult();
                }

                await _all.Task.WaitAsync(TimeSpan.FromSeconds(60)); // nobody writes before every party is at its INSERT
            }
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await GateAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await GateAsync(command);
            return result;
        }
    }

    private sealed class FailTheSave(Exception failure) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) => throw failure;
    }

    private async Task WaitUntilAWriterIsBlockedAsync()
    {
        for (var attempt = 0; attempt < 600; attempt++)
        {
            if (await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%PaymentIpnObservations%'""") > 0)
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("no writer waited for the other writer's row");
    }

    [Fact]
    public async Task Each_of_the_three_relations_is_kept_from_the_real_authenticator_with_its_fields_as_sent_and_a_wrong_signature_a_match_and_a_missing_evidence_add_no_row_and_touch_no_other_table()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using (var legacy = VnpayHost()) // one merchant and no merchant source: the attempt it makes carries no merchant
        {
            legacy.Gateway.IssueAt = _ => FixedUtc.AddMinutes(10);
            using var client = legacy.Host.CreateClient();
            Assert.Equal(HttpStatusCode.Created, (await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 3))).Response.StatusCode);
        }

        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var legacyReference = await ScalarAsync<string>("""SELECT "ProviderReference" AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL""");
        var before = await BoundFootprintAsync();
        var cases = new (string Name, string Raw, PaymentIpnRelation Relation, string Reference, string Merchant, string ResponseCode, long Amount, DateTimeOffset At)[]
        {
            ("no attempt", OrphanRaw(), PaymentIpnRelation.NoAttempt, OrphanReference, MerchantA, "00", 15_000, T1),
            ("legacy attempt", VnpayIpnBoundSupport.Raw(KeyA, MerchantA, "bha" + legacyReference["bha_".Length..], chain.PayAmount, "24"), PaymentIpnRelation.MerchantNotBound, legacyReference, MerchantA, "24", long.Parse(chain.PayAmount) / 100, T1.AddMinutes(1)),
            ("attempt of A, signed by B naming B", IpnRaw(chain, KeyB, tmnCode: MerchantB, responseCode: "07"), PaymentIpnRelation.MerchantMismatch, chain.Reference, MerchantB, "07", long.Parse(chain.PayAmount) / 100, T1.AddMinutes(2)),
        };

        foreach (var (name, raw, _, _, _, _, _, at) in cases)
        {
            var evidence = await AuthenticEvidenceAsync(raw);

            Assert.True(PaymentIpnObservationOutcome.Recorded == await KeepAsync(evidence, at), name);
        }

        var rows = await ObservationsAsync(); // read back from a new scope
        Assert.Equal(3, rows.Count);
        foreach (var (name, _, relation, reference, merchant, responseCode, amount, at) in cases)
        {
            var row = Assert.Single(rows, candidate => candidate.ProviderReference == reference);
            Assert.True((IpnProvider, relation, merchant, responseCode, "14098765", "20261219235812", at) == (row.Provider, row.Relation, row.TmnCode, row.ResponseCode, row.TransactionNo, row.PayDate, row.ReceivedAtUtc), name);
            Assert.Equal(("ipn1:" + row.PayloadHash, 69, 64), (row.ProviderEventId, row.ProviderEventId.Length, row.PayloadHash.Length));
            Assert.True(amount == row.AmountVnd, name); // the amount as the callback carried it, whatever the attempt asks for
        }

        // Not kept: a callback that matched the bound merchant (it belongs to the inbox), the one with a wrong signature (the authenticator hands back no evidence), and no evidence at all.
        var (matched, _) = await IpnAsync(BoundMerchants(), IpnRaw(chain, KeyA));
        var (forged, _) = await IpnAsync(BoundMerchants(), IpnRaw(chain, KeyA, tmnCode: MerchantB)); // names B, signed with A's key
        Assert.Equal((VnpayIpnBoundOutcome.BoundMerchantMatched, VnpayIpnRelation.BoundMerchantMatched), (matched.Outcome, matched.Evidence!.Relation));
        Assert.Equal((VnpayIpnBoundOutcome.NotAuthentic, null), (forged.Outcome, forged.Evidence));
        await Assert.ThrowsAsync<ArgumentException>(() => KeepAsync(matched.Evidence));
        await Assert.ThrowsAsync<ArgumentNullException>(() => KeepAsync(forged.Evidence));
        Assert.Equal(3, await CountAsync("PaymentIpnObservations"));
        await AssertBoundUnchangedAsync(before); // no attempt, no inbox row, no evidence, no charge, no booking, no folio, no outbox changed
    }

    [Fact]
    public async Task A_replay_with_another_order_or_encoding_is_a_duplicate_that_keeps_the_first_row_whatever_the_relation_says_now_and_a_different_digest_is_never_merged_not_even_with_the_same_transaction_number_or_one_of_only_zeros()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var first = await AuthenticEvidenceAsync(OrphanRaw());
        Assert.Equal(PaymentIpnObservationOutcome.Recorded, await KeepAsync(first, T1));
        var kept = await ObservationRowsAsync();

        var reordered = VnpayIpnBoundSupport.Raw(VnpayIpnBoundSupport.Fields(MerchantA, OrphanTxnRef, "1500000").AsEnumerable().Reverse(), KeyA).Replace("Pay+booking+test", "Pay%20booking%20test", StringComparison.Ordinal).Replace("vnp_BankCode=NCB", "vnp_BankCode=%4eCB", StringComparison.Ordinal);
        Assert.NotEqual(OrphanRaw(), reordered);
        var replay = await AuthenticEvidenceAsync(reordered);
        Assert.Equal(first.ProviderEventId, replay.ProviderEventId);
        Assert.Equal(PaymentIpnObservationOutcome.Duplicate, await KeepAsync(replay, T2));
        Assert.Equal(kept, await ObservationRowsAsync()); // the first row, with its time, byte for byte

        // The same wire, now read as the attempt of ANOTHER merchant (a counting reader through the same authenticator): same digest, another relation. Duplicate says only that this content is stored.
        var selector = BoundMerchants();
        var mismatched = await new VnpayIpnBoundMerchantAuthenticator(selector, new VnpayIpnBoundSupport.CountingReader((_, _) => new PaymentAttemptQuerySession(15_000, "20261219170000", MerchantB)))
            .AuthenticateAsync(IpnProvider, OrphanRaw(), CancellationToken.None);
        Assert.Equal(VnpayIpnRelation.MerchantMismatch, mismatched.Evidence!.Relation);
        Assert.Equal(first.ProviderEventId, mismatched.Evidence.ProviderEventId);
        Assert.Equal(PaymentIpnObservationOutcome.Duplicate, await KeepAsync(mismatched.Evidence, T2.AddMinutes(1)));
        var stillFirst = Assert.Single(await ObservationsAsync());
        Assert.Equal((PaymentIpnRelation.NoAttempt, T1), (stillFirst.Relation, stillFirst.ReceivedAtUtc));
        Assert.Equal(kept, await ObservationRowsAsync());

        // Other digests are other observations: another amount with the same reference and the same transaction number, a number of only zeros, the same zeros with other content, and fifteen zeros.
        var distinct = new[]
        {
            await AuthenticEvidenceAsync(OrphanRaw(fields => SetField(fields, "vnp_Amount", "2000000"))),
            await AuthenticEvidenceAsync(OrphanRaw(fields => SetField(fields, "vnp_TransactionNo", "0"))),
            await AuthenticEvidenceAsync(OrphanRaw(fields => { SetField(fields, "vnp_TransactionNo", "0"); SetField(fields, "vnp_Amount", "2000000"); })),
            await AuthenticEvidenceAsync(OrphanRaw(fields => SetField(fields, "vnp_TransactionNo", "000000000000000"))),
        };
        foreach (var evidence in distinct)
        {
            Assert.Equal(PaymentIpnObservationOutcome.Recorded, await KeepAsync(evidence, T2.AddMinutes(2)));
        }

        Assert.Equal(PaymentIpnObservationOutcome.Duplicate, await KeepAsync(await AuthenticEvidenceAsync(OrphanRaw(fields => SetField(fields, "vnp_TransactionNo", "0"))), T2.AddMinutes(3))); // zeros with the same content: the same observation
        var rows = await ObservationsAsync();
        Assert.Equal(5, rows.Count);
        Assert.Equal(5, rows.Select(row => row.ProviderEventId).Distinct().Count());
        Assert.Equal(["0", "0", "000000000000000", "14098765", "14098765"], rows.Select(row => row.TransactionNo).Order(StringComparer.Ordinal)); // as sent, zeros included
        Assert.Equal(5, rows.Count(row => row.ProviderReference == OrphanReference)); // one reference, five contents
        Assert.Equal(T1, Assert.Single(rows, row => row.Id == stillFirst.Id).ReceivedAtUtc);
    }

    [Fact]
    public async Task Two_requests_held_at_the_insert_by_a_barrier_commit_one_row_and_a_writer_that_has_not_committed_makes_the_other_wait_for_its_row_and_then_a_duplicate_only_when_it_committed()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var evidence = await AuthenticEvidenceAsync(OrphanRaw());

        // 1. two callers, both at the INSERT before either writes: one commits, the other gets the unique violation, reads the committed row back and finds the same content.
        var barrier = new BothAtInsert(2);
        var pair = await Task.WhenAll(KeepAsync(evidence, T1, barrier), KeepAsync(evidence, T1, barrier));
        Assert.Equal(2, barrier.Arrived);
        Assert.Equal([PaymentIpnObservationOutcome.Recorded, PaymentIpnObservationOutcome.Duplicate], pair.Order()); // one committed, one read the committed row back
        Assert.Equal(1, await CountAsync("PaymentIpnObservations"));
        await ResetObservationsAsync();

        // 2. the first writer has inserted and NOT committed: the second waits on the index (it can neither report a duplicate nor a record), then is a duplicate once the first commits, and the row is the first's.
        await using (var holder = NewContext())
        {
            await using var transaction = await holder.Database.BeginTransactionAsync();
            Factory.Clock.UtcNow = T1;
            Assert.Equal(PaymentIpnObservationOutcome.Recorded, await new PaymentIpnObservationStore(holder, Factory.Clock).RecordAsync(IpnProvider, evidence, CancellationToken.None));
            var competing = KeepAsync(evidence, T2);
            await WaitUntilAWriterIsBlockedAsync();
            Assert.False(competing.IsCompleted);
            Assert.Equal(0, await CountAsync("PaymentIpnObservations")); // nothing is committed yet

            await transaction.CommitAsync();

            Assert.Equal(PaymentIpnObservationOutcome.Duplicate, await competing.WaitAsync(TimeSpan.FromSeconds(60)));
        }

        Assert.Equal((1, T1), (await CountAsync("PaymentIpnObservations"), Assert.Single(await ObservationsAsync()).ReceivedAtUtc));
        await ResetObservationsAsync();

        // 3. the first writer rolls back: the second was only waiting, and now records its own row, with its own time.
        await using (var holder = NewContext())
        {
            await using var transaction = await holder.Database.BeginTransactionAsync();
            Factory.Clock.UtcNow = T1;
            Assert.Equal(PaymentIpnObservationOutcome.Recorded, await new PaymentIpnObservationStore(holder, Factory.Clock).RecordAsync(IpnProvider, evidence, CancellationToken.None));
            var competing = KeepAsync(evidence, T2);
            await WaitUntilAWriterIsBlockedAsync();

            await transaction.RollbackAsync();

            Assert.Equal(PaymentIpnObservationOutcome.Recorded, await competing.WaitAsync(TimeSpan.FromSeconds(60)));
        }

        Assert.Equal(T2, Assert.Single(await ObservationsAsync()).ReceivedAtUtc);
    }

    private async Task ResetObservationsAsync()
    {
        await using var context = NewContext();
        await context.Database.ExecuteSqlRawAsync("""TRUNCATE TABLE "PaymentIpnObservations" """);
    }

    [Fact]
    public async Task The_same_key_with_other_content_is_a_conflict_that_writes_nothing_and_every_other_failure_is_thrown_never_reported_as_stored_or_as_a_duplicate()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var evidence = await AuthenticEvidenceAsync(OrphanRaw());

        // FIXTURE OF INCONSISTENT DATA, on purpose, to reach the store's defensive branch: a committed row under the key of this evidence (same Provider, EventId and PayloadHash) that holds another TransactionNo and nothing else different, the Relation included.
        // It is not a simulation of a SHA-256 collision: the store cannot make such a row, and the database accepts it because every constraint holds for it.
        Assert.Equal(VnpayIpnRelation.NoAttempt, evidence.Relation);
        await using (var seed = NewContext())
        {
            seed.PaymentIpnObservations.Add(new PaymentIpnObservation(Guid.NewGuid(), IpnProvider, evidence.ProviderEventId, evidence.PayloadHash, evidence.ProviderReference, evidence.TmnCode, evidence.AmountVnd, evidence.ResponseCode, evidence.TransactionStatus, "99999999", evidence.PayDate, PaymentIpnRelation.NoAttempt, T1));
            await seed.SaveChangesAsync();
        }

        // Snapshots taken right before and right after the call that returns Conflict, before any other case of this test: the table (content and xmin) and every table a payment, booking or outbox could touch.
        var footprintBefore = await BoundFootprintAsync();
        var held = await ObservationRowsAsync();
        Assert.Equal(1, await CountAsync("PaymentIpnObservations"));
        Assert.Contains("99999999", held, StringComparison.Ordinal);

        Assert.Equal(PaymentIpnObservationOutcome.Conflict, await KeepAsync(evidence, T2));

        Assert.Equal(1, await CountAsync("PaymentIpnObservations")); // exactly the seeded row
        Assert.Equal(held, await ObservationRowsAsync()); // content, Relation, ReceivedAtUtc and xmin: not overwritten, not rewritten, not counted as a duplicate
        await AssertBoundUnchangedAsync(footprintBefore); // inbox, charge evidence, charge, booking, folio and outbox: no row, nothing changed
        await ResetObservationsAsync();

        // A unique violation of ANOTHER index is the database refusing something else: it is thrown with its own constraint, and nothing is reported as stored.
        await using (var context = NewContext())
        {
            await context.Database.ExecuteSqlRawAsync("""CREATE UNIQUE INDEX "IX_probe_zero_transaction_no" ON "PaymentIpnObservations" ("TransactionNo") WHERE "TransactionNo" = '0'""");
        }

        try
        {
            var a = await AuthenticEvidenceAsync(OrphanRaw(fields => SetField(fields, "vnp_TransactionNo", "0")));
            var b = await AuthenticEvidenceAsync(OrphanRaw(fields => { SetField(fields, "vnp_TransactionNo", "0"); SetField(fields, "vnp_Amount", "2000000"); }));
            Assert.NotEqual(a.ProviderEventId, b.ProviderEventId);
            Assert.Equal(PaymentIpnObservationOutcome.Recorded, await KeepAsync(a, T1));

            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => KeepAsync(b, T2));

            var postgres = Assert.IsType<PostgresException>(refused.InnerException);
            Assert.Equal((PostgresErrorCodes.UniqueViolation, "IX_probe_zero_transaction_no"), (postgres.SqlState, postgres.ConstraintName));
            Assert.Equal(a.ProviderEventId, Assert.Single(await ObservationsAsync()).ProviderEventId);
        }
        finally
        {
            await using var context = NewContext();
            await context.Database.ExecuteSqlRawAsync("""DROP INDEX IF EXISTS "IX_probe_zero_transaction_no" """);
        }

        await ResetObservationsAsync();

        // The target index's violation with no committed row to read, and a failure of another kind: both are thrown as they came.
        var targetNoRow = new DbUpdateException("synthetic", new PostgresException("duplicate", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: "IX_PaymentIpnObservations_Provider_ProviderEventId"));
        Assert.Same(targetNoRow, await Assert.ThrowsAsync<DbUpdateException>(() => KeepAsync(evidence, T1, new FailTheSave(targetNoRow))));
        var check = new DbUpdateException("synthetic", new PostgresException("check", "ERROR", "ERROR", PostgresErrorCodes.CheckViolation, constraintName: "CK_PaymentIpnObservations_Fields"));
        Assert.Same(check, await Assert.ThrowsAsync<DbUpdateException>(() => KeepAsync(evidence, T1, new FailTheSave(check))));
        var unknown = new TimeoutException("synthetic: the outcome of the commit is not known");
        Assert.Same(unknown, await Assert.ThrowsAsync<TimeoutException>(() => KeepAsync(evidence, T1, new FailTheSave(unknown))));
        Assert.Equal(0, await CountAsync("PaymentIpnObservations"));
    }

    [Fact]
    public async Task The_recovery_reader_sees_none_of_the_observations_no_other_table_changes_no_response_code_exists_nothing_registers_the_store_and_only_its_own_files_name_the_table()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var before = await BoundFootprintAsync();
        foreach (var evidence in new[] { await AuthenticEvidenceAsync(OrphanRaw()), await AuthenticEvidenceAsync(IpnRaw(chain, KeyB, tmnCode: MerchantB)) })
        {
            Assert.Equal(PaymentIpnObservationOutcome.Recorded, await KeepAsync(evidence, T1));
        }

        Assert.Equal(2, await CountAsync("PaymentIpnObservations"));
        await using (var context = NewContext())
        {
            var inbox = new PaymentProviderEventStore(context);
            Assert.Null(await inbox.ReadUpperBoundAsync(CancellationToken.None)); // what a recovery sweep reads first: there is nothing to sweep
            Assert.Empty(await inbox.ReadReceivedAsync(null, new PaymentInboxKey(DateTimeOffset.MaxValue.AddDays(-1), Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")), 100, CancellationToken.None));
        }

        await AssertBoundUnchangedAsync(before); // inbox, charge evidence, charge, booking, folio and outbox: no row, and the rest as it was

        var store = typeof(PaymentIpnObservationStore);
        Assert.Equal(["Conflict", "Duplicate", "Recorded"], Enum.GetNames<PaymentIpnObservationOutcome>().Order(StringComparer.Ordinal));
        Assert.DoesNotContain(store.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly), member => member.ToString()!.Contains("Rsp", StringComparison.OrdinalIgnoreCase) || member.ToString()!.Contains("Ack", StringComparison.OrdinalIgnoreCase));

        using var plain = PayHost();
        foreach (var host in new[] { plain, bound.Host })
        {
            Assert.Null(host.Services.GetService<PaymentIpnObservationStore>());
        }

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "Back_End", "src")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var named = Directory.EnumerateFiles(Path.Combine(root.FullName, "Back_End", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains("PaymentIpnObservation", StringComparison.Ordinal))
            .Select(path => Path.GetFileName(path)!.Replace("20261219084025_", string.Empty, StringComparison.Ordinal).Replace("20261220065354_", string.Empty, StringComparison.Ordinal).Replace("20261226063119_", string.Empty, StringComparison.Ordinal).Replace("20261227003929_", string.Empty, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
            ["AddPaymentIpnObservations.Designer.cs", "AddPaymentIpnObservations.cs", "AddPaymentProviderEventSource.Designer.cs", "AddRefundCancellation.Designer.cs", "AddRefundRequestApproval.Designer.cs", "ContentPackSpec.cs", "PaymentConfigurations.cs", "PaymentIpnObservation.cs", "PaymentIpnObservationStore.cs", "TheBhaDbContext.cs", "TheBhaDbContextModelSnapshot.cs", "VnpayIpnInternalIntake.cs"],
            named); // no inbox, recovery, reconciliation, charge, folio or route file names the table; the one internal intake (PR17A9-3) names the store; the snapshot of the next migration (PR17A9-5) holds the whole model
    }
}
