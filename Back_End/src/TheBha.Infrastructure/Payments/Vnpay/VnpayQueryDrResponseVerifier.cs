using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>Why a QueryDR response was refused. Only the category: no reason ever carries the JSON, a reference, the hash or the key.</summary>
public enum VnpayQueryDrRejection
{
    TooLarge,
    MalformedJson,
    DuplicateField,
    AmbiguousField,
    MissingSignature,
    MalformedSignature,
    MissingField,
    MalformedField,
    SignatureMismatch,
    CommandMismatch,
    UnrecognizedCode,
    QueryNotSuccessful,
    MerchantMismatch,
    ReferenceMismatch,
    AmountMismatch,
    NoTransactionNumber,
}

/// <summary>What the caller of the (later) QueryDR call already knows: the merchant code, the S2 reference (<c>bha_</c> + 32 hex) and <c>PayableAmount</c> in whole VND. The response is compared with it, never the other way round. <see cref="object.ToString"/> prints no member.</summary>
public sealed record VnpayQueryDrExpectation(string TmnCode, string ProviderReference, long AmountVnd)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A7B: what an authentic QueryDR response says about ONE transaction, exactly as it says it. It is NOT a payment verdict: <see cref="ResponseCode"/> (<c>vnp_ResponseCode</c>, always "00" here: the query itself worked) and <see cref="TransactionStatus"/> (<c>vnp_TransactionStatus</c>)
/// are kept apart and unread; <see cref="TransactionType"/> is the vendor's code; <see cref="TransactionNo"/> is the provider's number as text, exactly as sent and never all zeros; <see cref="PayDate"/> is the vendor's 14 digits, not converted and with NO time zone assumed (null when sent empty): the QueryDR response tables of the web page and of the PDF name none; the PDF's "GMT+7" is in the PAY return/IPN table, a different message;
/// <see cref="AmountVnd"/> is whole VND (<c>vnp_Amount / 100</c>). <see cref="object.ToString"/> prints no member.
/// </summary>
public sealed record VnpayQueryDrTransaction(
    string ProviderReference,
    string TmnCode,
    long AmountVnd,
    string ResponseCode,
    string TransactionStatus,
    string TransactionType,
    string TransactionNo,
    string? PayDate)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A7B: pure, offline check and reader of a VNPAY QueryDR 2.1.0 JSON response (no I/O, no DI, no clock, no database, no HTTP, no log). It answers "is this response authentic and is it about OUR merchant, reference and amount?", and nothing else:
