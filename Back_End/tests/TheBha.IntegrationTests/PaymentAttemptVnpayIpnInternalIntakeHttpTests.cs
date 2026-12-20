using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Routing;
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
/// BHA-CHECKOUT-001-PR17A9-3: the internal intake sends one authentic IPN to at most one of two destinations, on PostgreSQL: the triage table (no match with the attempt's merchant) or one Received inbox row (a match). Callbacks are signed by <see cref="VnpayIpnBoundSupport"/>, the attempts are made by the real
/// checkout, every call uses a new database scope and every row is read back from another one. Where one wire must be read as another relation (an attempt that appears later) a counting reader stands in, as in the triage store's tests: no merchant of any attempt is edited. The store-level matrix (barrier, held writer,
/// rollback, other constraints) is that of A9-2 and of the inbox's own store tests; here only what the intake adds is checked: routing, the answer, the time kept, the conflict, the token and the footprint. The intake is built here and nowhere else. Every code, key, host and address is made up.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private static readonly string[] IntakeUntouchedTables =
    [
        "PaymentAttempts", "PaymentTransactions", "PaymentChargeEvidence", "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents", "AdminActivities",
    ];

    private async Task<VnpayIpnIntakeOutcome> IntakeAsync(
        string raw,
        DateTimeOffset? at = null,
        VnpayMerchantConfigSelector? selector = null,
        IPaymentAttemptQuerySessionReader? reader = null,
        CancellationToken token = default,
        params IInterceptor[] interceptors)
    {
        if (at is { } instant)
        {
            Factory.Clock.UtcNow = instant;
        }

        await using var context = NewContext(interceptors); // a new scope for every call
        var authenticator = new VnpayIpnBoundMerchantAuthenticator(selector ?? BoundMerchants(), reader ?? new PaymentAttemptQuerySessionReader(context));
        var intake = new VnpayIpnInternalIntake(authenticator, new PaymentIpnObservationStore(context, Factory.Clock), new PaymentProviderEventStore(context), Factory.Clock);
        return await intake.ReceiveAsync(IpnProvider, raw, token).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
    }

    /// <summary>Every row of the inbox as the database holds it, plus its xmin: a row that was updated, even to the same values, is a different row here.</summary>
    private Task<string> InboxRowsAsync() =>
        ScalarAsync<string>("""SELECT coalesce(string_agg(to_jsonb(e)::text || ' xmin=' || e.xmin::text, ' | ' ORDER BY e."ProviderEventId"), '') AS "Value" FROM "PaymentProviderEvents" e""");

    private async Task<List<PaymentProviderEvent>> InboxAsync()
    {
        await using var context = NewContext();
        return await context.PaymentProviderEvents.AsNoTracking().OrderBy(row => row.ProviderEventId).ToListAsync();
    }

    private async Task ResetInboxAsync()
    {
        await using var context = NewContext();
        await context.Database.ExecuteSqlRawAsync("""TRUNCATE TABLE "PaymentProviderEvents" """);
    }

    /// <summary>Every row of every table a payment, booking or outbox could touch, with its version, EXCEPT the two destinations of the intake (the test counts those).</summary>
    private async Task<string> IntakeOtherTablesAsync()
    {
        var parts = new List<string>();
        foreach (var table in IntakeUntouchedTables)
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts);
    }

    private async Task AssertDestinationsAsync(long observations, long inbox, string context)
    {
        Assert.True((observations, inbox) == (await CountAsync("PaymentIpnObservations"), await CountAsync("PaymentProviderEvents")), context);
    }

    private async Task SeedInboxRowAsync(VnpayIpnAuthenticEvidence evidence, string? payloadHash = null, string? reference = null, bool noReference = false, bool withSource = true)
    {
        await using var seed = NewContext();
        var row = new PaymentProviderEvent(Guid.NewGuid(), IpnProvider, evidence.ProviderEventId, true, payloadHash ?? evidence.PayloadHash, T1, noReference ? null : reference ?? evidence.ProviderReference);
        seed.PaymentProviderEvents.Add(row);
        if (withSource)
        {
            seed.Entry(row).Property(e => e.Source).CurrentValue = PaymentProviderEventSource.VnpayAuthenticatedIpn; // fixture only: the entity has no public way to take a source
        }

        await seed.SaveChangesAsync();
    }

    [Fact]
    public async Task A_matched_callback_is_one_Received_inbox_row_the_three_others_only_a_triage_row_and_a_refused_callback_writes_nowhere_and_the_recovery_reader_sees_only_the_Received_row()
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
        var others = await IntakeOtherTablesAsync();
        var onlyB = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr)]);
        var aWithoutIpn = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(MerchantA, KeyA, VnpayMerchantUse.IssuePay | VnpayMerchantUse.SignQueryDr)]);
        var matchedRaw = IpnRaw(chain, KeyA, amountTimes100: "20000", responseCode: "24"); // 200 VND and a failure code for an attempt that asks for more: the row is still only a prompt to look

        // Refused: nothing is written in either store, whatever the reason.
        var refusals = new (string Name, string Raw, VnpayMerchantConfigSelector? Selector, VnpayIpnIntakeOutcome Expected)[]
        {
            ("malformed escape", "?vnp_TmnCode=TESTMRC1&vnp_Amount=%zz", null, VnpayIpnIntakeOutcome.QueryRefused),
            ("merchant field twice", VnpayIpnBoundSupport.Raw([.. VnpayIpnBoundSupport.Fields(MerchantA, chain.TxnRef, chain.PayAmount), new("vnp_TmnCode", MerchantA)], KeyA), null, VnpayIpnIntakeOutcome.QueryRefused),
            ("A's reference naming B, signed with A", IpnRaw(chain, KeyA, tmnCode: MerchantB), null, VnpayIpnIntakeOutcome.NotAuthentic),
            ("A's reference naming A, signed with B", IpnRaw(chain, KeyB), null, VnpayIpnIntakeOutcome.NotAuthentic),
            ("A is not configured", matchedRaw, onlyB, VnpayIpnIntakeOutcome.ConfigurationNotSelected),
            ("A has no IPN use", matchedRaw, aWithoutIpn, VnpayIpnIntakeOutcome.ConfigurationNotSelected),
        };

        foreach (var (name, raw, selector, expected) in refusals)
        {
            Assert.True(expected == await IntakeAsync(raw, T1, selector), name);
            await AssertDestinationsAsync(0, 0, name);
        }

        // Matched: exactly one Received row, with the provider, reference, event id and digest of the evidence, read from a new scope.
        var evidence = await AuthenticEvidenceAsync(matchedRaw);
        Assert.Equal(VnpayIpnRelation.BoundMerchantMatched, evidence.Relation);
        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(matchedRaw, T1));
        var row = Assert.Single(await InboxAsync());
        Assert.Equal(
            (IpnProvider, chain.Reference, evidence.ProviderEventId, evidence.PayloadHash, true, PaymentEventProcessingStatus.Received, T1, (Guid?)null, (PaymentProviderEventSource?)PaymentProviderEventSource.VnpayAuthenticatedIpn),
            (row.Provider, row.ProviderReference, row.ProviderEventId, row.PayloadHash, row.SignatureValid, row.ProcessingStatus, row.ReceivedAtUtc, row.AttemptId, row.Source)); // not Processed, Ignored or Rejected, and no attempt is claimed
        Assert.Equal(("ipn1:" + row.PayloadHash, 69, 64), (row.ProviderEventId, row.ProviderEventId.Length, row.PayloadHash.Length));
        await AssertDestinationsAsync(0, 1, "matched");
        var held = await InboxRowsAsync();

        // The three relations that are not a match: the triage table only, the inbox row above is not touched.
        var triage = new (string Name, string Raw, PaymentIpnRelation Relation, string Reference)[]
        {
            ("no attempt", OrphanRaw(), PaymentIpnRelation.NoAttempt, OrphanReference),
            ("legacy attempt", VnpayIpnBoundSupport.Raw(KeyA, MerchantA, "bha" + legacyReference["bha_".Length..], chain.PayAmount, "24"), PaymentIpnRelation.MerchantNotBound, legacyReference),
            ("attempt of A, signed by B naming B", IpnRaw(chain, KeyB, tmnCode: MerchantB, responseCode: "07"), PaymentIpnRelation.MerchantMismatch, chain.Reference),
        };

        var count = 0;
        foreach (var (name, raw, _, _) in triage)
        {
            Assert.True(VnpayIpnIntakeOutcome.ObservationRecorded == await IntakeAsync(raw, T2), name);
            await AssertDestinationsAsync(++count, 1, name);
        }

        var observations = await ObservationsAsync();
        foreach (var (name, _, relation, reference) in triage)
        {
            Assert.True(relation == Assert.Single(observations, candidate => candidate.ProviderReference == reference).Relation, name);
        }

        Assert.Equal(held, await InboxRowsAsync());

        // What a recovery sweep reads: the one Received row, and none of the triage rows.
        await using (var context = NewContext())
        {
            var inbox = new PaymentProviderEventStore(context);
            var bound2 = Assert.IsType<PaymentInboxKey>(await inbox.ReadUpperBoundAsync(CancellationToken.None));
            Assert.Equal((T1, row.Id), (bound2.ReceivedAtUtc, bound2.Id));
            var entry = Assert.Single(await inbox.ReadReceivedAsync(null, bound2, 100, CancellationToken.None));
            Assert.Equal((row.Id, chain.Reference), (entry.Id, entry.ProviderReference));
        }

        Assert.Equal(others, await IntakeOtherTablesAsync()); // no attempt, charge evidence, payment transaction, booking, folio, hold or outbox row changed
    }

    [Fact]
    public async Task A_replay_in_a_new_scope_and_two_requests_at_the_barrier_commit_one_inbox_row_that_keeps_its_content_and_time_and_the_same_key_with_another_hash_or_reference_is_a_conflict_that_changes_nothing()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var raw = IpnRaw(chain, KeyA);
        var evidence = await AuthenticEvidenceAsync(raw);
        var others = await IntakeOtherTablesAsync();

        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(raw, T1));
        var held = await InboxRowsAsync();

        // The same content in another order and encoding is the same event: a duplicate, and the first row, with its time, byte for byte.
        var reordered = VnpayIpnBoundSupport.Raw(VnpayIpnBoundSupport.Fields(MerchantA, chain.TxnRef, chain.PayAmount).AsEnumerable().Reverse(), KeyA).Replace("Pay+booking+test", "Pay%20booking%20test", StringComparison.Ordinal);
        Assert.NotEqual(raw, reordered);
        Assert.Equal(VnpayIpnIntakeOutcome.InboxDuplicate, await IntakeAsync(reordered, T2));
        Assert.Equal(held, await InboxRowsAsync());
        Assert.Equal(T1, Assert.Single(await InboxAsync()).ReceivedAtUtc);
        await AssertDestinationsAsync(0, 1, "replay");

        // Two requests, both held at the INSERT of the inbox before either writes: one commits, the other reads the committed row back and finds the same content.
        await ResetInboxAsync();
        var barrier = new BothAtInsert(2, "PaymentProviderEvents");
        var pair = await Task.WhenAll(IntakeAsync(raw, T1, interceptors: barrier), IntakeAsync(raw, T1, interceptors: barrier));
        Assert.Equal(2, barrier.Arrived);
        Assert.Equal([VnpayIpnIntakeOutcome.InboxReceived, VnpayIpnIntakeOutcome.InboxDuplicate], pair.Order());
        await AssertDestinationsAsync(0, 1, "barrier");
        Assert.Equal(PaymentProviderEventSource.VnpayAuthenticatedIpn, Assert.Single(await InboxAsync()).Source); // the one committed row carries the source, written in the same INSERT
        Assert.Equal(T1, Assert.Single(await InboxAsync()).ReceivedAtUtc);

        // FIXTURES OF INCONSISTENT DATA, on purpose: a committed row under the key of this evidence that holds another hash, another reference, or none (as a row from before references were kept). The key embeds the digest, so no honest writer makes these; the database accepts them.
        var inconsistent = new (string Name, string? Hash, string? Reference, bool NoReference, bool WithSource)[]
        {
            ("another hash", new string('a', 64), null, false, true),
            ("another reference", null, "bha_" + new string('f', 32), false, true),
            ("no reference", null, null, true, true),
            ("another hash and another reference", new string('b', 64), "bha_" + new string('e', 32), false, true),
            ("the same hash and reference but no source (a row some other path wrote)", null, null, false, false),
        };

        foreach (var (name, hash, reference, noReference, withSource) in inconsistent)
        {
            await ResetInboxAsync();
            await SeedInboxRowAsync(evidence, hash, reference, noReference, withSource);
            var seeded = await InboxRowsAsync();

            Assert.True(VnpayIpnIntakeOutcome.InboxConflict == await IntakeAsync(raw, T2), name); // not a duplicate, not an overwrite
            Assert.True(seeded == await InboxRowsAsync(), name); // content, time and xmin
            await AssertDestinationsAsync(0, 1, name);
        }

        Assert.Equal(others, await IntakeOtherTablesAsync());
    }

    [Fact]
    public async Task A_database_failure_an_unknown_commit_and_a_cancellation_are_thrown_never_answered_and_the_token_reaches_both_stores()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var matched = OrphanRaw();
        var inboxRefusal = new DbUpdateException("synthetic", new PostgresException("duplicate", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: "IX_PaymentProviderEvents_Provider_ProviderEventId"));
        var check = new DbUpdateException("synthetic", new PostgresException("check", "ERROR", "ERROR", PostgresErrorCodes.CheckViolation, constraintName: "CK_PaymentProviderEvents_Fields"));
        var unknown = new TimeoutException("synthetic: the outcome of the commit is not known");
        var asMatched = new VnpayIpnBoundSupport.CountingReader((_, _) => new PaymentAttemptQuerySession(15_000, "20261219170000", MerchantA));
        var asOrphan = new VnpayIpnBoundSupport.CountingReader((_, _) => null);

        // Inbox: the unique violation of its own index with no committed row to read, another constraint, and a commit of unknown outcome come out as they came.
        Assert.Same(inboxRefusal, await Assert.ThrowsAsync<DbUpdateException>(() => IntakeAsync(matched, T1, reader: asMatched, interceptors: new FailTheSave(inboxRefusal))));
        Assert.Same(check, await Assert.ThrowsAsync<DbUpdateException>(() => IntakeAsync(matched, T1, reader: asMatched, interceptors: new FailTheSave(check))));
        Assert.Same(unknown, await Assert.ThrowsAsync<TimeoutException>(() => IntakeAsync(matched, T1, reader: asMatched, interceptors: new FailTheSave(unknown))));
        await AssertDestinationsAsync(0, 0, "inbox failures");

        // Triage: an unknown commit comes out as it came, too.
        Assert.Same(unknown, await Assert.ThrowsAsync<TimeoutException>(() => IntakeAsync(matched, T1, reader: asOrphan, interceptors: new FailTheSave(unknown))));
        await AssertDestinationsAsync(0, 0, "triage failure");

        // The token goes down to each store: it is cancelled right after the authenticator's read, so only the store's own write can see it.
        using (var cancelsForInbox = new CancellationTokenSource())
        {
            var reader = new VnpayIpnBoundSupport.CountingReader((_, _) =>
            {
                cancelsForInbox.Cancel();
                return new PaymentAttemptQuerySession(15_000, "20261219170000", MerchantA);
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IntakeAsync(matched, T1, reader: reader, token: cancelsForInbox.Token));
        }

        using (var cancelsForTriage = new CancellationTokenSource())
        {
            var reader = new VnpayIpnBoundSupport.CountingReader((_, _) =>
            {
                cancelsForTriage.Cancel();
                return null;
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IntakeAsync(matched, T1, reader: reader, token: cancelsForTriage.Token));
        }

        await AssertDestinationsAsync(0, 0, "cancelled");
    }

    [Fact]
    public async Task A_callback_kept_in_triage_and_authenticated_again_as_a_match_is_a_new_Received_row_beside_the_untouched_triage_row_and_each_destination_dedupes_by_its_own_key()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var attemptExists = false;
        var reader = new VnpayIpnBoundSupport.CountingReader((_, _) => attemptExists ? new PaymentAttemptQuerySession(15_000, "20261219170000", MerchantA) : null);
        var raw = OrphanRaw();
        var others = await IntakeOtherTablesAsync();

        Assert.Equal(VnpayIpnIntakeOutcome.ObservationRecorded, await IntakeAsync(raw, T1, reader: reader));
        var observed = await ObservationRowsAsync();
        Assert.Equal(PaymentIpnRelation.NoAttempt, Assert.Single(await ObservationsAsync()).Relation);
        await AssertDestinationsAsync(1, 0, "first");

        attemptExists = true; // the same wire, now read against an attempt bound to the merchant that signed it
        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(raw, T2, reader: reader)); // not a duplicate: the triage row is not the inbox's
        await AssertDestinationsAsync(1, 1, "transition");
        Assert.Equal(observed, await ObservationRowsAsync()); // the triage row, its first time and its xmin
        var observation = Assert.Single(await ObservationsAsync());
        var received = Assert.Single(await InboxAsync());
        Assert.Equal((T1, T2, observation.ProviderEventId), (observation.ReceivedAtUtc, received.ReceivedAtUtc, received.ProviderEventId));
        Assert.Equal((observation.PayloadHash, observation.ProviderReference), (received.PayloadHash, received.ProviderReference));
        var held = await InboxRowsAsync();

        // Each destination answers from its own table.
        Assert.Equal(VnpayIpnIntakeOutcome.InboxDuplicate, await IntakeAsync(raw, T2.AddMinutes(1), reader: reader));
        attemptExists = false;
        Assert.Equal(VnpayIpnIntakeOutcome.ObservationDuplicate, await IntakeAsync(raw, T2.AddMinutes(2), reader: reader));
        await AssertDestinationsAsync(1, 1, "replays");
        Assert.Equal(observed, await ObservationRowsAsync());
        Assert.Equal(held, await InboxRowsAsync());
        Assert.Equal(others, await IntakeOtherTablesAsync());
    }

    [Fact]
    public void No_host_resolves_the_internal_intake_or_maps_an_IPN_route_the_webhook_stays_POST_only_and_the_answer_holds_no_response_code_and_only_its_own_file_names_the_intake()
    {
        using var plain = PayHost();
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));

        foreach (var host in new[] { plain, bound.Host })
        {
            Assert.Null(host.Services.GetService<VnpayIpnInternalIntake>());
            Assert.Null(host.Services.GetService<VnpayIpnBoundMerchantAuthenticator>());
            Assert.Null(host.Services.GetService<PaymentIpnObservationStore>());
            var endpoints = host.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();
            Assert.NotEmpty(endpoints); // the check looks at something
            Assert.DoesNotContain(endpoints, endpoint => (endpoint.RoutePattern.RawText ?? string.Empty).Contains("ipn", StringComparison.OrdinalIgnoreCase) || (endpoint.RoutePattern.RawText ?? string.Empty).Contains("intake", StringComparison.OrdinalIgnoreCase));
            var webhooks = endpoints.Where(endpoint => (endpoint.RoutePattern.RawText ?? string.Empty).Contains("payments/webhooks", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.NotEmpty(webhooks);
            Assert.All(webhooks, endpoint => Assert.Equal(["POST"], endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.ToArray())); // no GET route was added next to the webhook
        }

        Assert.Equal(
            ["ConfigurationNotSelected", "InboxConflict", "InboxDuplicate", "InboxReceived", "NotAuthentic", "ObservationConflict", "ObservationDuplicate", "ObservationRecorded", "QueryRefused"],
            Enum.GetNames<VnpayIpnIntakeOutcome>().Order(StringComparer.Ordinal));
        Assert.DoesNotContain(typeof(VnpayIpnInternalIntake).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly), member => member.ToString()!.Contains("Rsp", StringComparison.OrdinalIgnoreCase) || member.ToString()!.Contains("Ack", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(VnpayIpnInternalIntake).GetFields(BindingFlags.NonPublic | BindingFlags.Instance), field => field.FieldType.Name.Contains("Logger", StringComparison.Ordinal)); // nothing that could log a query

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "Back_End", "src")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var named = Directory.EnumerateFiles(Path.Combine(root.FullName, "Back_End", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains("VnpayIpnInternalIntake", StringComparison.Ordinal))
            .Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["PaymentIpnObservationStore.cs", "VnpayIpnInternalIntake.cs"], named); // the store's remark and the intake itself: no route, registration, worker, recovery or reconciliation file names it
    }
}
