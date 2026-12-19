using System.Text;
using TheBha.Infrastructure.Persistence;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>BHA-CHECKOUT-001-PR17A7D: the explicit settings of the lookup. Provider is the name attempts of this provider carry in <c>Provider</c>; merchant code and calling address are trusted configuration, never taken from a callback, a stored URL or a response. <see cref="object.ToString"/> prints no member.</summary>
public sealed record VnpayQueryDrLookupOptions(string Provider, string TmnCode, string IpAddress)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>How a lookup ended BEFORE or AROUND the call. <see cref="Called"/> is the only value that carries a transport result; the others mean nothing was sent and say nothing about VNPAY.</summary>
public enum VnpayQueryDrLookupOutcome
{
    /// <summary>No attempt has this provider and reference (an attempt of another provider is the same thing here). Nothing was sent.</summary>
    NoAttempt,
    /// <summary>The attempt exists but has no stored session, hence no transaction date. Nothing was sent and none is invented.</summary>
    NoTransactionDate,
    /// <summary>BHA-CHECKOUT-001-PR17A8C (<see cref="VnpayQueryDrBoundMerchantLookup"/> only): the attempt exists but no merchant was bound to it in Tx A (an older attempt). Nothing was sent; the merchant is neither guessed from the property, the link nor the configuration, and this is not "not found".</summary>
    MerchantNotBound,
    /// <summary>BHA-CHECKOUT-001-PR17A8C (<see cref="VnpayQueryDrBoundMerchantLookup"/> only): the attempt's merchant has no configuration any more (or none that matches it exactly). Nothing was sent; another merchant's key is never used instead.</summary>
    NoMerchantConfiguration,
    /// <summary>BHA-CHECKOUT-001-PR17A8C (<see cref="VnpayQueryDrBoundMerchantLookup"/> only): the attempt's merchant has a configuration that is not declared for <see cref="VnpayMerchantUse.SignQueryDr"/>. Nothing was sent.</summary>
    MerchantNotPermitted,
    /// <summary>The attempt was read and the transport was asked once; see <see cref="VnpayQueryDrLookupResult.Call"/>, which may itself be a failure (also <see cref="VnpayQueryDrCallOutcome.InvalidInput"/> for data that cannot be signed).</summary>
    Called,
}

/// <summary>What one lookup came to. It is a provider answer at transport/verifier level only: no Paid, no NotFound, no money state. <see cref="object.ToString"/> prints no member.</summary>
public sealed record VnpayQueryDrLookupResult(VnpayQueryDrLookupOutcome Outcome, VnpayQueryDrCallResult? Call = null)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A7D: reads ONE attempt, then asks VNPAY QueryDR about it once, through <see cref="VnpayQueryDrHttpTransport"/>. It is the join of the stored session (PR17A4/A5) and the transport (PR17A7C), and nothing more: it writes nothing, creates no charge, no Paid state, no inbox row,
/// settles nothing and acknowledges nothing; nothing registers it (a test host composes it).
/// <para>
/// Source of the data: the attempt is found by <c>(Provider, ProviderReference)</c>; <c>PayableAmount</c> and the transaction date come from the SAME row (<see cref="IPaymentAttemptQuerySessionReader"/>). The date is passed on exactly as stored: it is not re-read from the stored URL and not derived
/// from <c>CreatedAtUtc</c>, <c>ExpiresAtUtc</c>, a <c>PayDate</c> or the clock. The checkout link's expiry does not stop a query for an attempt that has a session (the date is still the date the link was signed with); which attempts are worth asking about is the caller's decision, not made here.
/// </para>
/// <para>
/// Boundary: the read is finished (<c>await</c>ed, untracked, no transaction, no lock) BEFORE the transport is called, so nothing of the database is held while waiting for HTTP. Cancellation reaches the read and the transport. One call, no retry.
/// Request ID and the instant of the query are arguments: how a unique ID is issued is not decided here.
/// </para>
/// <para>
/// Not settled here, for the runtime gate: the merchant expected is the ONE in <see cref="VnpayQueryDrLookupOptions.TmnCode"/>; no source here ties a real merchant to an attempt (see <c>IPaymentExpectedMerchants</c>, not used) and merchant entitlement is unverified. Nothing is logged: no reference, date, URL, body or key.
/// </para>
/// </summary>
public sealed class VnpayQueryDrSessionLookup
{
    /// <summary>A fixed text: no guest name, e-mail, phone or booking detail (the builder allows letters, digits, space and , . : -).</summary>
    public const string OrderInfo = "BHA payment status query";

    private readonly IPaymentAttemptQuerySessionReader _sessions;
    private readonly VnpayQueryDrHttpTransport _transport;
    private readonly VnpayQueryDrLookupOptions _options;

    public VnpayQueryDrSessionLookup(IPaymentAttemptQuerySessionReader sessions, VnpayQueryDrHttpTransport transport, VnpayQueryDrLookupOptions options)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Provider) || options.Provider != options.Provider.Trim())
        {
            throw new ArgumentException("VNPAY QueryDR lookup: Provider must be a non-blank, unpadded text.", nameof(options));
        }

        _sessions = sessions;
        _transport = transport;
        _options = options;
    }

    public async Task<VnpayQueryDrLookupResult> QueryAsync(string providerReference, string requestId, DateTimeOffset queriedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providerReference);
        ArgumentNullException.ThrowIfNull(requestId);
        var session = await _sessions.FindAsync(_options.Provider, providerReference, cancellationToken).ConfigureAwait(false); // finished before the call: nothing is held across HTTP
        if (session is null)
        {
            return new VnpayQueryDrLookupResult(VnpayQueryDrLookupOutcome.NoAttempt);
        }

        if (session.CheckoutTransactionDate is null)
        {
            return new VnpayQueryDrLookupResult(VnpayQueryDrLookupOutcome.NoTransactionDate);
        }

        var request = new VnpayQueryDrRequest(providerReference, session.CheckoutTransactionDate, requestId, queriedAt, _options.TmnCode, _options.IpAddress, OrderInfo);
        var call = await _transport.QueryAsync(request, session.PayableAmount, cancellationToken).ConfigureAwait(false);
        return new VnpayQueryDrLookupResult(VnpayQueryDrLookupOutcome.Called, call);
    }
}
