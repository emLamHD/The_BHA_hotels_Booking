using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A7B: offline contract of <see cref="VnpayQueryDrResponseVerifier"/> against VNPAY QueryDR 2.1.0 (querydr&amp;refund.html and the official 2.1.0 techspec PDF sections 2.5.4.2, 2.5.7.1, 2.5.7.2, read 2026-12-18). No database, no network, no real credential: the key,
/// merchant code and references are made up.
/// The expected checksums of R1 and R2 are literals computed OUTSIDE the verifier: the string to sign was written by hand in the order of the response rule (ResponseId|Command|ResponseCode|Message|TmnCode|TxnRef|Amount|BankCode|PayDate|TransactionNo|TransactionType|TransactionStatus|OrderInfo|PromotionCode|PromotionAmount,
/// an empty value stays an empty slot), signed with <c>python3 hmac.new(key, data, sha512)</c> and cross-checked with <c>openssl dgst -sha512 -hmac</c> (identical). Every other fixture below is signed by the small <see cref="Sign"/> helper, which is tied to those literals by the first tests.
/// Every theory row is plain ASCII with no control character: a theory row is named after its data, and the gate that compares what the build lists with what ran needs the same name on both sides (#253). Anything else sits in a Fact body, and most checks loop inside one Fact.
/// </summary>
public sealed class VnpayQueryDrResponseVerifierTests
{
    private const string Secret = "TEST_ONLY_FAKE_SECRET_QDRRESP_01";

    private static readonly string[] Order =
    [
        "ResponseId", "Command", "ResponseCode", "Message", "TmnCode", "TxnRef", "Amount", "BankCode", "PayDate", "TransactionNo", "TransactionType", "TransactionStatus", "OrderInfo", "PromotionCode", "PromotionAmount",
    ];

    /// <summary>R1: ResponseCode 00 and TransactionStatus 00, with a PayDate and the two optional promotion fields present but empty (two empty slots at the end of the signed text).</summary>
    private const string R1Data = "RESP20261231A001|querydr|00|Query Success|TESTTMN1|bha0123456789abcdef0123456789abcdef|150000000|NCB|20261231235812|14012345|01|00|Pay booking bha-0001: deposit, night 2||";
    private const string R1Hash = "da91602beb55bf8845c6cca11475bdc227fc8a2d0d0afe318544d1332144dd02c9578b189a3e85df0520971b3a22a7d402b1fd70303c765a5f7ed5115d3986fa";

    private const string R1Json = "{\"vnp_ResponseId\":\"RESP20261231A001\",\"vnp_Command\":\"querydr\",\"vnp_ResponseCode\":\"00\",\"vnp_Message\":\"Query Success\",\"vnp_TmnCode\":\"TESTTMN1\",\"vnp_TxnRef\":\"bha0123456789abcdef0123456789abcdef\"," +
        "\"vnp_Amount\":\"150000000\",\"vnp_BankCode\":\"NCB\",\"vnp_PayDate\":\"20261231235812\",\"vnp_TransactionNo\":\"14012345\",\"vnp_TransactionType\":\"01\",\"vnp_TransactionStatus\":\"00\"," +
        "\"vnp_OrderInfo\":\"Pay booking bha-0001: deposit, night 2\",\"vnp_PromotionCode\":\"\",\"vnp_PromotionAmount\":\"\",\"vnp_SecureHash\":\"" + R1Hash + "\"}";

    /// <summary>R2: ResponseCode 00 but TransactionStatus 02, an empty PayDate (an empty slot in the middle), a TransactionNo with a leading zero, and both promotion fields filled.</summary>
    private const string R2Data = "Q2|querydr|00|Query Success|TESTTMN1|bhafedcba9876543210fedcba9876543210|2000000|VNPAYQR||0123|01|02|q|PROMO12345AB|50000";
    private const string R2Hash = "fe5e72ea31f75ca8c89842ff992d5c0b232b0813ec24fb8cd5d8047a196ee22550e03cb07e2385dd874ad45905e7fd29b0e975bc2fa4f3f84c79e805724055a1";

