using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text;
using System.Text.Json;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A7D on an isolated PostgreSQL, with a fake <see cref="HttpMessageHandler"/> and a made-up merchant, key and endpoint (a reserved <c>.invalid</c> host): the stored session of an attempt (PR17A4/A5, written through <see cref="PaymentAttemptStore.RecordSessionAsync"/>) is joined to the
/// QueryDR transport (PR17A7C). No network, no sandbox, no real credential, no sleep: the time limit is a hand-fired timer, and every ordering is made by the test.
/// The authentic response is the literal R1 of <c>VnpayQueryDrResponseVerifierTests</c> (its checksum was computed OUTSIDE the verifier); to be about that response the fixture sets the attempt's own merchant reference to the reference R1 was signed for with one raw UPDATE of the test database
/// (the store only ever generates random references), and nothing else is arranged by hand.
/// Every test is a Fact: a theory row is named after its data and the gate that compares what the build lists with what ran needs the same name on both sides (#253).
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class VnpayQueryDrSessionLookupTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string VnpayProvider = "vnpay-fixture";
    private const string Secret = "TEST_ONLY_FAKE_SECRET_QDRRESP_01";
    private const string Endpoint = "https://qdr-fixture.invalid/merchant_webapi/api/transaction";
    private const string Ref1 = "bha_0123456789abcdef0123456789abcdef";
    private const string OtherRef = "bha_fedcba9876543210fedcba9876543210";
    private const string StoredDate = "20250102030405";
    private const string RequestId = "REQ20270101A001";
    private static readonly DateTimeOffset QueriedAt = new(2027, 1, 1, 0, 0, 5, TimeSpan.FromHours(7));

    private const string R1Hash = "da91602beb55bf8845c6cca11475bdc227fc8a2d0d0afe318544d1332144dd02c9578b189a3e85df0520971b3a22a7d402b1fd70303c765a5f7ed5115d3986fa";

    private const string R1Json = "{\"vnp_ResponseId\":\"RESP20261231A001\",\"vnp_Command\":\"querydr\",\"vnp_ResponseCode\":\"00\",\"vnp_Message\":\"Query Success\",\"vnp_TmnCode\":\"TESTTMN1\",\"vnp_TxnRef\":\"bha0123456789abcdef0123456789abcdef\"," +
        "\"vnp_Amount\":\"150000000\",\"vnp_BankCode\":\"NCB\",\"vnp_PayDate\":\"20261231235812\",\"vnp_TransactionNo\":\"14012345\",\"vnp_TransactionType\":\"01\",\"vnp_TransactionStatus\":\"00\"," +
        "\"vnp_OrderInfo\":\"Pay booking bha-0001: deposit, night 2\",\"vnp_PromotionCode\":\"\",\"vnp_PromotionAmount\":\"\",\"vnp_SecureHash\":\"" + R1Hash + "\"}";

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public List<byte[]> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Bodies.Add(request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken));
            return await respond(request, cancellationToken);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public List<ManualTimer> Timers { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static StubHandler Replying(string json) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }));

    private static StubHandler Failing() => new((_, _) => throw new InvalidOperationException("the handler must not be called"));

    private async Task<Guid> AttemptAsync(string provider = VnpayProvider, PaymentOption option = PaymentOption.Full, string reference = Ref1, int offset = 3)
    {
        var created = await CreateAsync(Req(offset: offset, option: option), NewKey(), NewToken(), policy: Open(provider: provider));
        var id = created.Attempt!.AttemptId;
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "ProviderReference" = '{reference}' WHERE "Id" = '{id}'""");
        return id;
    }

    private async Task StoreSessionAsync(Guid id, string date = StoredDate)
    {
        await using var context = NewContext();
        var recorded = await new PaymentAttemptStore(context, Factory.Clock, Open(provider: VnpayProvider))
            .RecordSessionAsync(id, "fsess_vnpay", new StoredCheckoutLink("https://pay.fake.test/pay?txn=1&created=" + date, date), CancellationToken.None);
        Assert.Equal(PaymentSessionRecordStatus.Recorded, recorded.Status);
    }

    private async Task<VnpayQueryDrLookupResult> LookupAsync(
        StubHandler handler, string reference = Ref1, string secret = Secret, string tmnCode = "TESTTMN1", string provider = VnpayProvider, TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        await using var context = NewContext();
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var transport = new VnpayQueryDrHttpTransport(client, new VnpayQueryDrHttpOptions(Endpoint, secret, TimeSpan.FromSeconds(30)), clock ?? TimeProvider.System);
        var lookup = new VnpayQueryDrSessionLookup(new PaymentAttemptQuerySessionReader(context), transport, new VnpayQueryDrLookupOptions(provider, tmnCode, "192.0.2.10"));
        return await lookup.QueryAsync(reference, RequestId, QueriedAt, cancellationToken).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
    }

    /// <summary>The xmin and a hash of every row of every table a payment, a booking or an outbox could touch.</summary>
    private async Task<string> SnapshotAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[] { "PaymentAttempts", "PaymentTransactions", "PaymentChargeEvidence", "PaymentProviderEvents", "InventoryHolds", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents", "AdminActivities" })
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts);
    }

    private static JsonElement Sent(StubHandler handler, out JsonDocument document)
    {
        document = JsonDocument.Parse(Assert.Single(handler.Bodies));
        return document.RootElement;
    }

    // ---- A1 ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_stored_date_and_the_payable_amount_of_one_attempt_row_reach_the_handler_and_an_authentic_answer_is_verified_against_that_attempt()
    {
        await SeedAsync();
        var id = await AttemptAsync();
        await StoreSessionAsync(id);
        var createdAt = await ScalarAsync<string>($"""SELECT to_char("CreatedAtUtc" AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISS') AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{id}' """);
        Assert.Equal(1_500_000L, await ScalarAsync<long>($"""SELECT "PayableAmount" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{id}' """));
        Assert.NotEqual(StoredDate, createdAt); // the stored date is neither the attempt's creation instant ...
        Assert.NotEqual("20270101000005", StoredDate); // ... nor the instant of the query
        var before = await SnapshotAsync();

        var handler = Replying(R1Json);
        var result = await LookupAsync(handler);

        Assert.Equal(VnpayQueryDrLookupOutcome.Called, result.Outcome);
        Assert.Equal(VnpayQueryDrCallOutcome.Verified, result.Call!.Outcome);
        var transaction = result.Call.Transaction!;
        Assert.Equal(("TESTTMN1", Ref1, 1_500_000L, "00", "00", "01", "14012345"), (transaction.TmnCode, transaction.ProviderReference, transaction.AmountVnd, transaction.ResponseCode, transaction.TransactionStatus, transaction.TransactionType, transaction.TransactionNo));

        var root = Sent(handler, out var document);
        using (document)
        {
            Assert.Equal("bha0123456789abcdef0123456789abcdef", root.GetProperty("vnp_TxnRef").GetString());
            Assert.Equal(StoredDate, root.GetProperty("vnp_TransactionDate").GetString());
            Assert.Equal("20270101000005", root.GetProperty("vnp_CreateDate").GetString());
            Assert.Equal(RequestId, root.GetProperty("vnp_RequestId").GetString());
            Assert.Equal("TESTTMN1", root.GetProperty("vnp_TmnCode").GetString());
            Assert.Equal("192.0.2.10", root.GetProperty("vnp_IpAddr").GetString());
            Assert.Equal(VnpayQueryDrSessionLookup.OrderInfo, root.GetProperty("vnp_OrderInfo").GetString());
        }

        Assert.Equal(before, await SnapshotAsync()); // reading and asking changed no row
    }

    [Fact]
    public async Task The_reader_projects_both_values_of_one_row_exactly_and_prints_no_member()
    {
        await SeedAsync();
        var id = await AttemptAsync();
        await using (var context = NewContext())
        {
            var without = await new PaymentAttemptQuerySessionReader(context).FindAsync(VnpayProvider, Ref1, CancellationToken.None);
            Assert.Equal((1_500_000L, (string?)null), (without!.PayableAmount, without.CheckoutTransactionDate));
        }

        await StoreSessionAsync(id);
        await using (var context = NewContext())
        {
            var reader = new PaymentAttemptQuerySessionReader(context);
            var with = await reader.FindAsync(VnpayProvider, Ref1, CancellationToken.None);
            Assert.Equal((1_500_000L, StoredDate), (with!.PayableAmount, with.CheckoutTransactionDate));
            Assert.DoesNotContain(StoredDate, with.ToString());
            Assert.Null(await reader.FindAsync(VnpayProvider, Ref1.ToUpperInvariant(), CancellationToken.None));
            Assert.Null(await reader.FindAsync(VnpayProvider, Ref1 + " ", CancellationToken.None));
            Assert.Null(await reader.FindAsync("fake-test", Ref1, CancellationToken.None));
        }
    }

    // ---- A2 ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task No_attempt_or_an_attempt_of_another_provider_never_reaches_the_handler()
    {
        await SeedAsync();
        var id = await AttemptAsync(provider: "fake-test");
        await StoreSessionAsync(id);
        var before = await SnapshotAsync();

        foreach (var (reference, provider) in new[] { (Ref1, VnpayProvider), (OtherRef, VnpayProvider), (Ref1.ToUpperInvariant(), "fake-test"), (Ref1, "FAKE-TEST") })
        {
            var handler = Failing();
            var result = await LookupAsync(handler, reference, provider: provider);

            Assert.Equal(VnpayQueryDrLookupOutcome.NoAttempt, result.Outcome);
            Assert.Null(result.Call);
            Assert.Equal(0, handler.Calls);
        }

        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task An_attempt_without_a_stored_session_has_no_transaction_date_and_none_is_invented()
    {
        await SeedAsync();
        var id = await AttemptAsync();
        var handler = Failing();

        var fresh = await LookupAsync(handler);
        await using (var context = NewContext())
        {
            Assert.Equal(PaymentSessionRecordStatus.Recorded, (await new PaymentAttemptStore(context, Factory.Clock, Open(provider: VnpayProvider)).RecordSessionAsync(id, "fsess_vnpay", null, CancellationToken.None)).Status);
        }

        var referenceOnly = await LookupAsync(handler);

        Assert.Equal((VnpayQueryDrLookupOutcome.NoTransactionDate, VnpayQueryDrLookupOutcome.NoTransactionDate), (fresh.Outcome, referenceOnly.Outcome));
        Assert.Null(fresh.Call);
        Assert.Null(referenceOnly.Call);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task An_attempt_past_its_checkout_expiry_is_still_asked_with_the_date_the_link_was_signed_with()
    {
        await SeedAsync();
        var id = await AttemptAsync();
        await StoreSessionAsync(id);
        var expires = await ScalarAsync<DateTime>($"""SELECT "ExpiresAtUtc" AT TIME ZONE 'UTC' AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{id}' """);
        Assert.True(QueriedAt.UtcDateTime > DateTime.SpecifyKind(expires, DateTimeKind.Utc).AddHours(168)); // long past the checkout expiry and past the 168 hours after it

        var handler = Replying(R1Json);
        var result = await LookupAsync(handler);

        Assert.Equal(VnpayQueryDrCallOutcome.Verified, result.Call!.Outcome);
        var root = Sent(handler, out var document);
        using (document)
        {
            Assert.Equal(StoredDate, root.GetProperty("vnp_TransactionDate").GetString());
        }
    }

    [Fact]
    public async Task A_stored_date_that_cannot_be_signed_is_a_data_failure_before_the_handler_and_not_a_provider_answer()
    {
        await SeedAsync();
        var id = await AttemptAsync();
        await StoreSessionAsync(id);
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "CheckoutTransactionDate" = '20250231000000' WHERE "Id" = '{id}'"""); // passes the table's pattern, is not a real day
        var handler = Failing();

        var result = await LookupAsync(handler);

        Assert.Equal(VnpayQueryDrLookupOutcome.Called, result.Outcome);
        Assert.Equal(VnpayQueryDrCallOutcome.InvalidInput, result.Call!.Outcome);
        Assert.Null(result.Call.Transaction);
        Assert.Equal(0, handler.Calls);
    }

    // ---- A3 ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_wrong_signature_or_an_authentic_answer_about_another_merchant_reference_or_amount_gives_no_transaction_and_changes_nothing()
    {
        await SeedAsync();
        await StoreSessionAsync(await AttemptAsync()); // the attempt R1 is about
        await StoreSessionAsync(await AttemptAsync(reference: OtherRef, offset: 5)); // an attempt whose reference R1 is NOT about
        const string OtherProvider = "vnpay-fixture-b";
        var deposit = await AttemptAsync(provider: OtherProvider, option: PaymentOption.Deposit30, offset: 7); // R1's reference, another provider's attempt, a smaller amount
        await StoreSessionAsync(deposit);
        Assert.NotEqual(1_500_000L, await ScalarAsync<long>($"""SELECT "PayableAmount" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{deposit}' """));
        var before = await SnapshotAsync();

        var wrongKey = await LookupAsync(Replying(R1Json), secret: "TEST_ONLY_FAKE_SECRET_QDRRESP_02");
        var merchant = await LookupAsync(Replying(R1Json), tmnCode: "TESTTMN2");
        var reference = await LookupAsync(Replying(R1Json), OtherRef);
        var amount = await LookupAsync(Replying(R1Json), provider: OtherProvider);

        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.SignatureMismatch), (wrongKey.Call!.Outcome, wrongKey.Call.Rejection));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.MerchantMismatch), (merchant.Call!.Outcome, merchant.Call.Rejection));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.ReferenceMismatch), (reference.Call!.Outcome, reference.Call.Rejection));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.AmountMismatch), (amount.Call!.Outcome, amount.Call.Rejection));
        Assert.All(new[] { wrongKey, merchant, reference, amount }, lookup => Assert.Null(lookup.Call!.Transaction));
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task A_caller_cancel_and_the_time_limit_while_waiting_for_the_handler_give_no_transaction_and_change_nothing()
    {
        await SeedAsync();
        var id = await AttemptAsync();
        await StoreSessionAsync(id);
        var before = await SnapshotAsync();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new StubHandler(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });
        using var caller = new CancellationTokenSource();
        var cancelled = LookupAsync(waiting, cancellationToken: caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(1, waiting.Calls);

        var enteredAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new StubHandler(async (_, token) =>
        {
            enteredAgain.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });
        var clock = new ManualClock();
        var limited = LookupAsync(slow, clock: clock);
        await enteredAgain.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(clock.Timers).Fire();
        var result = await limited;

        Assert.Equal((VnpayQueryDrLookupOutcome.Called, VnpayQueryDrCallOutcome.Timeout), (result.Outcome, result.Call!.Outcome));
        Assert.Null(result.Call.Transaction);
        Assert.Equal(1, slow.Calls);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task No_transaction_and_no_advisory_lock_is_open_while_the_lookup_waits_for_HTTP()
    {
        await SeedAsync();
        var id = await AttemptAsync();
        await StoreSessionAsync(id);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(R1Json, Encoding.UTF8, "application/json") };
        });
        var pending = LookupAsync(handler);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the read is finished and the handler is waiting: the lookup's own context is still alive in this very call
        Assert.False(pending.IsCompleted);
        var openTransactions = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND (xact_start IS NOT NULL OR state LIKE 'idle in transaction%')""");
        var advisory = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");
        var rowLocks = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE l.pid <> pg_backend_pid() AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND c.relname = 'PaymentAttempts'""");
        release.SetResult();
        var result = await pending;

        Assert.Equal((0L, 0L, 0L), (openTransactions, advisory, rowLocks));
        Assert.Equal(VnpayQueryDrCallOutcome.Verified, result.Call!.Outcome);
    }

    // ---- A4 ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Neither_a_verified_answer_nor_a_failure_writes_a_payment_a_booking_a_folio_line_or_an_outbox_event()
    {
        await SeedAsync();
        var id = await AttemptAsync();
        await StoreSessionAsync(id);
        var before = await SnapshotAsync();
        var footprint = await WrittenAsync();

        var verified = await LookupAsync(Replying(R1Json));
        var refused = await LookupAsync(Replying(R1Json.Replace(R1Hash, "0" + R1Hash[1..])));
        var broken = await LookupAsync(new StubHandler((_, _) => throw new HttpRequestException("down")));
        var status = await LookupAsync(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))));
        var redirect = await LookupAsync(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found))));

        Assert.Equal(VnpayQueryDrCallOutcome.Verified, verified.Call!.Outcome);
        Assert.Equal(
            new[] { VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrCallOutcome.TransportFailure, VnpayQueryDrCallOutcome.HttpStatusNotSuccessful, VnpayQueryDrCallOutcome.Redirected },
            new[] { refused.Call!.Outcome, broken.Call!.Outcome, status.Call!.Outcome, redirect.Call!.Outcome });
        Assert.Equal(before, await SnapshotAsync());
        Assert.Equal(footprint, await WrittenAsync());
        Assert.Equal(0, await CountAsync("PaymentTransactions"));
        Assert.Equal(0, await CountAsync("Reservations"));
        Assert.Equal(0, await CountAsync("FolioEntries"));
        Assert.Equal(0, await CountAsync("EmailOutboxEvents"));
        Assert.Equal("AwaitingPayment", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{id}' """));
    }

    [Fact]
    public async Task The_default_host_registers_no_QueryDR_path_and_the_lookup_checks_its_settings()
    {
        using var host = Host(enableDirect: false);
        await using var scope = host.Services.CreateAsyncScope();
        foreach (var type in new[] { typeof(VnpayQueryDrSessionLookup), typeof(VnpayQueryDrHttpTransport), typeof(IPaymentAttemptQuerySessionReader), typeof(PaymentAttemptQuerySessionReader), typeof(VnpayQueryDrHttpOptions), typeof(VnpayQueryDrLookupOptions) })
        {
            Assert.Null(scope.ServiceProvider.GetService(type));
        }

        using var client = new HttpClient(Failing());
        var transport = new VnpayQueryDrHttpTransport(client, new VnpayQueryDrHttpOptions(Endpoint, Secret, TimeSpan.FromSeconds(30)), TimeProvider.System);
        await using var context = NewContext();
        var reader = new PaymentAttemptQuerySessionReader(context);
        foreach (var provider in new[] { string.Empty, " ", " vnpay", "vnpay " })
        {
            Assert.Throws<ArgumentException>(() => new VnpayQueryDrSessionLookup(reader, transport, new VnpayQueryDrLookupOptions(provider, "TESTTMN1", "192.0.2.10")));
        }

        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrSessionLookup(null!, transport, new VnpayQueryDrLookupOptions("vnpay", "TESTTMN1", "192.0.2.10")));
        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrSessionLookup(reader, null!, new VnpayQueryDrLookupOptions("vnpay", "TESTTMN1", "192.0.2.10")));
        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrSessionLookup(reader, transport, null!));
        var options = new VnpayQueryDrLookupOptions("vnpay", "TESTTMN1", "192.0.2.10").ToString() + new VnpayQueryDrLookupResult(VnpayQueryDrLookupOutcome.NoAttempt);
        Assert.DoesNotContain("TESTTMN1", options);
        Assert.DoesNotContain("192.0.2.10", options);
    }
}