/// no Paid, no NotFound, no settlement, no IPN acknowledgement, no lookup, no money write.
/// Sources (both read 2026-12-18): sandbox.vnpayment.vn/apis/docs/truy-van-hoan-tien/querydr&amp;refund.html ("Thông tin nhận về từ VNPAY", error tables) and the official "Payment Gateway Techspec Post method 2.1.0" PDF, section 2.5.4.2 (response table), 2.5.7.1 and 2.5.7.2 (codes). They agree on everything that is signed:
/// HMACSHA512 (the PDF: "hỗ trợ HMACSHA512"; the web page: <c>hashWithSecureType</c>), lower-case hex, over these 15 values joined with '|', in this order, as they are in the JSON (no sorting, no urlencode):
/// <c>ResponseId|Command|ResponseCode|Message|TmnCode|TxnRef|Amount|BankCode|PayDate|TransactionNo|TransactionType|TransactionStatus|OrderInfo|PromotionCode|PromotionAmount</c> (each with its <c>vnp_</c> prefix). Not signed, so never read: <c>vnp_CardType</c> (PDF only) and any other name.
/// <para>
/// WHAT THE DOCS DO NOT SAY, and what is done about it (nothing is guessed, no second reading is tried):
/// (1) How an ABSENT optional field (Command, PayDate, PromotionCode, PromotionAmount) enters the signed text. A key that is absent is refused as <see cref="VnpayQueryDrRejection.MissingField"/>; a key that is present with an empty text is signed as that empty text, which is the rule "the value as it is in the JSON".
/// The same applies to an error response that omits transaction fields: only the shape with all 15 keys can be authenticated, anything shorter is refused, not interpreted. (2) No escape for '|': a signed value holding one is refused as <see cref="VnpayQueryDrRejection.AmbiguousField"/>.
/// (3) The text encoding of the signed string: every signed value must be printable ASCII (0x20..0x7E), so UTF-8 is not an assumption here; anything else is <see cref="VnpayQueryDrRejection.MalformedField"/>. (4) No JSON sample: every signed value must be a JSON string, a number or null is refused, never turned into text.
/// (5) <c>vnp_SecureHash</c> is "Bắt buộc" on the web page and "Tùy chọn" in the PDF: it is required here. (6) Typing slips between the two sources are resolved to the weaker reading that cannot change a checksum: OrderInfo and ResponseCode types are the PDF's (the web table prints Numeric[2] and Numeric[14] by mistake);
/// PromotionCode is accepted as Alphanumeric[1,12] (web: Numeric) or empty. The PDF's own example for <c>vnp_ResponseId</c> is a hyphenated UUID although the declared type is Alphanumeric[1,32]: the declared type is kept, as for <c>vnp_RequestId</c> in PR17A7A.
/// (7) The tables differ: ResponseCode has 08 in the PDF and 94 on the web, TransactionStatus has 08, 10, 11 and 20 only in the PDF. The union of both is recognised, nothing else.
/// </para>
/// <para>
/// CORRELATION LIMIT: the response carries neither <c>vnp_RequestId</c> nor the transaction date (<c>vnp_ResponseId</c> is VNPAY's own id), so merchant, reference and amount are all there is to bind it to a request. An authentic response of an earlier query for the same reference and amount verifies just as well:
/// freshness must come from the caller (one request, one response, over TLS), not from here.
/// </para>
/// Checks in this order: size, JSON shape, duplicate/ambiguous names, signature present and well-formed, the 15 signed values present as printable ASCII strings without '|', signature (constant-time), command, ResponseCode (anything but "00" ends here without data), types, merchant, reference, amount, status and type codes, transaction number.
/// <c>MaxJsonLength</c> is an application limit (a response is about 1 KB), not a VNPAY one. Failures name a category only; the key and the body are never part of any message.
/// </summary>
public static class VnpayQueryDrResponseVerifier
{
    /// <summary>Application limit on the JSON text (UTF-16 characters), checked before anything is parsed.</summary>
    public const int MaxJsonLength = 4096;

    private const int HexSignatureLength = 128; // HMACSHA512 = 64 bytes
    private const long MaxAmountMinor = 999_999_999_999; // vnp_Amount is Numeric[1,12]
    private const string SecureHash = "vnp_SecureHash";

    private static readonly string[] SignedNames =
    [
        "vnp_ResponseId", "vnp_Command", "vnp_ResponseCode", "vnp_Message", "vnp_TmnCode", "vnp_TxnRef", "vnp_Amount", "vnp_BankCode", "vnp_PayDate",
        "vnp_TransactionNo", "vnp_TransactionType", "vnp_TransactionStatus", "vnp_OrderInfo", "vnp_PromotionCode", "vnp_PromotionAmount",
    ];

