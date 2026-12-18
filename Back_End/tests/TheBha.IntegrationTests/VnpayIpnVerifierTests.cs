using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A6A, A1+A2: the offline contract of <see cref="VnpayIpnVerifier"/>. No database, no network, no real credential: the key and the merchant code are made up and the data is synthetic.
/// The three fixed vectors (A1) carry a hand-written canonical string and a digest that was computed OUTSIDE this code base, once with Python's hmac module and once with <c>openssl dgst -sha512 -hmac</c> (both agreed); neither the verifier nor the PAY builder made them.
/// The other cases sign with a small helper below that shares no code with the verifier.
/// </summary>
public sealed class VnpayIpnVerifierTests
{
    private const string Key = "TEST-ONLY-FAKE-KEY-0123456789abcdef";
    private const string Tmn = "TESTTMN1";
    private const string TxnRef = "bha0123456789abcdef0123456789abcdef";
    private const string Reference = "bha_0123456789abcdef0123456789abcdef";

    // Canonical text written by hand (PHP urlencode forms, names ascending) from the IPN example on pay.html; digest by Python hmac + openssl, key above.
    private const string V1Canonical = "vnp_Amount=1000000&vnp_BankCode=NCB&vnp_BankTranNo=VNP14226112&vnp_CardType=ATM&vnp_OrderInfo=Thanh+toan+don+hang+thoi+gian%3A+2023-12-07+17%3A00%3A44&vnp_PayDate=20231207170112&vnp_ResponseCode=00&vnp_TmnCode=TESTTMN1&vnp_TransactionNo=14226112&vnp_TransactionStatus=00&vnp_TxnRef=bha0123456789abcdef0123456789abcdef";
    private const string V1Hash = "ecd946fd07925dcbefa512a2201e8ccd3623a939ea4a5781c1b37e2eda791ecf64c599ca869689aacc735dd5b8b4e4f7e71fbeb28b72c266a44150a6365e2989";
    private const string V2Canonical = "vnp_Amount=25000000&vnp_BankCode=NCB&vnp_OrderInfo=BHA+hotel+booking+payment&vnp_ResponseCode=24&vnp_TmnCode=TESTTMN1&vnp_TransactionNo=0&vnp_TransactionStatus=02&vnp_TxnRef=bha0123456789abcdef0123456789abcdef";
    private const string V2Hash = "60f90cc535bf1c08ac1f5372f2bec37d02d06ca13a58c46fa5c6c1feb891ccfdb3a290f99594d20fdade59ed3907ec5642924602530b75c481a990fe26ed4a0a";
    private const string V3Canonical = "vnp_Amount=1000000&vnp_BankCode=NCB&vnp_OrderInfo=a%26b%3Dc%2Bd%25e%2Ff+%C3%B1&vnp_ResponseCode=00&vnp_TmnCode=TESTTMN1&vnp_TransactionNo=1&vnp_TransactionStatus=00&vnp_TxnRef=bha0123456789abcdef0123456789abcdef";
    private const string V3Hash = "e48e98a518c2038aa6171ab417be8faa5530313527283a7c4415e94db5eabd7132b4743b10987e4a5f1ab3ad2a22297824d09317bc26b4fedae9f1066edde9cf";

    /// <summary>Decodes a canonical text like a server would, once: '+' is a space, %XX are UTF-8 bytes.</summary>
    private static List<KeyValuePair<string, string>> Decode(string canonical) =>
        canonical.Split('&').Select(pair => pair.Split('=', 2)).Select(pair => KeyValuePair.Create(DecodeOnce(pair[0]), DecodeOnce(pair[1]))).ToList();

