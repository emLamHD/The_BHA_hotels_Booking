using TheBha.Infrastructure.Persistence;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>
/// How <see cref="VnpayIpnBoundMerchantAuthenticator"/> ended. Every value except <see cref="BoundMerchantMatched"/> is a refusal that says nothing about payment: none is "paid", "failed", "unknown order" or "processed". The order of this list is the order of the checks.
/// </summary>
public enum VnpayIpnBoundOutcome
{
    /// <summary>The raw query is not a well-formed query (<see cref="VnpayIpnQueryParser"/>). Nothing was selected, verified or read.</summary>
    QueryRefused,

    /// <summary>No pair is named exactly <c>vnp_TmnCode</c>.</summary>
    MerchantFieldMissing,

    /// <summary><c>vnp_TmnCode</c> appears more than once, even with equal values.</summary>
    MerchantFieldDuplicate,

    /// <summary>A name equals <c>vnp_TmnCode</c> only when case is ignored. It is neither folded nor ignored.</summary>
    MerchantFieldAmbiguous,

    /// <summary>No configuration has the (still unauthenticated) code. Nothing was verified or read.</summary>
    NoMerchantConfiguration,

    /// <summary>A configuration has the code but is not declared for <see cref="VnpayMerchantUse.AuthenticateIpn"/>. Nothing was verified or read.</summary>
    MerchantNotPermitted,

    /// <summary><see cref="VnpayIpnVerifier"/> refused the callback with the selected configuration (<see cref="VnpayIpnBoundResult.Rejection"/> says which category). No attempt was read.</summary>
    NotAuthentic,

    /// <summary>The callback is authentic, but no attempt of this provider has its reference.</summary>
    NoAttempt,

    /// <summary>The callback is authentic and the attempt exists, but the attempt carries no merchant (issued before binding, or by a provider that binds none).</summary>
    MerchantNotBound,

    /// <summary>The callback is authentic for one merchant and the attempt belongs to another.</summary>
    MerchantMismatch,

    /// <summary>The callback is authentic and its merchant is the attempt's merchant. That is all it says.</summary>
    BoundMerchantMatched,
}

/// <summary>
/// The typed end of one authentication. <see cref="Callback"/> is set for <see cref="VnpayIpnBoundOutcome.BoundMerchantMatched"/> and only then; <see cref="Rejection"/> is set for <see cref="VnpayIpnBoundOutcome.NotAuthentic"/> and only then. BHA-CHECKOUT-001-PR17A9-1: <see cref="Evidence"/> is set for the four endings AFTER the verifier accepted
/// the callback (no attempt, no merchant on the attempt, another merchant, the same merchant) and for no other; it is a value of its own, so the callback of a refusal is still never handed on as one that matched. Nothing here holds the query, a checksum or a key, and <see cref="object.ToString"/> prints no member.
/// </summary>
public sealed class VnpayIpnBoundResult
{
    private VnpayIpnBoundResult(VnpayIpnBoundOutcome outcome, VnpayIpnCallback? callback, VnpayIpnRejection? rejection, VnpayIpnAuthenticEvidence? evidence)
    {
        Outcome = outcome;
        Callback = callback;
        Rejection = rejection;
        Evidence = evidence;
    }

    public VnpayIpnBoundOutcome Outcome { get; }

    public VnpayIpnCallback? Callback { get; }

    public VnpayIpnRejection? Rejection { get; }

    public VnpayIpnAuthenticEvidence? Evidence { get; }

    internal static VnpayIpnBoundResult Refused(VnpayIpnBoundOutcome outcome) => new(outcome, null, null, null);

    internal static VnpayIpnBoundResult NotAuthentic(VnpayIpnRejection rejection) => new(VnpayIpnBoundOutcome.NotAuthentic, null, rejection, null);

    internal static VnpayIpnBoundResult Authentic(VnpayIpnBoundOutcome outcome, VnpayIpnRelation relation, VnpayIpnCallback callback) => new(outcome, null, null, VnpayIpnAuthenticEvidence.From(callback, relation));

