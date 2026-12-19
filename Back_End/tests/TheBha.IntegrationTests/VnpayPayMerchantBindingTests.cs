using System.Net;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8B, offline: the PAY adapter signs for the merchant an attempt is bound to, through the A8A selector and with <see cref="VnpayMerchantUse.IssuePay"/> only, and the wrapper that tells Tx A which merchant may issue. No database, no network; every code, key, host and address is
/// made up or a documentation value. Nothing here registers anything.
/// </summary>
public sealed class VnpayPayMerchantBindingTests
{
    private const string KeyA = "TEST_ONLY_FAKE_SECRET_A8B1";
    private const string KeyB = "TEST_ONLY_FAKE_SECRET_A8B2";
    private const string KeyV = "TEST_ONLY_FAKE_SECRET_A8B3";
    private const string Reference = "bha_0123456789abcdef0123456789abcdef";
    private static readonly VnpayPayEndpointOptions Endpoint = new("https://pay.example.test/paymentv2/vpcpay.html", "https://shop.example.test/vnpay/return", "other", "vn");
    private static readonly DateTimeOffset Now = new(2026, 7, 22, 18, 40, 0, TimeSpan.Zero);

    private static VnpayMerchantConfigSelector Merchants() => new(
    [
        new VnpayMerchantConfig("TESTMRC1", KeyA, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr),
        new VnpayMerchantConfig("TESTMRC2", KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr),
        new VnpayMerchantConfig("TESTMRC3", KeyV, VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr)
    ]);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static CreatePaymentSession Session(string? merchant) => new(Guid.NewGuid(), Reference, 1_500_000, Now.AddMinutes(10), IPAddress.Parse("203.0.113.9"), merchant);

    private static string Signature(string url) => url[(url.IndexOf("&vnp_SecureHash=", StringComparison.Ordinal) + "&vnp_SecureHash=".Length)..];

    private static string Expected(string url, string key)
    {
        var signed = url[(url.IndexOf('?') + 1)..url.IndexOf("&vnp_SecureHash=", StringComparison.Ordinal)];
        return Convert.ToHexString(System.Security.Cryptography.HMACSHA512.HashData(System.Text.Encoding.UTF8.GetBytes(key), System.Text.Encoding.UTF8.GetBytes(signed))).ToLowerInvariant();
    }

    private sealed class PropertyMerchants(Func<string, Guid, string?> answer) : IPaymentExpectedMerchants
    {
        public List<(string Provider, Guid PropertyId)> Asked { get; } = [];

        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken)
        {
            Asked.Add((provider, propertyId));
            return Task.FromResult(answer(provider, propertyId));
        }
    }

    [Fact]
    public void Each_bound_merchant_is_signed_with_its_own_key_and_the_answer_names_the_merchant_used()
    {
        var adapter = new VnpayPayOutboundAdapter(Endpoint, Merchants(), new FixedClock(Now));

        var first = adapter.CreateSession(Session("TESTMRC1"));
        var second = adapter.CreateSession(Session("TESTMRC2"));

        Assert.Equal(("TESTMRC1", "TESTMRC2"), (first.ProviderMerchant, second.ProviderMerchant));
        Assert.Contains("vnp_TmnCode=TESTMRC1&", first.CheckoutUrl, StringComparison.Ordinal);
        Assert.Contains("vnp_TmnCode=TESTMRC2&", second.CheckoutUrl, StringComparison.Ordinal);
        Assert.Equal(Expected(first.CheckoutUrl, KeyA), Signature(first.CheckoutUrl));
        Assert.Equal(Expected(second.CheckoutUrl, KeyB), Signature(second.CheckoutUrl));
        Assert.NotEqual(Expected(first.CheckoutUrl, KeyB), Signature(first.CheckoutUrl));
    }

    [Fact]
    public void A_request_without_a_merchant_or_with_an_unknown_wrong_case_or_verify_only_one_gets_no_url_and_no_default_is_taken()
    {
        var adapter = new VnpayPayOutboundAdapter(Endpoint, Merchants(), new FixedClock(Now));

        foreach (var merchant in new string?[] { null, "TESTMRC9", "testmrc1", "TESTMRC1 ", "TESTMRC3" })
        {
            var refused = Assert.Throws<PaymentGatewayUnavailableException>(() => adapter.CreateSession(Session(merchant)));
            Assert.DoesNotContain("TESTMRC", refused.Message, StringComparison.Ordinal); // no value in the message
        }
    }

    [Fact]
    public void The_one_merchant_adapter_keeps_its_old_behavior_without_a_merchant_and_never_signs_for_another_one()
    {
        var adapter = new VnpayPayOutboundAdapter(new VnpayPayOptions(Endpoint.PayUrl, Endpoint.ReturnUrl, "TESTTMN1", Endpoint.OrderType, Endpoint.Locale, KeyA), new FixedClock(Now));

        var legacy = adapter.CreateSession(Session(null));
        var named = adapter.CreateSession(Session("TESTTMN1"));

        Assert.Equal(("TESTTMN1", "TESTTMN1"), (legacy.ProviderMerchant, named.ProviderMerchant));
        Assert.Equal(Expected(named.CheckoutUrl, KeyA), Signature(named.CheckoutUrl));
        Assert.Throws<PaymentGatewayUnavailableException>(() => adapter.CreateSession(Session("TESTMRC1")));
    }

    [Fact]
    public async Task The_issuing_source_gives_the_property_merchant_only_while_it_may_issue_and_asks_the_property_source_with_the_provider_and_property()
    {
        var property = Guid.NewGuid();
        var answers = new Dictionary<Guid, string?> { [property] = "TESTMRC1" };
        var source = new PropertyMerchants((_, id) => answers.GetValueOrDefault(id));
        var issuing = new VnpayIssuingMerchants(source, Merchants());

        Assert.Equal("TESTMRC1", await issuing.FindAsync("vnpay", property, CancellationToken.None));
        Assert.Equal(("vnpay", property), Assert.Single(source.Asked));

        foreach (var other in new string?[] { "TESTMRC3", "TESTMRC9", "testmrc1", null, "  " })
        {
            answers[property] = other;
            Assert.Null(await issuing.FindAsync("vnpay", property, CancellationToken.None));
        }

        Assert.Null(await issuing.FindAsync("vnpay", Guid.NewGuid(), CancellationToken.None)); // a property the source knows nothing about
    }
}
