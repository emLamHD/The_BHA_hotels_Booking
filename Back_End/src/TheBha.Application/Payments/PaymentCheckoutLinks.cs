using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>
/// BHA-CHECKOUT-001-PR15C2: the only place a checkout link is judged. The origin comes from the adapter's own <see cref="IPaymentCheckoutGateway.CheckoutOrigin"/> and never from a request, a forwarded header, CORS, a query, a body or the link the
/// adapter happened to return: a link is accepted only when it is HTTPS, has no user information or fragment, sits on that exact origin (scheme, canonical host, effective port) and equals the link the adapter builds for the same session reference.
/// Nothing here does I/O, and nothing is logged or stored from it: the link is rebuilt whenever it is needed.
/// </summary>
public static class PaymentCheckoutLinks
{
    /// <summary>A session reference the domain can store untouched: not blank, not padded (the domain trims, so a padded one would be stored as another text), no control characters, within the column.</summary>
    public static bool IsValidSessionRef(string? value) =>
        value is { Length: > 0 and <= PaymentFieldLimits.ProviderSessionRef } && string.Equals(value, value.Trim(), StringComparison.Ordinal) && !value.Any(char.IsControl);

    /// <summary>The link of a stored session, or false when the reference is not storable, the origin is not a plain HTTPS origin, or the adapter's link does not sit on it.</summary>
    public static bool TryBuild(IPaymentCheckoutGateway gateway, string? providerSessionRef, out string url)
    {
        url = string.Empty;
        if (!IsValidSessionRef(providerSessionRef) || !TryParseOrigin(gateway.CheckoutOrigin, out var origin) || !TryParseLink(gateway.BuildCheckoutUrl(providerSessionRef!), origin, out var link))
        {
            return false;
        }

        url = link.AbsoluteUri;
        return true;
    }

    /// <summary>The session reference of a gateway answer when the reference is storable and the returned link is exactly the link built for it.</summary>
    public static bool TryAccept(IPaymentCheckoutGateway gateway, PaymentSessionCreated? created, out string providerSessionRef)
    {
        providerSessionRef = string.Empty;
        if (created is null || !TryBuild(gateway, created.ProviderSessionRef, out var built) || !TryParseOrigin(gateway.CheckoutOrigin, out var origin) ||
            !TryParseLink(created.CheckoutUrl, origin, out var returned) || !string.Equals(returned.AbsoluteUri, built, StringComparison.Ordinal))
        {
            return false;
        }

        providerSessionRef = created.ProviderSessionRef;
        return true;
    }

    /// <summary>
    /// PR17A4, a gateway that <see cref="IPaymentCheckoutGateway.StoresCheckoutUrl"/>: the session reference and the stored link of a gateway answer, only when the reference is storable, the date is a real 14-digit yyyyMMddHHmmss moment and the link passes
    /// <see cref="TryPublishStored"/>. The link is kept as the gateway wrote it: it is not rebuilt, compared with a built one, normalised or signed again.
    /// </summary>
    public static bool TryAcceptStored(IPaymentCheckoutGateway gateway, PaymentSessionCreated? created, out string providerSessionRef, out StoredCheckoutLink link)
    {
        providerSessionRef = string.Empty;
        link = null!;
        if (created is null || !gateway.StoresCheckoutUrl || !IsValidSessionRef(created.ProviderSessionRef) || created.TransactionDate is not { } date)
        {
            return false;
        }

        var offered = new StoredCheckoutLink(created.CheckoutUrl, date);
        if (!TryPublishStored(gateway, offered, out _))
        {
            return false;
        }

        providerSessionRef = created.ProviderSessionRef;
        link = offered;
        return true;
    }

    /// <summary>
    /// PR17A4: the stored link of a session, as stored, when it may be shown: the gateway declares stored links, the pair is whole and its date is a real moment, and the link is absolute HTTPS on the adapter's own origin with no user information or fragment,
    /// within the column, printable ASCII (so its UTF-8 bytes are its characters) and free of anything a second parser could read differently. The same check runs before a link is written and again before one is shown, whatever was stored.
    /// </summary>
    public static bool TryPublishStored(IPaymentCheckoutGateway gateway, StoredCheckoutLink? stored, out string url)
    {
        url = string.Empty;
        if (!gateway.StoresCheckoutUrl || stored is null || !IsValidTransactionDate(stored.TransactionDate) || stored.Url is not { Length: > 0 and <= PaymentFieldLimits.CheckoutUrl } text ||
            !text.All(char.IsAscii) || !TryParseOrigin(gateway.CheckoutOrigin, out var origin) || !TryParseLink(text, origin, out _))
        {
            return false;
        }

        url = text;
        return true;
    }

    /// <summary>Exactly 14 ASCII digits that read as a calendar date and a time of day (yyyyMMddHHmmss).</summary>
    public static bool IsValidTransactionDate(string? value) =>
        value is { Length: PaymentFieldLimits.CheckoutTransactionDate } && value.All(char.IsAsciiDigit) &&
        DateTime.TryParseExact(value, "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);

    /// <summary>An origin is authority only: HTTPS, a host, no user information, no query, no fragment and no path beyond the root slash.</summary>
    public static bool TryParseOrigin(string? origin, out Uri uri)
    {
        uri = null!;
        if (!IsPlain(origin) || !Uri.TryCreate(origin, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttps || parsed.UserInfo.Length > 0 || parsed.Query.Length > 0 || parsed.Fragment.Length > 0 || origin!.Contains('?') || origin.Contains('#') ||
            parsed.AbsolutePath != "/" || parsed.IdnHost.Length == 0)
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool TryParseLink(string? raw, Uri origin, out Uri link)
    {
        link = null!;
        if (!IsPlain(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttps || parsed.UserInfo.Length > 0 || parsed.Fragment.Length > 0 || raw!.Contains('#') ||
            !string.Equals(parsed.IdnHost, origin.IdnHost, StringComparison.OrdinalIgnoreCase) || parsed.Port != origin.Port)
        {
            return false;
        }

        link = parsed;
        return true;
    }

    /// <summary>No blank, no whitespace or control character and no backslash (a browser reads it as a slash): a text that more than one parser could read differently is refused outright.</summary>
    private static bool IsPlain(string? text) => !string.IsNullOrEmpty(text) && !text.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character == '\\');
}
