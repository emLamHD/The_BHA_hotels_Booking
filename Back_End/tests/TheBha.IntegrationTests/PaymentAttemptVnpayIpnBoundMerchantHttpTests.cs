using System.Net;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8D: an IPN callback is matched to the merchant the real checkout route bound to the attempt (A8B), through the real reader on PostgreSQL. Attempts are made by the checkout and read back from a new scope: this file holds no UPDATE and no SQL that sets a reference or a merchant.
/// The "merchant source" of the host stands for the server's configuration and is moved after the first attempt; the selector given to the authenticator is the IPN side of the same configuration. Callbacks are signed by <see cref="VnpayIpnBoundSupport"/>, which takes nothing from the code under test,
/// and the reader is wrapped in a counter so "no attempt was read" is a number. Nothing registers the authenticator in any host. Every code, key, host and address is made up.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string IpnProvider = "vnpay";

    private async Task<(VnpayIpnBoundResult Result, int Reads)> IpnAsync(VnpayMerchantConfigSelector selector, string rawQuery)
    {
        await using var context = NewContext(); // a new scope for every callback
        var reader = new VnpayIpnBoundSupport.CountingOver(new PaymentAttemptQuerySessionReader(context));
        var result = await new VnpayIpnBoundMerchantAuthenticator(selector, reader).AuthenticateAsync(IpnProvider, rawQuery, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
        return (result, reader.Asked.Count);
    }

    /// <summary>A callback for the attempt of <paramref name="chain"/>: its reference as the PAY URL carried it and its amount as the PAY URL carried it, unless told otherwise.</summary>
    private static string IpnRaw(BoundChain chain, string key, string? tmnCode = null, string? amountTimes100 = null, string responseCode = "00") =>
        VnpayIpnBoundSupport.Raw(key, tmnCode ?? chain.TmnCode, chain.TxnRef, amountTimes100 ?? chain.PayAmount, responseCode);

    [Fact]
    public async Task Each_attempt_is_matched_by_a_callback_signed_with_its_own_merchants_key_from_a_new_scope_after_the_property_moved_and_the_first_merchant_lost_the_right_to_issue()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        var first = await BoundChainAsync(bound, FixedUtc.AddMinutes(10).AddSeconds(7), offset: 3);
        property.Current = MerchantB; // the property moves to B; the next attempt is B's
        var second = await BoundChainAsync(bound, FixedUtc.AddMinutes(11).AddSeconds(9), offset: 6);
        Assert.Equal((MerchantA, MerchantB), (first.TmnCode, second.TmnCode));
        Assert.NotEqual(first.TxnRef, second.TxnRef);
        var before = await BoundFootprintAsync();
        var selector = BoundMerchants(aIssues: false); // A may no longer issue PAY links, and still authenticates its own callbacks
        Assert.NotEqual(VnpayMerchantSelectionOutcome.Selected, selector.TrySelect(MerchantA, VnpayMerchantUse.IssuePay, out _));

        foreach (var (chain, key) in new[] { (first, KeyA), (second, KeyB) })
        {
            var (result, reads) = await IpnAsync(selector, IpnRaw(chain, key));

            Assert.Equal((VnpayIpnBoundOutcome.BoundMerchantMatched, 1), (result.Outcome, reads));
            Assert.Equal((chain.Reference, chain.TmnCode, long.Parse(chain.PayAmount) / 100), (result.Callback!.ProviderReference, result.Callback.TmnCode, result.Callback.AmountVnd));
        }

        await AssertBoundUnchangedAsync(before);
    }

    [Fact]
    public async Task A_callback_for_the_reference_of_A_naming_B_is_authentic_but_a_mismatch_when_signed_with_B_and_refused_before_the_reader_when_signed_with_A()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(10).AddSeconds(7), offset: 3);
        var before = await BoundFootprintAsync();
        var onlyB = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr)]);
        var aWithoutIpn = new VnpayMerchantConfigSelector(
        [
            new VnpayMerchantConfig(MerchantA, KeyA, VnpayMerchantUse.IssuePay | VnpayMerchantUse.SignQueryDr),
            new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr),
        ]);
        var cases = new (string Name, string Raw, VnpayMerchantConfigSelector Selector, VnpayIpnBoundOutcome Expected, VnpayIpnRejection? Why, int Reads)[]
        {
            ("A's reference naming B, signed with B", IpnRaw(chain, KeyB, tmnCode: MerchantB), BoundMerchants(), VnpayIpnBoundOutcome.MerchantMismatch, null, 1),
            ("A's reference naming B, signed with A", IpnRaw(chain, KeyA, tmnCode: MerchantB), BoundMerchants(), VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.SignatureMismatch, 0),
            ("A's reference naming A, signed with B", IpnRaw(chain, KeyB), BoundMerchants(), VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.SignatureMismatch, 0),
            ("A has no IssuePay, still authenticates", IpnRaw(chain, KeyA), BoundMerchants(aIssues: false), VnpayIpnBoundOutcome.BoundMerchantMatched, null, 1),
            ("A is not configured, B is not tried for it", IpnRaw(chain, KeyA), onlyB, VnpayIpnBoundOutcome.NoMerchantConfiguration, null, 0),
            ("A has no IPN use", IpnRaw(chain, KeyA), aWithoutIpn, VnpayIpnBoundOutcome.MerchantNotPermitted, null, 0),
        };

        foreach (var (name, raw, selector, expected, why, expectedReads) in cases)
        {
            var (result, reads) = await IpnAsync(selector, raw);

            Assert.True((expected, why, expectedReads) == (result.Outcome, result.Rejection, reads), name);
            Assert.Equal(expected == VnpayIpnBoundOutcome.BoundMerchantMatched, result.Callback is not null); // only the last ending carries the callback
        }

        await AssertBoundUnchangedAsync(before);
    }

    [Fact]
    public async Task A_bad_query_a_repeated_or_case_varied_merchant_field_an_unknown_reference_and_a_legacy_attempt_are_typed_refusals_and_a_match_decides_nothing_about_the_amount()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using (var legacy = VnpayHost()) // one merchant and no merchant source: the attempt it makes carries no merchant (a legal way to a NULL, not an edit of A)
        {
            legacy.Gateway.IssueAt = _ => FixedUtc.AddMinutes(10);
            using var client = legacy.Host.CreateClient();
            var (made, _) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 3));
            Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        }

        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var stored = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var legacyRef = await ScalarAsync<string>("""SELECT "ProviderReference" AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL""");
        Assert.Equal(2, await CountAsync("PaymentAttempts"));
        var legacyTxn = "bha" + legacyRef["bha_".Length..];
        var payable = await ScalarAsync<long>($"""SELECT "PayableAmount" AS "Value" FROM "PaymentAttempts" WHERE "ProviderReference" = '{stored.Reference}' """);
        var before = await BoundFootprintAsync();
        var fields = VnpayIpnBoundSupport.Fields(MerchantA, stored.TxnRef, stored.PayAmount);
        var selector = BoundMerchants();
        var cases = new (string Name, string Raw, VnpayIpnBoundOutcome Expected, int Reads)[]
        {
            ("malformed escape", "?vnp_TmnCode=TESTMRC1&vnp_Amount=%zz", VnpayIpnBoundOutcome.QueryRefused, 0),
            ("no merchant field", VnpayIpnBoundSupport.Raw(fields.Where(f => f.Key != "vnp_TmnCode"), KeyA), VnpayIpnBoundOutcome.MerchantFieldMissing, 0),
            ("merchant field twice", VnpayIpnBoundSupport.Raw([.. fields, new("vnp_TmnCode", MerchantA)], KeyA), VnpayIpnBoundOutcome.MerchantFieldDuplicate, 0),
            ("merchant field with a lower-case twin", VnpayIpnBoundSupport.Raw([.. fields, new("vnp_tmncode", MerchantB)], KeyA), VnpayIpnBoundOutcome.MerchantFieldAmbiguous, 0),
            ("no attempt with this reference", VnpayIpnBoundSupport.Raw(KeyA, MerchantA, "bhaffffffffffffffffffffffffffffffff", stored.PayAmount), VnpayIpnBoundOutcome.NoAttempt, 1),
            ("legacy attempt, authentic for A", VnpayIpnBoundSupport.Raw(KeyA, MerchantA, legacyTxn, stored.PayAmount), VnpayIpnBoundOutcome.MerchantNotBound, 1), // A and B are configured; neither is taken for the legacy attempt
            ("legacy attempt, authentic for B", VnpayIpnBoundSupport.Raw(KeyB, MerchantB, legacyTxn, stored.PayAmount), VnpayIpnBoundOutcome.MerchantNotBound, 1),
        };

        foreach (var (name, raw, expected, expectedReads) in cases)
        {
            var (result, reads) = await IpnAsync(selector, raw);

            Assert.True((expected, expectedReads, null) == (result.Outcome, reads, result.Callback), name);
        }

        var (matched, matchedReads) = await IpnAsync(selector, IpnRaw(stored, KeyA, amountTimes100: "20000", responseCode: "24")); // 200 VND and a failure code, for an attempt that asks for more
        Assert.Equal((VnpayIpnBoundOutcome.BoundMerchantMatched, 1, 200L, "24"), (matched.Outcome, matchedReads, matched.Callback!.AmountVnd, matched.Callback.ResponseCode));
        Assert.NotEqual(payable, matched.Callback.AmountVnd); // the merchant matched; the amount was not compared, and nothing was concluded or written
        await AssertBoundUnchangedAsync(before);
    }

    [Fact]
    public void No_host_resolves_the_IPN_authenticator_or_maps_an_IPN_route_not_the_default_one_and_not_the_one_that_binds_merchants_at_checkout()
    {
        using var plain = PayHost();
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));

        foreach (var host in new[] { plain, bound.Host })
        {
            Assert.Null(host.Services.GetService<VnpayIpnBoundMerchantAuthenticator>());
            Assert.Null(host.Services.GetService<VnpayMerchantConfigSelector>());
            Assert.Null(host.Services.GetService<IPaymentAttemptQuerySessionReader>());
            var routes = host.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Select(endpoint => endpoint.RoutePattern.RawText ?? string.Empty).ToList();
            Assert.NotEmpty(routes); // the check looks at something
            Assert.DoesNotContain(routes, route => route.Contains("ipn", StringComparison.OrdinalIgnoreCase));
        }
    }
}