    private const string R2Json = "{\"vnp_ResponseId\":\"Q2\",\"vnp_Command\":\"querydr\",\"vnp_ResponseCode\":\"00\",\"vnp_Message\":\"Query Success\",\"vnp_TmnCode\":\"TESTTMN1\",\"vnp_TxnRef\":\"bhafedcba9876543210fedcba9876543210\"," +
        "\"vnp_Amount\":\"2000000\",\"vnp_BankCode\":\"VNPAYQR\",\"vnp_PayDate\":\"\",\"vnp_TransactionNo\":\"0123\",\"vnp_TransactionType\":\"01\",\"vnp_TransactionStatus\":\"02\",\"vnp_OrderInfo\":\"q\"," +
        "\"vnp_PromotionCode\":\"PROMO12345AB\",\"vnp_PromotionAmount\":\"50000\",\"vnp_SecureHash\":\"" + R2Hash + "\"}";

    private static readonly VnpayQueryDrExpectation E1 = new("TESTTMN1", "bha_0123456789abcdef0123456789abcdef", 1_500_000);
    private static readonly VnpayQueryDrExpectation E2 = new("TESTTMN1", "bha_fedcba9876543210fedcba9876543210", 20_000);

    private static Dictionary<string, string> R1() => new()
    {
        ["ResponseId"] = "RESP20261231A001", ["Command"] = "querydr", ["ResponseCode"] = "00", ["Message"] = "Query Success", ["TmnCode"] = "TESTTMN1", ["TxnRef"] = "bha0123456789abcdef0123456789abcdef",
        ["Amount"] = "150000000", ["BankCode"] = "NCB", ["PayDate"] = "20261231235812", ["TransactionNo"] = "14012345", ["TransactionType"] = "01", ["TransactionStatus"] = "00",
        ["OrderInfo"] = "Pay booking bha-0001: deposit, night 2", ["PromotionCode"] = "", ["PromotionAmount"] = "",
    };

    /// <summary>R1 with the given (name, value, name, value, ...) pairs replaced.</summary>
    private static Dictionary<string, string> R1With(params string[] pairs)
    {
        var fields = R1();
        for (var i = 0; i < pairs.Length; i += 2)
        {
            fields[pairs[i]] = pairs[i + 1];
        }

        return fields;
    }

