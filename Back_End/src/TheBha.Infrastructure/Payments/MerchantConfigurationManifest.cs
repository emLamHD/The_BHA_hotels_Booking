using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.Infrastructure.Payments;

/// <summary>A non-secret declaration that points to material held by a caller supplied resolver.</summary>
public sealed class MerchantConfigurationManifestEntry
{
    public MerchantConfigurationManifestEntry(Guid propertyId, string provider, string merchantCode, VnpayMerchantUse purposes, string secretReference)
    {
        PropertyId = propertyId;
        Provider = provider;
        MerchantCode = merchantCode;
        Purposes = purposes;
        SecretReference = secretReference;
    }

    public Guid PropertyId { get; }
    public string Provider { get; }
    public string MerchantCode { get; }
    public VnpayMerchantUse Purposes { get; }
    public string SecretReference { get; }
}

/// <summary>Manifest declarations only. The authoritative Property ID set is supplied separately to the materializer.</summary>
public sealed class MerchantConfigurationManifest
{
    public MerchantConfigurationManifest(IEnumerable<MerchantConfigurationManifestEntry> entries)
    {
        Entries = Array.AsReadOnly(entries?.ToArray() ?? throw new ArgumentNullException(nameof(entries)));
    }

    public IReadOnlyList<MerchantConfigurationManifestEntry> Entries { get; }
}

/// <summary>The one merchant configuration needed by one declared operation.</summary>
public sealed class MerchantConfigurationRequirement
{
    public MerchantConfigurationRequirement(Guid propertyId, string provider, string merchantCode, VnpayMerchantUse purpose)
    {
        PropertyId = propertyId;
        Provider = provider;
        MerchantCode = merchantCode;
        Purpose = purpose;
    }

    public Guid PropertyId { get; }
    public string Provider { get; }
    public string MerchantCode { get; }
    public VnpayMerchantUse Purpose { get; }
}

/// <summary>Resolves an opaque reference. Implementations belong to the caller and are deliberately not supplied by this slice.</summary>
public interface IMerchantSecretResolver
{
    string? Resolve(string opaqueReference);
}

public enum MerchantManifestFailure
{
    None,
    InvalidInput,
    InvalidManifest,
    MissingRequiredMerchant,
    MaterialUnavailable,
}

/// <summary>Safe result; diagnostics are fixed text and never include manifest fields, references, material, or resolver exceptions.</summary>
public sealed class MerchantManifestResult
{
    private MerchantManifestResult(MerchantManifestFailure failure, IReadOnlyDictionary<MerchantSelectorScope, VnpayMerchantConfigSelector>? selectors)
    {
        Failure = failure;
        Selectors = selectors;
    }

    public MerchantManifestFailure Failure { get; }
    public string Diagnostic => Failure switch
    {
        MerchantManifestFailure.None => "Merchant manifest materialized.",
        MerchantManifestFailure.InvalidInput => "Merchant manifest input is invalid.",
        MerchantManifestFailure.InvalidManifest => "Merchant manifest is invalid.",
        MerchantManifestFailure.MissingRequiredMerchant => "Required merchant declaration is missing or ambiguous.",
        MerchantManifestFailure.MaterialUnavailable => "Required merchant material is unavailable.",
        _ => "Merchant manifest could not be materialized.",
    };

    // Null on every failure prevents callers from observing a partially usable selector set.
    public IReadOnlyDictionary<MerchantSelectorScope, VnpayMerchantConfigSelector>? Selectors { get; }
    public bool Succeeded => Failure == MerchantManifestFailure.None;

    public VnpayMerchantSelectionOutcome TrySelect(Guid propertyId, string provider, string? merchantCode, VnpayMerchantUse purpose, out VnpayMerchantConfig? configuration)
    {
        configuration = null;
        if (!Succeeded || Selectors is null || !Selectors.TryGetValue(new MerchantSelectorScope(propertyId, provider), out var selector))
        {
            return VnpayMerchantSelectionOutcome.NoConfiguration;
        }

        return selector.TrySelect(merchantCode, purpose, out configuration);
    }

    internal static MerchantManifestResult Success(IReadOnlyDictionary<MerchantSelectorScope, VnpayMerchantConfigSelector> selectors) => new(MerchantManifestFailure.None, selectors);
    internal static MerchantManifestResult Refused(MerchantManifestFailure failure) => new(failure, null);
}
