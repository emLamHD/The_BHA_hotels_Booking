using System.Globalization;
using System.Text.RegularExpressions;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A1: offline contract of <see cref="VnpayPayUrlBuilder"/> against VNPAY PAY 2.1.0 (pay.html, changeTypeHash.html, read 2026-12-18). No database, no network, no real credential: the origin is a reserved
/// <c>.test</c> host, the addresses are RFC 5737 / RFC 3849 documentation addresses and the key is made up.
/// The expected canonical strings and signatures below are literals computed OUTSIDE the builder from the fixed field list: the string was written by hand in the order and encoding the PHP sample uses (ksort, urlencode), then signed with
/// <c>python3 hmac.new(key, canonical, sha512)</c>, cross-checked with <c>openssl dgst -sha512 -hmac</c> and with Node <c>crypto.createHmac</c> (V1 byte-identical in all three). Re-derive any vector by signing its canonical string with the same key.
/// </summary>
public sealed class VnpayPayUrlBuilderTests
{
    private const string Secret = "TEST_ONLY_FAKE_SECRET_0001";
    private const string PayUrl = "https://pay.example.test/paymentv2/vpcpay.html";

    /// <summary>Space, ':' and ',' in OrderInfo; ':' '/' '?' '=' '&amp;' and a literal '%' in ReturnUrl (so a second encoding would show as %2525); 2026-12-31 17:30Z is already 2027-01-01 in GMT+7.</summary>
    private static readonly VnpayPayRequest V1 = new(PayUrl, "https://shop.example.test/vnpay/return?lang=vi&ref=a%2Fb", "TESTTMN1", "192.0.2.10", "BhaSyntheticRef0001aBcD", 1_500_000,
        "Thanh toan dat coc: don bha 0001, 2 dem", "other", "vn", new DateTimeOffset(2026, 12, 31, 17, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero));

    private const string V1Canonical = "vnp_Amount=150000000&vnp_Command=pay&vnp_CreateDate=20270101003000&vnp_CurrCode=VND&vnp_ExpireDate=20270101010000&vnp_IpAddr=192.0.2.10&vnp_Locale=vn" +
        "&vnp_OrderInfo=Thanh+toan+dat+coc%3A+don+bha+0001%2C+2+dem&vnp_OrderType=other&vnp_ReturnUrl=https%3A%2F%2Fshop.example.test%2Fvnpay%2Freturn%3Flang%3Dvi%26ref%3Da%252Fb" +
        "&vnp_TmnCode=TESTTMN1&vnp_TxnRef=BhaSyntheticRef0001aBcD&vnp_Version=2.1.0";

    private const string V1Hash = "b7199e350824a145704fef6fe0d0abbf95596a89e64c2211329f413704bd76eac3ded06f0fbd413dde0dc69d87c5e818d4ecb9303008ae3e0a1273c17c3b492e";

    /// <summary>IPv6 address (colons to encode), English locale, and 2026-12-31 16:59:59Z = 23:59:59 GMT+7, the last second before the day changes.</summary>
    private static readonly VnpayPayRequest V2 = V1 with
    {
        ReturnUrl = "https://shop.example.test/vnpay/return",
        IpAddress = "2001:db8::1",
        AmountVnd = 50_000,
        OrderInfo = "Deposit for booking 0002",
        Locale = "en",
        TxnRef = "SYNTH0002xYz",
        CreatedAt = new DateTimeOffset(2026, 12, 31, 16, 59, 59, TimeSpan.Zero),
        ExpiresAt = new DateTimeOffset(2026, 12, 31, 17, 14, 59, TimeSpan.Zero),
    };

