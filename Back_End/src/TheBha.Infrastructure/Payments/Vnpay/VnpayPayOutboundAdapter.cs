using System.Net;
using System.Net.Sockets;
using System.Text;
using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>
/// BHA-CHECKOUT-001-PR17A5: the explicit PAY parameter set of one merchant. Every value is configuration, none comes from a request. <see cref="object.ToString"/> prints no member, so a logged options object never shows the key or the merchant code.
/// </summary>
public sealed record VnpayPayOptions(string PayUrl, string ReturnUrl, string TmnCode, string OrderType, string Locale, string HashSecret)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>BHA-CHECKOUT-001-PR17A8B: the PAY parameters every merchant shares; the merchant code and key come from the selected <see cref="VnpayMerchantConfig"/>. Prints no member.</summary>
public sealed record VnpayPayEndpointOptions(string PayUrl, string ReturnUrl, string OrderType, string Locale)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A5: the outbound half of a VNPAY PAY 2.1.0 gateway, and nothing else. It joins the PR17A3 reference mapper and the PR17A1 builder to the stored-link contract of PR17A4: it signs one checkout URL locally and does no I/O.
/// It is not an <see cref="IPaymentCheckoutGateway"/> (that port also needs IPN verification and QueryDR, which belong to later slices) and nothing registers it at runtime; a test host composes it with a stand-in for those two.
/// <para>
/// Reference: the S2 reference becomes the VNPAY <c>vnp_TxnRef</c> (<see cref="VnpayReference.ToTxnRef"/>) and that same text is the session reference to store; the internal reference is never changed. Amount: the attempt's payable VND goes to the builder, which
/// alone multiplies by 100. Time: the clock is read once, just before signing; that instant is <c>vnp_CreateDate</c> and its <see cref="VnpayTimestamp.Format"/> text is the date handed back to be stored with the link, so the stored date is the signed one.
/// <c>vnp_ExpireDate</c> is the attempt's own expiry, never extended; an attempt that is already expired, or whose two dates do not satisfy CreateDate &lt; ExpireDate at one-second resolution, gets no URL. Address: the edge's connection address, IPv4-mapped IPv6 turned
/// into IPv4; none, an unspecified or scoped one gets no URL and there is no default. Every refusal is a <see cref="PaymentGatewayUnavailableException"/> that names no value; the address, the URL and the key never appear in a message.
/// </para>
/// Each call signs a new URL (its CreateDate is its own); which one a guest is sent to is decided by the first commit in <see cref="IPaymentAttemptStore.RecordSessionAsync"/>, never by this class.
/// </summary>
public sealed class VnpayPayOutboundAdapter
{
    /// <summary>A fixed text: no guest name, e-mail, phone or booking detail (VNPAY needs 1..255 unaccented characters).</summary>
    public const string OrderInfo = "BHA hotel booking payment";

    private readonly VnpayPayOptions _options;
    private readonly TimeProvider _clock;
    private readonly VnpayMerchantConfigSelector? _merchants;

    /// <summary>Checks the whole configuration now, by signing a probe URL with it, so a bad value stops the host at start-up (and not a guest at checkout). The failure names the field and the rule, never the value.</summary>
    public VnpayPayOutboundAdapter(VnpayPayOptions options, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        var probeTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _ = VnpayPayUrlBuilder.Build(Request(options, "bha" + new string('0', 32), 1, "192.0.2.1", probeTime, probeTime.AddMinutes(1)), options.HashSecret);
        _options = options;
        _clock = clock;
        // The builder has accepted PayUrl as an absolute HTTPS URL, so the origin can be cut from it: the same endpoint the URLs are signed for.
        CheckoutOrigin = new Uri(options.PayUrl).GetLeftPart(UriPartial.Authority) + "/";
    }

    /// <summary>
    /// PR17A8B: the merchant is the one the attempt is bound to, picked from <paramref name="merchants"/> with <see cref="VnpayMerchantUse.IssuePay"/> and signed with that merchant's own key. A request that names no merchant, or one that is unknown or may not issue, gets no URL: there is no default and no
    /// fallback to another merchant. The shared endpoint values are checked at start-up exactly as the one-merchant constructor checks them.
    /// </summary>
    public VnpayPayOutboundAdapter(VnpayPayEndpointOptions endpoint, VnpayMerchantConfigSelector merchants, TimeProvider clock)
        : this(Shared(endpoint), clock)
    {
        _merchants = merchants ?? throw new ArgumentNullException(nameof(merchants));
    }

    private static VnpayPayOptions Shared(VnpayPayEndpointOptions endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return new VnpayPayOptions(endpoint.PayUrl, endpoint.ReturnUrl, "PROBE000", endpoint.OrderType, endpoint.Locale, "probe-key");
    }

    /// <summary>The one HTTPS origin of every URL this adapter signs, derived from the configured endpoint.</summary>
    public string CheckoutOrigin { get; }

    /// <summary>The stored-link mode (PR17A4): the URL is signed, is not rebuilt from its reference, and comes back with the date it was signed with.</summary>
    public bool StoresCheckoutUrl => true;

    public PaymentSessionCreated CreateSession(CreatePaymentSession request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TryFormatAddress(request.ClientAddress, out var address))
        {
            throw new PaymentGatewayUnavailableException();
        }

        var issuedAt = _clock.GetUtcNow().ToUniversalTime(); // the one reading of the clock
        try
        {
            var txnRef = VnpayReference.ToTxnRef(request.ProviderReference);
            var options = _options;
            if (_merchants is not null)
            {
                if (request.ProviderMerchant is null || _merchants.TrySelect(request.ProviderMerchant, VnpayMerchantUse.IssuePay, out var selected) != VnpayMerchantSelectionOutcome.Selected)
                {
                    throw new PaymentGatewayUnavailableException();
                }

                options = _options with { TmnCode = selected!.TmnCode, HashSecret = selected.HashSecret };
            }
            else if (request.ProviderMerchant is not null && !string.Equals(request.ProviderMerchant, _options.TmnCode, StringComparison.Ordinal))
            {
                // The one-merchant adapter never signs for another merchant than the one named.
                throw new PaymentGatewayUnavailableException();
            }

            var url = VnpayPayUrlBuilder.Build(Request(options, txnRef, request.AmountVnd, address, issuedAt, request.ExpiresAtUtc), options.HashSecret);
            return new PaymentSessionCreated(txnRef, url, VnpayTimestamp.Format(issuedAt), options.TmnCode);
        }
        catch (ArgumentException)
        {
            // A reference, an amount or a pair of dates the builder will not sign (including an attempt that has expired): its message names a rule, not a value, and still is not passed on.
            throw new PaymentGatewayUnavailableException();
        }
    }

    /// <summary>The canonical text of a usable address: IPv4-mapped IPv6 as IPv4, no scope, not unspecified or broadcast.</summary>
    public static bool TryFormatAddress(IPAddress? address, out string text)
    {
        text = string.Empty;
        if (address is null)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast) ||
            (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0) || address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            return false;
        }

        text = address.ToString();
        return true;
    }

    private static VnpayPayRequest Request(VnpayPayOptions options, string txnRef, long amountVnd, string address, DateTimeOffset createdAt, DateTimeOffset expiresAt) =>
        new(options.PayUrl, options.ReturnUrl, options.TmnCode, address, txnRef, amountVnd, OrderInfo, options.OrderType, options.Locale, createdAt, expiresAt);
}
