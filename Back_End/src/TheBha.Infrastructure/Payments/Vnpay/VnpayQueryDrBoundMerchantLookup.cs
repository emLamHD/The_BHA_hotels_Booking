using System.Text;
using TheBha.Infrastructure.Persistence;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>BHA-CHECKOUT-001-PR17A8C: the explicit settings of the bound-merchant lookup. Provider is the name attempts of this provider carry in <c>Provider</c>; the calling address is trusted configuration. There is no merchant code here on purpose: it comes from the attempt. <see cref="object.ToString"/> prints no member.</summary>
public sealed record VnpayQueryDrBoundLookupOptions(string Provider, string IpAddress)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A8C: <see cref="VnpayQueryDrSessionLookup"/> for an attempt that carries its own merchant. It reads ONE committed row by <c>(Provider, ProviderReference)</c> (merchant, amount and stored transaction date from the same row, finished before any HTTP: no transaction and no lock is held while waiting), takes that row's merchant
/// to <see cref="VnpayMerchantConfigSelector"/> for <see cref="VnpayMerchantUse.SignQueryDr"/> and asks through <see cref="VnpayQueryDrHttpTransport"/> with that one configuration: the request carries its code and is signed with its key, and the answer is checked against the same code and key. The merchant is never taken from the property's current
/// configuration, a stored URL, a callback, a response or a default; there is no fallback and no second key. An attempt that was issued by A is asked about as A while A may still sign QueryDR, even if the property names B now or A may no longer issue PAY links.
/// <para>
/// Five endings leave BEFORE the transport and say nothing about VNPAY (see <see cref="VnpayQueryDrLookupOutcome"/>): no attempt, no bound merchant, no configuration for it, a configuration without the QueryDR use, no stored transaction date. None is "not found", "paid", "failed" or "processed". Which one wins when several apply is the order of this list.
/// The class writes nothing, creates no charge, no inbox row, settles and acknowledges nothing, logs nothing, and nothing registers it (a test host composes it); the request ID and the instant of the query are arguments.
/// </para>
/// </summary>
public sealed class VnpayQueryDrBoundMerchantLookup
{
    private readonly IPaymentAttemptQuerySessionReader _sessions;
    private readonly VnpayQueryDrHttpTransport _transport;
    private readonly VnpayMerchantConfigSelector _merchants;
    private readonly VnpayQueryDrBoundLookupOptions _options;

    public VnpayQueryDrBoundMerchantLookup(IPaymentAttemptQuerySessionReader sessions, VnpayQueryDrHttpTransport transport, VnpayMerchantConfigSelector merchants, VnpayQueryDrBoundLookupOptions options)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(merchants);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Provider) || options.Provider != options.Provider.Trim())
        {
            throw new ArgumentException("VNPAY QueryDR lookup: Provider must be a non-blank, unpadded text.", nameof(options));
        }

        _sessions = sessions;
        _transport = transport;
        _merchants = merchants;
        _options = options;
    }

    /// <summary>BHA-CHECKOUT-001-PR17A9-4-C1: the provider name this lookup uses to find an attempt, read-only and exactly the value <see cref="QueryAsync"/> passes to the attempt reader, so a caller that must agree with it reads it here instead of being given a second copy.</summary>
    public string Provider => _options.Provider;

    public async Task<VnpayQueryDrLookupResult> QueryAsync(string providerReference, string requestId, DateTimeOffset queriedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providerReference);
        ArgumentNullException.ThrowIfNull(requestId);
        var session = await _sessions.FindAsync(_options.Provider, providerReference, cancellationToken).ConfigureAwait(false); // finished before the call: nothing is held across HTTP
        if (session is null)
        {
            return new VnpayQueryDrLookupResult(VnpayQueryDrLookupOutcome.NoAttempt);
        }

        if (session.ProviderMerchant is null)
        {
            return new VnpayQueryDrLookupResult(VnpayQueryDrLookupOutcome.MerchantNotBound);
        }

        var selection = _merchants.TrySelect(session.ProviderMerchant, VnpayMerchantUse.SignQueryDr, out var merchant);
        if (selection != VnpayMerchantSelectionOutcome.Selected || merchant is null)
        {
            return new VnpayQueryDrLookupResult(selection == VnpayMerchantSelectionOutcome.NotPermitted ? VnpayQueryDrLookupOutcome.MerchantNotPermitted : VnpayQueryDrLookupOutcome.NoMerchantConfiguration);
        }

        if (session.CheckoutTransactionDate is null)
        {
            return new VnpayQueryDrLookupResult(VnpayQueryDrLookupOutcome.NoTransactionDate);
        }

        var request = new VnpayQueryDrRequest(providerReference, session.CheckoutTransactionDate, requestId, queriedAt, merchant.TmnCode, _options.IpAddress, VnpayQueryDrSessionLookup.OrderInfo);
        var call = await _transport.QueryAsync(request, session.PayableAmount, merchant, cancellationToken).ConfigureAwait(false);
        return new VnpayQueryDrLookupResult(VnpayQueryDrLookupOutcome.Called, call);
    }
}
