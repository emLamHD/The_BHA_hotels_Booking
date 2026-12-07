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
