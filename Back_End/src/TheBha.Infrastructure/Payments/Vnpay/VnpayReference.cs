namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>
/// BHA-CHECKOUT-001-PR17A3: the pure, two-way mapping between the S2 merchant reference (<c>"bha_" + 32 lower-case hex</c>, issued at <c>PaymentAttemptStore</c>) and the VNPAY <c>vnp_TxnRef</c> (Alphanumeric[1,100], so no '_'): the one '_' after "bha" is
/// removed and put back, every other character is kept as it is. Both directions accept exactly their own shape: no trimming, no case folding, nothing before or after (a trailing line feed is refused), ASCII only. No error ever carries the value.
/// </summary>
public static class VnpayReference
{
    private const string Prefix = "bha";
    private const int PrefixLength = 3; // Prefix.Length, as a constant the patterns below accept
    private const int HexLength = 32;

    /// <summary><c>bha_&lt;32 hex&gt;</c> to <c>bha&lt;32 hex&gt;</c>; <see cref="ArgumentException"/> (without the value) for any other text.</summary>
    public static string ToTxnRef(string? providerReference) =>
        providerReference is { Length: PrefixLength + 1 + HexLength } && providerReference.StartsWith(Prefix, StringComparison.Ordinal) && providerReference[Prefix.Length] == '_' && IsHex(providerReference.AsSpan(Prefix.Length + 1))
            ? string.Concat(providerReference.AsSpan(0, Prefix.Length), providerReference.AsSpan(Prefix.Length + 1))
            : throw new ArgumentException("VNPAY reference: providerReference must be bha_ followed by 32 lower-case hex digits.", nameof(providerReference));

    /// <summary><c>bha&lt;32 hex&gt;</c> back to <c>bha_&lt;32 hex&gt;</c>; false (and an empty result) for any other text.</summary>
    public static bool TryFromTxnRef(string? txnRef, out string providerReference)
    {
        if (txnRef is { Length: PrefixLength + HexLength } && txnRef.StartsWith(Prefix, StringComparison.Ordinal) && IsHex(txnRef.AsSpan(Prefix.Length)))
        {
            providerReference = string.Concat(txnRef.AsSpan(0, Prefix.Length), "_", txnRef.AsSpan(Prefix.Length));
            return true;
        }

        providerReference = string.Empty;
        return false;
    }

    private static bool IsHex(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (!char.IsAsciiHexDigitLower(c))
            {
                return false;
            }
        }

        return true;
    }
}
