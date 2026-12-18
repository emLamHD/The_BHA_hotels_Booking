using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A7E2: one chain, end to end, on an isolated PostgreSQL and with no network. The real checkout route creates an attempt through the PAY adapter (A5); its reference, signed date and amount are read from what that checkout committed and are never rewritten (this file holds no UPDATE and no
/// SQL that sets a value); the QueryDR session lookup (A7D) then asks about that same attempt through a fake <see cref="HttpMessageHandler"/>; the answer is signed by the helper below and is verified (A7B); and only then the pure mapper (A7E1) is called, by the test, with the verified transaction. Nothing registers the lookup or the mapper in the host.
/// The answer is signed here, from the field order written in the vendor's QueryDR response table (see <c>VnpayQueryDrResponseVerifier</c>'s summary), with <c>HMACSHA512</c> and lower-case hex; no text to sign and no digest is taken from the verifier under test. Every key, host and address is a made-up value.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string ChainEndpoint = "https://qdr-chain.invalid/merchant_webapi/api/transaction";
    private const string ChainRequestId = "REQ20261219C001";
    private const string ChainTransactionNo = "14098765";

    private static readonly string[] ChainSignedOrder =
    [
        "ResponseId", "Command", "ResponseCode", "Message", "TmnCode", "TxnRef", "Amount", "BankCode", "PayDate", "TransactionNo", "TransactionType", "TransactionStatus", "OrderInfo", "PromotionCode", "PromotionAmount",
    ];

    private sealed class ChainHandler(string json) : HttpMessageHandler
    {
        public List<byte[]> Bodies { get; } = [];

        public List<Uri?> Uris { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri);
            Bodies.Add(request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>What the checkout committed and what the PAY URL it returned says, read once, plus the database as it stood right after that commit.</summary>
    private sealed record ChainCheckout(string Reference, string TxnRef, string TmnCode, string PayCreateDate, string PayAmount, long PayableVnd, string Session, string Snapshot, string Written);

    private async Task<string> ChainSnapshotAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[]
                 {
                     "PaymentAttempts", "PaymentTransactions", "PaymentChargeEvidence", "PaymentProviderEvents", "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents",
                     "AdminActivities",
                 })
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts);
    }

    private async Task<ChainCheckout> ChainCheckoutAsync()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var vnpay = VnpayHost();
        var issued = FixedUtc.AddMinutes(10).AddSeconds(7); // the instant of signing: neither the attempt's creation nor its expiry
        vnpay.Gateway.IssueAt = _ => issued;
        using var client = vnpay.Host.CreateClient();

        var (created, json) = await PostJsonAsync(client, NewKey(), NewToken());

        Assert.Equal((HttpStatusCode.Created, 1), (created.StatusCode, vnpay.Gateway.Calls));
        var url = Url(json);
        var query = PayQuery(url);
        var reference = await AttemptAsync("ProviderReference"); // a new connection: what the commit holds
        var stored = (await StoredSessionAsync()).Split('|');
        Assert.Equal(url, stored[1]); // the link the guest got is the committed one
        Assert.Equal(("bha_", "bha" + reference["bha_".Length..]), (reference[..4], query["vnp_TxnRef"])); // the PAY reference is the checkout's own, written without the underscore
        Assert.Equal(query["vnp_TxnRef"], stored[0]);
        Assert.Equal(query["vnp_CreateDate"], stored[2]); // the committed date is the signed one, character for character
        Assert.Equal(issued.ToOffset(TimeSpan.FromHours(7)).ToString("yyyyMMddHHmmss"), query["vnp_CreateDate"]);

        await using (var context = NewContext()) // a new scope: the row as the QueryDR reader sees it
        {
            var row = await new PaymentAttemptQuerySessionReader(context).FindAsync("vnpay", reference, CancellationToken.None);
            Assert.Equal((1_500_000L, query["vnp_CreateDate"]), (row!.PayableAmount, row.CheckoutTransactionDate));
        }

        Assert.Equal(("150000000", "AwaitingPayment"), (query["vnp_Amount"], await AttemptAsync("Status")));
        return new ChainCheckout(reference, query["vnp_TxnRef"], query["vnp_TmnCode"], query["vnp_CreateDate"], query["vnp_Amount"], 1_500_000L, stored[0] + "|" + stored[1] + "|" + stored[2], await ChainSnapshotAsync(), await WrittenAsync());
    }

    /// <summary>An answer in the vendor's shape, signed with the secret by the helper: fields in the table's order, joined with '|', as they are in the JSON.</summary>
    private static string ChainSignedAnswer(ChainCheckout checkout, string amount)
    {
        var fields = new Dictionary<string, string>
        {
            ["ResponseId"] = "RESP20261219C001", ["Command"] = "querydr", ["ResponseCode"] = "00", ["Message"] = "Query Success", ["TmnCode"] = checkout.TmnCode, ["TxnRef"] = checkout.TxnRef,
            ["Amount"] = amount, ["BankCode"] = "NCB", ["PayDate"] = "20261219235812", ["TransactionNo"] = ChainTransactionNo, ["TransactionType"] = "01", ["TransactionStatus"] = "00",
            ["OrderInfo"] = "Pay booking test", ["PromotionCode"] = string.Empty, ["PromotionAmount"] = string.Empty,
        };
        var hash = Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(VnpaySecret), Encoding.UTF8.GetBytes(string.Join('|', ChainSignedOrder.Select(name => fields[name]))))).ToLowerInvariant();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var name in ChainSignedOrder)
            {
                writer.WriteString("vnp_" + name, fields[name]);
            }

            writer.WriteString("vnp_SecureHash", hash);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Asks about the checkout's attempt on the day after it was signed in GMT+7, from a new scope, and checks the one request against what the checkout committed and what its PAY URL carried.</summary>
    private async Task<VnpayQueryDrLookupResult> ChainQueryAsync(ChainCheckout checkout, string answer)
    {
        var handler = new ChainHandler(answer);
        var signedLocal = DateTime.ParseExact(checkout.PayCreateDate, "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture).Date;
        var queriedLocal = new DateTimeOffset(signedLocal.AddDays(1).AddSeconds(5), TimeSpan.FromHours(7)); // 00:00:05 on the next day in GMT+7
        var queriedAt = queriedLocal.ToUniversalTime(); // given as a UTC instant: the day is the lookup's to work out
        Assert.NotEqual(checkout.PayCreateDate[..8], queriedLocal.ToString("yyyyMMddHHmmss")[..8]);

        VnpayQueryDrLookupResult result;
        await using (var context = NewContext())
        {
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            var transport = new VnpayQueryDrHttpTransport(client, new VnpayQueryDrHttpOptions(ChainEndpoint, VnpaySecret, TimeSpan.FromSeconds(30)), TimeProvider.System);
            var lookup = new VnpayQueryDrSessionLookup(new PaymentAttemptQuerySessionReader(context), transport, new VnpayQueryDrLookupOptions("vnpay", checkout.TmnCode, "192.0.2.10"));
            result = await lookup.QueryAsync(checkout.Reference, ChainRequestId, queriedAt, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
        }

        Assert.Equal((new Uri(ChainEndpoint), 1), (Assert.Single(handler.Uris), handler.Bodies.Count)); // the only request, and it went to the fake
        using var document = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var root = document.RootElement;
        Assert.Equal(checkout.TxnRef, root.GetProperty("vnp_TxnRef").GetString()); // the reference the PAY URL carried
        Assert.Equal(checkout.PayCreateDate, root.GetProperty("vnp_TransactionDate").GetString()); // the date the PAY URL was signed with, and the one the checkout committed
        Assert.Equal(queriedLocal.ToString("yyyyMMddHHmmss"), root.GetProperty("vnp_CreateDate").GetString()); // the instant of this query, not the checkout's
        Assert.NotEqual(checkout.PayCreateDate, root.GetProperty("vnp_CreateDate").GetString());
        Assert.Equal((ChainRequestId, checkout.TmnCode), (root.GetProperty("vnp_RequestId").GetString(), root.GetProperty("vnp_TmnCode").GetString()));
        return result;
    }

    private async Task AssertChainChangedNothingAsync(ChainCheckout checkout)
    {
        Assert.Equal(checkout.Snapshot, await ChainSnapshotAsync()); // every row of every table a payment, booking or outbox could touch, with its version
        Assert.Equal(checkout.Written, await WrittenAsync());
        Assert.Equal(checkout.Session, await StoredSessionAsync());
        Assert.Equal("AwaitingPayment", await AttemptAsync("Status"));
        foreach (var table in new[] { "PaymentTransactions", "PaymentChargeEvidence", "PaymentProviderEvents", "Reservations", "FolioEntries", "EmailOutboxEvents" })
        {
            Assert.Equal(0, await CountAsync(table));
        }

        await AssertOnePairOnlyAsync(); // the checkout's own hold and attempt, and nothing else
    }

    [Fact]
    public async Task An_attempt_made_by_the_checkout_is_asked_about_with_its_own_reference_and_signed_date_and_an_authentic_00_01_00_answer_maps_to_PaymentReported_and_changes_nothing()
    {
        var checkout = await ChainCheckoutAsync();
        var answer = ChainSignedAnswer(checkout, checkout.PayAmount);

        var result = await ChainQueryAsync(checkout, answer);

        Assert.Equal(VnpayQueryDrLookupOutcome.Called, result.Outcome);
        Assert.Equal(VnpayQueryDrCallOutcome.Verified, result.Call!.Outcome);
        var transaction = result.Call.Transaction!;
        Assert.Equal((checkout.Reference, checkout.TmnCode, checkout.PayableVnd, "00", "01", "00", ChainTransactionNo), (transaction.ProviderReference, transaction.TmnCode, transaction.AmountVnd, transaction.ResponseCode, transaction.TransactionType, transaction.TransactionStatus, transaction.TransactionNo));

        var outcome = VnpayQueryDrOutcomeMapper.Map(transaction);

        Assert.Equal((VnpayQueryDrOutcomeKind.PaymentReported, ChainTransactionNo, (long?)checkout.PayableVnd, (VnpayQueryDrUnresolvedReason?)null), (outcome.Kind, outcome.ProviderTransactionId, outcome.AmountVnd, outcome.Reason));
        await AssertChainChangedNothingAsync(checkout);
    }

    [Fact]
    public async Task An_authentic_answer_with_another_amount_stops_in_the_verifier_so_no_transaction_reaches_the_mapper_and_nothing_changes()
    {
        var checkout = await ChainCheckoutAsync();
        var answer = ChainSignedAnswer(checkout, "149999900"); // 1,499,999 VND: signed correctly, but not the attempt's payable amount

        var result = await ChainQueryAsync(checkout, answer);

        Assert.Equal(VnpayQueryDrLookupOutcome.Called, result.Outcome);
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.AmountMismatch), (result.Call!.Outcome, result.Call.Rejection)); // the signature passed (a bad one is SignatureMismatch, checked first)
        Assert.Null(result.Call.Transaction); // there is nothing to give the mapper
        await AssertChainChangedNothingAsync(checkout);
    }
}
