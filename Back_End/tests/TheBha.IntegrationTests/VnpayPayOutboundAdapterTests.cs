using System.Net;
using System.Security.Cryptography;
using System.Text;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A5, A1: the offline contract of <see cref="VnpayPayOutboundAdapter"/>. No database, no network, no real credential: the endpoint is a reserved <c>.test</c> host, the addresses are RFC 5737 / RFC 3849 documentation addresses and the key is made up.
/// The signature is checked by signing the query again here with the platform's HMAC, so it does not depend on the builder under test; the builder keeps its own vectors in <c>VnpayPayUrlBuilderTests</c>.
/// </summary>
public sealed class VnpayPayOutboundAdapterTests
{
    private const string Secret = "TEST_ONLY_FAKE_SECRET_0002";
    private const string Reference = "bha_0123456789abcdef0123456789abcdef";
    private const string TxnRef = "bha0123456789abcdef0123456789abcdef";
    private static readonly VnpayPayOptions Options = new("https://pay.example.test/paymentv2/vpcpay.html", "https://shop.example.test/vnpay/return", "TESTTMN1", "other", "vn", Secret);
    private static readonly DateTimeOffset Created = new(2026, 7, 22, 18, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Issued = new(2026, 7, 22, 18, 40, 7, 900, TimeSpan.Zero); // 01:40:07 on the 23rd in GMT+7; the fraction must be cut, not rounded

    private sealed class CountingClock(DateTimeOffset now) : TimeProvider
    {
        public int Reads { get; private set; }

        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return Now;
        }
    }

    private static CreatePaymentSession Session(IPAddress? address, long amount = 1_500_000, string reference = Reference, DateTimeOffset? expires = null) =>
        new(Guid.NewGuid(), reference, amount, expires ?? Created.AddMinutes(15), address);

