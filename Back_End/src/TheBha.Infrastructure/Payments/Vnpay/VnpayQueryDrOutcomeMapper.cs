using System.Text;

namespace TheBha.Infrastructure.Payments.Vnpay;

public enum VnpayQueryDrOutcomeKind
{
    /// <summary>An authentic QueryDR response says this payment transaction was collected, under a transaction number that can name it.</summary>
    PaymentReported,

    /// <summary>An authentic response says the payment is not collected AT THIS QUERY (incomplete or errored). An observation, never a final state.</summary>
    NoCollectionReported,

    /// <summary>Nothing may be concluded from it; <see cref="VnpayQueryDrOutcome.Reason"/> says which rule stopped it.</summary>
    Unresolved,
}

public enum VnpayQueryDrUnresolvedReason
{
    /// <summary>ResponseCode is not "00": whatever else the response holds says nothing about the payment.</summary>
    QueryNotSuccessful,

    /// <summary>TransactionType is not "01" (refund 02/03, or any other code): the number it carries is not a payment's identity.</summary>
    NotPaymentTransaction,

    /// <summary>Type 01 and a status that is neither 00, 01 nor 02 (reversal, suspected fraud, refund-only, one-source or unknown codes): no meaning is given to it.</summary>
    StatusNotMapped,

    /// <summary>Type 01 and status 00, but TransactionNo is empty, not 1 to 15 ASCII digits, or all zeros: it cannot name a collected payment.</summary>
    InvalidTransactionNo,
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A7E1: what the mapper concluded, and nothing the conclusion does not need. <see cref="ProviderTransactionId"/> and <see cref="AmountVnd"/> are set only for <see cref="VnpayQueryDrOutcomeKind.PaymentReported"/>;
/// <see cref="Reason"/> only for <see cref="VnpayQueryDrOutcomeKind.Unresolved"/>. Built only by the three factories, so no other combination exists. <see cref="object.ToString"/> prints no member.
/// </summary>
public sealed record VnpayQueryDrOutcome
{
    private VnpayQueryDrOutcome(VnpayQueryDrOutcomeKind kind, string? providerTransactionId = null, long? amountVnd = null, VnpayQueryDrUnresolvedReason? reason = null)
    {
        Kind = kind;
        ProviderTransactionId = providerTransactionId;
        AmountVnd = amountVnd;
        Reason = reason;
    }

    public VnpayQueryDrOutcomeKind Kind { get; }

    /// <summary>The provider's <c>vnp_TransactionNo</c>, every character as sent (leading zeros kept).</summary>
    public string? ProviderTransactionId { get; }

    /// <summary>The whole VND of the input transaction, as it is.</summary>
    public long? AmountVnd { get; }

    public VnpayQueryDrUnresolvedReason? Reason { get; }

    internal static VnpayQueryDrOutcome PaymentReported(string providerTransactionId, long amountVnd) => new(VnpayQueryDrOutcomeKind.PaymentReported, providerTransactionId, amountVnd);

    internal static VnpayQueryDrOutcome NoCollectionReported() => new(VnpayQueryDrOutcomeKind.NoCollectionReported);

    internal static VnpayQueryDrOutcome Unresolved(VnpayQueryDrUnresolvedReason reason) => new(VnpayQueryDrOutcomeKind.Unresolved, reason: reason);

    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A7E1: pure mapping of ONE authentic QueryDR transaction (<see cref="VnpayQueryDrTransaction"/>, from <see cref="VnpayQueryDrResponseVerifier"/>) to what it may be taken to say. No I/O, no clock, no DI, no log; it takes neither raw JSON nor a transport result, and
/// it creates no <c>GatewayCharge</c>, no paid-at instant, no Paid or NotFound and no Failed/Unavailable of the gateway port. Nothing calls it yet.
/// <para>
/// Rules (a code that only one of the two vendor sources lists, and 10/20, get no meaning here): ResponseCode "00" and TransactionType "01" are both required for anything but Unresolved. Then status "00" with a TransactionNo of 1 to 15 ASCII digits that are not all zeros (A7B's own rule, kept
/// character for character, so "0123" stays "0123") is <see cref="VnpayQueryDrOutcomeKind.PaymentReported"/>; status "01" or "02" is <see cref="VnpayQueryDrOutcomeKind.NoCollectionReported"/>, which carries no data of the transaction; every other combination is
/// <see cref="VnpayQueryDrOutcomeKind.Unresolved"/> with a typed reason. A refund transaction never yields its number as a payment's identity.
/// </para>
/// </summary>
public static class VnpayQueryDrOutcomeMapper
{
    public static VnpayQueryDrOutcome Map(VnpayQueryDrTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (!string.Equals(transaction.ResponseCode, "00", StringComparison.Ordinal))
        {
            return VnpayQueryDrOutcome.Unresolved(VnpayQueryDrUnresolvedReason.QueryNotSuccessful);
        }

        if (!string.Equals(transaction.TransactionType, "01", StringComparison.Ordinal))
        {
            return VnpayQueryDrOutcome.Unresolved(VnpayQueryDrUnresolvedReason.NotPaymentTransaction);
        }

        switch (transaction.TransactionStatus)
        {
            case "00":
                return IsUsableTransactionNo(transaction.TransactionNo)
                    ? VnpayQueryDrOutcome.PaymentReported(transaction.TransactionNo, transaction.AmountVnd)
                    : VnpayQueryDrOutcome.Unresolved(VnpayQueryDrUnresolvedReason.InvalidTransactionNo);
            case "01" or "02":
                return VnpayQueryDrOutcome.NoCollectionReported();
            default:
                return VnpayQueryDrOutcome.Unresolved(VnpayQueryDrUnresolvedReason.StatusNotMapped);
        }
    }

    /// <summary>The A7B rule for vnp_TransactionNo: Numeric[1,15], and all zeros means VNPAY has no number.</summary>
    private static bool IsUsableTransactionNo(string? value) =>
        value is { Length: >= 1 and <= 15 } && value.All(char.IsAsciiDigit) && value.Any(c => c != '0');
}
