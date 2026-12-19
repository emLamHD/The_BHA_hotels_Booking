using System.Security.Cryptography;
using System.Text;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8D test support: an IPN query signer written here from the vendor's rule (names ascending, <c>name=value</c> in PHP urlencode form joined with '&amp;', HMACSHA512 as lower-case hex) that takes nothing from the code under test (no parser, no verifier, no selector, no authenticator),
/// and a reader that counts. Every key, code and reference is made up; the values it writes are plain ASCII, so one escape rule serves both the signature and the wire.
/// </summary>
internal static class VnpayIpnBoundSupport
{
    private static string Enc(string text) => Uri.EscapeDataString(text).Replace("%20", "+", StringComparison.Ordinal);

    /// <summary>The fields of a successful-looking callback. <paramref name="txnRef"/> is the <c>vnp_TxnRef</c> form (no underscore); <paramref name="amountTimes100"/> is what <c>vnp_Amount</c> carries.</summary>
    public static List<KeyValuePair<string, string>> Fields(string tmnCode, string txnRef, string amountTimes100, string responseCode = "00") =>
    [
        new("vnp_Amount", amountTimes100),
        new("vnp_BankCode", "NCB"),
        new("vnp_OrderInfo", "Pay booking test"),
        new("vnp_PayDate", "20261219235812"),
        new("vnp_ResponseCode", responseCode),
        new("vnp_TmnCode", tmnCode),
        new("vnp_TransactionNo", "14098765"),
        new("vnp_TransactionStatus", responseCode == "00" ? "00" : "02"),
        new("vnp_TxnRef", txnRef),
    ];

    /// <summary>The raw query as <c>HttpRequest.QueryString.Value</c> gives it: '?', then every field in the given order, then the signature over every <c>vnp_</c> field made with <paramref name="key"/>.</summary>
    public static string Raw(IEnumerable<KeyValuePair<string, string>> fields, string key)
    {
        var list = fields.ToList();
        var canonical = string.Join('&', list.Where(f => f.Key.StartsWith("vnp_", StringComparison.Ordinal)).OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{Enc(f.Key)}={Enc(f.Value)}"));
        var hash = Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        return "?" + string.Join('&', list.Append(new("vnp_SecureHash", hash)).Select(f => $"{Enc(f.Key)}={Enc(f.Value)}"));
    }

    public static string Raw(string key, string tmnCode, string txnRef, string amountTimes100, string responseCode = "00") => Raw(Fields(tmnCode, txnRef, amountTimes100, responseCode), key);

    /// <summary>A reader that answers from a function and records every question. Nothing else.</summary>
    public sealed class CountingReader(Func<string, string, PaymentAttemptQuerySession?> answer) : IPaymentAttemptQuerySessionReader
    {
        public List<(string Provider, string Reference)> Asked { get; } = [];

        public Task<PaymentAttemptQuerySession?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken)
        {
            Asked.Add((provider, providerReference));
            return Task.FromResult(answer(provider, providerReference));
        }
    }

    /// <summary>The same, in front of a real reader.</summary>
    public sealed class CountingOver(IPaymentAttemptQuerySessionReader inner) : IPaymentAttemptQuerySessionReader
    {
        public List<(string Provider, string Reference)> Asked { get; } = [];

        public Task<PaymentAttemptQuerySession?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken)
        {
            Asked.Add((provider, providerReference));
            return inner.FindAsync(provider, providerReference, cancellationToken);
        }
    }
}
