using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>Why a callback was refused. Only the category: no reason ever carries the query, a reference, the hash or the key.</summary>
public enum VnpayIpnRejection
{
    MissingSignature,
    MalformedSignature,
    DuplicateField,
    AmbiguousField,
    SignatureMismatch,
    MerchantMismatch,
    MissingField,
    MalformedField,
    MalformedReference,
    MalformedAmount,
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A6A: what an authentic VNPAY PAY 2.1.0 IPN says, exactly as it says it. It is NOT a payment verdict: <see cref="ResponseCode"/> (<c>vnp_ResponseCode</c>) and <see cref="TransactionStatus"/> (<c>vnp_TransactionStatus</c>) are kept apart and unread,
/// <see cref="PayDate"/> is the vendor's 14 digits (GMT+7 by the docs, not converted here), <see cref="TransactionNo"/> is the provider's number as text, exactly as sent, and <see cref="AmountVnd"/> is whole VND (<c>vnp_Amount / 100</c>).
/// <see cref="object.ToString"/> prints no member.
/// </summary>
public sealed record VnpayIpnCallback(
    string ProviderReference,
    string TmnCode,
    long AmountVnd,
    string ResponseCode,
    string TransactionStatus,
    string TransactionNo,
    string? PayDate)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A6A: pure, offline check and reader of a VNPAY PAY 2.1.0 IPN (no I/O, no DI, no clock, no database, no HTTP, no log). It answers "is this callback authentic, for our merchant, with a readable reference and amount?", and nothing else:
/// no attempt lookup, no amount comparison against stored data, no Paid state, no event id, no inbox, no QueryDR, no <c>RspCode</c>.
/// Sources (read 2026-12-18): sandbox.vnpayment.vn/apis/docs/thanh-toan-pay/pay.html ("Cài đặt Code IPN URL": parameter table, PHP/C#/Python/Java/NodeJS samples) and .../chuyen-doi-thuat-toan/changeTypeHash.html (2.1.0 = HMACSHA512; <c>vnp_SecureHashType</c> is not sent).
/// <para>
/// INPUT CONTRACT (for the later HTTP slice): <c>query</c> is every name/value pair of the callback's query string, each name and value percent-decoded EXACTLY ONCE (form rules: '+' is a space), in any order, with repeated names kept as separate pairs.
/// Do not hand over <c>Request.Query</c> (its names are case-insensitive and merge), a map, or text that was decoded before and is decoded again. Pairs whose name does not start with the exact, case-sensitive text <c>vnp_</c> are ignored, as the docs' samples do.
/// </para>
/// <para>
/// CANONICAL STRING (PHP sample, the only sample that shows the encoding itself; the C#/Python helpers are not shown on the page and NodeJS differs only in the characters below): every <c>vnp_</c> pair except <c>vnp_SecureHash</c>, names sorted ascending (ordinal), each as <c>urlencode(name)=urlencode(value)</c> joined by '&amp;';
/// <c>urlencode</c> is PHP's (UTF-8 bytes, space = '+', everything outside letters, digits and <c>- _ .</c> as upper-case %XX). Signature = lower-case hex HMACSHA512 of that text under the key, which is 128 characters.
/// </para>
/// <para>
/// WHERE THE PAGE'S SAMPLES DISAGREE, the callback is refused instead of one reading being guessed (never several tried to find one that verifies):
/// (1) <c>vnp_SecureHashType</c>: PHP signs it when present, Java/NodeJS remove it first, the parameter table does not list it and 2.1.0 does not use it → refused as <see cref="VnpayIpnRejection.AmbiguousField"/>.
/// (2) A <c>vnp_</c> field with an empty value: Java drops it from the signed text, PHP/NodeJS keep it → refused as <see cref="VnpayIpnRejection.AmbiguousField"/>.
/// (3) <c>~ ! * ' ( )</c> in a name or value: PHP <c>urlencode</c> escapes them, NodeJS <c>encodeURIComponent</c> keeps most of them (the same rule PR17A1 applies when building) → refused as <see cref="VnpayIpnRejection.AmbiguousField"/>.
/// Also refused, without folding: a repeated <c>vnp_</c> name even with equal values (<see cref="VnpayIpnRejection.DuplicateField"/>); a signature that is not exactly 128 lower-case hex characters (the table says Alphanumeric[32,256], the HMACSHA512 hex form is 128; PHP/Java compare as plain text so the case is kept); text that is not valid UTF-16 for UTF-8 encoding.
/// Names are never trimmed or re-cased; values are never trimmed.
/// </para>
/// Required by the parameter table, so required here for every outcome (the page gives no exception by transaction status; the table marks them "Bắt buộc"): <c>vnp_BankCode</c> and <c>vnp_OrderInfo</c> must be present and not empty although they are not copied to the output, and <c>vnp_TransactionNo</c> must be present and 1..15 ASCII digits and is returned unchanged. Nothing is defaulted or inferred.
/// OFFLINE COMPATIBILITY LIMIT, not checked against the sandbox: the three refusals above (hash type, empty value, <c>~ ! * ' ( )</c>) and the three required fields may refuse a callback the real gateway would send. Only a sandbox run in a later, separately authorised slice can say.
/// Failures name a category only; the key is never part of any message.
/// </summary>
public static class VnpayIpnVerifier
{
    private const string Prefix = "vnp_";
    private const string SecureHash = "vnp_SecureHash";
    private const string SecureHashType = "vnp_SecureHashType";
    private const int HexSignatureLength = 128; // HMACSHA512 = 64 bytes
    private const int MaxAmountDigits = 12; // vnp_Amount is Numeric[1,12]
    private const int MaxTransactionNoDigits = 15; // vnp_TransactionNo is Numeric[1,15]
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool TryVerify(
        IReadOnlyList<KeyValuePair<string, string>> query,
        string expectedTmnCode,
        string hashSecret,
        [NotNullWhen(true)] out VnpayIpnCallback? callback,
        out VnpayIpnRejection rejection)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (expectedTmnCode is not { Length: 8 } || !expectedTmnCode.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("VNPAY IPN: expectedTmnCode must be exactly 8 ASCII letters or digits.", nameof(expectedTmnCode));
        }

