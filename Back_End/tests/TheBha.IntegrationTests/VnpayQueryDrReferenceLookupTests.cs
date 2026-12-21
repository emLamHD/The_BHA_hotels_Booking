using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-ROADMAP-PR15-01A, offline: the lookup-only question about one provider reference. A fake attempt reader, a fake handler and a scripted clock; no database, no host, no provider. Answers are signed by <see cref="VnpayQueryDrBoundSupport"/>, which uses nothing of the code under test.
/// Every code, key, host and address is made up: these are fixtures, not evidence of what real VNPAY sends. Response code 91 (not found) and the other non-"00" codes stop in the verifier (<c>VnpayQueryDrResponseVerifierTests</c>) before any seam, so they are not repeated here.
/// </summary>
public sealed class VnpayQueryDrReferenceLookupTests
{
    private const string Endpoint = "https://qdr-ref.invalid/merchant_webapi/api/transaction";
    private const string Key = "TEST_ONLY_FAKE_SECRET_R15A1";
    private const string OtherKey = "TEST_ONLY_FAKE_SECRET_R15A2";
    private const string Reference = "bha_0123456789abcdef0123456789abcdef";
    private const string TxnRef = "bha0123456789abcdef0123456789abcdef";
    private const string StoredDate = "20261219120000";
    private const long Payable = 1_500_000L;
    private const string Times100 = "150000000";

