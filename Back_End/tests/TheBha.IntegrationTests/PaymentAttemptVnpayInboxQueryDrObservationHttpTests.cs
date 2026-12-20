using System.Reflection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-4: an inbox row written by the internal IPN intake (A9-3) is re-read by its id from a new scope, its reference goes to the bound-merchant QueryDR lookup (A8C), and an authentic answer goes to the mapper (A7E1), on PostgreSQL. Attempts are made by the real checkout, the callback is
/// signed by <see cref="VnpayIpnBoundSupport"/> and the answers by <see cref="VnpayQueryDrBoundSupport"/>, which take nothing from the code under test; the HTTP side is a recording handler that answers from the request it gets. Rows that the intake cannot make (another provider, another status, no reference) are
/// fixtures of inconsistent data, on purpose, to reach the observer's refusals; they are never passed to a runtime caller. Nothing registers the observer. Every code, key, host and address is made up.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private async Task<VnpayInboxQueryDrObservation> ObserveAsync(
        Guid rowId,
        VnpayMerchantConfigSelector selector,
        HttpMessageHandler handler,
        BoundChain chain,
        string provider = IpnProvider,
        TimeSpan? timeout = null,
        CancellationToken token = default,
        IPaymentAttemptQuerySessionReader? sessions = null)
    {
        await using var context = NewContext(); // a new scope for every observation
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var transport = VnpayQueryDrHttpTransport.CreateKeyless(client, new VnpayQueryDrEndpointOptions(ChainEndpoint, timeout ?? TimeSpan.FromSeconds(30)), TimeProvider.System);
        var options = new VnpayQueryDrBoundLookupOptions(provider, BoundQueryIp);
        var lookup = new VnpayQueryDrBoundMerchantLookup(sessions ?? new PaymentAttemptQuerySessionReader(context), transport, selector, options);
        return await new VnpayInboxQueryDrObserver(new PaymentInboxRowReader(context), lookup)
            .ObserveAsync(rowId, ChainRequestId, chain.IssuedAt.AddDays(1), token).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
    }

    private async Task<Guid> SeedInboxFixtureAsync(string provider, string eventId, string hash, string? reference, bool signatureValid = true, Action<PaymentProviderEvent>? change = null)
    {
        await using var seed = NewContext();
        var row = new PaymentProviderEvent(Guid.NewGuid(), provider, eventId, signatureValid, hash, T1, reference);
        change?.Invoke(row);
        seed.PaymentProviderEvents.Add(row);
        await seed.SaveChangesAsync();
        return row.Id;
    }

    [Fact]
    public async Task A_Received_row_the_intake_wrote_goes_through_the_attempts_own_merchant_reference_and_date_to_one_signed_QueryDR_and_the_mapper_reports_a_payment_while_the_row_and_every_other_table_stay_as_they_were_and_a_triage_row_never_enters()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var received = IpnRaw(chain, KeyA, amountTimes100: "20000", responseCode: "24"); // 200 VND and a failure code: neither is read by the observation
        var mismatched = IpnRaw(chain, KeyB, tmnCode: MerchantB, responseCode: "07");
        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(received, T1));
        Assert.Equal(VnpayIpnIntakeOutcome.ObservationRecorded, await IntakeAsync(mismatched, T2));
        var row = Assert.Single(await InboxAsync());
        Assert.Equal(PaymentProviderEventSource.VnpayAuthenticatedIpn, row.Source);
        var triage = Assert.Single(await ObservationsAsync());
        Assert.NotEqual(row.Id, triage.Id);
        var heldInbox = await InboxRowsAsync();
        var heldTriage = await ObservationRowsAsync();
        var others = await IntakeOtherTablesAsync();

        // The way in: the id of the Received row. The answer is signed by A's key for the attempt's own reference and amount, built here and not by the code under test.
        var handler = BoundAnswering(chain, KeyA);
        var observed = await ObserveAsync(row.Id, BoundMerchants(), handler, chain);

        Assert.Equal((VnpayInboxObservationStage.Observed, null), (observed.Stage, observed.RowRefusal));
        Assert.Equal(VnpayQueryDrOutcomeKind.PaymentReported, observed.Outcome!.Kind);
        Assert.Equal(("14098765", long.Parse(chain.PayAmount) / 100), (observed.Outcome.ProviderTransactionId, observed.Outcome.AmountVnd)); // the attempt's amount, not the callback's 200 VND
        Assert.Equal(VnpayQueryDrLookupOutcome.Called, observed.Lookup!.Outcome);
        Assert.Equal(VnpayQueryDrCallOutcome.Verified, observed.Lookup.Call!.Outcome);
        Assert.Equal(1, handler.Calls);
        AssertAskedAs(chain, handler, KeyA, KeyB); // the attempt's merchant, reference and stored date, signed with A's key and not B's: nothing of the callback, its hash or the property's current merchant

        // The triage row of the mismatched callback is not an inbox row: its id stops at the row read, and nothing is asked of VNPAY.
        var other = BoundAnswering(chain, KeyA);
        var refused = await ObserveAsync(triage.Id, BoundMerchants(), other, chain);
        Assert.Equal((VnpayInboxObservationStage.RowRefused, VnpayInboxRowRefusal.RowMissing, 0), (refused.Stage, refused.RowRefusal, other.Calls));

        // Nothing was written: the row is still Received with its content, time and xmin; the triage row, every attempt, evidence, transaction, booking, folio and outbox row is as it was.
        Assert.Equal(PaymentEventProcessingStatus.Received, Assert.Single(await InboxAsync()).ProcessingStatus);
        Assert.Equal(heldInbox, await InboxRowsAsync());
        Assert.Equal(heldTriage, await ObservationRowsAsync());
        Assert.Equal(others, await IntakeOtherTablesAsync());
        await AssertDestinationsAsync(1, 1, "observed");
    }

    [Fact]
    public async Task A_missing_row_another_provider_another_status_a_foreign_event_id_and_a_missing_or_malformed_reference_stop_before_the_handler_and_a_lookup_that_cannot_be_sent_is_kept_apart_from_a_transport_failure_and_a_refused_answer()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(IpnRaw(chain, KeyA), T1));
        var good = Assert.Single(await InboxAsync());

        // FIXTURES OF INCONSISTENT DATA: rows the intake cannot make. The first two columns of an id are its namespace and its hash; only the thing under test differs.
        var hash = (char c) => new string(c, 64);
        var fixtures = new (string Name, Guid Id, VnpayInboxRowRefusal Expected, string Provider)[]
        {
            ("no row at all", Guid.NewGuid(), VnpayInboxRowRefusal.RowMissing, IpnProvider),
            ("a row of another provider", await SeedInboxFixtureAsync("other", "ipn1:" + hash('1'), hash('1'), chain.Reference), VnpayInboxRowRefusal.ProviderMismatch, IpnProvider),
            ("the same row asked as another provider", good.Id, VnpayInboxRowRefusal.ProviderMismatch, "other"),
            ("a Processed row", await SeedInboxFixtureAsync(IpnProvider, "ipn1:" + hash('2'), hash('2'), chain.Reference, change: event_ => event_.MarkProcessed(null)), VnpayInboxRowRefusal.NotReceived, IpnProvider),
            ("an Ignored row", await SeedInboxFixtureAsync(IpnProvider, "ipn1:" + hash('3'), hash('3'), chain.Reference, change: event_ => event_.MarkIgnored()), VnpayInboxRowRefusal.NotReceived, IpnProvider),
            ("a Rejected row (invalid signature)", await SeedInboxFixtureAsync(IpnProvider, "ipn1:" + hash('4'), hash('4'), chain.Reference, signatureValid: false), VnpayInboxRowRefusal.NotReceived, IpnProvider),
            ("an event id of another namespace", await SeedInboxFixtureAsync(IpnProvider, "gw:" + hash('5'), hash('5'), chain.Reference), VnpayInboxRowRefusal.EventIdOutsideNamespace, IpnProvider),
            ("an ipn1: id that is not the row's own hash", await SeedInboxFixtureAsync(IpnProvider, "ipn1:" + hash('6'), hash('7'), chain.Reference), VnpayInboxRowRefusal.EventIdOutsideNamespace, IpnProvider),
            ("no reference", await SeedInboxFixtureAsync(IpnProvider, "ipn1:" + hash('8'), hash('8'), null), VnpayInboxRowRefusal.ReferenceMissing, IpnProvider),
            ("a malformed reference", await SeedInboxFixtureAsync(IpnProvider, "ipn1:" + hash('9'), hash('9'), "bha_" + new string('z', 32)), VnpayInboxRowRefusal.ReferenceMalformed, IpnProvider),
        };

        var heldInbox = await InboxRowsAsync();
        var others = await IntakeOtherTablesAsync();
        foreach (var (name, id, expected, provider) in fixtures)
        {
            var handler = BoundAnswering(chain, KeyA);

            var result = await ObserveAsync(id, BoundMerchants(), handler, chain, provider);

            Assert.True((VnpayInboxObservationStage.RowRefused, expected, 0, null) == (result.Stage, result.RowRefusal, handler.Calls, result.Lookup), name); // stopped before the lookup: no attempt read, nothing sent
        }

        Assert.Equal(heldInbox, await InboxRowsAsync()); // the Received row and every fixture, byte for byte, with xmin

        // Through fake answers, from the Received row the intake wrote.
        var noCollection = new VnpayQueryDrBoundSupport.RecordingHandler(_ => VnpayQueryDrBoundSupport.SignedAnswer(KeyA, chain.TmnCode, chain.TxnRef, chain.PayAmount, transactionStatus: "02"));
        var none = await ObserveAsync(good.Id, BoundMerchants(), noCollection, chain);
        Assert.Equal((VnpayInboxObservationStage.Observed, VnpayQueryDrOutcomeKind.NoCollectionReported, null, null, 1), (none.Stage, none.Outcome!.Kind, none.Outcome.ProviderTransactionId, none.Outcome.AmountVnd, noCollection.Calls));

        var wrongAmount = new VnpayQueryDrBoundSupport.RecordingHandler(_ => VnpayQueryDrBoundSupport.SignedAnswer(KeyA, chain.TmnCode, chain.TxnRef, "149999900")); // signed correctly, not the attempt's payable amount
        var rejected = await ObserveAsync(good.Id, BoundMerchants(), wrongAmount, chain);
        Assert.Equal((VnpayInboxObservationStage.ResponseRejected, VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.AmountMismatch, null), (rejected.Stage, rejected.Lookup!.Call!.Outcome, rejected.Lookup.Call.Rejection, rejected.Outcome)); // the mapper was not reached

        var wrongKey = new VnpayQueryDrBoundSupport.RecordingHandler(_ => VnpayQueryDrBoundSupport.SignedAnswer(KeyB, chain.TmnCode, chain.TxnRef, chain.PayAmount)); // B's key for A's merchant
        var forged = await ObserveAsync(good.Id, BoundMerchants(), wrongKey, chain);
        Assert.Equal((VnpayInboxObservationStage.ResponseRejected, VnpayQueryDrRejection.SignatureMismatch, null), (forged.Stage, forged.Lookup!.Call!.Rejection, forged.Outcome));

        var notConfigured = new VnpayQueryDrBoundSupport.RecordingHandler(_ => VnpayQueryDrBoundSupport.SignedAnswer(KeyA, chain.TmnCode, chain.TxnRef, chain.PayAmount));
        var onlyB = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr)]);
        var unsent = await ObserveAsync(good.Id, onlyB, notConfigured, chain);
        Assert.Equal((VnpayInboxObservationStage.LookupRefused, VnpayQueryDrLookupOutcome.NoMerchantConfiguration, null, 0), (unsent.Stage, unsent.Lookup!.Outcome, unsent.Outcome, notConfigured.Calls)); // not "not found", and B's key is never tried

        // A transport failure is its own stage: a handler that is too slow for the call's limit ends as a timeout, which is neither a rejection nor an observation.
        var slow = new VnpayQueryDrBoundSupport.RecordingHandler(_ => VnpayQueryDrBoundSupport.SignedAnswer(KeyA, chain.TmnCode, chain.TxnRef, chain.PayAmount)) { Wait = () => Task.Delay(TimeSpan.FromSeconds(2)) };
        var timedOut = await ObserveAsync(good.Id, BoundMerchants(), slow, chain, timeout: TimeSpan.FromMilliseconds(300));
        Assert.Equal((VnpayInboxObservationStage.TransportFailed, VnpayQueryDrCallOutcome.Timeout, null), (timedOut.Stage, timedOut.Lookup!.Call!.Outcome, timedOut.Outcome));

        Assert.Equal(heldInbox, await InboxRowsAsync());
        Assert.Equal(others, await IntakeOtherTablesAsync());
    }

    [Fact]
    public async Task A_lookup_of_another_provider_never_asks_about_a_Received_row_of_this_one_even_when_it_has_an_attempt_with_the_same_reference_and_the_same_provider_still_goes_through_QueryDR_to_the_mapper_with_the_row_unchanged()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(IpnRaw(chain, KeyA), T1));
        var row = Assert.Single(await InboxAsync());
        Assert.Equal(IpnProvider, row.Provider);
        var heldInbox = await InboxRowsAsync();
        var others = await IntakeOtherTablesAsync();

        // The lookup is configured for ANOTHER provider, and that provider has an attempt with this very reference (a spy answers for it, and counts every question). The row is A's: it stops at the row, before any attempt is asked about and before any HTTP.
        var spy = new VnpayIpnBoundSupport.CountingReader((provider, reference) => provider == "other" && reference == chain.Reference ? new PaymentAttemptQuerySession(long.Parse(chain.PayAmount) / 100, chain.PayDate, MerchantA) : null);
        var handler = BoundAnswering(chain, KeyA);
        var refused = await ObserveAsync(row.Id, BoundMerchants(), handler, chain, provider: "other", sessions: spy);
        Assert.Equal((VnpayInboxObservationStage.RowRefused, VnpayInboxRowRefusal.ProviderMismatch, null, 0, 0), (refused.Stage, refused.RowRefusal, refused.Lookup, spy.Asked.Count, handler.Calls));

        // The same row through a lookup of its own provider, with the same spy in front of the real reader: one question, in the row's provider, then QueryDR, then the mapper.
        var own = new VnpayIpnBoundSupport.CountingReader((provider, reference) => provider == IpnProvider && reference == chain.Reference ? new PaymentAttemptQuerySession(long.Parse(chain.PayAmount) / 100, chain.PayDate, MerchantA) : null);
        var answering = BoundAnswering(chain, KeyA);
        var observed = await ObserveAsync(row.Id, BoundMerchants(), answering, chain, sessions: own);
        Assert.Equal((VnpayInboxObservationStage.Observed, VnpayQueryDrOutcomeKind.PaymentReported, 1, 1), (observed.Stage, observed.Outcome!.Kind, own.Asked.Count, answering.Calls));
        Assert.Equal((IpnProvider, chain.Reference), own.Asked.Single());
        AssertAskedAs(chain, answering, KeyA, KeyB);

        Assert.Equal(heldInbox, await InboxRowsAsync()); // still Received, same content and xmin
        Assert.Equal(PaymentEventProcessingStatus.Received, Assert.Single(await InboxAsync()).ProcessingStatus);
        Assert.Equal(others, await IntakeOtherTablesAsync());
        await AssertDestinationsAsync(0, 1, "provider alignment");
    }

    [Fact]
    public async Task The_callers_cancellation_reaches_the_row_read_and_the_call_and_is_raised_not_turned_into_a_result()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(IpnRaw(chain, KeyA), T1));
        var row = Assert.Single(await InboxAsync());
        var held = await InboxRowsAsync();

        using (var before = new CancellationTokenSource())
        {
            await before.CancelAsync();
            var idle = BoundAnswering(chain, KeyA);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ObserveAsync(row.Id, BoundMerchants(), idle, chain, token: before.Token));

            Assert.Equal(0, idle.Calls);
        }

        using var during = new CancellationTokenSource();
        var holding = BoundAnswering(chain, KeyA);
        holding.Wait = async () =>
        {
            await during.CancelAsync(); // the row and the attempt were read; the call is in flight
            await Task.Delay(Timeout.Infinite, during.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ObserveAsync(row.Id, BoundMerchants(), holding, chain, token: during.Token));

        Assert.Equal(1, holding.Calls);
        Assert.Equal(held, await InboxRowsAsync());
    }

    [Fact]
    public void No_host_resolves_the_observer_or_the_row_reader_or_maps_a_route_for_it_and_only_its_own_files_name_them()
    {
        using var plain = PayHost();
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));

        foreach (var host in new[] { plain, bound.Host })
        {
            Assert.Null(host.Services.GetService<VnpayInboxQueryDrObserver>());
            Assert.Null(host.Services.GetService<VnpayInboxQueryDrInvoker>());
            Assert.Null(host.Services.GetService<IPaymentInboxRowReader>());
            Assert.Null(host.Services.GetService<PaymentInboxRowReader>());
            Assert.Null(host.Services.GetService<VnpayQueryDrBoundMerchantLookup>());
            var routes = host.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Select(endpoint => endpoint.RoutePattern.RawText ?? string.Empty).ToList();
            Assert.NotEmpty(routes); // the check looks at something
            Assert.DoesNotContain(routes, route => new[] { "ipn", "intake", "querydr", "observ" }.Any(word => route.Contains(word, StringComparison.OrdinalIgnoreCase)));
        }

        Assert.Equal(
            ["EventIdOutsideNamespace", "NotReceived", "ProviderMismatch", "ReferenceMalformed", "ReferenceMissing", "RowMissing", "SourceNotAuthenticatedIpn"],
            Enum.GetNames<VnpayInboxRowRefusal>().Order(StringComparer.Ordinal));
        Assert.Equal(
            ["InputInvalid", "LookupRefused", "Observed", "ResponseRejected", "RowRefused", "TransportFailed"],
            Enum.GetNames<VnpayInboxObservationStage>().Order(StringComparer.Ordinal)); // no NotFound, Paid, Failed, Processed or Acknowledged
        var observer = typeof(VnpayInboxQueryDrObserver);
        Assert.DoesNotContain(observer.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly), member => member.ToString()!.Contains("Rsp", StringComparison.OrdinalIgnoreCase) || member.ToString()!.Contains("Ack", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(observer.GetFields(BindingFlags.NonPublic | BindingFlags.Instance), field => field.FieldType.Name.Contains("Logger", StringComparison.Ordinal) || field.FieldType.Name.Contains("DbContext", StringComparison.Ordinal)); // nothing that could log, and no context that could write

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
        Assert.Equal(["VnpayInboxQueryDrInvoker.cs", "VnpayInboxQueryDrObserver.cs"], Naming("VnpayInboxQueryDrObserver")); // PR17A9-6: the invoker names the observer it calls, and nothing else does
        Assert.Equal(["VnpayInboxQueryDrInvoker.cs"], Naming("VnpayInboxQueryDrInvoker")); // no route, registration, worker, recovery or reconciliation file names the invoker
        Assert.Equal(["PaymentInboxRowReader.cs", "VnpayInboxQueryDrObserver.cs"], Naming("PaymentInboxRowReader")); // no route, registration, worker, recovery or reconciliation file names the reader
    }
}
