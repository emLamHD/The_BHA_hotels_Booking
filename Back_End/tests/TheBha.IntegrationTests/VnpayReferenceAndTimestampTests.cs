using System.Globalization;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A3: offline contract of <see cref="VnpayReference"/> (S2 reference &lt;-&gt; vnp_TxnRef) and <see cref="VnpayTimestamp"/> (vnp_CreateDate / vnp_ExpireDate text). Pure: no database, network, clock or credential.
/// The PR17A1 signing vectors are not repeated here: <see cref="VnpayPayUrlBuilderTests"/> still holds them and now runs through the shared formatter.
/// </summary>
public sealed class VnpayReferenceAndTimestampTests
{
    private const string Hex = "0123456789abcdef0123456789abcdef";
    private const string Reference = "bha_" + Hex;
    private const string TxnRef = "bha" + Hex;

    [Fact]
    public void ToTxnRef_removes_only_the_underscore_after_bha_and_keeps_every_hex_character()
    {
        Assert.Equal(TxnRef, VnpayReference.ToTxnRef(Reference));
        Assert.Equal(35, TxnRef.Length);
    }

    [Fact]
    public void TryFromTxnRef_puts_that_underscore_back()
    {
        Assert.True(VnpayReference.TryFromTxnRef(TxnRef, out var reference));
        Assert.Equal(Reference, reference);
    }

    [Fact]
    public void References_issued_the_way_the_attempt_store_issues_them_survive_both_directions_and_the_pay_builder()
    {
        for (var i = 0; i < 200; i++)
        {
            var issued = "bha_" + Guid.NewGuid().ToString("N"); // PaymentAttemptStore.cs:171
            var txnRef = VnpayReference.ToTxnRef(issued);

            Assert.DoesNotContain('_', txnRef);
            Assert.True(VnpayReference.TryFromTxnRef(txnRef, out var back));
            Assert.Equal(issued, back);
            Assert.Equal(txnRef, VnpayReference.ToTxnRef(back));
        }
    }

    [Fact]
    public void The_forward_result_is_a_txn_ref_the_pay_builder_accepts_and_sends_unchanged()
    {
        var request = new VnpayPayRequest("https://pay.example.test/paymentv2/vpcpay.html", "https://shop.example.test/vnpay/return", "TESTTMN1", "192.0.2.10", VnpayReference.ToTxnRef(Reference), 1_500_000,
            "Thanh toan dat coc", "other", "vn", new DateTimeOffset(2026, 12, 31, 17, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero));

        var url = VnpayPayUrlBuilder.Build(request, "TEST_ONLY_FAKE_SECRET_0001");

        Assert.Contains($"&vnp_TxnRef={TxnRef}&vnp_Version=2.1.0&", url, StringComparison.Ordinal);
    }

    public static TheoryData<string?> NotAnS2Reference() => new()
    {
        null,
        "",
        Hex, // no prefix
        TxnRef, // already the txn ref shape
        "bha_" + Hex[..31],
        "bha_" + Hex + "0",
        "bha_" + Hex.ToUpperInvariant(),
        "BHA_" + Hex,
        "Bha_" + Hex,
        "bha-" + Hex,
        "bha__" + Hex[..31],
        "xbha_" + Hex,
        "bha_" + Hex[..31] + "g",
        "bha_" + Hex + "\n",
        "bha_" + Hex + "\r\n",
        "bha_" + Hex + " ",
        " bha_" + Hex,
        "bha_ " + Hex[..31],
        "bha_" + Hex[..31] + "\t",
        "bha\u0430_" + Hex[..30], // Cyrillic a in the prefix
        "bha_" + Hex[..31] + "\u0430", // Cyrillic a as the last hex digit
        "bha_" + Hex[..31] + "\uff11", // full-width digit one
        "bha\uff3f" + Hex, // full-width low line
        "bha_" + Hex[..30] + "\u0661\u0662", // Arabic-Indic digits
    };

    [Theory]
    [MemberData(nameof(NotAnS2Reference))]
    public void ToTxnRef_refuses_anything_but_bha_underscore_and_32_lower_case_hex_without_echoing_it(string? value)
    {
        var error = Assert.Throws<ArgumentException>(() => VnpayReference.ToTxnRef(value));

        Assert.Equal("providerReference", error.ParamName);
        if (!string.IsNullOrEmpty(value))
        {
            Assert.DoesNotContain(value.Trim(), error.Message, StringComparison.Ordinal);
        }
    }

