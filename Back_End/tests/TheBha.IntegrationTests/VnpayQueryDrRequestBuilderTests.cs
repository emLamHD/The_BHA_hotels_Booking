using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A7A: offline contract of <see cref="VnpayQueryDrRequestBuilder"/> against VNPAY QueryDR 2.1.0 (querydr&amp;refund.html and the official 2.1.0 techspec PDF section 2.5.4.1, read 2026-12-18). No database, no network, no real credential: the key, merchant code,
/// addresses and references are made up.
/// The expected checksums below are literals computed OUTSIDE the builder: the string to sign was written by hand in the order of the request table (RequestId|Version|Command|TmnCode|TxnRef|TransactionDate|CreateDate|IpAddr|OrderInfo), signed with
/// <c>python3 hmac.new(key, data, sha512)</c> and cross-checked with <c>openssl dgst -sha512 -hmac</c> (identical). Re-derive any vector by signing its data string with the same key.
/// Every theory row below is plain ASCII with no control character: a theory row is named after its data, and the gate that compares what the build lists with what ran needs the same name on both sides (#253). Anything else sits in a Fact body.
/// </summary>
public sealed class VnpayQueryDrRequestBuilderTests
{
    private const string Secret = "TEST_ONLY_FAKE_SECRET_QUERYDR_01";

    /// <summary>The PAY date (2026-12-31 23:55:00 GMT+7) and the query (2027-01-02 03:04:05 GMT+7 = 2027-01-01 20:04:05Z) are on different Vietnam days; OrderInfo has space , : -.</summary>
    private static readonly VnpayQueryDrRequest Q1 = new("bha_0123456789abcdef0123456789abcdef", "20261231235500", "6fd7af91258b4f32a965d1e1cfed61c8", new DateTimeOffset(2027, 1, 1, 20, 4, 5, TimeSpan.Zero),
        "TESTTMN1", "192.0.2.20", "Query transaction result, ref bha-0001: day 2");

    private const string Q1Data = "6fd7af91258b4f32a965d1e1cfed61c8|2.1.0|querydr|TESTTMN1|bha0123456789abcdef0123456789abcdef|20261231235500|20270102030405|192.0.2.20|Query transaction result, ref bha-0001: day 2";
    private const string Q1Hash = "2533dbf2385727eb221d4d44c17ec919949f98f9b974723cfee2ddf9a788d3e4e7bb9258fa46b89cc8de6cb49516474f4e842bf666a0729c787398d6f0aa75db";

    private const string Q1Json = "{\"vnp_RequestId\":\"6fd7af91258b4f32a965d1e1cfed61c8\",\"vnp_Version\":\"2.1.0\",\"vnp_Command\":\"querydr\",\"vnp_TmnCode\":\"TESTTMN1\",\"vnp_TxnRef\":\"bha0123456789abcdef0123456789abcdef\"," +
        "\"vnp_TransactionDate\":\"20261231235500\",\"vnp_CreateDate\":\"20270102030405\",\"vnp_IpAddr\":\"192.0.2.20\",\"vnp_OrderInfo\":\"Query transaction result, ref bha-0001: day 2\",\"vnp_SecureHash\":\"" + Q1Hash + "\"}";

    /// <summary>The shortest values (1-character request id and order info), an IPv6 address, and a query one second after the PAY date that already lies on the next Vietnam day while the UTC date is still 2026-12-31.</summary>
    private static readonly VnpayQueryDrRequest Q2 = new("bha_fedcba9876543210fedcba9876543210", "20261231235959", "Z", new DateTimeOffset(2026, 12, 31, 17, 0, 0, TimeSpan.Zero), "TESTTMN1", "2001:db8::2", "q");

    private const string Q2Hash = "9dd4204fdc6e8d4cb63f8d693c35f31f8fc081027fcaa3b312be6288163d65c9b95203d07c44f6d7ca295e5135cb906976a2386d7c10ca44bc38b06d1e3c58df";

    private const string Q2Json = "{\"vnp_RequestId\":\"Z\",\"vnp_Version\":\"2.1.0\",\"vnp_Command\":\"querydr\",\"vnp_TmnCode\":\"TESTTMN1\",\"vnp_TxnRef\":\"bhafedcba9876543210fedcba9876543210\"," +
        "\"vnp_TransactionDate\":\"20261231235959\",\"vnp_CreateDate\":\"20270101000000\",\"vnp_IpAddr\":\"2001:db8::2\",\"vnp_OrderInfo\":\"q\",\"vnp_SecureHash\":\"" + Q2Hash + "\"}";

