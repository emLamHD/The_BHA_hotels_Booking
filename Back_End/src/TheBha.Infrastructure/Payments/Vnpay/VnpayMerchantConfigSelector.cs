using System.Diagnostics.CodeAnalysis;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>What one merchant configuration may be used for. Three separate permissions: a merchant that no longer issues PAY links can still be needed to check old IPN callbacks and to sign QueryDR requests for attempts it issued.</summary>
[Flags]
public enum VnpayMerchantUse
{
    None = 0,

    /// <summary>Sign a new PAY checkout link.</summary>
    IssuePay = 1,

    /// <summary>Offer this merchant's key as a CANDIDATE for checking an IPN callback. Not an authentication and not proof that an attempt belongs to the merchant.</summary>
    AuthenticateIpn = 2,

    /// <summary>Sign a QueryDR request and check its answer.</summary>
    SignQueryDr = 4,
}

/// <summary>Why a selection gave no configuration. <see cref="Selected"/> is the only value that comes with one.</summary>
public enum VnpayMerchantSelectionOutcome
{
    Selected,

    /// <summary>No configuration has this merchant code (also: no code at all, or one that differs in case or white space).</summary>
    NoConfiguration,

    /// <summary>A configuration has this merchant code but was not declared for this use.</summary>
    NotPermitted,
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A8A: one merchant's code, ONE signing/verifying key and the uses it is declared for. The key is a synthetic-or-real value given by whoever builds the selector: it is never read from anywhere here, and it is in no message, no log and no <see cref="object.ToString"/> (a plain class, so there is no generated member printout).
/// Endpoints, timeouts and URLs are not merchant data and stay in their own options (<see cref="VnpayPayOptions"/>, <see cref="VnpayQueryDrHttpOptions"/>). Rules are the ones the existing builders and verifiers already enforce: the code is exactly 8 ASCII letters or digits, the key is non-blank without control characters.
/// </summary>
public sealed class VnpayMerchantConfig
{
    public VnpayMerchantConfig(string tmnCode, string hashSecret, VnpayMerchantUse uses)
    {
        if (tmnCode is not { Length: 8 } || !tmnCode.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("VNPAY merchant: the code must be exactly 8 ASCII letters or digits.", nameof(tmnCode));
        }

        if (string.IsNullOrWhiteSpace(hashSecret) || hashSecret.Any(char.IsControl))
        {
            throw new ArgumentException("VNPAY merchant: the key must be a non-blank text without control characters.", nameof(hashSecret));
        }

        const VnpayMerchantUse all = VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr;
        if (uses == VnpayMerchantUse.None || (uses & ~all) != 0)
        {
            throw new ArgumentException("VNPAY merchant: declare at least one known use and no other.", nameof(uses));
        }

        TmnCode = tmnCode;
        HashSecret = hashSecret;
        Uses = uses;
    }

    public string TmnCode { get; }

    public string HashSecret { get; }

    public VnpayMerchantUse Uses { get; }
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A8A: a pure lookup of ONE merchant configuration by its code, for ONE use. It has no clock, no I/O, no configuration reader, no database and no default: the configurations are handed to the constructor and the lookup is an exact ordinal match
/// (no trimming, no case folding, no "the only merchant" fallback). Two configurations with one code are refused when the selector is built, whatever else they differ in.
/// <para>
/// What a selection is NOT: for <see cref="VnpayMerchantUse.AuthenticateIpn"/> the code comes from a callback nobody has authenticated yet, so the result is only the key to TRY; the callback is authentic only after <see cref="VnpayIpnVerifier"/> accepts it with that key, and it belongs to an attempt only after the attempt's own merchant (stored by a later slice) equals the authenticated code.
/// Choosing which merchant to ISSUE a PAY link with is not done here either: the caller names it. Nothing registers or calls this type yet.
/// </para>
/// </summary>
public sealed class VnpayMerchantConfigSelector
{
    private readonly Dictionary<string, VnpayMerchantConfig> _byCode = new(StringComparer.Ordinal);

    public VnpayMerchantConfigSelector(IEnumerable<VnpayMerchantConfig> configurations)
    {
        ArgumentNullException.ThrowIfNull(configurations);
        foreach (var configuration in configurations)
        {
            ArgumentNullException.ThrowIfNull(configuration, nameof(configurations));
            if (!_byCode.TryAdd(configuration.TmnCode, configuration))
            {
                throw new ArgumentException("VNPAY merchants: two configurations share one merchant code.", nameof(configurations));
            }
        }
    }

    /// <summary><paramref name="use"/> is exactly one of the three uses; anything else is a programming error.</summary>
    public VnpayMerchantSelectionOutcome TrySelect(string? tmnCode, VnpayMerchantUse use, [NotNullWhen(true)] out VnpayMerchantConfig? configuration)
    {
        if (use is not (VnpayMerchantUse.IssuePay or VnpayMerchantUse.AuthenticateIpn or VnpayMerchantUse.SignQueryDr))
        {
            throw new ArgumentOutOfRangeException(nameof(use), "Select for exactly one use.");
        }

        configuration = null;
        if (tmnCode is null || !_byCode.TryGetValue(tmnCode, out var found))
        {
            return VnpayMerchantSelectionOutcome.NoConfiguration;
        }

        if ((found.Uses & use) == 0)
        {
            return VnpayMerchantSelectionOutcome.NotPermitted;
        }

        configuration = found;
        return VnpayMerchantSelectionOutcome.Selected;
    }
}
