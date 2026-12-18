using TheBha.Application.Payments;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR15C2: the one place a checkout link is judged. The origin is the adapter's own; a link is accepted only on that exact origin, over HTTPS, without user information or a fragment, and only when it is the link built for the same reference.</summary>
public sealed class PaymentCheckoutLinksTests
{
    private sealed class Adapter(string origin, Func<string, string>? build = null, bool stores = false) : IPaymentCheckoutGateway
    {
        public string Provider => "unit";

        public bool StoresCheckoutUrl => stores;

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

    private const string Good = "https://pay.fake.test/pay?txn=a1&amount=15000000&created=20250102030405&hash=ab";

    [Fact]
    public void A_stored_link_is_accepted_and_kept_as_given_not_rebuilt_normalised_or_compared_with_a_built_one()
    {
        var adapter = new Adapter("https://pay.fake.test", _ => throw new InvalidOperationException("never rebuilt"), stores: true);
        const string Odd = "https://PAY.fake.test:443/pay?b=%2f&a=%7E&txn=a%20b";

        Assert.True(PaymentCheckoutLinks.TryAcceptStored(adapter, new PaymentSessionCreated("sess_1", Odd, "20250102030405"), out var reference, out var link));
        Assert.Equal(("sess_1", Odd, "20250102030405"), (reference, link.Url, link.TransactionDate));
        Assert.True(PaymentCheckoutLinks.TryPublishStored(adapter, link, out var shown));
        Assert.Equal(Odd, shown);
    }

    [Theory]
    [InlineData("https://evil.example/pay?x=1")]
    [InlineData("https://pay.fake.test:8443/pay?x=1")]
    [InlineData("http://pay.fake.test/pay?x=1")]
    [InlineData("https://user@pay.fake.test/pay?x=1")]
    [InlineData("https://pay.fake.test/pay?x=1#f")]
    [InlineData("https://pay.fake.test/pay?x=1 ")]
    [InlineData("https://pay.fake.test\\pay?x=1")]
    [InlineData("https://pay.fake.test/pay?x=é")]
    [InlineData("/pay?x=1")]
    [InlineData("pay.fake.test/pay")]
    [InlineData("")]
    public void A_stored_link_off_the_origin_or_of_the_wrong_shape_is_refused(string url)
    {
        var adapter = new Adapter("https://pay.fake.test", stores: true);

        Assert.False(PaymentCheckoutLinks.TryAcceptStored(adapter, new PaymentSessionCreated("sess_1", url, "20250102030405"), out _, out _));
        Assert.False(PaymentCheckoutLinks.TryPublishStored(adapter, new StoredCheckoutLink(url, "20250102030405"), out _));
    }

    [Fact]
    public void A_stored_link_is_limited_to_2048_characters()
    {
        var adapter = new Adapter("https://pay.fake.test", stores: true);
        var atLimit = "https://pay.fake.test/p?" + new string('a', 2048 - "https://pay.fake.test/p?".Length);

        Assert.True(PaymentCheckoutLinks.TryPublishStored(adapter, new StoredCheckoutLink(atLimit, "20250102030405"), out _));
        Assert.False(PaymentCheckoutLinks.TryPublishStored(adapter, new StoredCheckoutLink(atLimit + "a", "20250102030405"), out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2025010203040")]
    [InlineData("202501020304055")]
    [InlineData("2025010203040a")]
    [InlineData("20250002030405")]
    [InlineData("20251302030405")]
    [InlineData("20250132030405")]
    [InlineData("20250230030405")]
    [InlineData("20250102240000")]
    [InlineData("20250102036005")]
    [InlineData("20250102030460")]
    [InlineData("٢٠٢٥٠١٠٢٠٣٠٤٠٥")]
    [InlineData(" 2025010203040")]
    public void A_stored_date_that_is_not_fourteen_ascii_digits_spelling_a_real_moment_is_refused(string? date)
    {
        var adapter = new Adapter("https://pay.fake.test", stores: true);

        Assert.False(PaymentCheckoutLinks.IsValidTransactionDate(date));
        Assert.False(PaymentCheckoutLinks.TryAcceptStored(adapter, new PaymentSessionCreated("sess_1", Good, date), out _, out _));
    }

    [Fact]
    public void A_stored_date_of_a_leap_day_and_of_the_last_second_is_accepted()
    {
        Assert.True(PaymentCheckoutLinks.IsValidTransactionDate("20240229235959"));
        Assert.False(PaymentCheckoutLinks.IsValidTransactionDate("20250229235959"));
    }

    [Fact]
    public void The_two_modes_never_cross_a_rebuilt_link_gateway_refuses_stored_data_and_a_stored_link_gateway_refuses_a_bare_link()
    {
        var rebuilt = new Adapter("https://pay.fake.test");
        var stored = new Adapter("https://pay.fake.test", stores: true);

        Assert.False(PaymentCheckoutLinks.TryAcceptStored(rebuilt, new PaymentSessionCreated("sess_1", Good, "20250102030405"), out _, out _));
        Assert.False(PaymentCheckoutLinks.TryPublishStored(rebuilt, new StoredCheckoutLink(Good, "20250102030405"), out _));
        Assert.False(PaymentCheckoutLinks.TryAcceptStored(stored, new PaymentSessionCreated("sess_1", Good), out _, out _)); // no date: not a session
        Assert.False(PaymentCheckoutLinks.TryPublishStored(stored, null, out _));
        Assert.False(PaymentCheckoutLinks.TryAcceptStored(stored, new PaymentSessionCreated(" sess_1", Good, "20250102030405"), out _, out _));
        Assert.False(PaymentCheckoutLinks.TryAcceptStored(stored, null, out _, out _));
        Assert.True(PaymentCheckoutLinks.TryAccept(rebuilt, new PaymentSessionCreated("sess_1", rebuilt.BuildCheckoutUrl("sess_1")), out _)); // the earlier contract, as before
    }

    [Fact]
    public void A_stored_link_pair_prints_nothing_of_itself()
    {
        Assert.DoesNotContain("pay.fake.test", new StoredCheckoutLink(Good, "20250102030405").ToString());
        Assert.DoesNotContain("20250102030405", new StoredCheckoutLink(Good, "20250102030405").ToString());
    }
}
