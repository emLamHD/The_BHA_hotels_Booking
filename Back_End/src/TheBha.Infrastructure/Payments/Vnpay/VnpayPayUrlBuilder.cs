using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>
/// BHA-CHECKOUT-001-PR17A1: everything VNPAY PAY 2.1.0 needs for one hosted-checkout URL. Every value is passed in: nothing is read from a clock, a request, a secret store or the environment.
/// <see cref="object.ToString"/> prints no member, so a logged request can never show an input.
/// </summary>
public sealed record VnpayPayRequest(
    string PayUrl,
    string ReturnUrl,
    string TmnCode,
    string IpAddress,
    string TxnRef,
    long AmountVnd,
    string OrderInfo,
    string OrderType,
    string Locale,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A1: pure builder of the signed VNPAY PAY 2.1.0 redirect URL (offline; no I/O, no DI, no clock). Source: sandbox.vnpayment.vn/apis/docs/thanh-toan-pay/pay.html ("Tạo URL Thanh toán" table, PHP/Java/NodeJS samples) and
/// .../chuyen-doi-thuat-toan/changeTypeHash.html (2.1.0 signs with HMACSHA512 and does not send <c>vnp_SecureHashType</c>); both read 2026-12-18.
/// Rules taken from those pages: fields sorted ascending by name (ordinal); values encoded like PHP <c>urlencode</c> (space = '+', UTF-8 bytes as %XX, upper-case hex); the string that is signed is exactly the query without <c>vnp_SecureHash</c>;
/// the URL is <c>PayUrl?query&amp;vnp_SecureHash=lower-case-hex</c>; <c>vnp_Amount</c> is VND x 100; <c>vnp_CreateDate</c> / <c>vnp_ExpireDate</c> are <c>yyyyMMddHHmmss</c> in GMT+7. <c>vnp_BankCode</c> is never sent: the guest picks the channel at VNPAY.
/// Where encoders disagree (<c>~ ! * ' ( )</c>) and where the pages are silent, the value is refused rather than guessed. Failures name the field and the rule, never the value; the secret and the URL are never part of a message.
/// </summary>
public static class VnpayPayUrlBuilder
{
    private const string Version = "2.1.0";
    private const long MaxAmountField = 999_999_999_999; // vnp_Amount is Numeric[1,12]
    private static readonly TimeSpan GmtPlus7 = TimeSpan.FromHours(7); // Vietnam has no DST
    private static readonly DateTimeOffset EarliestInstant = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LatestInstant = new(9998, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static string Build(VnpayPayRequest request, string hashSecret)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(hashSecret) || hashSecret.Any(char.IsControl))
        {
            throw Invalid(nameof(hashSecret), "must be a non-blank text without control characters");
        }

        RequireEndpoint(request.PayUrl, nameof(request.PayUrl), isPayEndpoint: true);
        RequireEndpoint(request.ReturnUrl, nameof(request.ReturnUrl), isPayEndpoint: false);
        Require(request.ReturnUrl.Length is >= 10 and <= 255, nameof(request.ReturnUrl), "length must be 10..255");
        Require(request.TmnCode.Length == 8 && request.TmnCode.All(char.IsAsciiLetterOrDigit), nameof(request.TmnCode), "must be exactly 8 ASCII letters or digits");
        Require(request.TxnRef.Length is >= 1 and <= 100 && request.TxnRef.All(char.IsAsciiLetterOrDigit), nameof(request.TxnRef), "must be 1..100 ASCII letters or digits (Alphanumeric[1,100]); it is sent as given, never changed");
        Require(request.OrderInfo.Length is >= 1 and <= 255 && request.OrderInfo == request.OrderInfo.Trim() && request.OrderInfo.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or ',' or '.' or ':' or '-'),
            nameof(request.OrderInfo), "must be 1..255 unaccented characters (letters, digits, space , . : -), not padded");
        Require(request.OrderType.Length is >= 1 and <= 100 && request.OrderType.All(char.IsAsciiLetter), nameof(request.OrderType), "must be 1..100 ASCII letters");
        Require(request.Locale is "vn" or "en", nameof(request.Locale), "must be vn or en");
        Require(IsIpAddress(request.IpAddress), nameof(request.IpAddress), "must be a canonical IPv4 or an IPv6 address of 7..45 characters");
        Require(request.AmountVnd >= 1 && request.AmountVnd <= MaxAmountField / 100, nameof(request.AmountVnd), "must be whole VND from 1 up to what fits vnp_Amount (12 digits) after x100");
        Require(request.CreatedAt >= EarliestInstant && request.CreatedAt < LatestInstant, nameof(request.CreatedAt), "must lie in 2000..9997");
        Require(request.ExpiresAt >= EarliestInstant && request.ExpiresAt < LatestInstant, nameof(request.ExpiresAt), "must lie in 2000..9997");

        var created = Stamp(request.CreatedAt);
        var expires = Stamp(request.ExpiresAt);
        Require(string.CompareOrdinal(expires, created) > 0, nameof(request.ExpiresAt), "must be later than CreatedAt at one-second resolution");

        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["vnp_Version"] = Version,
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = request.TmnCode,
            ["vnp_Amount"] = checked(request.AmountVnd * 100).ToString(CultureInfo.InvariantCulture),
            ["vnp_CreateDate"] = created,
            ["vnp_CurrCode"] = "VND",
            ["vnp_IpAddr"] = request.IpAddress,
            ["vnp_Locale"] = request.Locale,
            ["vnp_OrderInfo"] = request.OrderInfo,
            ["vnp_OrderType"] = request.OrderType,
            ["vnp_ReturnUrl"] = request.ReturnUrl,
            ["vnp_ExpireDate"] = expires,
            ["vnp_TxnRef"] = request.TxnRef,
        };

        var query = string.Join('&', fields.Select(field => $"{field.Key}={Encode(field.Value)}"));
        var signature = Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(hashSecret), Encoding.UTF8.GetBytes(query))).ToLowerInvariant();
        return $"{request.PayUrl}?{query}&vnp_SecureHash={signature}";
    }

    /// <summary>GMT+7 wall clock, truncated (not rounded) to the second; invariant culture so no calendar or digit set of the machine can leak in.</summary>
    private static string Stamp(DateTimeOffset instant) => instant.ToOffset(GmtPlus7).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    /// <summary>PHP <c>urlencode</c> for the characters the validators let through (all ASCII); <c>~ ! * ' ( )</c> never get here.</summary>
    private static string Encode(string value)
    {
        var builder = new StringBuilder(value.Length + 16);
        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                builder.Append(c);
            }
            else if (c == ' ')
            {
                builder.Append('+');
            }
            else
            {
                builder.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    /// <summary>An absolute HTTPS URL of plain ASCII: no user information, fragment, whitespace, control character, backslash or one of the characters encoders disagree on. The pay endpoint also has a real path and no query.</summary>
    private static void RequireEndpoint(string value, string name, bool isPayEndpoint)
    {
        Require(value.All(c => c is > ' ' and < (char)0x7f and not ('\\' or '~' or '!' or '*' or '\'' or '(' or ')' or '#')), name, "must be plain ASCII without whitespace, '#', '\\' or ~ ! * ' ( )");
        var valid = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.IdnHost.Length > 0;
        Require(valid, name, "must be an absolute HTTPS URL without user information");
        if (isPayEndpoint)
        {
            Require(!value.Contains('?') && uri!.AbsolutePath.Length > 1, name, "must have a path and no query");
        }
    }

    private static bool IsIpAddress(string value)
    {
        if (value.Length is < 7 or > 45 || !IPAddress.TryParse(value, out var ip))
        {
            return false;
        }

        return ip.AddressFamily switch
        {
            AddressFamily.InterNetwork => value == ip.ToString(),
            AddressFamily.InterNetworkV6 => ip.ScopeId == 0 && value.All(c => char.IsAsciiHexDigit(c) || c is ':' or '.'),
            _ => false,
        };
    }

    private static void Require(bool condition, string name, string rule)
    {
        if (!condition)
        {
            throw Invalid(name, rule);
        }
    }

    private static ArgumentException Invalid(string name, string rule) => new($"VNPAY PAY request: {name} {rule}.", name);
}