        if (string.IsNullOrWhiteSpace(hashSecret) || hashSecret.Any(char.IsControl))
        {
            throw new ArgumentException("VNPAY IPN: hashSecret must be a non-blank text without control characters.", nameof(hashSecret));
        }

        callback = null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query)
        {
            if (pair.Key is null || !pair.Key.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (!fields.TryAdd(pair.Key, pair.Value ?? string.Empty))
            {
                return Refuse(VnpayIpnRejection.DuplicateField, out rejection);
            }
        }

        if (fields.ContainsKey(SecureHashType))
        {
            return Refuse(VnpayIpnRejection.AmbiguousField, out rejection);
        }

        if (!fields.Remove(SecureHash, out var signature))
        {
            return Refuse(VnpayIpnRejection.MissingSignature, out rejection);
        }

        if (!IsLowerHexSignature(signature))
        {
            return Refuse(VnpayIpnRejection.MalformedSignature, out rejection);
        }

        if (!TryCanonicalize(fields, out var canonical))
        {
            return Refuse(VnpayIpnRejection.AmbiguousField, out rejection);
        }

        var computed = HMACSHA512.HashData(Encoding.UTF8.GetBytes(hashSecret), Encoding.UTF8.GetBytes(canonical));
        if (!CryptographicOperations.FixedTimeEquals(computed, Convert.FromHexString(signature)))
        {
            return Refuse(VnpayIpnRejection.SignatureMismatch, out rejection);
        }

        if (!fields.TryGetValue("vnp_TmnCode", out var tmnCode))
        {
            return Refuse(VnpayIpnRejection.MissingField, out rejection);
        }

        if (!string.Equals(tmnCode, expectedTmnCode, StringComparison.Ordinal))
        {
            return Refuse(VnpayIpnRejection.MerchantMismatch, out rejection);
        }

        if (!fields.TryGetValue("vnp_TxnRef", out var txnRef) || !fields.TryGetValue("vnp_Amount", out var amount)
            || !fields.TryGetValue("vnp_ResponseCode", out var responseCode) || !fields.TryGetValue("vnp_TransactionStatus", out var transactionStatus)
            || !fields.TryGetValue("vnp_TransactionNo", out var transactionNo) || !fields.ContainsKey("vnp_BankCode") || !fields.ContainsKey("vnp_OrderInfo"))
        {
            return Refuse(VnpayIpnRejection.MissingField, out rejection);
        }

        if (!VnpayReference.TryFromTxnRef(txnRef, out var providerReference))
        {
            return Refuse(VnpayIpnRejection.MalformedReference, out rejection);
        }

        if (!TryReadAmountVnd(amount, out var amountVnd))
        {
            return Refuse(VnpayIpnRejection.MalformedAmount, out rejection);
        }

        fields.TryGetValue("vnp_PayDate", out var payDate);
        if (!IsDigits(responseCode, 2, 2) || !IsDigits(transactionStatus, 2, 2)
            || !IsDigits(transactionNo, 1, MaxTransactionNoDigits)
            || (payDate is not null && !IsDigits(payDate, 14, 14)))
        {
            return Refuse(VnpayIpnRejection.MalformedField, out rejection);
        }

        rejection = default;
        callback = new VnpayIpnCallback(providerReference, tmnCode, amountVnd, responseCode, transactionStatus, transactionNo, payDate);
        return true;
    }