    private static readonly string[] SignedNames = ["vnp_RequestId", "vnp_Version", "vnp_Command", "vnp_TmnCode", "vnp_TxnRef", "vnp_TransactionDate", "vnp_CreateDate", "vnp_IpAddr", "vnp_OrderInfo"];

    private static string Build(VnpayQueryDrRequest request) => VnpayQueryDrRequestBuilder.Build(request, Secret);

    private static Dictionary<string, JsonElement> Fields(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
    }

    private static string Hmac(string data) => Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(data))).ToLowerInvariant();

    private static VnpayQueryDrRequest With(string field, string? value) => field switch
    {
        "ProviderReference" => Q1 with { ProviderReference = value! },
        "TransactionDate" => Q1 with { TransactionDate = value! },
        "RequestId" => Q1 with { RequestId = value! },
        "TmnCode" => Q1 with { TmnCode = value! },
        "IpAddress" => Q1 with { IpAddress = value! },
        "OrderInfo" => Q1 with { OrderInfo = value! },
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    [Fact]
    public void Build_returns_the_independently_signed_body_for_the_two_vnpay_days_vector()
    {
        Assert.Equal(Q1Json, Build(Q1));
        Assert.Equal(Q1Hash, Hmac(Q1Data)); // the literal is the signature of the hand-written data string
    }

    [Fact]
    public void Build_returns_the_independently_signed_body_for_the_shortest_values_ipv6_and_vietnam_midnight_vector()
    {
        Assert.Equal(Q2Json, Build(Q2));
    }

    [Fact]
    public void Build_sends_exactly_the_signed_fields_and_the_hash_all_as_json_strings_and_no_transaction_no_or_hash_type()
    {
        var fields = Fields(Build(Q1));

        Assert.Equal(SignedNames.Append("vnp_SecureHash").Order(StringComparer.Ordinal), fields.Keys.Order(StringComparer.Ordinal));
        Assert.All(fields.Values, value => Assert.Equal(JsonValueKind.String, value.ValueKind));
        Assert.DoesNotContain("vnp_TransactionNo", fields.Keys);
        Assert.DoesNotContain("vnp_SecureHashType", fields.Keys);
        Assert.Matches("^[0-9a-f]{128}$", fields["vnp_SecureHash"].GetString()!);
    }

    [Fact]
    public void Build_signs_the_pipe_joined_json_values_in_the_order_of_the_request_table_and_not_the_pay_query_string_form()
    {
        var fields = Fields(Build(Q1));
        var data = string.Join('|', SignedNames.Select(name => fields[name].GetString()));

        Assert.Equal(Q1Data, data);
        Assert.Equal(Hmac(data), fields["vnp_SecureHash"].GetString());
        Assert.DoesNotContain("&", data);
        Assert.DoesNotContain("=", data);
    }

    [Fact]
    public void Build_takes_the_transaction_reference_from_the_s2_reference_and_the_date_from_the_stored_pay_date()
    {
        var fields = Fields(Build(Q1));
        var txnRef = fields["vnp_TxnRef"].GetString()!;

        Assert.Equal(VnpayReference.ToTxnRef(Q1.ProviderReference), txnRef);
        Assert.True(VnpayReference.TryFromTxnRef(txnRef, out var back));
        Assert.Equal(Q1.ProviderReference, back);
        Assert.Equal(Q1.TransactionDate, fields["vnp_TransactionDate"].GetString());

        // The same reference and the instant the PAY URL was signed with give the same two texts in the PAY URL: that URL's vnp_CreateDate is what is stored as the transaction date.
        var payCreated = new DateTimeOffset(2026, 12, 31, 16, 55, 0, TimeSpan.Zero);
        var payUrl = VnpayPayUrlBuilder.Build(new VnpayPayRequest("https://pay.example.test/paymentv2/vpcpay.html", "https://shop.example.test/vnpay/return", "TESTTMN1", "192.0.2.10", txnRef, 1_500_000, "Deposit for booking 0001", "other", "vn", payCreated,
            payCreated.AddMinutes(15)), Secret);
        Assert.Contains("&vnp_CreateDate=" + Q1.TransactionDate + "&", payUrl);
        Assert.Contains("&vnp_TxnRef=" + txnRef + "&", payUrl);
    }

    [Fact]
    public void Build_changes_only_the_create_date_and_the_hash_for_another_query_time_and_only_the_request_id_and_the_hash_for_another_request_id()
    {
        var baseline = Fields(Build(Q1));

        var later = Fields(Build(Q1 with { QueriedAt = Q1.QueriedAt.AddSeconds(1) }));
        Assert.Equal("20270102030406", later["vnp_CreateDate"].GetString());
        Assert.Equal("70dd0228454276ea42957678c59f95371150cb511cc2f6463efc30ef990d8105429fee286c67847b135245b60440bc9752701608f3d03f773a42f07dabc74a86", later["vnp_SecureHash"].GetString()); // signed outside the builder
        Assert.Equal(new[] { "vnp_CreateDate", "vnp_SecureHash" }, Differences(baseline, later));

        var other = Fields(Build(Q1 with { RequestId = "6fd7af91258b4f32a965d1e1cfed61c9" }));
        Assert.Equal("ff8ef7151aaebc265afbccb8df0e3a06f3488bb7b8a758c5a041947d257f8e2f71f1f7116dc4739b32373c6e66af8e0422356d2a79b3bfd05d1c227bafb0d734", other["vnp_SecureHash"].GetString()); // signed outside the builder
        Assert.Equal(new[] { "vnp_RequestId", "vnp_SecureHash" }, Differences(baseline, other));

        // Neither the reference nor the stored transaction date moves with the query: a query on another Vietnam day keeps both.
        var nextDay = Fields(Build(Q1 with { QueriedAt = Q1.QueriedAt.AddDays(30) }));
        Assert.Equal(baseline["vnp_TxnRef"].GetString(), nextDay["vnp_TxnRef"].GetString());
        Assert.Equal("20261231235500", nextDay["vnp_TransactionDate"].GetString());
        Assert.NotEqual(nextDay["vnp_TransactionDate"].GetString(), nextDay["vnp_CreateDate"].GetString());
    }

    private static string[] Differences(Dictionary<string, JsonElement> left, Dictionary<string, JsonElement> right) =>
        left.Keys.Where(name => left[name].GetString() != right[name].GetString()).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void Build_writes_the_query_time_in_gmt_plus_7_whatever_offset_the_instant_carries()
    {
        var sameInstant = new[] { Q1.QueriedAt, Q1.QueriedAt.ToOffset(TimeSpan.FromHours(7)), Q1.QueriedAt.ToOffset(TimeSpan.FromHours(-5)) };

        Assert.All(sameInstant, instant => Assert.Equal(Q1Json, Build(Q1 with { QueriedAt = instant })));
    }

    [Fact]
    public void Build_accepts_the_edges_of_every_rule_and_keeps_case_and_text_as_given()
    {
        Assert.Equal("20000101070000", Fields(Build(Q1 with { QueriedAt = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero) }))["vnp_CreateDate"].GetString());
        Assert.Equal("99980101065959", Fields(Build(Q1 with { QueriedAt = new DateTimeOffset(9997, 12, 31, 23, 59, 59, TimeSpan.Zero) }))["vnp_CreateDate"].GetString());
        Assert.Equal("20000101000000", Fields(Build(Q1 with { TransactionDate = "20000101000000" }))["vnp_TransactionDate"].GetString());
        Assert.Equal("99971231235959", Fields(Build(Q1 with { TransactionDate = "99971231235959" }))["vnp_TransactionDate"].GetString());
        Assert.Equal("20280229000000", Fields(Build(Q1 with { TransactionDate = "20280229000000" }))["vnp_TransactionDate"].GetString()); // 29 February of a leap year

        var longestRequestId = new string('a', 31) + "Z";
        Assert.Equal(longestRequestId, Fields(Build(Q1 with { RequestId = longestRequestId }))["vnp_RequestId"].GetString());
        var longestOrderInfo = new string('x', 255);
        Assert.Equal(longestOrderInfo, Fields(Build(Q1 with { OrderInfo = longestOrderInfo }))["vnp_OrderInfo"].GetString());
        Assert.Equal("MixedCase9", Fields(Build(Q1 with { RequestId = "MixedCase9" }))["vnp_RequestId"].GetString());
    }

    [Fact]
    public void Build_is_repeatable_and_does_not_depend_on_the_clock()
    {
        Assert.Equal(Build(Q1), Build(Q1 with { }));
        Assert.Equal(Build(Q2), Build(Q2));
    }

    [Theory]
    [InlineData("ProviderReference", null)]
    [InlineData("ProviderReference", "")]
    [InlineData("ProviderReference", "bha_0123456789abcdef0123456789abcde")]
    [InlineData("ProviderReference", "bha_0123456789abcdef0123456789abcdef0")]
    [InlineData("ProviderReference", "bha_0123456789ABCDEF0123456789abcdef")]
    [InlineData("ProviderReference", "bha0123456789abcdef0123456789abcdef")]
    [InlineData("ProviderReference", "BHA_0123456789abcdef0123456789abcdef")]
    [InlineData("ProviderReference", " bha_0123456789abcdef0123456789abcdef")]
    [InlineData("ProviderReference", "bha_0123456789abcdef0123456789abcdeg")]
    [InlineData("ProviderReference", "bha|0123456789abcdef0123456789abcdef")]
    [InlineData("TransactionDate", null)]
    [InlineData("TransactionDate", "")]
    [InlineData("TransactionDate", "2026123123550")]
    [InlineData("TransactionDate", "202612312355000")]
    [InlineData("TransactionDate", "2026123123550a")]
    [InlineData("TransactionDate", "2026123123550|")]
    [InlineData("TransactionDate", "20261301235500")]
    [InlineData("TransactionDate", "20260001235500")]
    [InlineData("TransactionDate", "20261232235500")]
    [InlineData("TransactionDate", "20260230235500")]
    [InlineData("TransactionDate", "20270229000000")]
    [InlineData("TransactionDate", "20261231240000")]
    [InlineData("TransactionDate", "20261231236000")]
    [InlineData("TransactionDate", "20261231235560")]
    [InlineData("TransactionDate", "19991231235959")]
    [InlineData("TransactionDate", "00001231235500")]
    [InlineData("TransactionDate", "99981231235500")]
    [InlineData("RequestId", null)]
    [InlineData("RequestId", "")]
    [InlineData("RequestId", "6fd7af91-258b-4f32-a965-d1e1cfed61c8")]
    [InlineData("RequestId", "6fd7af91258b4f32a965d1e1cfed61c8x")]
    [InlineData("RequestId", "a_b")]
    [InlineData("RequestId", "a b")]
    [InlineData("RequestId", "a|b")]
    [InlineData("TmnCode", null)]
    [InlineData("TmnCode", "")]
    [InlineData("TmnCode", "TESTTMN")]
    [InlineData("TmnCode", "TESTTMN12")]
    [InlineData("TmnCode", "TESTTMN!")]
    [InlineData("TmnCode", "TEST|MN1")]
    [InlineData("IpAddress", null)]
    [InlineData("IpAddress", "")]
    [InlineData("IpAddress", "1.2.3")]
    [InlineData("IpAddress", "192.0.2.256")]
    [InlineData("IpAddress", "192.000.002.020")]
    [InlineData("IpAddress", "192.0.2.20|x")]
    [InlineData("IpAddress", "192.0.2.20 ")]
    [InlineData("IpAddress", "fe80::1%eth0")]
    [InlineData("IpAddress", "example.test")]
    [InlineData("OrderInfo", null)]
    [InlineData("OrderInfo", "")]
    [InlineData("OrderInfo", " front-gap")]
    [InlineData("OrderInfo", "back-gap ")]
    [InlineData("OrderInfo", "left|right")]
    [InlineData("OrderInfo", "left=right")]
    [InlineData("OrderInfo", "left&right")]
    [InlineData("OrderInfo", "left/right")]
    public void A_missing_or_wrongly_shaped_value_is_refused_naming_the_field_and_never_echoing_the_value(string field, string? value)
    {
        var exception = Assert.Throws<ArgumentException>(() => Build(With(field, value)));

        Assert.Equal(field, exception.ParamName, ignoreCase: true);
        if (value is { Length: >= 5 })
        {
            Assert.DoesNotContain(value, exception.Message);
        }

        Assert.DoesNotContain(Secret, exception.ToString());
    }

    [Fact]
    public void A_value_too_long_for_the_vendor_limit_is_refused()
    {
        Assert.Equal("RequestId", Assert.Throws<ArgumentException>(() => Build(Q1 with { RequestId = new string('a', 33) })).ParamName);
        Assert.Equal("OrderInfo", Assert.Throws<ArgumentException>(() => Build(Q1 with { OrderInfo = new string('x', 256) })).ParamName);
    }

    [Fact]
    public void A_query_time_outside_2000_to_9997_is_refused()
    {
        Assert.Equal("QueriedAt", Assert.Throws<ArgumentException>(() => Build(Q1 with { QueriedAt = new DateTimeOffset(1999, 12, 31, 23, 59, 59, TimeSpan.Zero) })).ParamName);
        Assert.Equal("QueriedAt", Assert.Throws<ArgumentException>(() => Build(Q1 with { QueriedAt = new DateTimeOffset(9998, 1, 1, 0, 0, 0, TimeSpan.Zero) })).ParamName);
        Assert.Equal("QueriedAt", Assert.Throws<ArgumentException>(() => Build(Q1 with { QueriedAt = default })).ParamName);
    }

    [Fact]
    public void Control_characters_non_ascii_text_and_a_trailing_line_feed_are_refused_in_every_text_field()
    {
        // Kept in a body, not in theory rows: a row is named after its data, and the gate that compares the listed names with the run names needs plain ASCII on both sides.
        var odd = new[] { "x\n", "\nx", "x\r", "x\ty", "x\0y", "x\u0085y", "x\u00e9y", "x\uff11y", "x\u0430y", "x\ud83d\ude00y", "\ud83d\ude00" };
        var cases = new List<(string Field, string Value)>();
        foreach (var value in odd)
        {
            cases.Add(("RequestId", value));
            cases.Add(("TmnCode", "TESTT" + value));
            cases.Add(("IpAddress", "192.0.2.20" + value));
            cases.Add(("OrderInfo", "Query " + value));
        }

        cases.Add(("ProviderReference", Q1.ProviderReference + "\n"));
        cases.Add(("ProviderReference", "bha_0123456789abcdef0123456789abcde\u0430"));
        cases.Add(("TransactionDate", Q1.TransactionDate[..13] + "\n"));
        cases.Add(("TransactionDate", "\uff12\uff10\uff12\uff16\uff11\uff12\uff13\uff11\uff12\uff13\uff15\uff15\uff10\uff10")); // fullwidth digits

        for (var index = 0; index < cases.Count; index++)
        {
            var (field, value) = cases[index];
            var exception = Record.Exception(() => Build(With(field, value)));
            Assert.True(exception is ArgumentException, $"case {index} ({field}) was accepted");
            Assert.False(value.Length >= 5 && exception!.Message.Contains(value, StringComparison.Ordinal), $"case {index} ({field}): the message echoes the value");
        }
    }

    [Fact]
    public void A_pipe_in_any_signed_text_is_refused_not_repaired_because_the_pages_give_no_escape()
    {
        foreach (var field in new[] { "ProviderReference", "TransactionDate", "RequestId", "TmnCode", "IpAddress", "OrderInfo" })
        {
            var value = field switch
            {
                "ProviderReference" => Q1.ProviderReference[..^1] + "|",
                "TransactionDate" => Q1.TransactionDate[..^1] + "|",
                "RequestId" => "id|id",
                "TmnCode" => "TESTTMN|",
                "IpAddress" => "192.0.2|20",
                _ => "a|b",
            };
            Assert.Equal(field, Assert.Throws<ArgumentException>(() => Build(With(field, value))).ParamName, ignoreCase: true);
        }
    }

    [Fact]
    public void A_missing_or_unusable_secret_is_refused_without_echoing_it()
    {
        foreach (var secret in new string?[] { null, "", " ", "\t", "TEST-ONLY\nsecret-0001", "TEST-ONLY\0secret-0001" })
        {
            var exception = Assert.Throws<ArgumentException>(() => VnpayQueryDrRequestBuilder.Build(Q1, secret!));
            Assert.Equal("hashSecret", exception.ParamName);
            Assert.DoesNotContain("secret-0001", exception.ToString());
        }
    }

    [Fact]
    public void A_null_request_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => VnpayQueryDrRequestBuilder.Build(null!, Secret));
    }

    [Fact]
    public void The_request_prints_none_of_its_values()
    {
        var text = Q1.ToString();

        foreach (var value in new[] { Q1.ProviderReference, Q1.TransactionDate, Q1.RequestId, Q1.TmnCode, Q1.IpAddress, Q1.OrderInfo, "2027" })
        {
            Assert.DoesNotContain(value, text);
        }
    }
}
