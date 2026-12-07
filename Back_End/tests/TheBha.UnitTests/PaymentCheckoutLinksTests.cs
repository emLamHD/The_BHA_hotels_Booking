using TheBha.Application.Payments;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR15C2: the one place a checkout link is judged. The origin is the adapter's own; a link is accepted only on that exact origin, over HTTPS, without user information or a fragment, and only when it is the link built for the same reference.</summary>
public sealed class PaymentCheckoutLinksTests
{
    private sealed class Adapter(string origin, Func<string, string>? build = null) : IPaymentCheckoutGateway
    {
        public string Provider => "unit";

        public string CheckoutOrigin => origin;

        public string BuildCheckoutUrl(string providerSessionRef) => build?.Invoke(providerSessionRef) ?? $"{origin.TrimEnd('/')}/checkout/{Uri.EscapeDataString(providerSessionRef)}";

        public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope) => throw new NotSupportedException();

        public Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("https://pay.fake.test")]
    [InlineData("https://pay.fake.test/")]
    [InlineData("https://pay.fake.test:8443")]
    [InlineData("https://PAY.fake.test")]
    public void A_plain_https_origin_builds_the_link_of_a_reference(string origin)
    {
        Assert.True(PaymentCheckoutLinks.TryBuild(new Adapter(origin), "sess_1", out var url));
        Assert.StartsWith(new Uri(origin).GetLeftPart(UriPartial.Authority).ToLowerInvariant() + "/checkout/sess_1", url);
    }

    [Theory]
    [InlineData("http://pay.fake.test")]
    [InlineData("https://user:pass@pay.fake.test")]
    [InlineData("https://pay.fake.test/path")]
    [InlineData("https://pay.fake.test/?x=1")]
    [InlineData("https://pay.fake.test/#x")]
    [InlineData("https://pay.fake.test\\")]
    [InlineData("pay.fake.test")]
    [InlineData("/checkout")]
    [InlineData(" https://pay.fake.test")]
    [InlineData("")]
    public void An_origin_that_is_not_plain_https_authority_builds_no_link(string origin)
    {
        Assert.False(PaymentCheckoutLinks.TryParseOrigin(origin, out _));
        Assert.False(PaymentCheckoutLinks.TryBuild(new Adapter(origin, _ => "https://pay.fake.test/checkout/x"), "sess_1", out _));
    }

    [Theory]
    [InlineData("https://other.test/checkout/sess_1")]
    [InlineData("https://pay.fake.test:444/checkout/sess_1")]
    [InlineData("http://pay.fake.test/checkout/sess_1")]
    [InlineData("https://user@pay.fake.test/checkout/sess_1")]
    [InlineData("https://pay.fake.test/checkout/sess_1#x")]
    [InlineData("https://pay.fake.test\\checkout\\sess_1")]
    [InlineData("/checkout/sess_1")]
    [InlineData("checkout/sess_1")]
    [InlineData("https://pay.fake.test/checkout/sess 1")]
    public void A_link_off_the_origin_or_with_an_ambiguous_form_is_never_built_or_accepted(string link)
    {
        var adapter = new Adapter("https://pay.fake.test", _ => link);

        Assert.False(PaymentCheckoutLinks.TryBuild(adapter, "sess_1", out _));
        Assert.False(PaymentCheckoutLinks.TryAccept(adapter, new PaymentSessionCreated("sess_1", link), out _));
    }

    [Theory]
    [InlineData("sess_1", true)]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData(" sess_1", false)]
    [InlineData("sess_1 ", false)]
    [InlineData("sess\n1", false)]
    public void A_session_reference_is_storable_only_unpadded_and_without_control_characters(string reference, bool valid) =>
        Assert.Equal(valid, PaymentCheckoutLinks.IsValidSessionRef(reference));

    [Fact]
    public void A_reference_is_limited_to_the_column()
    {
        Assert.True(PaymentCheckoutLinks.IsValidSessionRef(new string('s', 256)));
        Assert.False(PaymentCheckoutLinks.IsValidSessionRef(new string('s', 257)));
        Assert.False(PaymentCheckoutLinks.IsValidSessionRef(null));
    }

    [Fact]
    public void An_answer_is_accepted_only_when_its_link_is_the_link_built_for_its_reference()
    {
        var adapter = new Adapter("https://pay.fake.test");

        Assert.True(PaymentCheckoutLinks.TryAccept(adapter, new PaymentSessionCreated("sess_1", adapter.BuildCheckoutUrl("sess_1")), out var reference));
        Assert.Equal("sess_1", reference);
        Assert.False(PaymentCheckoutLinks.TryAccept(adapter, new PaymentSessionCreated("sess_1", adapter.BuildCheckoutUrl("sess_2")), out _));
        Assert.False(PaymentCheckoutLinks.TryAccept(adapter, new PaymentSessionCreated(" sess_1", adapter.BuildCheckoutUrl(" sess_1")), out _));
        Assert.False(PaymentCheckoutLinks.TryAccept(adapter, null, out _));
    }
}