    private const string V2Canonical = "vnp_Amount=5000000&vnp_Command=pay&vnp_CreateDate=20261231235959&vnp_CurrCode=VND&vnp_ExpireDate=20270101001459&vnp_IpAddr=2001%3Adb8%3A%3A1&vnp_Locale=en" +
        "&vnp_OrderInfo=Deposit+for+booking+0002&vnp_OrderType=other&vnp_ReturnUrl=https%3A%2F%2Fshop.example.test%2Fvnpay%2Freturn&vnp_TmnCode=TESTTMN1&vnp_TxnRef=SYNTH0002xYz&vnp_Version=2.1.0";

    private const string V2Hash = "cf31737ecb605766f07cf1f9d50da38eae6123fecc12245c2929acf93b5e27d5000b803871ad01a432f89086250096930b76f464c9b87d23eb74cb6e3a1d0698";

    [Fact]
    public void Build_returns_the_independently_signed_url_for_the_space_and_encoding_vector()
    {
        Assert.Equal($"{PayUrl}?{V1Canonical}&vnp_SecureHash={V1Hash}", VnpayPayUrlBuilder.Build(V1, Secret));
    }

    [Fact]
    public void Build_returns_the_independently_signed_url_for_the_ipv6_english_vector_at_the_last_second_of_the_vietnam_day()
    {
        Assert.Equal($"{PayUrl}?{V2Canonical}&vnp_SecureHash={V2Hash}", VnpayPayUrlBuilder.Build(V2, Secret));
    }