    private static string DecodeOnce(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));

    private static List<KeyValuePair<string, string>> Vector(string canonical, string hash) => [.. Decode(canonical), KeyValuePair.Create("vnp_SecureHash", hash)];

    /// <summary>A test-only signer for the structural cases: plain ASCII values, space = '+', everything else %XX.</summary>
    private static string Sign(IEnumerable<KeyValuePair<string, string>> pairs, string key = Key)
    {
        string Enc(string s) => Uri.EscapeDataString(s).Replace("%20", "+", StringComparison.Ordinal);
        var canonical = string.Join('&', pairs.Where(p => p.Key.StartsWith("vnp_", StringComparison.Ordinal) && p.Key != "vnp_SecureHash").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{Enc(p.Key)}={Enc(p.Value)}"));
        return Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static List<KeyValuePair<string, string>> Callback(Action<List<KeyValuePair<string, string>>>? change = null, string key = Key)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("vnp_Amount", "1000000"),
            new("vnp_BankCode", "NCB"),
            new("vnp_OrderInfo", "BHA hotel booking payment"),
            new("vnp_ResponseCode", "00"),
            new("vnp_TmnCode", Tmn),
            new("vnp_TransactionNo", "14226112"),
            new("vnp_TransactionStatus", "00"),
            new("vnp_TxnRef", TxnRef),
        };
        change?.Invoke(fields);
        fields.Add(new("vnp_SecureHash", Sign(fields, key)));
        return fields;
    }

    private static void Set(List<KeyValuePair<string, string>> fields, string name, string? value)
    {
        fields.RemoveAll(f => f.Key == name);
        if (value is not null)
        {
            fields.Add(new(name, value));
        }
    }

    private static VnpayIpnRejection Refused(IReadOnlyList<KeyValuePair<string, string>> query, string tmn = Tmn, string key = Key)
    {
        Assert.False(VnpayIpnVerifier.TryVerify(query, tmn, key, out var callback, out var rejection));
        Assert.Null(callback);
        return rejection;
    }

    private static VnpayIpnCallback Verified(IReadOnlyList<KeyValuePair<string, string>> query)
    {
        Assert.True(VnpayIpnVerifier.TryVerify(query, Tmn, Key, out var callback, out _));
        return callback!;
    }

    // ---- A1: fixed vectors -------------------------------------------------------------------------------------------------

    [Fact]
    public void The_documented_example_shape_verifies_and_is_read_without_any_conversion()
    {
        var callback = Verified(Vector(V1Canonical, V1Hash));

        Assert.Equal(new VnpayIpnCallback(Reference, Tmn, 10_000, "00", "00", "14226112", "20231207170112"), callback);
    }

    [Fact]
    public void A_failed_payment_without_a_pay_date_verifies_and_keeps_its_own_codes()
    {
        var callback = Verified(Vector(V2Canonical, V2Hash));

        Assert.Equal(new VnpayIpnCallback(Reference, Tmn, 250_000, "24", "02", "0", null), callback); // a cancelled payment: its own codes, a provider number, no PayDate
    }

    [Fact]
    public void Reserved_characters_and_utf8_in_a_value_are_encoded_the_way_the_vector_was_signed()
    {
        Assert.Equal("a&b=c+d%e/f ñ", Vector(V3Canonical, V3Hash).Single(f => f.Key == "vnp_OrderInfo").Value); // the input really holds the decoded text
        Assert.Equal(Reference, Verified(Vector(V3Canonical, V3Hash)).ProviderReference);
    }

    [Fact]
    public void The_order_of_the_fields_and_foreign_parameters_do_not_change_the_verdict()
    {
        var baseline = Vector(V1Canonical, V1Hash);
        var reversed = Enumerable.Reverse(baseline).ToList();
        var rotated = baseline.Skip(4).Concat(baseline.Take(4)).ToList();
        var noisy = new List<KeyValuePair<string, string>> { new("utm_source", "x"), new("utm_source", "y"), new("VNP_Amount", "1"), new("vnp", "1") };
        noisy.AddRange(baseline);

        foreach (var query in new[] { baseline, reversed, rotated, noisy })
        {
            Assert.Equal(10_000, Verified(query).AmountVnd);
        }
    }

    [Fact]
    public void The_input_list_is_not_changed()
    {
        var query = Vector(V1Canonical, V1Hash);
        var before = query.ToArray();

        Verified(query);

        Assert.Equal(before, query.ToArray());
    }

    // ---- A2: signature ------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_wrong_key_is_a_mismatch()
    {
        Assert.Equal(VnpayIpnRejection.SignatureMismatch, Refused(Vector(V1Canonical, V1Hash), key: "TEST-ONLY-OTHER-KEY-0123456789"));
    }

    [Fact]
    public void Changing_any_one_signed_value_is_a_mismatch()
    {
        var baseline = Vector(V1Canonical, V1Hash);
        foreach (var index in Enumerable.Range(0, baseline.Count).Where(i => baseline[i].Key != "vnp_SecureHash"))
        {
            var tampered = baseline.ToList();
            tampered[index] = KeyValuePair.Create(baseline[index].Key, baseline[index].Value + "0");

            var reason = Refused(tampered);

            Assert.True(reason is VnpayIpnRejection.SignatureMismatch, $"{baseline[index].Key}: {reason}");
        }
    }

    [Fact]
    public void Adding_or_removing_a_signed_field_is_a_mismatch()
    {
        var baseline = Vector(V1Canonical, V1Hash);

        Assert.Equal(VnpayIpnRejection.SignatureMismatch, Refused([.. baseline, new("vnp_Extra", "1")]));
        Assert.Equal(VnpayIpnRejection.SignatureMismatch, Refused(baseline.Where(f => f.Key != "vnp_BankCode").ToList()));
    }

    [Fact]
    public void A_field_that_only_differs_by_case_is_neither_folded_nor_read()
    {
        var baseline = Vector(V1Canonical, V1Hash);
        var renamed = baseline.Select(f => f.Key == "vnp_Amount" ? KeyValuePair.Create("VNP_Amount", f.Value) : f).ToList(); // no longer starts with the exact prefix: ignored, so the amount is missing
        var lower = baseline.Select(f => f.Key == "vnp_TxnRef" ? KeyValuePair.Create("vnp_txnref", f.Value) : f).ToList(); // still a vnp_ field, but another name than the signed one

        Assert.Equal(VnpayIpnRejection.SignatureMismatch, Refused(renamed));
        Assert.Equal(VnpayIpnRejection.SignatureMismatch, Refused(lower));
        Assert.Equal(VnpayIpnRejection.MissingField, Refused(Callback(f => Set(f, "vnp_Amount", null)))); // a correctly signed callback without an amount
    }

    [Fact]
    public void A_missing_or_empty_signature_is_refused_before_anything_else()
    {
        Assert.Equal(VnpayIpnRejection.MissingSignature, Refused(Vector(V1Canonical, V1Hash).Where(f => f.Key != "vnp_SecureHash").ToList()));
        Assert.Equal(VnpayIpnRejection.MalformedSignature, Refused(Vector(V1Canonical, string.Empty)));
    }

    [Fact]
    public void A_signature_of_the_wrong_length_or_alphabet_is_malformed()
    {
        Assert.Equal(VnpayIpnRejection.MalformedSignature, Refused(Vector(V1Canonical, V1Hash[..127])));
        Assert.Equal(VnpayIpnRejection.MalformedSignature, Refused(Vector(V1Canonical, V1Hash + "0")));
        Assert.Equal(VnpayIpnRejection.MalformedSignature, Refused(Vector(V1Canonical, new string('g', 128))));
        Assert.Equal(VnpayIpnRejection.MalformedSignature, Refused(Vector(V1Canonical, "0")));
    }

    [Fact]
    public void A_signature_in_upper_case_or_padded_is_malformed_and_never_folded()
    {
        Assert.Equal(VnpayIpnRejection.MalformedSignature, Refused(Vector(V1Canonical, V1Hash.ToUpperInvariant())));
        Assert.Equal(VnpayIpnRejection.MalformedSignature, Refused(Vector(V1Canonical, " " + V1Hash[1..])));
        Assert.Equal(VnpayIpnRejection.MalformedSignature, Refused(Vector(V1Canonical, V1Hash[..127] + "\n")));
    }

    [Fact]
    public void A_repeated_field_is_refused_even_when_both_values_are_equal()
    {
        var baseline = Vector(V1Canonical, V1Hash);
        foreach (var name in baseline.Select(f => f.Key).ToList())
        {
            var repeated = baseline.ToList();
            repeated.Add(KeyValuePair.Create(name, baseline.First(f => f.Key == name).Value));

            Assert.Equal(VnpayIpnRejection.DuplicateField, Refused(repeated));
        }

        var otherValue = baseline.ToList();
        otherValue.Add(new("vnp_TxnRef", "bha" + new string('f', 32)));
        Assert.Equal(VnpayIpnRejection.DuplicateField, Refused(otherValue));
    }

    [Fact]
    public void The_hash_type_field_is_refused_whether_or_not_it_is_signed()
    {
        Assert.Equal(VnpayIpnRejection.AmbiguousField, Refused(Callback(f => f.Add(new("vnp_SecureHashType", "HmacSHA512")))));
        Assert.Equal(VnpayIpnRejection.AmbiguousField, Refused([.. Vector(V1Canonical, V1Hash), new("vnp_SecureHashType", "HmacSHA512")]));
    }

    [Theory]
    [InlineData("vnp_CardType", "")]
    [InlineData("vnp_OrderInfo", "pay~now")]
    [InlineData("vnp_OrderInfo", "wow!")]
    [InlineData("vnp_OrderInfo", "a*b")]
    [InlineData("vnp_OrderInfo", "it's")]
    [InlineData("vnp_OrderInfo", "(x)")]
    public void An_empty_value_or_a_character_the_documented_encoders_disagree_on_is_refused_even_when_correctly_signed(string name, string value)
    {
        Assert.Equal(VnpayIpnRejection.AmbiguousField, Refused(Callback(f => Set(f, name, value))));
    }

    [Fact]
    public void A_value_that_cannot_be_turned_into_utf8_is_refused_even_when_correctly_signed()
    {
        var query = Callback(f => Set(f, "vnp_OrderInfo", "x"));
        var index = query.FindIndex(f => f.Key == "vnp_OrderInfo");
        query[index] = KeyValuePair.Create("vnp_OrderInfo", "bad" + '\ud800' + "text"); // a lone surrogate; the signature is not even reached

        Assert.Equal(VnpayIpnRejection.AmbiguousField, Refused(query));
    }

    [Fact]
    public void A_foreign_field_name_with_a_character_the_encoders_disagree_on_is_refused()
    {
        Assert.Equal(VnpayIpnRejection.AmbiguousField, Refused(Callback(f => f.Add(new("vnp_x~", "1")))));
    }

    // ---- A2: merchant, reference, amount, codes ----------------------------------------------------------------------------

    [Fact]
    public void A_valid_signature_for_another_merchant_is_refused()
    {
        Assert.Equal(VnpayIpnRejection.MerchantMismatch, Refused(Callback(f => Set(f, "vnp_TmnCode", "OTHERTMN"))));
        Assert.Equal(VnpayIpnRejection.MerchantMismatch, Refused(Callback(f => Set(f, "vnp_TmnCode", "testtmn1")))); // no case folding
        Assert.Equal(VnpayIpnRejection.MerchantMismatch, Refused(Vector(V1Canonical, V1Hash), tmn: "TESTTMN2"));
    }

    [Fact]
    public void A_signed_callback_without_a_merchant_or_a_required_field_is_refused()
    {
        foreach (var name in new[] { "vnp_TmnCode", "vnp_TxnRef", "vnp_Amount", "vnp_ResponseCode", "vnp_TransactionStatus", "vnp_TransactionNo", "vnp_BankCode", "vnp_OrderInfo" })
        {
            Assert.Equal(VnpayIpnRejection.MissingField, Refused(Callback(f => Set(f, name, null))));
        }
    }

    [Theory]
    [InlineData("vnp_BankCode")]
    [InlineData("vnp_OrderInfo")]
    [InlineData("vnp_TransactionNo")]
    public void A_correctly_signed_callback_without_one_of_the_three_required_fields_is_refused_for_every_outcome(string missing)
    {
        foreach (var (responseCode, status) in new[] { ("00", "00"), ("24", "02"), ("07", "00"), ("99", "99") })
        {
            var query = Callback(f => { Set(f, "vnp_ResponseCode", responseCode); Set(f, "vnp_TransactionStatus", status); Set(f, missing, null); });

            Assert.DoesNotContain(query, f => f.Key == missing);
            Assert.Equal(Sign(query.Where(f => f.Key != "vnp_SecureHash")), query.Single(f => f.Key == "vnp_SecureHash").Value); // the signature was recomputed over what is left, so only the contract can refuse it
            Assert.Equal(VnpayIpnRejection.MissingField, Refused(query));
        }
    }

    [Theory]
    [InlineData("vnp_BankCode")]
    [InlineData("vnp_OrderInfo")]
    [InlineData("vnp_TransactionNo")]
    public void A_correctly_signed_callback_with_an_empty_required_field_is_refused(string name)
    {
        Assert.Equal(VnpayIpnRejection.AmbiguousField, Refused(Callback(f => Set(f, name, string.Empty))));
    }

    [Fact]
    public void Refusals_never_carry_the_callback_data()
    {
        var query = Callback(f => Set(f, "vnp_TransactionNo", null));
        var reason = Refused(query);

        var text = reason.ToString();
        foreach (var value in query.Select(f => f.Value).Where(v => v.Length > 3))
        {
            Assert.DoesNotContain(value, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(Key, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bha_0123456789abcdef0123456789abcdef")] // the S2 form, not the VNPAY form
    [InlineData("bha0123456789ABCDEF0123456789abcdef")]
    [InlineData("bha0123456789abcdef0123456789abcde")]
    [InlineData("bha0123456789abcdef0123456789abcdef0")]
    [InlineData(" bha0123456789abcdef0123456789abcdef")]
    [InlineData("bha0123456789abcdef0123456789abcdef\n")]
    [InlineData("166117")] // the documentation's own example reference
    [InlineData("xyz0123456789abcdef0123456789abcdef")]
    public void A_reference_that_does_not_map_back_is_refused(string txnRef)
    {
        Assert.Equal(VnpayIpnRejection.MalformedReference, Refused(Callback(f => Set(f, "vnp_TxnRef", txnRef))));
    }

    [Theory]
    [InlineData("100", 1L)]
    [InlineData("1000000", 10_000L)]
    [InlineData("999999999900", 9_999_999_999L)] // the largest 12-digit multiple of 100
    public void The_amount_is_read_as_whole_vnd_after_dividing_by_one_hundred(string amount, long expectedVnd)
    {
        Assert.Equal(expectedVnd, Verified(Callback(f => Set(f, "vnp_Amount", amount))).AmountVnd);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("00")]
    [InlineData("99")] // below one VND
    [InlineData("150")] // not a whole number of VND
    [InlineData("10050")]
    [InlineData("0100")] // leading zero
    [InlineData("-100")]
    [InlineData("+100")]
    [InlineData(" 100")]
    [InlineData("100 ")]
    [InlineData("100.00")]
    [InlineData("1,000")]
    [InlineData("1e4")]
    [InlineData("１００")] // full-width digits
    [InlineData("abc")]
    [InlineData("1000000000000")] // 13 digits: past Numeric[1,12]
    [InlineData("99999999999999999999")]
    public void An_amount_that_is_malformed_or_not_a_whole_vnd_is_refused_without_rounding(string amount)
    {
        var reason = Refused(Callback(f => Set(f, "vnp_Amount", amount)));

        Assert.True(reason is VnpayIpnRejection.MalformedAmount or VnpayIpnRejection.AmbiguousField, reason.ToString()); // an empty value is refused earlier, as ambiguous
    }

    [Theory]
    [InlineData("00", "00")]
    [InlineData("00", "02")]
    [InlineData("02", "00")]
    [InlineData("07", "00")]
    [InlineData("24", "02")]
    [InlineData("99", "99")]
    [InlineData("75", "01")]
    public void Every_combination_of_codes_is_kept_as_sent_and_nothing_is_concluded_from_it(string responseCode, string status)
    {
        var callback = Verified(Callback(f => { Set(f, "vnp_ResponseCode", responseCode); Set(f, "vnp_TransactionStatus", status); }));

        Assert.Equal(responseCode, callback.ResponseCode);
        Assert.Equal(status, callback.TransactionStatus);
        Assert.Equal(10_000, callback.AmountVnd);
        Assert.Equal(Reference, callback.ProviderReference);
    }

    [Theory]
    [InlineData("vnp_ResponseCode", "0")]
    [InlineData("vnp_ResponseCode", "000")]
    [InlineData("vnp_ResponseCode", "0a")]
    [InlineData("vnp_ResponseCode", " 0")]
    [InlineData("vnp_TransactionStatus", "1")]
    [InlineData("vnp_TransactionStatus", "ab")]
    [InlineData("vnp_TransactionNo", "1234567890123456")]
    [InlineData("vnp_TransactionNo", "12a")]
    [InlineData("vnp_TransactionNo", "-1")]
    [InlineData("vnp_TransactionNo", " 1")]
    [InlineData("vnp_TransactionNo", "1\n")]
    [InlineData("vnp_TransactionNo", "１２")]
    [InlineData("vnp_PayDate", "2023120717011")]
    [InlineData("vnp_PayDate", "202312071701120")]
    [InlineData("vnp_PayDate", "2023-12-07 17:0")]
    public void A_code_number_or_date_in_a_shape_the_table_does_not_allow_is_refused(string name, string value)
    {
        Assert.Equal(VnpayIpnRejection.MalformedField, Refused(Callback(f => Set(f, name, value))));
    }

    [Fact]
    public void The_provider_number_is_kept_as_text_and_the_pay_date_is_not_converted()
    {
        var callback = Verified(Callback(f => { Set(f, "vnp_TransactionNo", "000000000000001"); Set(f, "vnp_PayDate", "20231207170112"); }));

        Assert.Equal("000000000000001", callback.TransactionNo); // leading zeros survive: it is text
        Assert.Equal("20231207170112", callback.PayDate); // vendor form, no time zone applied
        Assert.Null(Verified(Callback(f => Set(f, "vnp_PayDate", null))).PayDate); // the one optional field of the three the reader returns
        Assert.Equal("14226112", Verified(Callback()).TransactionNo);
    }

    // ---- hygiene -------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_bad_key_or_merchant_argument_is_a_caller_error_that_never_echoes_the_key()
    {
        var query = Vector(V1Canonical, V1Hash);
        const string secretLooking = "TEST-ONLY-BAD\nKEY-should-not-show";

        foreach (var key in new[] { "", "   ", secretLooking })
        {
            var ex = Assert.Throws<ArgumentException>(() => VnpayIpnVerifier.TryVerify(query, Tmn, key, out _, out _));
            Assert.DoesNotContain("should-not-show", ex.Message, StringComparison.Ordinal);
        }

        foreach (var tmn in new[] { "", "SHORT", "TOOLONG123", "TEST TMN" })
        {
            Assert.Throws<ArgumentException>(() => VnpayIpnVerifier.TryVerify(query, tmn, Key, out _, out _));
        }

        Assert.Throws<ArgumentNullException>(() => VnpayIpnVerifier.TryVerify(null!, Tmn, Key, out _, out _));
    }

    [Fact]
    public void The_verified_data_prints_nothing_and_carries_no_payment_verdict()
    {
        var callback = Verified(Vector(V1Canonical, V1Hash));

        var text = callback.ToString();
        Assert.Equal("VnpayIpnCallback { }", text); // a record with PrintMembers off prints only its braces
        foreach (var secret in new[] { Reference, TxnRef, V1Hash, Key, "14226112", "20231207170112" })
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }

        var names = typeof(VnpayIpnCallback).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.DeclaringType == typeof(VnpayIpnCallback)).Select(p => p.Name).Order().ToArray();
        Assert.Equal(["AmountVnd", "PayDate", "ProviderReference", "ResponseCode", "TmnCode", "TransactionNo", "TransactionStatus"], names);
    }

    [Fact]
    public void The_verifier_is_pure_it_holds_no_state_and_reaches_for_no_other_service()
    {
        Assert.True(typeof(VnpayIpnVerifier).IsAbstract && typeof(VnpayIpnVerifier).IsSealed); // a static class
        Assert.Empty(typeof(VnpayIpnVerifier).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Where(f => !f.IsLiteral && !f.IsInitOnly));
        Assert.Equal(["TryVerify"], typeof(VnpayIpnVerifier).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name).ToArray());
    }
}
