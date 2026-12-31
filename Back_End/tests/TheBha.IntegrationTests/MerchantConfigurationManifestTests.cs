using TheBha.Infrastructure.Payments;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>Offline-only manifest → fake resolver → existing selector checks. No host, database, provider or real credential is used.</summary>
public sealed class MerchantConfigurationManifestTests
{
    private static readonly Guid PropertyA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PropertyB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string Provider = "vnpay";
    private const string NewMerchant = "TESTMRC1";
    private const string OldMerchant = "TESTMRC2";
    private const string PropertyBMerchant = "TESTMRC3";
    private const string SecretA = "TEST_ONLY_FAKE_KEY_MANIFEST_A_01";
    private const string SecretB = "TEST_ONLY_FAKE_KEY_MANIFEST_B_02";
    private const string SecretOld = "TEST_ONLY_FAKE_KEY_MANIFEST_OLD_03";
    private const string SecretNext = "TEST_ONLY_FAKE_KEY_MANIFEST_NEXT_04";
    private const string RefA = "fake-ref-property-a";
    private const string RefB = "fake-ref-property-b";
    private const string RefOld = "fake-ref-old-binding";
    private const string RefNext = "fake-ref-new-issuing";
    private static readonly VnpayMerchantUse Issue = VnpayMerchantUse.IssuePay;
    private static readonly VnpayMerchantUse Ipn = VnpayMerchantUse.AuthenticateIpn;
    private static readonly VnpayMerchantUse Query = VnpayMerchantUse.SignQueryDr;

    private sealed class FakeResolver(IReadOnlyDictionary<string, string> values) : IMerchantSecretResolver
    {
        public List<string> Asked { get; } = [];
        public bool Throw { get; init; }

        public string? Resolve(string opaqueReference)
        {
            Asked.Add(opaqueReference);
            if (Throw)
            {
                throw new InvalidOperationException($"resolver leaked {SecretA} and {opaqueReference}");
            }

            return values.GetValueOrDefault(opaqueReference);
        }
    }

    private static MerchantConfigurationManifestEntry Entry(Guid property, string code, VnpayMerchantUse purposes, string reference) =>
        new(property, Provider, code, purposes, reference);

    private static MerchantConfigurationRequirement Need(Guid property, string code, VnpayMerchantUse purpose) =>
        new(property, Provider, code, purpose);

    private static MerchantManifestResult Build(MerchantConfigurationManifest manifest, IEnumerable<MerchantConfigurationRequirement> needs, FakeResolver resolver) =>
        new MerchantConfigurationMaterializer().Materialize(manifest, [PropertyA, PropertyB], needs, resolver);