    [Fact]
    public void Build_keeps_the_signed_string_equal_to_the_query_and_sends_no_bank_code_or_hash_type()
    {
        var url = VnpayPayUrlBuilder.Build(V1, Secret);
        var split = url.IndexOf("&vnp_SecureHash=", StringComparison.Ordinal);

        Assert.Equal($"{PayUrl}?{V1Canonical}", url[..split]);
        Assert.Matches("^[0-9a-f]{128}$", url[(split + "&vnp_SecureHash=".Length)..]);
        Assert.DoesNotContain("vnp_BankCode", url, StringComparison.Ordinal);
        Assert.DoesNotContain("vnp_SecureHashType", url, StringComparison.Ordinal);
        Assert.Contains("%252F", url, StringComparison.Ordinal); // encoded once from "%2F"
        Assert.DoesNotContain("%2525", url, StringComparison.Ordinal);
        Assert.DoesNotContain("%20", url, StringComparison.Ordinal);
        Assert.DoesNotContain("++", url, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_lists_every_required_pay_field_once_sorted_by_name()
    {
        var names = Regex.Matches(VnpayPayUrlBuilder.Build(V1, Secret), "[?&](vnp_[A-Za-z]+)=").Select(match => match.Groups[1].Value).ToList();

        Assert.Equal(["vnp_Amount", "vnp_Command", "vnp_CreateDate", "vnp_CurrCode", "vnp_ExpireDate", "vnp_IpAddr", "vnp_Locale", "vnp_OrderInfo", "vnp_OrderType", "vnp_ReturnUrl", "vnp_TmnCode", "vnp_TxnRef", "vnp_Version", "vnp_SecureHash"], names);
    }

    [Theory]
    [InlineData(1, "100")]
    [InlineData(10_000, "1000000")]
    [InlineData(9_999_999_999, "999999999900")]
    public void Build_multiplies_whole_dong_by_one_hundred(long amountVnd, string expectedField)
    {
        Assert.Contains($"vnp_Amount={expectedField}&", VnpayPayUrlBuilder.Build(V1 with { AmountVnd = amountVnd }, Secret), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(10_000_000_000)] // x100 would need 13 digits
    [InlineData(long.MaxValue / 100 + 1)] // x100 would overflow
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    public void Build_rejects_an_amount_outside_the_field_without_rounding_or_cutting(long amountVnd)
    {
        var error = Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1 with { AmountVnd = amountVnd }, Secret));
        Assert.Equal(nameof(VnpayPayRequest.AmountVnd), error.ParamName);
    }

    [Theory]
    [InlineData(2026, 12, 31, 16, 59, 59, 0, "20261231235959")]
    [InlineData(2026, 12, 31, 17, 0, 0, 0, "20270101000000")] // UTC date changes at 17:00Z
    [InlineData(2026, 2, 28, 17, 0, 0, 0, "20260301000000")]
    [InlineData(2028, 2, 28, 17, 0, 0, 0, "20280229000000")] // leap day
    [InlineData(2026, 12, 31, 20, 0, 0, 5, "20261231220000")] // 20:00+05:00 is 15:00Z, 22:00 in GMT+7
    public void Build_formats_the_create_date_in_gmt_plus_7(int year, int month, int day, int hour, int minute, int second, int offsetHours, string expected)
    {
        var instant = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.FromHours(offsetHours));
        var url = VnpayPayUrlBuilder.Build(V1 with { CreatedAt = instant, ExpiresAt = instant.AddHours(1) }, Secret);

        Assert.Contains($"vnp_CreateDate={expected}&", url, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_truncates_sub_second_time_and_requires_expiry_after_creation_at_one_second()
    {
        var created = new DateTimeOffset(2026, 12, 31, 16, 59, 59, TimeSpan.Zero).AddMilliseconds(999);
        var url = VnpayPayUrlBuilder.Build(V1 with { CreatedAt = created, ExpiresAt = created.AddSeconds(1) }, Secret);

        Assert.Contains("vnp_CreateDate=20261231235959&", url, StringComparison.Ordinal);
        Assert.Contains("vnp_ExpireDate=20270101000000&", url, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1 with { CreatedAt = created.AddMilliseconds(-899), ExpiresAt = created.AddMilliseconds(-100) }, Secret)); // both in :59.100-:59.899
        Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1 with { ExpiresAt = V1.CreatedAt }, Secret));
        Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1 with { ExpiresAt = V1.CreatedAt.AddSeconds(-1) }, Secret));
    }

    [Theory]
    [InlineData("th-TH")] // Buddhist calendar year
    [InlineData("ar-SA")] // Hijri calendar, Arabic digits in some formats
    [InlineData("fa-IR")]
    [InlineData("vi-VN")]
    [InlineData("tr-TR")]
    public void Build_gives_the_same_url_whatever_the_thread_culture_is(string cultureName)
    {
        var before = CultureInfo.CurrentCulture;
        var beforeUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(cultureName);

            Assert.Equal($"{PayUrl}?{V1Canonical}&vnp_SecureHash={V1Hash}", VnpayPayUrlBuilder.Build(V1, Secret));
            Assert.Equal($"{PayUrl}?{V2Canonical}&vnp_SecureHash={V2Hash}", VnpayPayUrlBuilder.Build(V2, Secret));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
            CultureInfo.CurrentUICulture = beforeUi;
        }
    }

    [Fact]
    public void Build_is_repeatable_and_ignores_trailing_zero_ticks_of_the_same_instant()
    {
        var first = VnpayPayUrlBuilder.Build(V1, Secret);

        Assert.Equal(first, VnpayPayUrlBuilder.Build(V1, Secret));
        Assert.Equal(first, VnpayPayUrlBuilder.Build(V1 with { CreatedAt = V1.CreatedAt.ToOffset(TimeSpan.FromHours(-8)), ExpiresAt = V1.ExpiresAt.ToOffset(TimeSpan.FromHours(14)) }, Secret));
    }

    [Fact]
    public void Build_changes_the_signature_when_the_key_or_any_signed_value_changes()
    {
        var original = VnpayPayUrlBuilder.Build(V1, Secret);

        Assert.NotEqual(original, VnpayPayUrlBuilder.Build(V1, Secret + "x"));
        Assert.NotEqual(original, VnpayPayUrlBuilder.Build(V1 with { AmountVnd = V1.AmountVnd + 1 }, Secret));
        Assert.NotEqual(original, VnpayPayUrlBuilder.Build(V1 with { OrderInfo = "Thanh toan dat coc: don bha 0001, 3 dem" }, Secret));
    }

    [Theory]
    [InlineData(nameof(VnpayPayRequest.PayUrl), "http://pay.example.test/paymentv2/vpcpay.html")] // not HTTPS
    [InlineData(nameof(VnpayPayRequest.PayUrl), "https://pay.example.test/")] // no path
    [InlineData(nameof(VnpayPayRequest.PayUrl), "https://pay.example.test")]
    [InlineData(nameof(VnpayPayRequest.PayUrl), "https://pay.example.test/paymentv2/vpcpay.html?x=1")] // query
    [InlineData(nameof(VnpayPayRequest.PayUrl), "https://user:pw@pay.example.test/paymentv2/vpcpay.html")]
    [InlineData(nameof(VnpayPayRequest.PayUrl), "https://pay.example.test/paymentv2/vpcpay.html#f")]
    [InlineData(nameof(VnpayPayRequest.PayUrl), "pay.example.test/paymentv2/vpcpay.html")]
    [InlineData(nameof(VnpayPayRequest.PayUrl), "https://pay.example.test/paymentv2/vpc pay.html")]
    [InlineData(nameof(VnpayPayRequest.ReturnUrl), "http://shop.example.test/vnpay/return")]
    [InlineData(nameof(VnpayPayRequest.ReturnUrl), "https://a")] // 9 characters
    [InlineData(nameof(VnpayPayRequest.ReturnUrl), "https://shop.example.test/return page")]
    [InlineData(nameof(VnpayPayRequest.ReturnUrl), "https://shop.example.test/return~x")] // encoders disagree on '~'
    [InlineData(nameof(VnpayPayRequest.ReturnUrl), "https://shop.example.test/return?a=(1)")]
    [InlineData(nameof(VnpayPayRequest.ReturnUrl), "https://shop.example.test/trả-về")] // non-ASCII
    [InlineData(nameof(VnpayPayRequest.ReturnUrl), "https://shop.example.test/return#frag")]
    [InlineData(nameof(VnpayPayRequest.TmnCode), "SHORT")]
    [InlineData(nameof(VnpayPayRequest.TmnCode), "TESTTMN12")]
    [InlineData(nameof(VnpayPayRequest.TmnCode), "TEST-TMN")]
    [InlineData(nameof(VnpayPayRequest.TxnRef), "")]
    [InlineData(nameof(VnpayPayRequest.TxnRef), "bha ref")]
    [InlineData(nameof(VnpayPayRequest.TxnRef), "bha&ref")]
    [InlineData(nameof(VnpayPayRequest.TxnRef), "bha_0123456789abcdef0123456789abcdef")] // the S2 shape is not a PAY ref: mapping is a later slice
    [InlineData(nameof(VnpayPayRequest.TxnRef), "abc-123")]
    [InlineData(nameof(VnpayPayRequest.TxnRef), "abc_123")]
    [InlineData(nameof(VnpayPayRequest.TxnRef), " abc123")]
    [InlineData(nameof(VnpayPayRequest.TxnRef), "abc123\n")]
    [InlineData(nameof(VnpayPayRequest.TxnRef), "m\u00e3\u0111\u01a1n1")] // non-ASCII letters
    [InlineData(nameof(VnpayPayRequest.TxnRef), "ref\uff11\uff12")] // full-width digits
    [InlineData(nameof(VnpayPayRequest.OrderInfo), "")]
    [InlineData(nameof(VnpayPayRequest.OrderInfo), " leading space")]
    [InlineData(nameof(VnpayPayRequest.OrderInfo), "Thanh toán có dấu")]
    [InlineData(nameof(VnpayPayRequest.OrderInfo), "a&vnp_Amount=1")]
    [InlineData(nameof(VnpayPayRequest.OrderInfo), "special # char")]
    [InlineData(nameof(VnpayPayRequest.OrderType), "")]
    [InlineData(nameof(VnpayPayRequest.OrderType), "other1")]
    [InlineData(nameof(VnpayPayRequest.Locale), "vi")]
    [InlineData(nameof(VnpayPayRequest.Locale), "VN")]
    [InlineData(nameof(VnpayPayRequest.IpAddress), "")]
    [InlineData(nameof(VnpayPayRequest.IpAddress), "1.1.1")]
    [InlineData(nameof(VnpayPayRequest.IpAddress), "192.0.2.010")] // not canonical
    [InlineData(nameof(VnpayPayRequest.IpAddress), "192.0.2.10 ")]
    [InlineData(nameof(VnpayPayRequest.IpAddress), "fe80::1%eth0")] // scope id
    [InlineData(nameof(VnpayPayRequest.IpAddress), "localhost")]
    public void Build_rejects_a_value_outside_the_pay_field_rules_and_never_echoes_it(string field, string value)
    {
        var request = field switch
        {
            nameof(VnpayPayRequest.PayUrl) => V1 with { PayUrl = value },
            nameof(VnpayPayRequest.ReturnUrl) => V1 with { ReturnUrl = value },
            nameof(VnpayPayRequest.TmnCode) => V1 with { TmnCode = value },
            nameof(VnpayPayRequest.TxnRef) => V1 with { TxnRef = value },
            nameof(VnpayPayRequest.OrderInfo) => V1 with { OrderInfo = value },
            nameof(VnpayPayRequest.OrderType) => V1 with { OrderType = value },
            nameof(VnpayPayRequest.Locale) => V1 with { Locale = value },
            nameof(VnpayPayRequest.IpAddress) => V1 with { IpAddress = value },
            _ => throw new InvalidOperationException(),
        };

        var error = Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(request, Secret));

        Assert.Equal(field, error.ParamName);
        Assert.DoesNotContain(Secret, error.ToString(), StringComparison.Ordinal);
        if (value.Length > 2)
        {
            Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("a")]
    [InlineData("0")]
    [InlineData("aBcDeF0123456789ZyXw")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("aZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZaZ")] // 100
    public void Build_sends_a_valid_txn_ref_exactly_as_given_keeping_its_case(string txnRef)
    {
        var url = VnpayPayUrlBuilder.Build(V1 with { TxnRef = txnRef }, Secret);

        Assert.Contains($"&vnp_TxnRef={txnRef}&vnp_Version=2.1.0&", url, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_accepts_field_values_at_their_documented_limits()
    {
        var longRef = string.Concat(Enumerable.Repeat("aZ", 50)); // 100 characters
        var longInfo = new string('a', 255);

        Assert.StartsWith(PayUrl, VnpayPayUrlBuilder.Build(V1 with { TxnRef = longRef, OrderInfo = longInfo, IpAddress = "255.255.255.255" }, Secret), StringComparison.Ordinal);
        Assert.StartsWith(PayUrl, VnpayPayUrlBuilder.Build(V1 with { IpAddress = "0.0.0.0", TxnRef = "a" }, Secret), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1 with { TxnRef = longRef + "a" }, Secret)); // 101
        Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1 with { OrderInfo = longInfo + "a" }, Secret));
        Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1 with { ReturnUrl = "https://shop.example.test/" + new string('a', 230) }, Secret)); // 256
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("key\nline")]
    public void Build_rejects_a_blank_or_control_key_without_echoing_it(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1, secret));

        Assert.Equal("hashSecret", error.ParamName);
    }

    [Fact]
    public void A_request_prints_no_member_so_a_log_line_cannot_leak_one()
    {
        var text = V1.ToString();

        Assert.DoesNotContain("TESTTMN1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.10", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BhaSyntheticRef", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Instants_outside_the_four_digit_year_window_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1 with { CreatedAt = new DateTimeOffset(1999, 12, 31, 0, 0, 0, TimeSpan.Zero) }, Secret));
        Assert.Throws<ArgumentException>(() => VnpayPayUrlBuilder.Build(V1 with { ExpiresAt = DateTimeOffset.MaxValue }, Secret));
    }
}