    private static readonly VnpayMerchantConfig Merchant = new("TESTMRC1", Key, VnpayMerchantUse.SignQueryDr);
    private static readonly PaymentAttemptQuerySession Attempt = new(Payable, StoredDate, "TESTMRC1");
    private static readonly Regex RequestIdShape = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);

    private sealed class FakeReader(PaymentAttemptQuerySession? row) : IPaymentAttemptQuerySessionReader
    {
        public int Calls { get; private set; }

        public Task<PaymentAttemptQuerySession?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(provider == "vnpay" && providerReference == Reference ? row : null);
        }
    }

    /// <summary>The lookup's clock: a script of instants, one per read, that counts its reads and refuses a read beyond the script.</summary>
    private sealed class ScriptedClock(params DateTimeOffset[] script) : TimeProvider
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public override DateTimeOffset GetUtcNow()
        {
            var index = Interlocked.Increment(ref _reads) - 1;
            return index < script.Length ? script[index] : throw new InvalidOperationException("The lookup read the clock more often than the script allows.");
        }
    }

    private sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return respond(cancellationToken);
        }
    }

    private static VnpayQueryDrBoundSupport.RecordingHandler Answering(string transactionNo = "14098765", string status = "00", string key = Key, string tmnCode = "TESTMRC1", string amount = Times100, string? txnRef = null) =>
        new(body => VnpayQueryDrBoundSupport.SignedAnswer(key, tmnCode, txnRef ?? body.GetProperty("vnp_TxnRef").GetString()!, amount, transactionNo, status));

    private static VnpayQueryDrReferenceLookup Lookup(FakeReader reader, HttpMessageHandler handler, TimeProvider clock, TimeSpan? timeout = null)
    {
        var client = new HttpClient(handler, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var transport = VnpayQueryDrHttpTransport.CreateKeyless(client, new VnpayQueryDrEndpointOptions(Endpoint, timeout ?? TimeSpan.FromSeconds(30)), TimeProvider.System);
        return new VnpayQueryDrReferenceLookup(new VnpayQueryDrBoundMerchantLookup(reader, transport, new VnpayMerchantConfigSelector([Merchant]), new VnpayQueryDrBoundLookupOptions("vnpay", "192.0.2.10")), clock);
    }

    private static ScriptedClock Clock(int reads = 1) => new(Enumerable.Range(0, reads).Select(i => new DateTimeOffset(2026, 12, 20, 3, 0, i, TimeSpan.Zero)).ToArray());

    private static async Task<VnpayQueryDrReferenceLookupResult> AskAsync(HttpMessageHandler handler, PaymentAttemptQuerySession? row = null, string reference = Reference, TimeSpan? timeout = null)
    {
        var reader = new FakeReader(row ?? Attempt);
        return await Lookup(reader, handler, Clock(), timeout).QueryAsync(reference);
    }

    private static void AssertNoConclusion(VnpayQueryDrReferenceLookupResult result)
    {
        Assert.Equal(VnpayQueryDrReferenceLookupKind.Unresolved, result.Kind);
        Assert.Null(result.Payment);
        Assert.NotNull(result.Stage);
    }

    /// <summary>The result's whole public surface, followed through every nested type: only enums and the four-fact payment. The verified transaction (and with it PayDate), the lookup and call results, the mapper outcome, raw text and exceptions are not reachable from it.</summary>
    private static void AssertResultCarriesOnlyFactsAndTypedCauses()
    {
        Assert.Equal(["CallOutcome", "Kind", "LookupRefusal", "Payment", "Rejection", "Stage", "UnresolvedReason"], typeof(VnpayQueryDrReferenceLookupResult).GetProperties().Select(p => p.Name).Order().ToArray());
        var seen = new HashSet<Type>();
        var pending = new Queue<Type>([typeof(VnpayQueryDrReferenceLookupResult)]);
        while (pending.Count > 0)
        {
            foreach (var property in pending.Dequeue().GetProperties())
            {
                var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                if (!type.IsEnum && !type.IsPrimitive && seen.Add(type))
                {
                    pending.Enqueue(type);
                }
            }
        }

        Assert.Equal([typeof(string), typeof(VnpayQueryDrReportedPayment)], seen.OrderBy(t => t.Name).ToArray()); // string: the payment's reference, merchant and transaction number, and nothing else
    }

    [Fact]
    public async Task A_verified_paid_answer_gives_the_reference_merchant_amount_and_transaction_number_as_they_are_and_no_currency_paid_at_or_charge()
    {
        var handler = Answering(transactionNo: "0123");
        var reader = new FakeReader(Attempt);

        var result = await Lookup(reader, handler, Clock()).QueryAsync(Reference);

        Assert.Equal(VnpayQueryDrReferenceLookupKind.PaymentReported, result.Kind);
        Assert.Equal(new VnpayQueryDrReportedPayment(Reference, "TESTMRC1", Payable, "0123"), result.Payment); // the number keeps its leading zero; the amount is whole VND as the mapper has it
        Assert.Equal((1, 1), (handler.Calls, reader.Calls)); // one POST, and the attempt was read once, not again for the facts
        Assert.Equal(["AmountVnd", "MerchantId", "ProviderReference", "ProviderTransactionId"], typeof(VnpayQueryDrReportedPayment).GetProperties().Select(p => p.Name).Order().ToArray());
        AssertResultCarriesOnlyFactsAndTypedCauses();
        Assert.DoesNotContain("TESTMRC1", result.Payment!.ToString()); // prints no member
    }

    [Fact]
    public async Task A_verified_answer_that_reports_no_collection_is_the_only_success_without_a_payment()
    {
        foreach (var status in new[] { "01", "02" })
        {
            var handler = Answering(status: status);

            var result = await AskAsync(handler);

            Assert.Equal((VnpayQueryDrReferenceLookupKind.NoCollectionReported, 1), (result.Kind, handler.Calls));
            Assert.Null(result.Payment);
            Assert.Null(result.Stage); // no cause: nothing went wrong
        }
    }

    [Fact]
    public async Task A_verified_answer_the_mapper_cannot_place_is_unresolved_and_never_the_no_collection_branch()
    {
        foreach (var status in new[] { "04", "05", "06", "07", "08", "09", "10", "11", "20" })
        {
            var result = await AskAsync(Answering(status: status));

            AssertNoConclusion(result);
            Assert.Equal((VnpayQueryDrReferenceLookupStage.MapperUnresolved, VnpayQueryDrUnresolvedReason.StatusNotMapped), (result.Stage, result.UnresolvedReason));
        }
    }

    [Fact]
    public async Task An_answer_for_another_key_merchant_reference_or_amount_or_without_a_transaction_number_is_rejected_and_concludes_nothing()
    {
        var cases = new (string Name, VnpayQueryDrBoundSupport.RecordingHandler Handler, VnpayQueryDrRejection Expected)[]
        {
            ("other key", Answering(key: OtherKey), VnpayQueryDrRejection.SignatureMismatch),
            ("other merchant", Answering(tmnCode: "TESTMRC2"), VnpayQueryDrRejection.MerchantMismatch),
            ("other reference", Answering(txnRef: "bhaffffffffffffffffffffffffffffffff"), VnpayQueryDrRejection.ReferenceMismatch),
            ("other amount", Answering(amount: "150000100"), VnpayQueryDrRejection.AmountMismatch),
            ("no transaction number", Answering(transactionNo: "0", status: "01"), VnpayQueryDrRejection.NoTransactionNumber),
        };

        foreach (var (name, handler, expected) in cases)
        {
            var result = await AskAsync(handler);

            AssertNoConclusion(result);
            Assert.True((VnpayQueryDrReferenceLookupStage.ResponseRejected, VnpayQueryDrCallOutcome.ResponseRejected, expected, 1) == (result.Stage, result.CallOutcome, result.Rejection, handler.Calls), name);
            Assert.Null(result.UnresolvedReason);
        }
    }

    [Fact]
    public async Task A_failed_call_is_unresolved_with_its_own_cause_one_POST_and_no_retry()
    {
        var cases = new (string Name, StubHandler Handler, TimeSpan? Timeout, VnpayQueryDrCallOutcome Expected)[]
        {
            ("HTTP 500", new(_ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError))), null, VnpayQueryDrCallOutcome.HttpStatusNotSuccessful),
            ("connection failure", new(_ => throw new HttpRequestException("fake")), null, VnpayQueryDrCallOutcome.TransportFailure),
            ("time limit", new(async token =>
            {
                await Task.Delay(System.Threading.Timeout.Infinite, token); // the transport's own limit, not the caller's, ends it
                return new HttpResponseMessage();
            }), TimeSpan.FromMilliseconds(200), VnpayQueryDrCallOutcome.Timeout),
        };

        foreach (var (name, handler, timeout, expected) in cases)
        {
            var result = await AskAsync(handler, timeout: timeout);

            AssertNoConclusion(result);
            Assert.True((VnpayQueryDrReferenceLookupStage.TransportFailed, expected, 1) == (result.Stage, result.CallOutcome, handler.Calls), name);
            Assert.Null(result.Rejection); // no body reached the verifier
            Assert.Null(result.UnresolvedReason);
        }
    }

    [Fact]
    public async Task A_lookup_that_cannot_be_sent_is_unresolved_with_no_POST()
    {
        var cases = new (string Name, PaymentAttemptQuerySession? Row, string Reference, VnpayQueryDrReferenceLookupStage Stage, VnpayQueryDrLookupOutcome? Refusal, VnpayQueryDrCallOutcome? Call)[]
        {
            ("no attempt", null, Reference, VnpayQueryDrReferenceLookupStage.LookupRefused, VnpayQueryDrLookupOutcome.NoAttempt, null),
            ("unknown reference", Attempt, "bha_ffffffffffffffffffffffffffffffff", VnpayQueryDrReferenceLookupStage.LookupRefused, VnpayQueryDrLookupOutcome.NoAttempt, null),
            ("merchant not bound", new(Payable, StoredDate), Reference, VnpayQueryDrReferenceLookupStage.LookupRefused, VnpayQueryDrLookupOutcome.MerchantNotBound, null),
            ("no stored date", new(Payable, null, "TESTMRC1"), Reference, VnpayQueryDrReferenceLookupStage.LookupRefused, VnpayQueryDrLookupOutcome.NoTransactionDate, null),
            ("stored date not a real date", new(Payable, "20261319120000", "TESTMRC1"), Reference, VnpayQueryDrReferenceLookupStage.InputInvalid, null, VnpayQueryDrCallOutcome.InvalidInput),
        };

        foreach (var (name, row, reference, stage, refusal, call) in cases)
        {
            var handler = Answering();

            var result = await Lookup(new FakeReader(row), handler, Clock()).QueryAsync(reference); // AskAsync would turn a null row into the default attempt

            AssertNoConclusion(result);
            Assert.True((stage, refusal, call, 0) == (result.Stage, result.LookupRefusal, result.CallOutcome, handler.Calls), name);
        }
    }

    [Fact]
    public async Task A_cancelled_caller_costs_no_read_no_clock_and_no_POST_and_a_cancel_during_the_call_is_raised_not_retried()
    {
        using (var before = new CancellationTokenSource())
        {
            await before.CancelAsync();
            var idle = Answering();
            var idleReader = new FakeReader(Attempt);
            var idleClock = Clock();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Lookup(idleReader, idle, idleClock).QueryAsync(Reference, before.Token));

            Assert.Equal((0, 0, 0), (idle.Calls, idleReader.Calls, idleClock.Reads));
        }

        using var during = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = Answering();
        holding.Wait = async () =>
        {
            entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, during.Token);
        };
        var clock = Clock();

        var pending = Lookup(new FakeReader(Attempt), holding, clock).QueryAsync(Reference, during.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
        await during.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending); // raised: not a Timeout or TransportFailure result
        Assert.Equal((1, 1), (holding.Calls, clock.Reads));
    }

    [Fact]
    public async Task Each_invocation_has_its_own_request_id_reads_the_clock_once_and_sends_that_instant_as_the_GMT_plus_7_create_date()
    {
        var handler = Answering();
        var clock = Clock(2);
        var lookup = Lookup(new FakeReader(Attempt), handler, clock);

        await lookup.QueryAsync(Reference);
        await lookup.QueryAsync(Reference);

        Assert.Equal((2, 2), (handler.Calls, clock.Reads));
        var bodies = handler.Bodies.Select(body => System.Text.Json.JsonDocument.Parse(body).RootElement).ToList();
        var ids = bodies.Select(body => body.GetProperty("vnp_RequestId").GetString()!).ToList();
        Assert.All(ids, id => Assert.Matches(RequestIdShape, id));
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal(["20261220100000", "20261220100001"], bodies.Select(body => body.GetProperty("vnp_CreateDate").GetString()).ToArray());
        Assert.All(bodies, body => Assert.Equal(StoredDate, body.GetProperty("vnp_TransactionDate").GetString())); // the committed PAY date, never the query instant
    }

    [Fact]
    public void The_default_infrastructure_composition_does_not_resolve_or_register_the_lookup_or_the_path_under_it()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:TheBhaDatabase"] = "Host=localhost;Database=never_opened" }).Build();
        var services = new ServiceCollection().AddLogging().AddInfrastructure(configuration);
        using var provider = services.BuildServiceProvider(); // nothing is resolved here, so no database is opened
        var types = new[] { typeof(VnpayQueryDrReferenceLookup), typeof(VnpayQueryDrBoundMerchantLookup), typeof(VnpayQueryDrHttpTransport), typeof(VnpayInboxQueryDrObserver), typeof(VnpayInboxQueryDrInvoker), typeof(IPaymentAttemptQuerySessionReader) };

        Assert.All(types, type => Assert.Null(provider.GetService(type)));
        Assert.DoesNotContain(services, descriptor => types.Contains(descriptor.ServiceType) || types.Contains(descriptor.ImplementationType));
    }
}
