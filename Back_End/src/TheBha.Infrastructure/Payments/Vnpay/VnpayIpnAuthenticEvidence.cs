using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>How an authentic IPN relates to the attempt of its reference. It is the authenticator's ending, repeated here so the evidence says it without being a verdict about money.</summary>
public enum VnpayIpnRelation
{
    /// <summary>No attempt of the provider has the reference.</summary>
    NoAttempt,

    /// <summary>The attempt carries no merchant.</summary>
    MerchantNotBound,

    /// <summary>The attempt is bound to another merchant than the one that signed the callback.</summary>
    MerchantMismatch,

    /// <summary>The attempt is bound to the merchant that signed the callback.</summary>
    BoundMerchantMatched,
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-1: what an AUTHENTIC VNPAY IPN said, kept as a value of its own: the seven fields <see cref="VnpayIpnVerifier"/> read from a callback it accepted, how that callback relates to the attempt (<see cref="Relation"/>), and the identity a later slice can store it under
/// (<see cref="ProviderEventId"/>, <see cref="PayloadHash"/>). It is NOT a <see cref="VnpayIpnCallback"/> that matched, not a gateway charge, and not a right to write money: nothing converts it into either, it holds no clock, and the amount is as sent (never compared), the payment date is the vendor's text (never read as a time),
/// the code and status are never a verdict. Nothing stores it, nothing registers it.
/// <para>
/// DIGEST: SHA-256 (UTF-8, lower-case hex) of <c>v1|reference|merchant|amountVnd|responseCode|transactionStatus|transactionNo|payDate</c>, the amount as an invariant-culture integer and an absent payDate as the empty text. Neither the relation, the time received, the order of the query nor its URL encoding is part of it, so a replay that differs only there has the same digest.
/// The '|' cannot occur in any of the seven fields the verifier hands over (reference: <c>bha_</c> and 32 lower-case hex; merchant: the 8 ASCII letters or digits the selected configuration holds and the verifier compares ordinally; amount, codes, number and date: ASCII digits), so the text cannot be read two ways; <see cref="From"/> still refuses a value that holds one.
/// <see cref="PayloadHash"/> is the 64-character digest, and <see cref="ProviderEventId"/> is <c>ipn1:</c> and the same digest (69 characters), meant to sit beside the provider name in the inbox key. <see cref="TransactionNo"/> is kept as sent; one that is only zeros is <see cref="TransactionNoUsable"/> false and names no payment.
/// No raw query, signature or key is held, and <see cref="object.ToString"/> prints no member.
/// </para>
/// </summary>
public sealed class VnpayIpnAuthenticEvidence
{
    private const char Delimiter = '|';
    private const string EventIdPrefix = "ipn1:";

    private VnpayIpnAuthenticEvidence(VnpayIpnCallback callback, VnpayIpnRelation relation, string digest)
    {
        ProviderReference = callback.ProviderReference;
        TmnCode = callback.TmnCode;
        AmountVnd = callback.AmountVnd;
        ResponseCode = callback.ResponseCode;
        TransactionStatus = callback.TransactionStatus;
        TransactionNo = callback.TransactionNo;
        PayDate = callback.PayDate;
        Relation = relation;
        PayloadHash = digest;
        ProviderEventId = EventIdPrefix + digest;
        TransactionNoUsable = callback.TransactionNo.Any(character => character != '0');
    }

    public string ProviderReference { get; }

    public string TmnCode { get; }

    public long AmountVnd { get; }

    public string ResponseCode { get; }

    public string TransactionStatus { get; }

    /// <summary>As the provider sent it, leading zeros kept.</summary>
    public string TransactionNo { get; }

    /// <summary>The vendor's 14 digits, or null when none was sent. Not converted.</summary>
    public string? PayDate { get; }

    public VnpayIpnRelation Relation { get; }

    public string ProviderEventId { get; }

    public string PayloadHash { get; }

    /// <summary>False when <see cref="TransactionNo"/> is only zeros: the provider has no number for it, so it is never the identity of a collected payment.</summary>
    public bool TransactionNoUsable { get; }

    /// <summary>Internal on purpose: the only caller is <see cref="VnpayIpnBoundMerchantAuthenticator"/>, after <see cref="VnpayIpnVerifier"/> accepted the callback. Code outside this assembly can read an evidence the authenticator returns and cannot make one.</summary>
    internal static VnpayIpnAuthenticEvidence From(VnpayIpnCallback callback, VnpayIpnRelation relation)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (!Enum.IsDefined(relation))
        {
            throw new ArgumentOutOfRangeException(nameof(relation), "VNPAY IPN evidence: unknown relation.");
        }

        var amount = callback.AmountVnd.ToString(CultureInfo.InvariantCulture);
        var fields = new[] { callback.ProviderReference, callback.TmnCode, amount, callback.ResponseCode, callback.TransactionStatus, callback.TransactionNo, callback.PayDate ?? string.Empty };
        if (fields.Any(field => field is null || field.Contains(Delimiter, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("VNPAY IPN evidence: a field of the callback is missing or holds the delimiter."); // no value in the message
        }

        var text = "v1" + Delimiter + string.Join(Delimiter, fields);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return new VnpayIpnAuthenticEvidence(callback, relation, digest);
    }
}
