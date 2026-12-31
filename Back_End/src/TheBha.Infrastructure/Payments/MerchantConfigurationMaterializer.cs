using System.Collections.ObjectModel;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.Infrastructure.Payments;

/// <summary>Exact (Property, provider) selector scope. Equality is ordinal for provider.</summary>
public readonly struct MerchantSelectorScope : IEquatable<MerchantSelectorScope>
{
    public MerchantSelectorScope(Guid propertyId, string provider)
    {
        PropertyId = propertyId;
        Provider = provider;
    }

    public Guid PropertyId { get; }
    public string Provider { get; }
    public bool Equals(MerchantSelectorScope other) => PropertyId == other.PropertyId && StringComparer.Ordinal.Equals(Provider, other.Provider);
    public override bool Equals(object? obj) => obj is MerchantSelectorScope other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(PropertyId, Provider is null ? 0 : StringComparer.Ordinal.GetHashCode(Provider));
}

/// <summary>Offline validation and materialization only. No configuration, secret store, network, startup or activation behavior is provided.</summary>
public sealed class MerchantConfigurationMaterializer
{
    /// <summary>Offline provider identifier exercised by the existing payment adapter fixture.</summary>
    public const string VnpayProvider = "vnpay";

    private const VnpayMerchantUse KnownPurposes = VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr;

    public MerchantManifestResult Materialize(
        MerchantConfigurationManifest? manifest,
        IEnumerable<Guid>? authoritativePropertyIds,
        IEnumerable<MerchantConfigurationRequirement>? requirements,
        IMerchantSecretResolver? resolver)
    {
        if (manifest is null || authoritativePropertyIds is null || requirements is null || resolver is null)
        {
            return MerchantManifestResult.Refused(MerchantManifestFailure.InvalidInput);
        }

        var propertyIds = authoritativePropertyIds.ToArray();
        if (propertyIds.Any(id => id == Guid.Empty) || propertyIds.Distinct().Count() != propertyIds.Length)
        {
            return MerchantManifestResult.Refused(MerchantManifestFailure.InvalidInput);
        }

        var knownProperties = new HashSet<Guid>(propertyIds);
        var required = requirements.ToArray();
        if (required.Any(r => r is null) || required.Any(r => r.PropertyId == Guid.Empty || !IsProvider(r.Provider) || !IsMerchantCode(r.MerchantCode) || !IsSinglePurpose(r.Purpose)))
        {
            return MerchantManifestResult.Refused(MerchantManifestFailure.InvalidInput);
        }

        var entries = manifest.Entries;
        if (entries.Any(e => e is null || !ValidEntry(e, knownProperties)))
        {
            return MerchantManifestResult.Refused(MerchantManifestFailure.InvalidManifest);
        }

        // A scope/code has exactly one declaration. Purposes and references are never merged.
        var keys = new HashSet<(Guid PropertyId, string Provider, string MerchantCode)>(new EntryKeyComparer());
        foreach (var entry in entries)
        {
            if (!keys.Add((entry.PropertyId, entry.Provider, entry.MerchantCode)))
            {
                return MerchantManifestResult.Refused(MerchantManifestFailure.InvalidManifest);
            }
        }

        var selectedEntries = new Dictionary<MerchantSelectorScope, List<(MerchantConfigurationManifestEntry Entry, VnpayMerchantUse Uses)>>();
        foreach (var requirement in required)
        {
            var matches = entries.Where(e => e.PropertyId == requirement.PropertyId
                && StringComparer.Ordinal.Equals(e.Provider, requirement.Provider)
                && StringComparer.Ordinal.Equals(e.MerchantCode, requirement.MerchantCode)
                && (e.Purposes & requirement.Purpose) != 0).ToArray();
            if (matches.Length != 1)
            {
                return MerchantManifestResult.Refused(MerchantManifestFailure.MissingRequiredMerchant);
            }

            var entry = matches[0];
            var scope = new MerchantSelectorScope(entry.PropertyId, entry.Provider);
            if (!selectedEntries.TryGetValue(scope, out var list))
            {
                list = [];
                selectedEntries.Add(scope, list);
            }

            var existing = list.FindIndex(item => StringComparer.Ordinal.Equals(item.Entry.MerchantCode, entry.MerchantCode));
            if (existing < 0)
            {
                list.Add((entry, entry.Purposes));
            }
        }

        // All structure and every requested binding is checked before the first resolver call.
        var built = new Dictionary<MerchantSelectorScope, VnpayMerchantConfigSelector>();
        try
        {
            foreach (var (scope, scopedEntries) in selectedEntries)
            {
                var configurations = new List<VnpayMerchantConfig>(scopedEntries.Count);
                foreach (var (entry, purposes) in scopedEntries)
                {
                    var key = resolver.Resolve(entry.SecretReference);
                    if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
                    {
                        return MerchantManifestResult.Refused(MerchantManifestFailure.MaterialUnavailable);
                    }

                    configurations.Add(new VnpayMerchantConfig(entry.MerchantCode, key, purposes));
                }

                built.Add(scope, new VnpayMerchantConfigSelector(configurations));
            }
        }
        catch
        {
            // Resolver and constructor exception text may include planted values. Never expose it.
            return MerchantManifestResult.Refused(MerchantManifestFailure.MaterialUnavailable);
        }

        return MerchantManifestResult.Success(new ReadOnlyDictionary<MerchantSelectorScope, VnpayMerchantConfigSelector>(built));
    }

    private static bool ValidEntry(MerchantConfigurationManifestEntry entry, HashSet<Guid> properties) =>
        entry.PropertyId != Guid.Empty
        && properties.Contains(entry.PropertyId)
        && IsProvider(entry.Provider)
        && IsMerchantCode(entry.MerchantCode)
        && IsValidPurposeFlags(entry.Purposes)
        && IsOpaqueReference(entry.SecretReference);

    private static bool IsProvider(string? provider) => StringComparer.Ordinal.Equals(provider, VnpayProvider);
    private static bool IsMerchantCode(string? code) => code is { Length: 8 } && code.All(char.IsAsciiLetterOrDigit);
    private static bool IsOpaqueReference(string? reference) => !string.IsNullOrWhiteSpace(reference) && !reference.Any(char.IsControl);
    private static bool IsValidPurposeFlags(VnpayMerchantUse purposes) => purposes != VnpayMerchantUse.None && (purposes & ~KnownPurposes) == 0;
    private static bool IsSinglePurpose(VnpayMerchantUse purpose) => purpose is VnpayMerchantUse.IssuePay or VnpayMerchantUse.AuthenticateIpn or VnpayMerchantUse.SignQueryDr;

    private sealed class EntryKeyComparer : IEqualityComparer<(Guid PropertyId, string Provider, string MerchantCode)>
    {
        public bool Equals((Guid PropertyId, string Provider, string MerchantCode) x, (Guid PropertyId, string Provider, string MerchantCode) y) =>
            x.PropertyId == y.PropertyId && StringComparer.Ordinal.Equals(x.Provider, y.Provider) && StringComparer.Ordinal.Equals(x.MerchantCode, y.MerchantCode);

        public int GetHashCode((Guid PropertyId, string Provider, string MerchantCode) value) => HashCode.Combine(
            value.PropertyId,
            StringComparer.Ordinal.GetHashCode(value.Provider),
            StringComparer.Ordinal.GetHashCode(value.MerchantCode));
    }
}