    internal static VnpayIpnBoundResult Matched(VnpayIpnCallback callback) => new(VnpayIpnBoundOutcome.BoundMerchantMatched, callback, null, VnpayIpnAuthenticEvidence.From(callback, VnpayIpnRelation.BoundMerchantMatched));
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A8D: the narrow step between a raw IPN query and "this callback is authentic AND belongs to the merchant the attempt was issued by". It parses the query once (<see cref="VnpayIpnQueryParser"/>), takes the one unauthenticated <c>vnp_TmnCode</c> to the A8A selector for
/// <see cref="VnpayMerchantUse.AuthenticateIpn"/> (a CANDIDATE only), verifies with <see cref="VnpayIpnVerifier"/> using the code and key of that same configuration, and only then reads the attempt by <c>(provider, authenticated reference)</c> and compares the authenticated code, ordinally, with the merchant stored on that committed row.
/// The merchant is never taken from the property's current configuration, a stored URL or anything unsigned; no other merchant's key is ever tried and nothing falls back. A refusal before the verifier's verdict reads no attempt.
/// <para>
/// A match proves ONE thing: the sender holds the key of the merchant the attempt was issued with. It does not compare the amount with <c>PayableAmount</c>, read the payment time, decide Paid, grant a right to write money, store evidence, make an event id, dedupe, write an inbox row, call QueryDR or choose an <c>RspCode</c>.
/// The class writes nothing, logs nothing and has no route, response or registration; the caller passes the raw query (as <c>HttpRequest.QueryString.Value</c> would give it) and the internal provider name from its own trusted context.
/// </para>
/// </summary>
public sealed class VnpayIpnBoundMerchantAuthenticator
{
    private const string MerchantField = "vnp_TmnCode";

    private readonly VnpayMerchantConfigSelector _merchants;
    private readonly IPaymentAttemptQuerySessionReader _sessions;

    public VnpayIpnBoundMerchantAuthenticator(VnpayMerchantConfigSelector merchants, IPaymentAttemptQuerySessionReader sessions)
    {
        ArgumentNullException.ThrowIfNull(merchants);
        ArgumentNullException.ThrowIfNull(sessions);
        _merchants = merchants;
        _sessions = sessions;
    }

    public async Task<VnpayIpnBoundResult> AuthenticateAsync(string provider, string? rawQuery, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(provider) || provider != provider.Trim())
        {
            throw new ArgumentException("VNPAY IPN: provider must be a non-blank, unpadded text.", nameof(provider));
        }

        if (!VnpayIpnQueryParser.TryParse(rawQuery, out var pairs, out _))
        {
            return VnpayIpnBoundResult.Refused(VnpayIpnBoundOutcome.QueryRefused);
        }

        string? candidate = null;
        var exact = 0;
        var otherCase = 0;
        foreach (var pair in pairs)
        {
            if (string.Equals(pair.Key, MerchantField, StringComparison.Ordinal))
            {
                exact++;
                candidate = pair.Value;
            }
            else if (string.Equals(pair.Key, MerchantField, StringComparison.OrdinalIgnoreCase))
            {
                otherCase++;
            }
        }

        if (otherCase > 0 || exact != 1)
        {
            return VnpayIpnBoundResult.Refused(otherCase > 0 ? VnpayIpnBoundOutcome.MerchantFieldAmbiguous : exact == 0 ? VnpayIpnBoundOutcome.MerchantFieldMissing : VnpayIpnBoundOutcome.MerchantFieldDuplicate);
        }

        var selection = _merchants.TrySelect(candidate, VnpayMerchantUse.AuthenticateIpn, out var merchant);
        if (selection != VnpayMerchantSelectionOutcome.Selected || merchant is null)
        {
            return VnpayIpnBoundResult.Refused(selection == VnpayMerchantSelectionOutcome.NotPermitted ? VnpayIpnBoundOutcome.MerchantNotPermitted : VnpayIpnBoundOutcome.NoMerchantConfiguration);
        }

        if (!VnpayIpnVerifier.TryVerify(pairs, merchant.TmnCode, merchant.HashSecret, out var callback, out var rejection))
        {
            return VnpayIpnBoundResult.NotAuthentic(rejection);
        }

        var session = await _sessions.FindAsync(provider, callback.ProviderReference, cancellationToken).ConfigureAwait(false); // one finished read, after authentication only
        if (session is null)
        {
            return VnpayIpnBoundResult.Authentic(VnpayIpnBoundOutcome.NoAttempt, VnpayIpnRelation.NoAttempt, callback);
        }

        if (session.ProviderMerchant is null)
        {
            return VnpayIpnBoundResult.Authentic(VnpayIpnBoundOutcome.MerchantNotBound, VnpayIpnRelation.MerchantNotBound, callback);
        }

        return string.Equals(session.ProviderMerchant, callback.TmnCode, StringComparison.Ordinal)
            ? VnpayIpnBoundResult.Matched(callback)
            : VnpayIpnBoundResult.Authentic(VnpayIpnBoundOutcome.MerchantMismatch, VnpayIpnRelation.MerchantMismatch, callback);
    }
}