    private static bool Refuse(VnpayIpnRejection reason, out VnpayIpnRejection rejection)
    {
        rejection = reason;
        return false;
    }

    private static bool TryCanonicalize(Dictionary<string, string> fields, out string canonical)
    {
        var builder = new StringBuilder();
        canonical = string.Empty;
        foreach (var field in fields.OrderBy(field => field.Key, StringComparer.Ordinal))
        {
            if (field.Value.Length == 0)
            {
                return false;
            }

            if (builder.Length > 0)
            {
                builder.Append('&');
            }

            if (!TryEncode(field.Key, builder))
            {
                return false;
            }

            builder.Append('=');
            if (!TryEncode(field.Value, builder))
            {
                return false;
            }
        }

        canonical = builder.ToString();
        return true;
    }

    /// <summary>PHP <c>urlencode</c> over UTF-8 bytes; false when the text holds a character the samples disagree on or cannot be turned into UTF-8.</summary>
    private static bool TryEncode(string text, StringBuilder builder)
    {
        if (text.AsSpan().IndexOfAny("~!*'()") >= 0)
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            return false;
        }

        foreach (var b in bytes)
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                builder.Append(c);
            }
            else if (b == ' ')
            {
                builder.Append('+');
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return true;
    }

    private static bool IsLowerHexSignature(string value)
    {
        if (value.Length != HexSignatureLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigitLower(c) && !char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDigits(string value, int min, int max) => value.Length >= min && value.Length <= max && value.All(char.IsAsciiDigit);

    /// <summary><c>vnp_Amount</c> is whole VND x 100 (Numeric[1,12]): plain digits without a leading zero, at least 100 and an exact multiple of 100. Nothing is rounded.</summary>
    private static bool TryReadAmountVnd(string value, out long amountVnd)
    {
        amountVnd = 0;
        if (!IsDigits(value, 1, MaxAmountDigits) || value[0] == '0' || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor) || minor % 100 != 0)
        {
            return false;
        }

        amountVnd = minor / 100;
        return true;
    }
}
