using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>
/// BHA-CHECKOUT-001-PR17A7A: everything one VNPAY QueryDR 2.1.0 request (<c>vnp_Command=querydr</c>) needs, to ask by merchant reference and transaction date only. Every value is passed in: nothing is read from a clock, a request, a secret store or the environment.
/// <see cref="ProviderReference"/> is the S2 reference (<c>bha_</c> + 32 hex); <see cref="TransactionDate"/> is the text stored with the checkout link (<c>CheckoutTransactionDate</c>, the PAY <c>vnp_CreateDate</c>), used as it is and never derived from another date;
/// <see cref="QueriedAt"/> is the instant of THIS query and becomes <c>vnp_CreateDate</c>. <see cref="object.ToString"/> prints no member, so a logged request can never show an input.
/// </summary>
public sealed record VnpayQueryDrRequest(
    string ProviderReference,
    string TransactionDate,
    string RequestId,
    DateTimeOffset QueriedAt,
    string TmnCode,
    string IpAddress,
    string OrderInfo)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A7A: pure builder of the signed VNPAY QueryDR 2.1.0 JSON body (offline: no HTTP, no DB, no DI, no clock). Sources, both read 2026-12-18: sandbox.vnpayment.vn/apis/docs/truy-van-hoan-tien/querydr&amp;refund.html (request table) and the
/// official "Payment Gateway Techspec Post method 2.1.0" PDF, section 2.5.4.1 (same table; HMACSHA512 is stated as the default). The two agree on everything that is signed.
/// Rules taken from them: the body is JSON; the checksum is HMACSHA512 (lower-case hex) over <c>vnp_RequestId|vnp_Version|vnp_Command|vnp_TmnCode|vnp_TxnRef|vnp_TransactionDate|vnp_CreateDate|vnp_IpAddr|vnp_OrderInfo</c>, joined with '|', values as they are in the JSON (no encoding, no sorting);
/// this is not the PAY/IPN query-string canonical form. <c>vnp_TransactionNo</c> is optional, is not part of the checksum, and is not sent here (no empty slot, no "0"); <c>vnp_SecureHashType</c> does not exist in 2.1.0.
/// The pages give no escape for '|' and no JSON sample, so every signed text is limited to characters that cannot contain '|' (and OrderInfo to the set the PAY builder already allows); anything else is refused, not repaired. Every JSON value is a string: the signed text is the value,
/// and a number would lose it if it ever began with 0. Failures name the field and the rule, never the value; the secret and the body are never part of a message.
/// </summary>
public static class VnpayQueryDrRequestBuilder
{
    private const string Version = "2.1.0";
    private const string Command = "querydr";
    private const int MaxRequestIdLength = 32; // vnp_RequestId is Alphanumeric[1,32]
    private static readonly DateTimeOffset EarliestInstant = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LatestInstant = new(9998, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static string Build(VnpayQueryDrRequest request, string hashSecret)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(hashSecret) || hashSecret.Any(char.IsControl))
        {
            throw Invalid(nameof(hashSecret), "must be a non-blank text without control characters");
        }

        var txnRef = VnpayReference.ToTxnRef(request.ProviderReference); // throws without the value
        Require(IsTransactionDate(request.TransactionDate), nameof(request.TransactionDate), "must be the stored 14-digit yyyyMMddHHmmss text of a real date and time in 2000..9997");
        Require(request.RequestId is { Length: >= 1 and <= MaxRequestIdLength } id && id.All(char.IsAsciiLetterOrDigit), nameof(request.RequestId), "must be 1..32 ASCII letters or digits (Alphanumeric[1,32])");
        Require(request.TmnCode is { Length: 8 } tmn && tmn.All(char.IsAsciiLetterOrDigit), nameof(request.TmnCode), "must be exactly 8 ASCII letters or digits");
        Require(request.IpAddress is { } ip && VnpayPayUrlBuilder.IsIpAddress(ip), nameof(request.IpAddress), "must be a canonical IPv4 or an IPv6 address of 7..45 characters");
        Require(request.OrderInfo is { Length: >= 1 and <= 255 } info && info == info.Trim() && info.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or ',' or '.' or ':' or '-'),
            nameof(request.OrderInfo), "must be 1..255 unaccented characters (letters, digits, space , . : -), not padded");
        Require(request.QueriedAt >= EarliestInstant && request.QueriedAt < LatestInstant, nameof(request.QueriedAt), "must lie in 2000..9997");

        var signed = new (string Name, string Value)[]
        {
            ("vnp_RequestId", request.RequestId),
            ("vnp_Version", Version),
            ("vnp_Command", Command),
            ("vnp_TmnCode", request.TmnCode),
            ("vnp_TxnRef", txnRef),
            ("vnp_TransactionDate", request.TransactionDate),
            ("vnp_CreateDate", VnpayTimestamp.Format(request.QueriedAt)),
            ("vnp_IpAddr", request.IpAddress),
            ("vnp_OrderInfo", request.OrderInfo),
        };

        var data = string.Join('|', signed.Select(field => field.Value));
        var checksum = Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(hashSecret), Encoding.UTF8.GetBytes(data))).ToLowerInvariant();

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in signed)
            {
                writer.WriteString(name, value);
            }

            writer.WriteString("vnp_SecureHash", checksum);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Exactly 14 ASCII digits that form a real <c>yyyyMMddHHmmss</c> date and time (no 13th month, no 30 February, no second 60) with a year the PAY builder could have issued (2000..9997).</summary>
    private static bool IsTransactionDate(string? value) =>
        value is { Length: 14 } && value.All(char.IsAsciiDigit) &&
        DateTime.TryParseExact(value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) && parsed.Year is >= 2000 and <= 9997;

    private static void Require(bool condition, string name, string rule)
    {
        if (!condition)
        {
            throw Invalid(name, rule);
        }
    }

    private static ArgumentException Invalid(string name, string rule) => new($"VNPAY QueryDR request: {name} {rule}.", name);
}
