using System.Text.Json;
using System.Text.RegularExpressions;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-6: the internal invoker (<see cref="VnpayInboxQueryDrInvoker"/>) takes ONE inbox row id and a token, makes a new QueryDR request id and reads the clock once per invocation that goes on, and hands both to the existing observer, on PostgreSQL. The checkout, the signed IPN, the answers and the recording handler are the ones of the earlier files
/// (<see cref="VnpayIpnBoundSupport"/>, <see cref="VnpayQueryDrBoundSupport"/>); no VNPAY, no key and no host is real. The clock of the invoker is a scripted one that counts its reads; the transport keeps the system clock, so the count belongs to the invoker alone. One invoker, one handler and one database context serve both calls of a test that compares two invocations.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private static readonly Regex RequestIdShape = new("^[A-Za-z0-9]{32}$", RegexOptions.CultureInvariant);

    /// <summary>The invoker's clock: a script of instants, one per read, that counts its reads and refuses a read beyond the script.</summary>
    private sealed class ScriptedClock(params DateTimeOffset[] script) : TimeProvider
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public override DateTimeOffset GetUtcNow()
        {
            var index = Interlocked.Increment(ref _reads) - 1;
            return index < script.Length ? script[index] : throw new InvalidOperationException("The invoker read the clock more often than the script allows.");
        }
    }

    /// <summary>An invoker over the real row reader, attempt reader and lookup of one database context and one client, kept alive until the rig is disposed.</summary>
    private sealed class InvokerRig(TheBhaDbContext context, HttpClient client, VnpayInboxQueryDrInvoker invoker) : IAsyncDisposable
    {
        public VnpayInboxQueryDrInvoker Invoker => invoker;

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await context.DisposeAsync();
        }
    }

    private InvokerRig NewInvoker(VnpayMerchantConfigSelector selector, HttpMessageHandler handler, TimeProvider clock)
    {
        var context = NewContext();
        var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var transport = VnpayQueryDrHttpTransport.CreateKeyless(client, new VnpayQueryDrEndpointOptions(ChainEndpoint, TimeSpan.FromSeconds(30)), TimeProvider.System);
        var lookup = new VnpayQueryDrBoundMerchantLookup(new PaymentAttemptQuerySessionReader(context), transport, selector, new VnpayQueryDrBoundLookupOptions(IpnProvider, BoundQueryIp));
        return new InvokerRig(context, client, new VnpayInboxQueryDrInvoker(new VnpayInboxQueryDrObserver(new PaymentInboxRowReader(context), lookup), clock));
    }

    private static Task<VnpayInboxQueryDrObservation> InvokeAsync(InvokerRig rig, Guid rowId, CancellationToken token = default) =>
        rig.Invoker.InvokeAsync(rowId, token).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);

    private static (string RequestId, string CreateDate, string TransactionDate) Sent(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        return (root.GetProperty("vnp_RequestId").GetString()!, root.GetProperty("vnp_CreateDate").GetString()!, root.GetProperty("vnp_TransactionDate").GetString()!);
    }

    /// <summary>The checkout and the signed IPN of the earlier files: one committed attempt and ONE Received inbox row written by the intake.</summary>
    private async Task<(BoundChain Chain, PaymentProviderEvent Row)> ReceivedRowAsync(BoundHosted bound)
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(IpnRaw(chain, KeyA), T1));
        var row = Assert.Single(await InboxAsync());
        Assert.Equal((PaymentEventProcessingStatus.Received, PaymentProviderEventSource.VnpayAuthenticatedIpn), (row.ProcessingStatus, row.Source));
        return (chain, row);
    }

    [Fact]
    public async Task Two_invocations_on_the_same_Received_row_send_two_different_32_character_request_ids_one_POST_each_and_read_the_clock_once_each_and_write_nothing()
    {
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var (chain, row) = await ReceivedRowAsync(bound);
        var heldInbox = await InboxRowsAsync();
        var others = await IntakeOtherTablesAsync();
        var handler = BoundAnswering(chain, KeyA);
        var clock = new ScriptedClock(DateTimeOffset.Parse("2026-12-20T03:00:00Z"), DateTimeOffset.Parse("2026-12-20T03:00:01Z"));
        await using var rig = NewInvoker(BoundMerchants(), handler, clock);

        var first = await InvokeAsync(rig, row.Id);
        var afterFirst = (handler.Calls, clock.Reads);
        var second = await InvokeAsync(rig, row.Id);

        Assert.Equal((1, 1), afterFirst); // one POST and one clock read for the first invocation ...
        Assert.Equal((2, 2), (handler.Calls, clock.Reads)); // ... and one more of each for the second: nothing is retried or read twice
        Assert.Equal([VnpayInboxObservationStage.Observed, VnpayInboxObservationStage.Observed], [first.Stage, second.Stage]);
        var sent = handler.Bodies.Select(Sent).ToList();
        Assert.Equal(2, sent.Count);
        Assert.All(sent, one => Assert.Matches(RequestIdShape, one.RequestId)); // exactly 32 ASCII letters or digits
        Assert.NotEqual(sent[0].RequestId, sent[1].RequestId); // never the same id for two invocations of one invoker
        foreach (var id in new[] { row.Id.ToString("N"), chain.Reference["bha_".Length..], chain.TxnRef, ChainRequestId })
        {
            Assert.DoesNotContain(id, sent.Select(one => one.RequestId)); // not made from the row id, the reference or a constant
        }

        Assert.Equal(heldInbox, await InboxRowsAsync()); // still Received, same content and xmin
        Assert.Equal(others, await IntakeOtherTablesAsync());
        await AssertDestinationsAsync(0, 1, "two invocations");
    }

    [Fact]
    public async Task The_instant_the_invoker_reads_becomes_the_GMT_plus_7_CreateDate_across_midnight_while_the_TransactionDate_stays_the_committed_PAY_date()
    {
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var (chain, row) = await ReceivedRowAsync(bound);
        var stored = await ScalarAsync<string>($"""SELECT "CheckoutTransactionDate" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{chain.Id}' """);
        Assert.Equal(chain.PayDate, stored);
        // 16:59:59 UTC is 23:59:59 on the 21st in GMT+7; one second later it is the 22nd, while the UTC date is still the 21st.
        var before = DateTimeOffset.Parse("2026-12-21T16:59:59Z");
        var after = DateTimeOffset.Parse("2026-12-21T17:00:00Z");
        var handler = BoundAnswering(chain, KeyA);
        var clock = new ScriptedClock(before, after);
        await using var rig = NewInvoker(BoundMerchants(), handler, clock);

        await InvokeAsync(rig, row.Id);
        Assert.Equal(1, clock.Reads); // one read for the first invocation
        await InvokeAsync(rig, row.Id);

        Assert.Equal(2, clock.Reads);
        var sent = handler.Bodies.Select(Sent).ToList();
        Assert.Equal(["20261221235959", "20261222000000"], [sent[0].CreateDate, sent[1].CreateDate]);
        Assert.Equal(before.UtcDateTime.Date, after.UtcDateTime.Date); // the UTC date did not move: only the GMT+7 reading did
        Assert.All(sent, one => Assert.Equal(stored, one.TransactionDate)); // the committed PAY date, in both requests
        Assert.All(sent, one => Assert.NotEqual(one.TransactionDate, one.CreateDate)); // and never the instant of the query
        foreach (var body in handler.Bodies)
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            Assert.Equal((chain.TmnCode, chain.TxnRef), (root.GetProperty("vnp_TmnCode").GetString(), root.GetProperty("vnp_TxnRef").GetString()));
            Assert.True(VnpayQueryDrBoundSupport.RequestIsSignedWith(KeyA, root)); // the attempt's merchant, signed with its key and not the other
            Assert.False(VnpayQueryDrBoundSupport.RequestIsSignedWith(KeyB, root));
        }
    }

    [Fact]
    public async Task A_row_the_observer_refuses_returns_that_refusal_with_no_POST_and_the_clock_read_once()
    {
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var (chain, _) = await ReceivedRowAsync(bound);
        var hash = (char c) => new string(c, 64);
        var noSource = await SeedInboxFixtureAsync(IpnProvider, "ipn1:" + hash('1'), hash('1'), chain.Reference); // written by no intake: it carries no source
        var processed = await SeedInboxFixtureAsync(IpnProvider, "ipn1:" + hash('2'), hash('2'), chain.Reference, change: event_ => event_.MarkProcessed(null));
        var held = await InboxRowsAsync();
        var others = await IntakeOtherTablesAsync();
        var cases = new (string Name, Guid Id, VnpayInboxRowRefusal Expected)[]
        {
            ("a row with no stored source", noSource, VnpayInboxRowRefusal.SourceNotAuthenticatedIpn),
            ("a Processed row", processed, VnpayInboxRowRefusal.NotReceived),
            ("no row at all", Guid.NewGuid(), VnpayInboxRowRefusal.RowMissing),
        };

        foreach (var (name, id, expected) in cases)
        {
            var handler = BoundAnswering(chain, KeyA);
            var clock = new ScriptedClock(DateTimeOffset.Parse("2026-12-20T03:00:00Z"));
            await using var rig = NewInvoker(BoundMerchants(), handler, clock);

            var result = await InvokeAsync(rig, id);

            Assert.True((VnpayInboxObservationStage.RowRefused, expected, null, 0, 1) == (result.Stage, result.RowRefusal, result.Lookup, handler.Calls, clock.Reads), name);
        }

        Assert.Equal(held, await InboxRowsAsync());
        Assert.Equal(others, await IntakeOtherTablesAsync());
    }

    [Fact]
    public async Task The_callers_cancellation_before_and_during_the_call_is_raised_without_a_second_POST_a_timeout_result_or_a_write()
    {
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var (chain, row) = await ReceivedRowAsync(bound);
        var held = await InboxRowsAsync();
        var others = await IntakeOtherTablesAsync();

        using (var before = new CancellationTokenSource())
        {
            await before.CancelAsync();
            var idle = BoundAnswering(chain, KeyA);
            var idleClock = new ScriptedClock();
            await using var idleRig = NewInvoker(BoundMerchants(), idle, idleClock);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeAsync(idleRig, row.Id, before.Token));

            Assert.Equal((0, 0), (idle.Calls, idleClock.Reads)); // a cancelled caller costs no POST and no clock read
        }

        using var during = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = BoundAnswering(chain, KeyA);
        holding.Wait = async () =>
        {
            entered.TrySetResult(); // the call is in flight: the row and the attempt were read
            await Task.Delay(Timeout.Infinite, during.Token);
        };
        var clock = new ScriptedClock(DateTimeOffset.Parse("2026-12-20T03:00:00Z"));
        await using var rig = NewInvoker(BoundMerchants(), holding, clock);

        var pending = InvokeAsync(rig, row.Id, during.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
        await during.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending); // raised: not a TransportFailed or Timeout result, not retried
        Assert.Equal((1, 1), (holding.Calls, clock.Reads));
        Assert.Equal(held, await InboxRowsAsync());
        Assert.Equal(others, await IntakeOtherTablesAsync());
    }

    [Fact]
    public async Task The_invoker_returns_the_observers_own_outcome_for_a_payment_a_rejected_answer_and_a_lookup_that_cannot_be_sent_and_only_observes()
    {
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var (chain, row) = await ReceivedRowAsync(bound);
        var held = await InboxRowsAsync();
        var others = await IntakeOtherTablesAsync();
        static object Shape(VnpayInboxQueryDrObservation o) =>
            (o.Stage, o.RowRefusal, o.Lookup?.Outcome, o.Lookup?.Call?.Outcome, o.Lookup?.Call?.Rejection, o.Outcome?.Kind, o.Outcome?.ProviderTransactionId, o.Outcome?.AmountVnd);
        var onlyB = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr)]);
        var scenarios = new (string Name, Func<VnpayQueryDrBoundSupport.RecordingHandler> Handler, VnpayMerchantConfigSelector Selector)[]
        {
            ("an authentic payment", () => BoundAnswering(chain, KeyA), BoundMerchants()),
            ("a signed answer for another amount", () => new VnpayQueryDrBoundSupport.RecordingHandler(_ => VnpayQueryDrBoundSupport.SignedAnswer(KeyA, chain.TmnCode, chain.TxnRef, "149999900")), BoundMerchants()),
            ("no collection reported", () => new VnpayQueryDrBoundSupport.RecordingHandler(_ => VnpayQueryDrBoundSupport.SignedAnswer(KeyA, chain.TmnCode, chain.TxnRef, chain.PayAmount, transactionStatus: "02")), BoundMerchants()),
            ("no configuration for the attempt's merchant", () => BoundAnswering(chain, KeyA), onlyB),
        };

        foreach (var (name, makeHandler, selector) in scenarios)
        {
            var direct = await ObserveAsync(row.Id, selector, makeHandler(), chain); // the observer itself, with its own request id and instant
            var handler = makeHandler();
            await using var rig = NewInvoker(selector, handler, new ScriptedClock(DateTimeOffset.Parse("2026-12-20T03:00:00Z")));

            var invoked = await InvokeAsync(rig, row.Id);

            Assert.True(Shape(direct).Equals(Shape(invoked)), name);
        }

        Assert.Equal(held, await InboxRowsAsync()); // every outcome left the row Received with its content and xmin
        Assert.Equal(PaymentEventProcessingStatus.Received, Assert.Single(await InboxAsync()).ProcessingStatus);
        Assert.Equal(others, await IntakeOtherTablesAsync());
        await AssertDestinationsAsync(0, 1, "outcomes");
    }
}