    private static Dictionary<string, string> Query(string url)
    {
        var query = url[(url.IndexOf('?') + 1)..];
        return query.Split('&').Select(pair => pair.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
    }

    private static string SignatureOf(string url, string secret)
    {
        var split = url.IndexOf("&vnp_SecureHash=", StringComparison.Ordinal);
        var signed = url[(url.IndexOf('?') + 1)..split];
        return Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(signed))).ToLowerInvariant();
    }

    [Fact]
    public void CreateSession_maps_the_reference_the_payable_amount_the_clock_the_expiry_and_the_address_and_signs_without_a_bank_code()
    {
        var clock = new CountingClock(Issued);
        var adapter = new VnpayPayOutboundAdapter(Options, clock);
        var reads = clock.Reads;

        var answer = adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44")));

        Assert.Equal(1, clock.Reads - reads); // one reading, just before signing
        Assert.StartsWith("https://pay.example.test/paymentv2/vpcpay.html?", answer.CheckoutUrl, StringComparison.Ordinal);
        var query = Query(answer.CheckoutUrl);
        Assert.Equal(TxnRef, answer.ProviderSessionRef); // the VNPAY reference is the session reference to store
        Assert.Equal(TxnRef, query["vnp_TxnRef"]);
        Assert.Equal("150000000", query["vnp_Amount"]); // whole VND x 100, once
        Assert.Equal("20260723014007", query["vnp_CreateDate"]); // the issue instant in GMT+7, fraction cut
        Assert.Equal("20260723014007", answer.TransactionDate); // the date to store is the signed one
        Assert.Equal("20260723014500", query["vnp_ExpireDate"]); // the attempt's own expiry (18:45Z), not extended
        Assert.Equal("192.0.2.44", query["vnp_IpAddr"]);
        Assert.Equal("BHA+hotel+booking+payment", query["vnp_OrderInfo"]);
        Assert.Equal(("TESTTMN1", "VND", "vn", "other", "2.1.0", "pay"), (query["vnp_TmnCode"], query["vnp_CurrCode"], query["vnp_Locale"], query["vnp_OrderType"], query["vnp_Version"], query["vnp_Command"]));
        Assert.DoesNotContain("vnp_BankCode", answer.CheckoutUrl, StringComparison.Ordinal);
        Assert.Equal(SignatureOf(answer.CheckoutUrl, Secret), query["vnp_SecureHash"]);
        Assert.Equal("https://pay.example.test/", adapter.CheckoutOrigin);
        Assert.True(adapter.StoresCheckoutUrl);
    }

    [Fact]
    public void The_issue_instant_is_the_clock_not_the_creation_time_or_the_expiry_and_a_new_call_signs_a_new_date()
    {
        var clock = new CountingClock(Issued);
        var adapter = new VnpayPayOutboundAdapter(Options, clock);

        var first = adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44")));
        clock.Now = Issued.AddSeconds(30);
        var second = adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44")));

        Assert.Equal(("20260723014007", "20260723014037"), (first.TransactionDate, second.TransactionDate));
        Assert.NotEqual(first.CheckoutUrl, second.CheckoutUrl);
        Assert.NotEqual(VnpayTimestamp.Format(Created), first.TransactionDate);
    }

    [Fact]
    public void The_issue_instant_may_cross_the_day_in_Vietnam_between_the_creation_and_the_signing()
    {
        var clock = new CountingClock(new DateTimeOffset(2026, 7, 22, 17, 0, 30, TimeSpan.Zero)); // 00:00:30 on the 23rd; the attempt was made at 23:55 on the 22nd
        var adapter = new VnpayPayOutboundAdapter(Options, clock);

        var answer = adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44"), expires: new DateTimeOffset(2026, 7, 22, 17, 10, 0, TimeSpan.Zero)));

        Assert.Equal(("20260723000030", "20260723001000"), (answer.TransactionDate, Query(answer.CheckoutUrl)["vnp_ExpireDate"]));
        Assert.Equal(answer.TransactionDate, Query(answer.CheckoutUrl)["vnp_CreateDate"]);
    }

    [Theory]
    [InlineData("::ffff:203.0.113.10", "203.0.113.10")]
    [InlineData("203.0.113.10", "203.0.113.10")]
    [InlineData("2001:db8::1", "2001%3Adb8%3A%3A1")]
    [InlineData("2001:0db8:0000:0000:0000:0000:0000:0001", "2001%3Adb8%3A%3A1")]
    public void The_address_is_the_canonical_text_of_the_IPAddress_with_an_IPv4_mapped_one_turned_into_IPv4(string given, string signed)
    {
        var answer = new VnpayPayOutboundAdapter(Options, new CountingClock(Issued)).CreateSession(Session(IPAddress.Parse(given)));

        Assert.Equal(signed, Query(answer.CheckoutUrl)["vnp_IpAddr"]);
        Assert.Equal(SignatureOf(answer.CheckoutUrl, Secret), Query(answer.CheckoutUrl)["vnp_SecureHash"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("fe80::1%3")]
    [InlineData("::1")] // shorter than the 7 characters VNPAY's builder contract allows: refused there, not defaulted here
    public void A_missing_or_unusable_address_gets_no_url_and_no_default(string? given)
    {
        var adapter = new VnpayPayOutboundAdapter(Options, new CountingClock(Issued));

        var failure = Assert.Throws<PaymentGatewayUnavailableException>(() => adapter.CreateSession(Session(given is null ? null : IPAddress.Parse(given))));

        Assert.DoesNotContain(given ?? "unused", failure.ToString(), StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
    }

    [Theory]
    [InlineData(15 * 60, "at the expiry")] // 18:45:00Z is the expiry
    [InlineData(15 * 60 + 1, "after the expiry")]
    [InlineData(15 * 60 - 1, "a second before it: the dates differ by one second, which still signs")]
    public void An_attempt_at_or_past_its_expiry_gets_no_url_and_the_last_second_before_it_still_does(int secondsAfterCreation, string note)
    {
        Assert.NotEmpty(note);
        var adapter = new VnpayPayOutboundAdapter(Options, new CountingClock(Created.AddSeconds(secondsAfterCreation)));

        if (secondsAfterCreation < 15 * 60)
        {
            Assert.Equal("20260723014459", adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44"))).TransactionDate);
        }
        else
        {
            Assert.Throws<PaymentGatewayUnavailableException>(() => adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44"))));
        }
    }

    [Fact]
    public void The_two_dates_are_compared_at_one_second_resolution_so_the_same_second_gets_no_url()
    {
        var adapter = new VnpayPayOutboundAdapter(Options, new CountingClock(Created.AddMinutes(15).AddMilliseconds(-100))); // 18:44:59.9, but the expiry is 18:45:00.5

        Assert.Equal("20260723014459", adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44"), expires: Created.AddMinutes(15).AddMilliseconds(500))).TransactionDate);

        var sameSecond = new VnpayPayOutboundAdapter(Options, new CountingClock(Created.AddMinutes(15).AddMilliseconds(100)));
        Assert.Throws<PaymentGatewayUnavailableException>(() => sameSecond.CreateSession(Session(IPAddress.Parse("192.0.2.44"), expires: Created.AddMinutes(15).AddMilliseconds(500))));
    }

    [Theory]
    [InlineData("bha-0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData("bha_0123456789ABCDEF0123456789abcdef")]
    public void A_reference_that_is_not_the_S2_shape_gets_no_url(string reference)
    {
        var adapter = new VnpayPayOutboundAdapter(Options, new CountingClock(Issued));

        Assert.Throws<PaymentGatewayUnavailableException>(() => adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44"), reference: reference)));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(10_000_000_000L)]
    public void An_amount_the_builder_will_not_sign_gets_no_url_and_the_adapter_never_scales_it_itself(long amount)
    {
        var adapter = new VnpayPayOutboundAdapter(Options, new CountingClock(Issued));

        Assert.Throws<PaymentGatewayUnavailableException>(() => adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44"), amount)));
        Assert.Equal("100", Query(adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44"), 1)).CheckoutUrl)["vnp_Amount"]);
    }

    [Fact]
    public void The_options_are_checked_when_the_adapter_is_made_and_a_failure_names_the_rule_never_the_value()
    {
        var clock = new CountingClock(Issued);
        foreach (var bad in new[]
                 {
                     Options with { PayUrl = "http://pay.example.test/paymentv2/vpcpay.html" },
                     Options with { PayUrl = "https://pay.example.test/" },
                     Options with { ReturnUrl = "https://shop.example.test/a b" },
                     Options with { TmnCode = "SHORT" },
                     Options with { Locale = "fr" },
                     Options with { OrderType = "o ther" },
                     Options with { HashSecret = "  " },
                 })
        {
            var failure = Assert.Throws<ArgumentException>(() => new VnpayPayOutboundAdapter(bad, clock));
            Assert.DoesNotContain(Secret, failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("pay.example.test", failure.Message, StringComparison.Ordinal);
        }

        Assert.Equal("https://pay.example.test:8443/", new VnpayPayOutboundAdapter(Options with { PayUrl = "https://pay.example.test:8443/paymentv2/vpcpay.html" }, clock).CheckoutOrigin);
    }

    [Fact]
    public void The_origin_the_adapter_declares_is_one_the_checkout_link_policy_accepts_for_the_url_it_signs()
    {
        var adapter = new VnpayPayOutboundAdapter(Options, new CountingClock(Issued));
        var answer = adapter.CreateSession(Session(IPAddress.Parse("192.0.2.44")));
        var gateway = new PolicyView(adapter);

        Assert.True(PaymentCheckoutLinks.TryAcceptStored(gateway, answer, out var reference, out var link));
        Assert.Equal((TxnRef, answer.CheckoutUrl, answer.TransactionDate), (reference, link.Url, link.TransactionDate));
    }

    [Fact]
    public void Options_and_requests_print_no_member_so_a_log_line_cannot_show_the_key_the_address_or_the_reference()
    {
        var session = Session(IPAddress.Parse("192.0.2.44"));

        Assert.DoesNotContain(Secret, Options.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("TESTTMN1", Options.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.44", session.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Reference, session.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Only what the link policy reads from a port; the notification and lookup halves are not part of this slice.</summary>
    private sealed class PolicyView(VnpayPayOutboundAdapter adapter) : IPaymentCheckoutGateway
    {
        public string Provider => "vnpay";

        public string CheckoutOrigin => adapter.CheckoutOrigin;

        public bool StoresCheckoutUrl => adapter.StoresCheckoutUrl;

        public string BuildCheckoutUrl(string providerSessionRef) => throw new InvalidOperationException();

        public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope) => throw new NotSupportedException();

        public Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