    public static TheoryData<string?> NotATxnRef() => new()
    {
        null,
        "",
        Hex,
        Reference, // the S2 shape is not a txn ref
        "bha" + Hex[..31],
        "bha" + Hex + "0",
        "bha" + Hex.ToUpperInvariant(),
        "BHA" + Hex,
        "Bha" + Hex,
        "bhb" + Hex,
        "xbha" + Hex,
        "bha" + Hex[..31] + "g",
        "bha" + Hex + "\n",
        "bha" + Hex + "\r\n",
        "bha" + Hex + " ",
        " bha" + Hex,
        "bha" + Hex[..31] + "\t",
        "bha-" + Hex[..31],
        "bha\u0430" + Hex[..29], // Cyrillic a in the prefix
        "bha" + Hex[..31] + "\u0430",
        "bha" + Hex[..31] + "\uff11",
        "bha" + Hex[..30] + "\u0661\u0662",
    };

    [Theory]
    [MemberData(nameof(NotATxnRef))]
    public void TryFromTxnRef_refuses_anything_but_bha_and_32_lower_case_hex_and_gives_an_empty_result(string? value)
    {
        Assert.False(VnpayReference.TryFromTxnRef(value, out var reference));
        Assert.Equal(string.Empty, reference);
    }

    [Theory]
    [InlineData(2026, 12, 31, 16, 59, 59, 0, "20261231235959")] // last second of the Vietnam day
    [InlineData(2026, 12, 31, 17, 0, 0, 0, "20270101000000")] // the first second of the next one
    [InlineData(2026, 2, 28, 16, 59, 59, 0, "20260228235959")]
    [InlineData(2026, 2, 28, 17, 0, 0, 0, "20260301000000")]
    [InlineData(2028, 2, 28, 17, 0, 0, 0, "20280229000000")] // leap day
    [InlineData(2026, 12, 31, 20, 0, 0, 5, "20261231220000")] // 20:00+05:00 is 15:00Z, 22:00 in GMT+7
    [InlineData(2026, 12, 31, 23, 59, 59, -8, "20270101145959")] // 23:59:59-08:00 is 07:59:59Z next day, 14:59:59 GMT+7
    [InlineData(2026, 6, 15, 7, 0, 0, 7, "20260615070000")] // already GMT+7
    public void Format_writes_gmt_plus_7_wall_clock_for_the_instant_whatever_offset_it_came_in(int year, int month, int day, int hour, int minute, int second, int offsetHours, string expected)
    {
        Assert.Equal(expected, VnpayTimestamp.Format(new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.FromHours(offsetHours))));
    }

    [Fact]
    public void Format_gives_one_text_for_one_instant_in_every_offset_and_cuts_the_sub_second_down()
    {
        var instant = new DateTimeOffset(2026, 12, 31, 16, 59, 59, TimeSpan.Zero).AddTicks(9_999_999);

        foreach (var offset in new[] { -12, -5, 0, 7, 14 })
        {
            Assert.Equal("20261231235959", VnpayTimestamp.Format(instant.ToOffset(TimeSpan.FromHours(offset))));
        }

        Assert.Equal("20270101000000", VnpayTimestamp.Format(instant.AddTicks(1)));
    }

    [Theory]
    [InlineData("th-TH")] // Buddhist calendar
    [InlineData("ar-SA")] // Hijri calendar
    [InlineData("fa-IR")]
    [InlineData("vi-VN")]
    [InlineData("tr-TR")]
    public void Format_is_the_same_text_under_every_thread_culture(string cultureName)
    {
        var before = CultureInfo.CurrentCulture;
        var beforeUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(cultureName);

            Assert.Equal("20261231235959", VnpayTimestamp.Format(new DateTimeOffset(2026, 12, 31, 16, 59, 59, TimeSpan.Zero)));
            Assert.Equal("20270101000000", VnpayTimestamp.Format(new DateTimeOffset(2026, 12, 31, 17, 0, 0, TimeSpan.Zero)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
            CultureInfo.CurrentUICulture = beforeUi;
        }
    }
}