    private static readonly HashSet<string> KnownNames = new(SignedNames.Append(SecureHash), StringComparer.Ordinal);
    private static readonly HashSet<string> ResponseCodes = new(["00", "02", "03", "08", "91", "94", "97", "99"], StringComparer.Ordinal);
    private static readonly HashSet<string> TransactionStatuses = new(["00", "01", "02", "04", "05", "06", "07", "08", "09", "10", "11", "20"], StringComparer.Ordinal);
    private static readonly HashSet<string> TransactionTypes = new(["01", "02", "03"], StringComparer.Ordinal);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool TryVerify(
        string json,
        VnpayQueryDrExpectation expected,
        string hashSecret,
        [NotNullWhen(true)] out VnpayQueryDrTransaction? transaction,
        out VnpayQueryDrRejection rejection)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.TmnCode is not { Length: 8 } || !expected.TmnCode.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("VNPAY QueryDR response: expected TmnCode must be exactly 8 ASCII letters or digits.", nameof(expected));
        }

        var expectedTxnRef = VnpayReference.ToTxnRef(expected.ProviderReference); // throws without the value
        if (expected.AmountVnd < 1 || expected.AmountVnd > MaxAmountMinor / 100)
        {
            throw new ArgumentException("VNPAY QueryDR response: expected AmountVnd must be whole VND from 1 up to what fits vnp_Amount (12 digits) after x100.", nameof(expected));
        }

        if (string.IsNullOrWhiteSpace(hashSecret) || hashSecret.Any(char.IsControl))
        {
            throw new ArgumentException("VNPAY QueryDR response: hashSecret must be a non-blank text without control characters.", nameof(hashSecret));
        }

        transaction = null;
        if (json.Length > MaxJsonLength)
        {
            return Refuse(VnpayQueryDrRejection.TooLarge, out rejection);
        }

        if (!TryReadFields(json, out var fields, out rejection))
        {
            return false;
        }

        if (!fields.TryGetValue(SecureHash, out var signatureElement))
        {
            return Refuse(VnpayQueryDrRejection.MissingSignature, out rejection);
        }

        if (!TryText(signatureElement, out var signature) || !IsLowerHexSignature(signature))
        {
            return Refuse(VnpayQueryDrRejection.MalformedSignature, out rejection);
        }

        var values = new Dictionary<string, string>(SignedNames.Length, StringComparer.Ordinal);
        foreach (var name in SignedNames)
        {
            if (!fields.TryGetValue(name, out var element))
            {
                return Refuse(VnpayQueryDrRejection.MissingField, out rejection);
            }

            if (!TryText(element, out var value) || !value.All(c => c is >= ' ' and <= '~'))
            {
                return Refuse(VnpayQueryDrRejection.MalformedField, out rejection);
            }

            values[name] = value;
        }

        if (values.Values.Any(value => value.Contains('|')))
        {
            return Refuse(VnpayQueryDrRejection.AmbiguousField, out rejection);
        }

        var computed = HMACSHA512.HashData(Encoding.UTF8.GetBytes(hashSecret), Encoding.UTF8.GetBytes(string.Join('|', SignedNames.Select(name => values[name]))));
        if (!CryptographicOperations.FixedTimeEquals(computed, Convert.FromHexString(signature)))
        {
            return Refuse(VnpayQueryDrRejection.SignatureMismatch, out rejection);
        }

        // From here on the values are authentic: they are interpreted, never repaired.
        if (!string.Equals(values["vnp_Command"], "querydr", StringComparison.Ordinal))
        {
            return Refuse(VnpayQueryDrRejection.CommandMismatch, out rejection);
        }

        var responseCode = values["vnp_ResponseCode"];
        if (!IsDigits(responseCode, 2, 2))
        {
            return Refuse(VnpayQueryDrRejection.MalformedField, out rejection);
        }

        if (!ResponseCodes.Contains(responseCode))
        {
            return Refuse(VnpayQueryDrRejection.UnrecognizedCode, out rejection);
        }

        if (responseCode != "00")
        {
            return Refuse(VnpayQueryDrRejection.QueryNotSuccessful, out rejection);
        }

        var transactionNo = values["vnp_TransactionNo"];
        var payDate = values["vnp_PayDate"];
        var amount = values["vnp_Amount"];
        var status = values["vnp_TransactionStatus"];
        var type = values["vnp_TransactionType"];
        if (!IsAlphanumeric(values["vnp_ResponseId"], 1, 32) || !IsText(values["vnp_Message"], 10, 255) || !IsAlphanumeric(values["vnp_TmnCode"], 8, 8)
            || !IsAlphanumeric(values["vnp_TxnRef"], 1, 100) || !IsDigits(amount, 1, 12) || !IsAlphanumeric(values["vnp_BankCode"], 3, 20)
            || (payDate.Length > 0 && !IsDigits(payDate, 14, 14)) || !IsDigits(transactionNo, 1, 15) || !IsDigits(type, 2, 2) || !IsDigits(status, 2, 2)
            || !IsText(values["vnp_OrderInfo"], 1, 255) || (values["vnp_PromotionCode"].Length > 0 && !IsAlphanumeric(values["vnp_PromotionCode"], 1, 12))
            || (values["vnp_PromotionAmount"].Length > 0 && !IsDigits(values["vnp_PromotionAmount"], 1, 12)))
        {
            return Refuse(VnpayQueryDrRejection.MalformedField, out rejection);
        }

        if (!string.Equals(values["vnp_TmnCode"], expected.TmnCode, StringComparison.Ordinal))
        {
            return Refuse(VnpayQueryDrRejection.MerchantMismatch, out rejection);
        }

        if (!string.Equals(values["vnp_TxnRef"], expectedTxnRef, StringComparison.Ordinal))
        {
            return Refuse(VnpayQueryDrRejection.ReferenceMismatch, out rejection);
        }

        if (!string.Equals(amount, (expected.AmountVnd * 100).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return Refuse(VnpayQueryDrRejection.AmountMismatch, out rejection);
        }

        if (!TransactionStatuses.Contains(status) || !TransactionTypes.Contains(type))
        {
            return Refuse(VnpayQueryDrRejection.UnrecognizedCode, out rejection);
        }

        if (transactionNo.All(c => c == '0'))
        {
            return Refuse(VnpayQueryDrRejection.NoTransactionNumber, out rejection); // "0" means VNPAY has no transaction number: never an identifier
        }

        rejection = default;
        transaction = new VnpayQueryDrTransaction(expected.ProviderReference, expected.TmnCode, expected.AmountVnd, responseCode, status, type, transactionNo, payDate.Length == 0 ? null : payDate);
        return true;
    }

    private static bool Refuse(VnpayQueryDrRejection reason, out VnpayQueryDrRejection rejection)
    {
        rejection = reason;
        return false;
    }

    /// <summary>One flat JSON object (nesting up to 4 levels is tolerated inside names this class does not read); every name is decoded once, and a repeated name, even with an equal value or only a different case, is refused.</summary>
    private static bool TryReadFields(string json, out Dictionary<string, JsonElement> fields, out VnpayQueryDrRejection rejection)
    {
        fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        rejection = VnpayQueryDrRejection.MalformedJson;
        if (json.Length > 0 && json[0] == '\uFEFF')
        {
            return false; // JsonDocument would silently skip a byte-order mark
        }

        try
        {
            using var document = JsonDocument.Parse(StrictUtf8.GetBytes(json), new JsonDocumentOptions { MaxDepth = 4, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var exact = new HashSet<string>(StringComparer.Ordinal);
            var folded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var name = property.Name;
                if (!exact.Add(name))
                {
                    rejection = VnpayQueryDrRejection.DuplicateField;
                    return false;
                }

                if (!folded.Add(name))
                {
                    rejection = VnpayQueryDrRejection.AmbiguousField;
                    return false;
                }

                if (KnownNames.Contains(name))
                {
                    fields[name] = property.Value.Clone();
                }
            }

            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or EncoderFallbackException)
        {
            fields.Clear();
            rejection = VnpayQueryDrRejection.MalformedJson;
            return false;
        }
    }

    /// <summary>A JSON string and nothing else: a number would lose a leading zero, null and booleans have no text.</summary>
    private static bool TryText(JsonElement element, [NotNullWhen(true)] out string? text)
    {
        text = null;
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            text = element.GetString();
        }
        catch (InvalidOperationException)
        {
            return false; // an escape that is not valid UTF-16, e.g. a lone surrogate
        }

        return text is not null;
    }

    private static bool IsLowerHexSignature(string value) => value.Length == HexSignatureLength && value.All(c => char.IsAsciiDigit(c) || char.IsAsciiHexDigitLower(c));

    private static bool IsDigits(string value, int min, int max) => value.Length >= min && value.Length <= max && value.All(char.IsAsciiDigit);

    private static bool IsAlphanumeric(string value, int min, int max) => value.Length >= min && value.Length <= max && value.All(char.IsAsciiLetterOrDigit);

    /// <summary>Free text the docs type as Alphanumeric but whose own examples hold spaces and punctuation ("Query Success", "Nap 100K ..."): printable ASCII, already free of '|'.</summary>
    private static bool IsText(string value, int min, int max) => value.Length >= min && value.Length <= max;
}