    private static string Hmac(string data, string secret = Secret) => Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(data))).ToLowerInvariant();

    private static string Sign(Dictionary<string, string> fields, string secret = Secret) => Hmac(string.Join('|', Order.Select(name => fields[name])), secret);

    /// <summary>The fields in table order as JSON strings (a name in <paramref name="raw"/> gets that raw JSON instead; a name missing from <paramref name="fields"/> is left out), then the hash when there is one.</summary>
    private static string Json(Dictionary<string, string> fields, string? hash, Dictionary<string, string>? raw = null)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var name in Order.Where(fields.ContainsKey))
            {
                writer.WritePropertyName("vnp_" + name);
                if (raw is not null && raw.TryGetValue(name, out var rawValue))
                {
                    writer.WriteRawValue(rawValue);
                }
                else
                {
                    writer.WriteStringValue(fields[name]);
                }
            }

            if (hash is not null)
            {
                writer.WriteString("vnp_SecureHash", hash);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Signed(Dictionary<string, string> fields) => Json(fields, Sign(fields));

    private static bool Verify(string json, out VnpayQueryDrTransaction? transaction, out VnpayQueryDrRejection rejection, VnpayQueryDrExpectation? expected = null, string secret = Secret) =>
        VnpayQueryDrResponseVerifier.TryVerify(json, expected ?? E1, secret, out transaction, out rejection);

    private static VnpayQueryDrTransaction Accepted(string json, VnpayQueryDrExpectation? expected = null)
    {
        Assert.True(Verify(json, out var transaction, out var rejection, expected), rejection.ToString());
        return transaction!;
    }

    private static VnpayQueryDrRejection Refused(string json, VnpayQueryDrExpectation? expected = null)
    {
        Assert.False(Verify(json, out var transaction, out var rejection, expected));
        Assert.Null(transaction); // a refusal never carries data
        return rejection;
    }

    [Fact]
    public void R1_the_independently_signed_vector_is_read_with_its_two_result_codes_apart()
    {
        Assert.Equal(R1Hash, Hmac(R1Data)); // the literal is the signature of the hand-written data string
        Assert.Equal(R1Json, Signed(R1())); // the helper writes exactly the literal body

        var transaction = Accepted(R1Json);

        Assert.Equal(new VnpayQueryDrTransaction("bha_0123456789abcdef0123456789abcdef", "TESTTMN1", 1_500_000, "00", "00", "01", "14012345", "20261231235812"), transaction);
    }

    [Fact]
    public void R2_the_independently_signed_vector_keeps_response_code_00_apart_from_transaction_status_02_and_reads_empty_pay_date_as_none()
    {
        Assert.Equal(R2Hash, Hmac(R2Data));

        var transaction = Accepted(R2Json, E2);

        Assert.Equal("00", transaction.ResponseCode);
        Assert.Equal("02", transaction.TransactionStatus);
        Assert.Equal("0123", transaction.TransactionNo); // exactly as sent, the leading zero is kept
        Assert.Null(transaction.PayDate);
        Assert.Equal(new VnpayQueryDrTransaction("bha_fedcba9876543210fedcba9876543210", "TESTTMN1", 20_000, "00", "02", "01", "0123", null), transaction);
    }

    [Fact]
    public void A_verified_transaction_and_an_expectation_print_no_member_and_the_same_input_gives_the_same_answer()
    {
        var transaction = Accepted(R1Json);

        Assert.DoesNotContain("TESTTMN1", transaction.ToString());
        Assert.DoesNotContain("0123456789abcdef", transaction.ToString());
        Assert.DoesNotContain("14012345", transaction.ToString());
        Assert.DoesNotContain("TESTTMN1", E1.ToString());
        Assert.DoesNotContain("0123456789abcdef", E1.ToString());
        Assert.Equal(transaction, Accepted(R1Json));
    }

    [Fact]
    public void The_response_is_tied_to_the_request_builder_by_the_same_txn_ref()
    {
        var request = VnpayQueryDrRequestBuilder.Build(
            new VnpayQueryDrRequest(E1.ProviderReference, "20261231235500", "6fd7af91258b4f32a965d1e1cfed61c8", new DateTimeOffset(2027, 1, 1, 20, 4, 5, TimeSpan.Zero), E1.TmnCode, "192.0.2.20", "Query transaction result"), Secret);
        using var document = JsonDocument.Parse(request);

        Assert.Equal(R1()["TxnRef"], document.RootElement.GetProperty("vnp_TxnRef").GetString());
        Assert.Equal(E1.TmnCode, document.RootElement.GetProperty("vnp_TmnCode").GetString());
    }

    [Fact]
    public void Names_that_are_not_signed_are_ignored_and_never_change_the_answer()
    {
        // vnp_CardType is in the PDF's table but not in its checksum; the other names are unknown. None of them is read, whatever it holds, up to the nesting limit.
        var extra = ",\"vnp_CardType\":\"ATM\",\"vnp_Extra\":{\"a\":[1,{\"b\":2}]},\"vnp_Count\":5,\"vnp_Nothing\":null";
        var withExtra = R1Json.Replace(",\"vnp_SecureHash\"", extra + ",\"vnp_SecureHash\"");

        Assert.Equal(Accepted(R1Json), Accepted(withExtra));
        Assert.Equal(Accepted(R1Json), Accepted(withExtra.Replace("\"ATM\"", "\"QRCODE\"")));
    }

    [Fact]
    public void Every_recognised_transaction_status_and_type_is_returned_as_sent_and_nothing_else_is()
    {
        foreach (var status in new[] { "00", "01", "02", "04", "05", "06", "07", "08", "09", "10", "11", "20" })
        {
            Assert.Equal(status, Accepted(Signed(R1With("TransactionStatus", status))).TransactionStatus);
        }

        foreach (var type in new[] { "01", "02", "03" })
        {
            Assert.Equal(type, Accepted(Signed(R1With("TransactionType", type))).TransactionType);
        }

        foreach (var status in new[] { "03", "12", "19", "21", "99" })
        {
            Assert.Equal(VnpayQueryDrRejection.UnrecognizedCode, Refused(Signed(R1With("TransactionStatus", status))));
        }

        foreach (var type in new[] { "00", "04", "10", "99" })
        {
            Assert.Equal(VnpayQueryDrRejection.UnrecognizedCode, Refused(Signed(R1With("TransactionType", type))));
        }

        foreach (var bad in new[] { "0", "000", "ab", "" })
        {
            Assert.Equal(VnpayQueryDrRejection.MalformedField, Refused(Signed(R1With("TransactionStatus", bad))));
            Assert.Equal(VnpayQueryDrRejection.MalformedField, Refused(Signed(R1With("TransactionType", bad))));
        }
    }

    [Fact]
    public void A_failed_query_is_refused_without_data_and_an_unrecognised_or_misshapen_response_code_is_refused_too()
    {
        foreach (var code in new[] { "02", "03", "08", "91", "94", "97", "99" })
        {
            Assert.Equal(VnpayQueryDrRejection.QueryNotSuccessful, Refused(Signed(R1With("ResponseCode", code))));
        }

        foreach (var code in new[] { "01", "05", "55", "98" })
        {
            Assert.Equal(VnpayQueryDrRejection.UnrecognizedCode, Refused(Signed(R1With("ResponseCode", code))));
        }

        foreach (var code in new[] { "0", "000", "ok", "", "0 " })
        {
            Assert.Equal(VnpayQueryDrRejection.MalformedField, Refused(Signed(R1With("ResponseCode", code))));
        }

        // a failure is authentic or it is nothing: the same code under a wrong signature is a signature failure, not a "not found"
        Assert.Equal(VnpayQueryDrRejection.SignatureMismatch, Refused(Json(R1With("ResponseCode", "91"), R1Hash)));
    }

    [Fact]
    public void A_transaction_number_of_only_zeros_is_never_an_identifier_and_anything_else_must_be_1_to_15_digits()
    {
        foreach (var zeros in new[] { "0", "00", "000000000000000" })
        {
            Assert.Equal(VnpayQueryDrRejection.NoTransactionNumber, Refused(Signed(R1With("TransactionNo", zeros))));
            Assert.Equal(VnpayQueryDrRejection.NoTransactionNumber, Refused(Signed(R1With("TransactionNo", zeros, "TransactionStatus", "01"))));
        }

        foreach (var good in new[] { "1", "0123", "100", "123456789012345" })
        {
            Assert.Equal(good, Accepted(Signed(R1With("TransactionNo", good))).TransactionNo);
        }

        foreach (var bad in new[] { "", "12a", "-1", " 1", "1 ", "1234567890123456", "0000000000000001" })
        {
            Assert.Equal(VnpayQueryDrRejection.MalformedField, Refused(Signed(R1With("TransactionNo", bad))));
        }
    }

    [Fact]
    public void The_command_must_be_querydr_exactly()
    {
        foreach (var command in new[] { "refund", "QUERYDR", "querydr ", "pay", "" })
        {
            Assert.Equal(VnpayQueryDrRejection.CommandMismatch, Refused(Signed(R1With("Command", command))));
        }
    }

    [Fact]
    public void A_correctly_signed_response_for_another_merchant_reference_or_amount_is_refused_each_for_its_own_reason()
    {
        Assert.Equal(VnpayQueryDrRejection.MerchantMismatch, Refused(Signed(R1With("TmnCode", "OTHERTMN"))));
        Assert.Equal(VnpayQueryDrRejection.MerchantMismatch, Refused(Signed(R1With("TmnCode", "testtmn1"))));

        foreach (var txnRef in new[] { "bha0123456789abcdef0123456789abcde0", "bhafedcba9876543210fedcba9876543210", "BHA0123456789ABCDEF0123456789ABCDEF", "VNPAY123", "bha0123456789abcdef0123456789abcdef0" })
        {
            Assert.Equal(VnpayQueryDrRejection.ReferenceMismatch, Refused(Signed(R1With("TxnRef", txnRef))));
        }

        // the amount is whole VND x 100 as text: no rounding, no leading zero, no other scale
        foreach (var amount in new[] { "1500000", "150000100", "0150000000", "15000000", "1500000000", "1" })
        {
            Assert.Equal(VnpayQueryDrRejection.AmountMismatch, Refused(Signed(R1With("Amount", amount))));
        }

        Assert.Equal(VnpayQueryDrRejection.AmountMismatch, Refused(R1Json, E1 with { AmountVnd = 1_500_001 }));
        Assert.Equal(VnpayQueryDrRejection.MerchantMismatch, Refused(R1Json, E1 with { TmnCode = "OTHERTMN" }));
        Assert.Equal(VnpayQueryDrRejection.ReferenceMismatch, Refused(R1Json, E1 with { ProviderReference = "bha_fedcba9876543210fedcba9876543210" }));
    }

    [Fact]
    public void The_smallest_and_the_largest_amount_that_fit_vnp_amount_are_compared_exactly()
    {
        Assert.Equal(1, Accepted(Signed(R1With("Amount", "100")), E1 with { AmountVnd = 1 }).AmountVnd);
        Assert.Equal(9_999_999_999, Accepted(Signed(R1With("Amount", "999999999900")), E1 with { AmountVnd = 9_999_999_999 }).AmountVnd);
    }

    [Fact]
    public void Changing_any_one_signed_value_without_a_new_signature_is_a_signature_failure()
    {
        foreach (var name in Order)
        {
            var changed = R1();
            changed[name] += "1";

            Assert.True(VnpayQueryDrRejection.SignatureMismatch == Refused(Json(changed, R1Hash)), name);
        }

        // the same if a value is swapped for one of the other response's
        Assert.Equal(VnpayQueryDrRejection.SignatureMismatch, Refused(R1Json.Replace("\"NCB\"", "\"VNPAYQR\"")));
        Assert.Equal(VnpayQueryDrRejection.SignatureMismatch, Refused(R1Json.Replace(R1Hash, R2Hash)));
    }

    [Fact]
    public void A_wrong_key_a_wrong_order_and_the_pay_ipn_canonical_form_do_not_verify()
    {
        var fields = R1();
        Assert.Equal(VnpayQueryDrRejection.SignatureMismatch, Refused(Json(fields, Sign(fields, "OTHER_TEST_ONLY_FAKE_SECRET_01"))));

        var swapped = R1Data.Replace("|Query Success|TESTTMN1|", "|TESTTMN1|Query Success|");
        Assert.Equal(VnpayQueryDrRejection.SignatureMismatch, Refused(Json(fields, Hmac(swapped))));

        var canonical = string.Join('&', Order.OrderBy(name => "vnp_" + name, StringComparer.Ordinal).Select(name => "vnp_" + name + "=" + fields[name].Replace(' ', '+')));
        Assert.Equal(VnpayQueryDrRejection.SignatureMismatch, Refused(Json(fields, Hmac(canonical))));

        // the bytes of a different key are not the key: a verifier built on the wrong secret says so
        Assert.False(Verify(R1Json, out _, out var rejection, secret: "OTHER_TEST_ONLY_FAKE_SECRET_01"));
        Assert.Equal(VnpayQueryDrRejection.SignatureMismatch, rejection);
    }

    [Fact]
    public void A_missing_or_misshapen_signature_is_refused_before_anything_is_read()
    {
        Assert.Equal(VnpayQueryDrRejection.MissingSignature, Refused(Json(R1(), null)));
        Assert.Equal(VnpayQueryDrRejection.MissingSignature, Refused("{}"));

        foreach (var raw in new[] { "5", "null", "true", "[]", "{}" })
        {
            Assert.Equal(VnpayQueryDrRejection.MalformedSignature, Refused(Json(R1(), "x", new Dictionary<string, string>()).Replace("\"x\"", raw)));
        }

        var upper = R1Hash.ToUpperInvariant();
        foreach (var hash in new[] { "", "abc", R1Hash[..127], R1Hash + "0", upper, R1Hash[..127] + "g", " " + R1Hash[..127], R1Hash[..127] + "\u00e9" })
        {
            Assert.Equal(VnpayQueryDrRejection.MalformedSignature, Refused(Json(R1(), hash)));
        }

        Assert.NotEqual(R1Hash, upper);
        var flipped = (R1Hash[0] == 'd' ? 'e' : 'd') + R1Hash[1..];
        Assert.Equal(VnpayQueryDrRejection.SignatureMismatch, Refused(Json(R1(), flipped)));
    }

    [Fact]
    public void Every_signed_field_must_be_present_a_missing_key_is_not_an_empty_value()
    {
        foreach (var name in Order)
        {
            var fields = R1();
            fields.Remove(name);

            Assert.True(VnpayQueryDrRejection.MissingField == Refused(Json(fields, R1Hash)), name);
        }

        // an error-shaped answer with only a few fields cannot be authenticated, so it is not interpreted
        Assert.Equal(VnpayQueryDrRejection.MissingField, Refused("{\"vnp_ResponseId\":\"X1\",\"vnp_Command\":\"querydr\",\"vnp_ResponseCode\":\"91\",\"vnp_Message\":\"Transaction not found\",\"vnp_TmnCode\":\"TESTTMN1\",\"vnp_SecureHash\":\"" + R1Hash + "\"}"));
    }

    [Fact]
    public void Every_signed_value_must_be_a_json_string_and_is_never_turned_into_text()
    {
        foreach (var name in Order)
        {
            Assert.True(VnpayQueryDrRejection.MalformedField == Refused(Json(R1(), R1Hash, new Dictionary<string, string> { [name] = "5" })), name);
        }

        foreach (var raw in new[] { "null", "true", "false", "1.5", "{}", "[]", "[\"00\"]", "1500000" })
        {
            Assert.Equal(VnpayQueryDrRejection.MalformedField, Refused(Json(R1(), R1Hash, new Dictionary<string, string> { ["Amount"] = raw })));
            Assert.Equal(VnpayQueryDrRejection.MalformedField, Refused(Json(R1(), R1Hash, new Dictionary<string, string> { ["PromotionCode"] = raw })));
        }
    }

    [Fact]
    public void A_repeated_name_is_refused_even_with_the_same_value_or_another_spelling_or_case()
    {
        Assert.Equal(VnpayQueryDrRejection.DuplicateField, Refused(R1Json.Replace("\"vnp_Command\":\"querydr\"", "\"vnp_Command\":\"querydr\",\"vnp_Command\":\"querydr\"")));
        Assert.Equal(VnpayQueryDrRejection.DuplicateField, Refused(R1Json.Replace("\"vnp_Command\":\"querydr\"", "\"vnp_Command\":\"querydr\",\"vnp_Comman\\u0064\":\"querydr\"")));
        Assert.Equal(VnpayQueryDrRejection.DuplicateField, Refused(R1Json.Replace(",\"vnp_SecureHash\"", ",\"vnp_Other\":1,\"vnp_Other\":2,\"vnp_SecureHash\"")));
        Assert.Equal(VnpayQueryDrRejection.DuplicateField, Refused(R1Json.TrimEnd('}') + ",\"vnp_SecureHash\":\"" + R1Hash + "\"}"));

        Assert.Equal(VnpayQueryDrRejection.AmbiguousField, Refused(R1Json.Replace(",\"vnp_SecureHash\"", ",\"vnp_amount\":\"1\",\"vnp_SecureHash\"")));
        Assert.Equal(VnpayQueryDrRejection.AmbiguousField, Refused(R1Json.Replace(",\"vnp_SecureHash\"", ",\"VNP_SECUREHASH\":\"" + R1Hash + "\",\"vnp_SecureHash\"")));

        // a lone spelling of another case is just an unknown name, so the real field is missing
        Assert.Equal(VnpayQueryDrRejection.MissingField, Refused(R1Json.Replace("\"vnp_Amount\"", "\"vnp_amount\"")));
    }

    [Fact]
    public void A_pipe_in_any_signed_value_is_ambiguous_even_when_it_is_signed()
    {
        foreach (var name in Order)
        {
            Assert.True(VnpayQueryDrRejection.AmbiguousField == Refused(Json(R1With(name, "a|b"), R1Hash)), name);
        }

        // two different splits of the same text sign identically, which is why neither can be taken
        var first = R1With("Message", "x|y", "TmnCode", "z");
        var second = R1With("Message", "x", "TmnCode", "y|z");
        Assert.Equal(Sign(first), Sign(second));
        Assert.Equal(VnpayQueryDrRejection.AmbiguousField, Refused(Signed(first)));
        Assert.Equal(VnpayQueryDrRejection.AmbiguousField, Refused(Signed(second)));
    }

    [Fact]
    public void A_signed_value_with_a_control_non_ascii_or_astral_character_is_refused_and_never_encoded()
    {
        foreach (var message in new[] { "Query Succes\u00e9", "Query Success\n", "Query\tSuccess ok", "Query Success\u007f", "Query Succ\ud83d\ude00ess", "Query Success\u0000", "Truy v\u1ea5n th\u00e0nh c\u00f4ng" })
        {
            Assert.Equal(VnpayQueryDrRejection.MalformedField, Refused(Signed(R1With("Message", message))));
            Assert.Equal(VnpayQueryDrRejection.MalformedField, Refused(Signed(R1With("OrderInfo", message))));
        }

        // a lone surrogate, as a JSON escape and as a character of the text itself
        Assert.Equal(VnpayQueryDrRejection.MalformedField, Refused(R1Json.Replace("Query Success", "Query \\ud800 ok")));
        Assert.Equal(VnpayQueryDrRejection.MalformedJson, Refused(R1Json.Replace("Query Success", "Query \ud800 ok")));
        Assert.Equal(VnpayQueryDrRejection.MalformedJson, Refused("{\"\\ud800\":1}"));
    }

    [Fact]
    public void The_size_limit_is_an_application_limit_checked_on_both_sides_before_parsing()
    {
        var atLimit = R1Json + new string(' ', VnpayQueryDrResponseVerifier.MaxJsonLength - R1Json.Length);

        Assert.Equal(4096, VnpayQueryDrResponseVerifier.MaxJsonLength);
        Assert.Equal(4096, atLimit.Length);
        Assert.Equal("00", Accepted(atLimit).ResponseCode);
        Assert.Equal(VnpayQueryDrRejection.TooLarge, Refused(atLimit + " "));
        Assert.Equal(VnpayQueryDrRejection.TooLarge, Refused(new string('x', 1_000_000))); // not even parsed

        Assert.Equal(VnpayQueryDrRejection.MalformedJson, Refused(string.Empty));
        Assert.Equal(VnpayQueryDrRejection.MalformedJson, Refused("   "));
    }

    [Fact]
    public void Text_that_is_not_one_plain_json_object_is_malformed()
    {
        foreach (var json in new[] { "[]", "12", "null", "true", "\"x\"", "{", "{}}", "{} {}", "{\"a\":1,}", "{\"a\":}", "{'a':1}", "/**/{}", "{} // x", "{\"a\":1} x", "{\"vnp_x\":\"\\x\"}" })
        {
            Assert.True(VnpayQueryDrRejection.MalformedJson == Refused(json), json);
        }

        Assert.Equal(VnpayQueryDrRejection.MissingSignature, Refused("{}")); // an empty object is an object
    }

    [Fact]
    public void Trailing_text_a_byte_order_mark_and_deep_nesting_are_malformed()
    {
        Assert.Equal(VnpayQueryDrRejection.MalformedJson, Refused(R1Json + "x"));
        Assert.Equal(VnpayQueryDrRejection.MalformedJson, Refused("\ufeff" + R1Json));
        Assert.Equal(VnpayQueryDrRejection.MalformedJson, Refused(R1Json.Replace(",\"vnp_SecureHash\"", ",\"vnp_Deep\":{\"a\":{\"b\":{\"c\":{\"d\":1}}}},\"vnp_SecureHash\"")));
        Assert.Equal("00", Accepted(R1Json.Replace(",\"vnp_SecureHash\"", ",\"vnp_Deep\":{\"a\":{\"b\":{\"c\":1}}},\"vnp_SecureHash\"")).ResponseCode);
        Assert.Equal("00", Accepted(" \r\n\t" + R1Json + " \r\n").ResponseCode); // plain whitespace around the object is JSON
    }

    [Fact]
    public void Each_field_has_its_documented_length_and_characters_after_the_signature_is_checked()
    {
        var cases = new (string Name, string Value)[]
        {
            ("ResponseId", ""), ("ResponseId", new string('a', 33)), ("ResponseId", "6fd7af91-258b-4f32-a965-d1e1cfed61c8"), ("ResponseId", "a b"),
            ("Message", ""), ("Message", "too short"), ("Message", new string('m', 256)),
            ("TmnCode", "TESTTMN"), ("TmnCode", "TESTTMN12"), ("TmnCode", "TEST TMN"),
            ("TxnRef", ""), ("TxnRef", "bha_0123456789abcdef0123456789abcdef"), ("TxnRef", new string('a', 101)),
            ("Amount", ""), ("Amount", "12a"), ("Amount", "-5"), ("Amount", "1000000000000"), ("Amount", "1.5"), ("Amount", "150000000 "),
            ("BankCode", "NC"), ("BankCode", "N C B"), ("BankCode", new string('N', 21)),
            ("PayDate", "2026123123581"), ("PayDate", "202612312358120"), ("PayDate", "2026-12-31 23:5"), ("PayDate", "abcdefghijklmn"),
            ("TransactionType", "1"), ("TransactionType", "001"), ("TransactionStatus", "0"), ("TransactionStatus", "ab"),
            ("OrderInfo", ""), ("OrderInfo", new string('o', 256)),
            ("PromotionCode", "has space"), ("PromotionCode", "a_b"), ("PromotionCode", new string('p', 13)),
            ("PromotionAmount", "x1"), ("PromotionAmount", "-1"), ("PromotionAmount", "1234567890123"),
        };

        foreach (var (name, value) in cases)
        {
            Assert.True(VnpayQueryDrRejection.MalformedField == Refused(Signed(R1With(name, value))), name + " " + value.Length);
        }

        // the other side of every limit: the shortest and the longest value each rule allows
        var edges = R1();
        edges["ResponseId"] = new string('R', 32);
        edges["Message"] = new string('m', 255);
        edges["BankCode"] = new string('B', 20);
        edges["OrderInfo"] = new string('o', 255);
        edges["PromotionCode"] = new string('P', 12);
        edges["PromotionAmount"] = "123456789012";
        edges["TransactionNo"] = "123456789012345";
        Assert.Equal("123456789012345", Accepted(Signed(edges)).TransactionNo);

        var shortest = R1();
        shortest["ResponseId"] = "1";
        shortest["Message"] = "0123456789";
        shortest["BankCode"] = "ABC";
        shortest["OrderInfo"] = "q";
        shortest["PayDate"] = string.Empty;
        shortest["TransactionNo"] = "1";
        Assert.Null(Accepted(Signed(shortest)).PayDate);
    }

    [Fact]
    public void Free_text_may_hold_the_ascii_punctuation_the_docs_own_examples_use()
    {
        var fields = R1With("Message", "Query Success: ok, (1) - done.", "OrderInfo", "Nap 100K cho so dien thoai 0934998386 ~ !#$%&'*+/=?@[]^_`{}");

        Assert.Equal("00", Accepted(Signed(fields)).ResponseCode);
    }

    [Fact]
    public void An_invalid_expectation_or_secret_is_a_caller_error_that_names_no_value()
    {
        var badSecrets = new string?[] { null, "", "   ", "bad\u0001secret", "bad\nsecret" };
        foreach (var secret in badSecrets)
        {
            var error = Assert.ThrowsAny<ArgumentException>(() => VnpayQueryDrResponseVerifier.TryVerify(R1Json, E1, secret!, out _, out _));
            Assert.DoesNotContain("bad", error.Message, StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(secret))
            {
                Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal);
            }
        }

        foreach (var expected in new[]
                 {
                     E1 with { TmnCode = "" }, E1 with { TmnCode = "TESTTMN" }, E1 with { TmnCode = "TESTTMN12" }, E1 with { TmnCode = "TEST_MN1" }, E1 with { TmnCode = null! },
                     E1 with { ProviderReference = "" }, E1 with { ProviderReference = "bha0123456789abcdef0123456789abcdef" }, E1 with { ProviderReference = "BHA_0123456789ABCDEF0123456789ABCDEF" }, E1 with { ProviderReference = null! },
                     E1 with { AmountVnd = 0 }, E1 with { AmountVnd = -1 }, E1 with { AmountVnd = 10_000_000_000 }, E1 with { AmountVnd = long.MaxValue },
                 })
        {
            var error = Assert.ThrowsAny<ArgumentException>(() => VnpayQueryDrResponseVerifier.TryVerify(R1Json, expected, Secret, out _, out _));
            Assert.DoesNotContain(Secret, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("0123456789abcdef", error.Message, StringComparison.Ordinal);
        }

        Assert.Throws<ArgumentNullException>(() => VnpayQueryDrResponseVerifier.TryVerify(null!, E1, Secret, out _, out _));
        Assert.Throws<ArgumentNullException>(() => VnpayQueryDrResponseVerifier.TryVerify(R1Json, null!, Secret, out _, out _));
    }
}
