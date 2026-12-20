using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8C test support: an answer signer and a request checker that are written here from the field order of the vendor's QueryDR tables and take nothing from the code under test (no builder, no verifier, no selector). Every key, code, host and address is made up.
/// </summary>
internal static class VnpayQueryDrBoundSupport
{
    private static readonly string[] AnswerOrder =
    [
        "ResponseId", "Command", "ResponseCode", "Message", "TmnCode", "TxnRef", "Amount", "BankCode", "PayDate", "TransactionNo", "TransactionType", "TransactionStatus", "OrderInfo", "PromotionCode", "PromotionAmount",
    ];

    private static readonly string[] RequestOrder = ["RequestId", "Version", "Command", "TmnCode", "TxnRef", "TransactionDate", "CreateDate", "IpAddr", "OrderInfo"];

    /// <summary>An answer in the vendor's shape, signed with <paramref name="key"/>: fields in the table's order, joined with '|', as they are in the JSON.</summary>
    public static string SignedAnswer(string key, string tmnCode, string txnRef, string amountTimes100, string transactionNo = "14098765", string transactionStatus = "00")
    {
        var fields = new Dictionary<string, string>
        {
            ["ResponseId"] = "RESP20261219D001", ["Command"] = "querydr", ["ResponseCode"] = "00", ["Message"] = "Query Success", ["TmnCode"] = tmnCode, ["TxnRef"] = txnRef,
            ["Amount"] = amountTimes100, ["BankCode"] = "NCB", ["PayDate"] = "20261219235812", ["TransactionNo"] = transactionNo, ["TransactionType"] = "01", ["TransactionStatus"] = transactionStatus,
            ["OrderInfo"] = "Pay booking test", ["PromotionCode"] = string.Empty, ["PromotionAmount"] = string.Empty,
        };
        var hash = Hmac(key, string.Join('|', AnswerOrder.Select(name => fields[name])));
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var name in AnswerOrder)
            {
                writer.WriteString("vnp_" + name, fields[name]);
            }

            writer.WriteString("vnp_SecureHash", hash);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>True when the request body's own <c>vnp_SecureHash</c> is the HMACSHA512 of its fields (vendor order, joined with '|') under <paramref name="key"/>.</summary>
    public static bool RequestIsSignedWith(string key, JsonElement body) =>
        string.Equals(body.GetProperty("vnp_SecureHash").GetString(), Hmac(key, string.Join('|', RequestOrder.Select(name => body.GetProperty("vnp_" + name).GetString()))), StringComparison.Ordinal);

    private static string Hmac(string key, string text) => Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>Records every body it gets; the answer is chosen from the request body by the test.</summary>
    public sealed class RecordingHandler(Func<JsonElement, string> answer) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public List<string> Bodies { get; } = [];

        public Func<Task>? Wait { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            if (Wait is { } wait)
            {
                await wait();
            }

            using var document = JsonDocument.Parse(body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer(document.RootElement), Encoding.UTF8, "application/json") };
        }
    }
}
