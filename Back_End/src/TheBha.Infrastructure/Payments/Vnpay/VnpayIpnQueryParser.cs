using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>Why a raw query was refused. Only the kind: never the query, a name or a value.</summary>
public enum VnpayIpnQueryFailure
{
    /// <summary>Over the application's size or pair limit. Decided before anything is split or decoded.</summary>
    TooLarge,

    /// <summary>Not a well-formed raw query: shape, raw characters, an empty segment, a bad percent escape, text that is not UTF-8, or a control character after decoding.</summary>
    Malformed,
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A6B-1: pure, offline parser from the raw query of a VNPAY IPN to the name/value pairs <see cref="VnpayIpnVerifier.TryVerify"/> asks for (no I/O, no DI, no log, no HTTP, no route). It exists so the later HTTP slice cannot lose a repeated field,
/// merge names by case, or decode twice (the verifier's input contract, PR17A6A).
/// <para>
/// INPUT: the raw query in the shape of <c>HttpRequest.QueryString.Value</c>: exactly one leading '?', then the percent-encoded query. Not a full URL, not an already decoded set. Refused: null, empty, '?' alone, no leading '?'.
/// </para>
/// <para>
/// LIMITS (the application's own, set by OC; VNPAY publishes none): at most <see cref="MaxQueryLength"/> ASCII bytes after the '?' and at most <see cref="MaxPairs"/> pairs. The length is checked first, then every raw character and the pair count in one pass over the text, before anything is split, decoded or allocated for the result.
/// Raw characters outside ASCII, a raw space, a raw control character and a raw '#' are refused (<see cref="VnpayIpnQueryFailure.Malformed"/>); Unicode arrives as percent-encoded UTF-8.
/// </para>
/// <para>
/// SPLIT: on '&amp;', then on the FIRST '=' (a later '=' belongs to the value). An empty segment, a segment without '=' and an empty name are refused; an empty value is kept, for the verifier to judge.
/// </para>
/// <para>
/// DECODE, once, as form encoding: '+' is a space, <c>%XX</c> (either hex case) is one byte, <c>%252B</c> is the text <c>%2B</c>. The bytes must be strict UTF-8; a bad or truncated escape, invalid UTF-8 and any control character after decoding are refused. Nothing is trimmed, normalised or re-cased, and names are decoded like values and kept as sent.
/// </para>
/// <para>
/// RESULT: the pairs in wire order, every repeat kept (also names that only become equal after decoding), never a map. Either all of them or none: a failure leaves no partial list. <see cref="object.ToString"/> of the failure is only its kind.
/// </para>
/// </summary>
public static class VnpayIpnQueryParser
{
    /// <summary>The most ASCII bytes of query accepted after the leading '?'.</summary>
    public const int MaxQueryLength = 4096;

    public const int MaxPairs = 64;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool TryParse(
        string? rawQuery,
        [NotNullWhen(true)] out IReadOnlyList<KeyValuePair<string, string>>? pairs,
        out VnpayIpnQueryFailure failure)
    {
        pairs = null;
        if (rawQuery is not { Length: > 1 } || rawQuery[0] != '?')
        {
            return Refuse(VnpayIpnQueryFailure.Malformed, out failure);
        }

        var query = rawQuery.AsSpan(1);
        if (query.Length > MaxQueryLength)
        {
            return Refuse(VnpayIpnQueryFailure.TooLarge, out failure);
        }

        var segments = 1;
        foreach (var c in query)
        {
            if (c is <= ' ' or >= (char)0x7f or '#')
            {
                return Refuse(VnpayIpnQueryFailure.Malformed, out failure);
            }

            if (c == '&')
            {
                segments++;
            }
        }

        if (segments > MaxPairs)
        {
            return Refuse(VnpayIpnQueryFailure.TooLarge, out failure);
        }

        var result = new List<KeyValuePair<string, string>>(segments);
        while (true)
        {
            var end = query.IndexOf('&');
            var segment = end < 0 ? query : query[..end];
            var equals = segment.IndexOf('=');
            if (equals < 1 || !TryDecode(segment[..equals], out var name) || !TryDecode(segment[(equals + 1)..], out var value))
            {
                return Refuse(VnpayIpnQueryFailure.Malformed, out failure); // an empty segment, no '=' (equals < 0) and an empty name (equals == 0) all land here
            }

            result.Add(KeyValuePair.Create(name, value));
            if (end < 0)
            {
                break;
            }

            query = query[(end + 1)..];
        }

        pairs = result;
        failure = default;
        return true;
    }

    private static bool Refuse(VnpayIpnQueryFailure reason, out VnpayIpnQueryFailure failure)
    {
        failure = reason;
        return false;
    }

    /// <summary>Form decoding of one name or value: '+' to a space, <c>%XX</c> to a byte, then strict UTF-8, then no control character.</summary>
    private static bool TryDecode(ReadOnlySpan<char> encoded, out string text)
    {
        text = string.Empty;
        var bytes = new byte[encoded.Length]; // a decoded text is never longer than its encoded form
        var count = 0;
        for (var i = 0; i < encoded.Length; i++)
        {
            var c = encoded[i];
            if (c == '%')
            {
                if (i + 2 >= encoded.Length || !char.IsAsciiHexDigit(encoded[i + 1]) || !char.IsAsciiHexDigit(encoded[i + 2]))
                {
                    return false; // a truncated or non-hex escape
                }

                var b = (byte)(HexValue(encoded[i + 1]) * 16 + HexValue(encoded[i + 2]));
                bytes[count++] = b;
                i += 2;
            }
            else
            {
                bytes[count++] = c == '+' ? (byte)' ' : (byte)c; // the raw text is ASCII: checked before the split
            }
        }

        try
        {
            text = StrictUtf8.GetString(bytes, 0, count);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                text = string.Empty;
                return false;
            }
        }

        return true;
    }

    private static int HexValue(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
}