    [Fact]
    public void All_three_existing_purposes_materialize_and_select_only_the_declared_property_binding()
    {
        var manifest = new MerchantConfigurationManifest([
            Entry(PropertyA, NewMerchant, Issue | Ipn | Query, RefA),
            Entry(PropertyB, NewMerchant, Ipn, RefB),
        ]);
        var resolver = new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA, [RefB] = SecretB });
        var result = Build(manifest, [Need(PropertyA, NewMerchant, Issue), Need(PropertyA, NewMerchant, Ipn), Need(PropertyA, NewMerchant, Query), Need(PropertyB, NewMerchant, Ipn)], resolver);

        Assert.True(result.Succeeded);
        Assert.Equal(2, resolver.Asked.Count); // one resolution per required entry, not per purpose
        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, result.TrySelect(PropertyA, Provider, NewMerchant, Issue, out var issue));
        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, result.TrySelect(PropertyA, Provider, NewMerchant, Ipn, out var ipn));
        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, result.TrySelect(PropertyA, Provider, NewMerchant, Query, out var query));
        Assert.Equal((SecretA, SecretA, SecretA), (issue!.HashSecret, ipn!.HashSecret, query!.HashSecret));
        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, result.TrySelect(PropertyB, Provider, NewMerchant, Ipn, out var propertyB));
        Assert.Equal(SecretB, propertyB!.HashSecret);
        Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, result.TrySelect(Guid.NewGuid(), Provider, NewMerchant, Ipn, out var unknownScope));
        Assert.Null(unknownScope);
        Assert.Equal(VnpayMerchantSelectionOutcome.NotPermitted, result.TrySelect(PropertyB, Provider, NewMerchant, Issue, out var notDeclared));
        Assert.Null(notDeclared);
    }

    [Fact]
    public void Same_code_in_two_properties_is_scoped_and_never_falls_back_to_the_other_property()
    {
        var manifest = new MerchantConfigurationManifest([
            Entry(PropertyA, NewMerchant, Issue, RefA),
            Entry(PropertyB, NewMerchant, Ipn, RefB),
        ]);
        var resolver = new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA, [RefB] = SecretB });
        var result = Build(manifest, [Need(PropertyA, NewMerchant, Issue), Need(PropertyB, NewMerchant, Ipn)], resolver);

        Assert.True(result.Succeeded);
        Assert.Equal(SecretA, AssertSelected(result, PropertyA, NewMerchant, Issue).HashSecret);
        Assert.Equal(SecretB, AssertSelected(result, PropertyB, NewMerchant, Ipn).HashSecret);
        Assert.Equal(VnpayMerchantSelectionOutcome.NotPermitted, result.TrySelect(PropertyA, Provider, NewMerchant, Ipn, out var noFallback));
        Assert.Null(noFallback);
    }

    [Fact]
    public void Rotation_changes_new_issuing_merchant_but_keeps_old_binding_for_ipn_and_querydr()
    {
        var before = new MerchantConfigurationManifest([
            Entry(PropertyA, OldMerchant, Issue | Ipn | Query, RefOld),
            Entry(PropertyB, PropertyBMerchant, Issue | Ipn | Query, RefB),
        ]);
        var after = new MerchantConfigurationManifest([
            Entry(PropertyA, NewMerchant, Issue, RefNext),
            Entry(PropertyA, OldMerchant, Ipn | Query, RefOld),
            Entry(PropertyB, PropertyBMerchant, Issue | Ipn | Query, RefB),
        ]);
        var beforeNeeds = new[] { Need(PropertyA, OldMerchant, Issue), Need(PropertyA, OldMerchant, Ipn), Need(PropertyA, OldMerchant, Query), Need(PropertyB, PropertyBMerchant, Issue), Need(PropertyB, PropertyBMerchant, Ipn), Need(PropertyB, PropertyBMerchant, Query) };
        var afterNeeds = new[] { Need(PropertyA, NewMerchant, Issue), Need(PropertyA, OldMerchant, Ipn), Need(PropertyA, OldMerchant, Query), Need(PropertyB, PropertyBMerchant, Issue), Need(PropertyB, PropertyBMerchant, Ipn), Need(PropertyB, PropertyBMerchant, Query) };
        var first = Build(before, beforeNeeds, new FakeResolver(new Dictionary<string, string> { [RefOld] = SecretOld, [RefB] = SecretB }));
        var second = Build(after, afterNeeds, new FakeResolver(new Dictionary<string, string> { [RefNext] = SecretNext, [RefOld] = SecretOld, [RefB] = SecretB }));

        Assert.Equal(SecretOld, AssertSelected(first, PropertyA, OldMerchant, Issue).HashSecret);
        Assert.Equal(OldMerchant, AssertSelected(first, PropertyA, OldMerchant, Issue).TmnCode);
        Assert.Equal(SecretOld, AssertSelected(first, PropertyA, OldMerchant, Ipn).HashSecret);
        Assert.Equal(OldMerchant, AssertSelected(first, PropertyA, OldMerchant, Ipn).TmnCode);
        Assert.Equal(SecretOld, AssertSelected(first, PropertyA, OldMerchant, Query).HashSecret);
        Assert.Equal(OldMerchant, AssertSelected(first, PropertyA, OldMerchant, Query).TmnCode);
        Assert.Equal(SecretOld, AssertSelected(second, PropertyA, OldMerchant, Ipn).HashSecret);
        Assert.Equal(OldMerchant, AssertSelected(second, PropertyA, OldMerchant, Ipn).TmnCode);
        Assert.Equal(SecretOld, AssertSelected(second, PropertyA, OldMerchant, Query).HashSecret);
        Assert.Equal(OldMerchant, AssertSelected(second, PropertyA, OldMerchant, Query).TmnCode);
        Assert.Equal(SecretNext, AssertSelected(second, PropertyA, NewMerchant, Issue).HashSecret);
        Assert.Equal(NewMerchant, AssertSelected(second, PropertyA, NewMerchant, Issue).TmnCode);
        Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, first.TrySelect(PropertyA, Provider, NewMerchant, Issue, out var newMerchantBefore));
        Assert.Null(newMerchantBefore);
        Assert.Equal(VnpayMerchantSelectionOutcome.NotPermitted, second.TrySelect(PropertyA, Provider, OldMerchant, Issue, out var oldCannotIssue));
        Assert.Null(oldCannotIssue);

        foreach (var snapshot in new[] { first, second })
        {
            foreach (var purpose in new[] { Issue, Ipn, Query })
            {
                var stable = AssertSelected(snapshot, PropertyB, PropertyBMerchant, purpose);
                Assert.Equal(PropertyBMerchant, stable.TmnCode);
                Assert.Equal(SecretB, stable.HashSecret);
                Assert.Equal(Issue | Ipn | Query, stable.Uses);
            }

            Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, snapshot.TrySelect(PropertyA, Provider, PropertyBMerchant, Issue, out var noPropertyFallback));
            Assert.Null(noPropertyFallback);
        }
    }

    [Fact]
    public void Unused_manifest_references_are_not_resolved()
    {
        const string unused = "PLANTED_UNUSED_REFERENCE_05";
        var manifest = new MerchantConfigurationManifest([
            Entry(PropertyA, NewMerchant, Issue, RefA),
            Entry(PropertyB, OldMerchant, Ipn, unused),
        ]);
        var resolver = new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA });
        var result = Build(manifest, [Need(PropertyA, NewMerchant, Issue)], resolver);

        Assert.True(result.Succeeded);
        Assert.Equal(new[] { RefA }, resolver.Asked);
        Assert.DoesNotContain(unused, resolver.Asked);
    }

    [Fact]
    public void Invalid_structural_inputs_and_duplicate_or_ambiguous_declarations_fail_before_resolving()
    {
        var valid = Entry(PropertyA, NewMerchant, Issue, RefA);
        var badEntries = new MerchantConfigurationManifest[]
        {
            new([valid, Entry(PropertyA, NewMerchant, Issue, RefA)]), // identical duplicate
            new([valid, Entry(PropertyA, NewMerchant, Ipn, RefB)]), // duplicate, never merged
            new([Entry(Guid.Empty, NewMerchant, Issue, RefA)]),
            new([Entry(Guid.NewGuid(), NewMerchant, Issue, RefA)]),
            new([Entry(PropertyA, "bad", Issue, RefA)]),
            new([Entry(PropertyA, NewMerchant, VnpayMerchantUse.None, RefA)]),
            new([Entry(PropertyA, NewMerchant, (VnpayMerchantUse)8, RefA)]),
            new([Entry(PropertyA, NewMerchant, Issue, " ")]),
            new([new MerchantConfigurationManifestEntry(PropertyA, "VNPAY", NewMerchant, Issue, RefA)]),
        };

        foreach (var manifest in badEntries)
        {
            var resolver = new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA, [RefB] = SecretB });
            var result = Build(manifest, [Need(PropertyA, NewMerchant, Issue)], resolver);
            Assert.Equal(MerchantManifestFailure.InvalidManifest, result.Failure);
            Assert.False(result.Succeeded);
            Assert.Null(result.Selectors);
            Assert.Empty(resolver.Asked);
            AssertSanitized(result.Diagnostic, SecretA, RefA, SecretB, RefB);
        }

        var unknownProperty = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var outsideResolver = new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA });
        var outside = new MerchantConfigurationMaterializer().Materialize(
            new MerchantConfigurationManifest([Entry(unknownProperty, NewMerchant, Issue, RefA)]),
            [PropertyA, PropertyB], [Need(unknownProperty, NewMerchant, Issue)], outsideResolver);
        Assert.Equal(MerchantManifestFailure.InvalidManifest, outside.Failure);
        Assert.False(outside.Succeeded);
        Assert.Null(outside.Selectors);
        Assert.Empty(outsideResolver.Asked);
        AssertSanitized(outside.Diagnostic, SecretA, RefA);
    }

    [Fact]
    public void Missing_mismatched_purpose_unknown_property_and_invalid_requirement_refuse_without_resolving()
    {
        var resolver = new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA });
        var manifest = new MerchantConfigurationManifest([Entry(PropertyA, NewMerchant, Ipn, RefA)]);
        foreach (var need in new[]
        {
            Need(PropertyA, NewMerchant, Issue),
            Need(PropertyB, NewMerchant, Ipn),
            new MerchantConfigurationRequirement(PropertyA, Provider, NewMerchant, Issue | Ipn),
        })
        {
            var result = Build(manifest, [need], resolver);
            Assert.False(result.Succeeded);
            Assert.Null(result.Selectors);
        }

        var bad = new MerchantConfigurationMaterializer().Materialize(manifest, [PropertyA, PropertyB], [Need(Guid.Empty, NewMerchant, Ipn)], resolver);
        Assert.False(bad.Succeeded);
        Assert.Empty(resolver.Asked);
        AssertSanitized(bad.Diagnostic, SecretA, RefA);

        foreach (var propertyIds in new[] { new[] { PropertyA, PropertyA }, new[] { PropertyA, Guid.Empty } })
        {
            var authorityResolver = new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA });
            var invalidAuthority = new MerchantConfigurationMaterializer().Materialize(
                manifest, propertyIds, [Need(PropertyA, NewMerchant, Ipn)], authorityResolver);
            Assert.Equal(MerchantManifestFailure.InvalidInput, invalidAuthority.Failure);
            Assert.False(invalidAuthority.Succeeded);
            Assert.Null(invalidAuthority.Selectors);
            Assert.Empty(authorityResolver.Asked);
            AssertSanitized(invalidAuthority.Diagnostic, SecretA, RefA);
        }
    }

    [Fact]
    public void Provider_and_merchant_case_mismatches_are_ordinal_and_never_resolve_or_fall_back()
    {
        var manifest = new MerchantConfigurationManifest([Entry(PropertyA, NewMerchant, Issue, RefA)]);
        var needs = new[]
        {
            new MerchantConfigurationRequirement(PropertyA, "VNPAY", NewMerchant, Issue),
            Need(PropertyA, "testmrc1", Issue),
            new MerchantConfigurationRequirement(PropertyA, "vnpay ", NewMerchant, Issue),
        };
        foreach (var need in needs)
        {
            var resolver = new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA });
            var result = Build(manifest, [need], resolver);
            Assert.False(result.Succeeded);
            Assert.Null(result.Selectors);
            Assert.Empty(resolver.Asked);
            AssertSanitized(result.Diagnostic, SecretA, RefA);
        }

        var resolved = Build(manifest, [Need(PropertyA, NewMerchant, Issue)], new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA }));
        Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, resolved.TrySelect(PropertyA, "VNPAY", NewMerchant, Issue, out var providerFallback));
        Assert.Null(providerFallback);
        Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, resolved.TrySelect(PropertyA, Provider, "testmrc1", Issue, out var codeFallback));
        Assert.Null(codeFallback);
    }

    [Fact]
    public void Missing_resolver_or_required_declaration_is_refused_without_partial_output_or_sensitive_diagnostics()
    {
        var manifest = new MerchantConfigurationManifest([Entry(PropertyA, NewMerchant, Issue, RefA)]);
        var materializer = new MerchantConfigurationMaterializer();
        var noResolver = materializer.Materialize(manifest, [PropertyA, PropertyB], [Need(PropertyA, NewMerchant, Issue)], null);
        var emptyResolver = new FakeResolver(new Dictionary<string, string>());
        var noDeclaration = Build(new MerchantConfigurationManifest([]), [Need(PropertyA, NewMerchant, Issue)], emptyResolver);

        Assert.Equal(MerchantManifestFailure.InvalidInput, noResolver.Failure);
        Assert.Null(noResolver.Selectors);
        AssertSanitized(noResolver.Diagnostic, SecretA, RefA);
        Assert.Equal(MerchantManifestFailure.MissingRequiredMerchant, noDeclaration.Failure);
        Assert.Null(noDeclaration.Selectors);
        Assert.Empty(emptyResolver.Asked);
        AssertSanitized(noDeclaration.Diagnostic, SecretA, RefA);

        var orderedResolver = new FakeResolver(new Dictionary<string, string> { [RefA] = SecretA });
        var validThenMissing = Build(manifest, [Need(PropertyA, NewMerchant, Issue), Need(PropertyB, OldMerchant, Ipn)], orderedResolver);
        Assert.Equal(MerchantManifestFailure.MissingRequiredMerchant, validThenMissing.Failure);
        Assert.False(validThenMissing.Succeeded);
        Assert.Null(validThenMissing.Selectors);
        Assert.Empty(orderedResolver.Asked);
        AssertSanitized(validThenMissing.Diagnostic, SecretA, RefA);
    }

    [Fact]
    public void Missing_or_unavailable_material_and_resolver_exceptions_return_fixed_sanitized_failure_without_partial_selectors()
    {
        var manifest = new MerchantConfigurationManifest([
            Entry(PropertyA, NewMerchant, Issue, RefA),
            Entry(PropertyB, OldMerchant, Ipn, RefB),
        ]);
        var needs = new[] { Need(PropertyA, NewMerchant, Issue), Need(PropertyB, OldMerchant, Ipn) };
        foreach (var values in new Dictionary<string, string>[]
        {
            new() { [RefA] = SecretA },
            new() { [RefA] = SecretA, [RefB] = " " },
            new() { [RefA] = SecretA, [RefB] = "BAD\nKEY" },
        })
        {
            var resolver = new FakeResolver(values);
            var result = Build(manifest, needs, resolver);
            Assert.Equal(MerchantManifestFailure.MaterialUnavailable, result.Failure);
            Assert.Null(result.Selectors);
            AssertSanitized(result.Diagnostic, SecretA, SecretB, RefA, RefB);
        }

        var throwing = Build(manifest, needs, new FakeResolver(new Dictionary<string, string>()) { Throw = true });
        Assert.Equal(MerchantManifestFailure.MaterialUnavailable, throwing.Failure);
        Assert.Null(throwing.Selectors);
        AssertSanitized(throwing.Diagnostic, SecretA, RefA, RefB);
    }

    private static VnpayMerchantConfig AssertSelected(MerchantManifestResult result, Guid property, string code, VnpayMerchantUse purpose)
    {
        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, result.TrySelect(property, Provider, code, purpose, out var selected));
        return Assert.IsType<VnpayMerchantConfig>(selected);
    }

    private static void AssertSanitized(string diagnostic, params string[] plantedValues)
    {
        foreach (var planted in plantedValues)
        {
            Assert.DoesNotContain(planted, diagnostic, StringComparison.Ordinal);
        }
    }
}
