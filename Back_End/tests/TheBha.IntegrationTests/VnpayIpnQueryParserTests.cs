using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A6B-1: the offline contract of <see cref="VnpayIpnQueryParser"/>. No database, no network, no real credential. The two end-to-end cases feed a raw query to the PR17A6A verifier; their canonical text and digests are the fixed vectors of
/// <c>VnpayIpnVerifierTests</c>, computed outside this code base (Python hmac and openssl, fake key), not by the parser or the verifier.
/// </summary>
public sealed class VnpayIpnQueryParserTests
{
    private const string Key = "TEST-ONLY-FAKE-KEY-0123456789abcdef";
    private const string Tmn = "TESTTMN1";
    private const string V1Query = "vnp_Amount=1000000&vnp_BankCode=NCB&vnp_BankTranNo=VNP14226112&vnp_CardType=ATM&vnp_OrderInfo=Thanh+toan+don+hang+thoi+gian%3A+2023-12-07+17%3A00%3A44&vnp_PayDate=20231207170112&vnp_ResponseCode=00&vnp_TmnCode=TESTTMN1&vnp_TransactionNo=14226112&vnp_TransactionStatus=00&vnp_TxnRef=bha0123456789abcdef0123456789abcdef";
    private const string V1Hash = "ecd946fd07925dcbefa512a2201e8ccd3623a939ea4a5781c1b37e2eda791ecf64c599ca869689aacc735dd5b8b4e4f7e71fbeb28b72c266a44150a6365e2989";
    private const string V3Query = "vnp_Amount=1000000&vnp_BankCode=NCB&vnp_OrderInfo=a%26b%3Dc%2Bd%25e%2Ff+%C3%B1&vnp_ResponseCode=00&vnp_TmnCode=TESTTMN1&vnp_TransactionNo=1&vnp_TransactionStatus=00&vnp_TxnRef=bha0123456789abcdef0123456789abcdef";
    private const string V3Hash = "e48e98a518c2038aa6171ab417be8faa5530313527283a7c4415e94db5eabd7132b4743b10987e4a5f1ab3ad2a22297824d09317bc26b4fedae9f1066edde9cf";

    private static IReadOnlyList<KeyValuePair<string, string>> Parsed(string raw)
    {
        Assert.True(VnpayIpnQueryParser.TryParse(raw, out var pairs, out var failure), failure.ToString());
        return pairs!;
    }

    private static VnpayIpnQueryFailure Refused(string? raw)
    {
        Assert.False(VnpayIpnQueryParser.TryParse(raw, out var pairs, out var failure));
        Assert.Null(pairs); // all or nothing
        return failure;
    }

    private static string Flat(IReadOnlyList<KeyValuePair<string, string>> pairs) => string.Join("|", pairs.Select(p => $"{p.Key}={p.Value}"));

    // ---- shape of the input -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("?")]
    [InlineData("a=1")] // no leading '?'
    [InlineData("&a=1")]
    [InlineData("https://shop.example.test/ipn?a=1")] // a full URL is not the input
    public void A_missing_or_misshaped_start_is_malformed(string? raw)
    {
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused(raw));
    }

    [Fact]
    public void A_second_question_mark_is_an_ordinary_raw_character_of_the_name()
    {
        Assert.Equal("?a=1", Flat(Parsed("??a=1")));
    }

    [Fact]
    public void The_pairs_keep_their_order_their_case_and_every_repeat()
    {
        var pairs = Parsed("?b=2&A=1&a=3&b=2&b=4");

        Assert.Equal("b=2|A=1|a=3|b=2|b=4", Flat(pairs));
    }

    [Fact]
    public void A_name_that_only_becomes_equal_after_decoding_is_kept_twice()
    {
        var pairs = Parsed("?vnp_Amount=100&vnp_%41mount=100");

        Assert.Equal(2, pairs.Count);
        Assert.All(pairs, p => Assert.Equal("vnp_Amount", p.Key));
    }

    [Fact]
    public void The_first_equals_sign_splits_and_a_later_one_belongs_to_the_value()
    {
        Assert.Equal("a=b=c=", Flat(Parsed("?a=b=c=")));
        Assert.Equal("a==", Flat(Parsed("?a==")));
    }

    [Fact]
    public void An_empty_value_is_kept_for_the_verifier_to_judge()
    {
        Assert.Equal("a=|b=2|c=", Flat(Parsed("?a=&b=2&c=")));
    }

    [Theory]
    [InlineData("?=1")] // empty name
    [InlineData("?a")] // no '='
    [InlineData("?a=1&")] // empty trailing segment
    [InlineData("?&a=1")] // empty leading segment
    [InlineData("?a=1&&b=2")] // empty segment in the middle
    [InlineData("?a=1&b")] // a later segment without '='
    [InlineData("?a=1&=2")] // a later empty name
    [InlineData("?&")]
    public void An_empty_segment_a_segment_without_equals_or_an_empty_name_is_malformed(string raw)
    {
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused(raw));
    }

    [Fact]
    public void A_failure_after_a_valid_pair_returns_no_pair_at_all()
    {
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused("?a=1&b=2&c=%ZZ"));
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused("?a=1&b=2&c"));
    }

    // ---- raw characters ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("?a=1 b")] // raw space
    [InlineData("?a=1\tb")]
    [InlineData("?a=1\nb")]
    [InlineData("?a=1\rb")]
    [InlineData("?a=1\u0000b")]
    [InlineData("?a=1\u007fb")]
    [InlineData("?a=1#frag")] // raw '#'
    [InlineData("?a=ñ")] // raw non-ASCII
    [InlineData("?a=1\u0085b")]
    [InlineData("?ñ=1")]
    [InlineData("?a=1\n")] // a trailing line feed
    public void A_raw_space_control_character_hash_or_non_ascii_character_is_malformed(string raw)
    {
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused(raw));
    }

    [Fact]
    public void A_raw_emoji_is_malformed()
    {
        // Kept out of the theory above: a theory row is named after its data, and the gate that compares what the build lists with what ran needs ASCII names.
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused("?a=1\ud83d\ude00")); // U+1F600, a surrogate pair in the string passed to the parser
    }

    [Fact]
    public void Unicode_arrives_only_as_percent_encoded_utf8()
    {
        Assert.Equal("a=ñ", Flat(Parsed("?a=%C3%B1")));
        Assert.Equal("a=\ud83d\ude00", Flat(Parsed("?a=%F0%9F%98%80"))); // four bytes, one scalar
        Assert.Equal("ñ=1", Flat(Parsed("?%C3%B1=1"))); // names are decoded like values
    }

    // ---- decoding ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void Plus_is_a_space_and_an_escaped_plus_is_a_plus()
    {
        Assert.Equal("a=x y", Flat(Parsed("?a=x+y")));
        Assert.Equal("a=x+y", Flat(Parsed("?a=x%2By")));
        Assert.Equal("a=x+y", Flat(Parsed("?a=x%2by"))); // either hex case
        Assert.Equal("a b=1", Flat(Parsed("?a+b=1"))); // a name is decoded like a value, and not trimmed
        Assert.Equal("a= ", Flat(Parsed("?a=+"))); // a value of one space is kept
    }

    [Fact]
    public void A_value_is_decoded_exactly_once()
    {
        Assert.Equal("a=%2B", Flat(Parsed("?a=%252B")));
        Assert.Equal("a=%", Flat(Parsed("?a=%25")));
        Assert.Equal("a=%41", Flat(Parsed("?a=%2541")));
    }

    [Fact]
    public void An_escaped_ampersand_and_equals_stay_inside_their_value()
    {
        Assert.Equal("a=b&c", Flat(Parsed("?a=b%26c")));
        Assert.Equal("a=b=c", Flat(Parsed("?a=b%3Dc")));
        Assert.Equal("a&b=c=d", Flat(Parsed("?a%26b=c%3Dd")));
    }

    [Theory]
    [InlineData("?a=%")]
    [InlineData("?a=%2")]
    [InlineData("?a=%G1")]
    [InlineData("?a=%1G")]
    [InlineData("?a=%%41")]
    [InlineData("?a=1%")]
    [InlineData("?%=1")]
    public void A_truncated_or_non_hex_percent_escape_is_malformed(string raw)
    {
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused(raw));
    }

    [Theory]
    [InlineData("?a=%C3")] // truncated sequence
    [InlineData("?a=%FF")]
    [InlineData("?a=%80")] // a continuation byte alone
    [InlineData("?a=%C0%AF")] // overlong
    [InlineData("?a=%ED%A0%80")] // an encoded lone surrogate
    [InlineData("?a=%F4%90%80%80")] // past U+10FFFF
    [InlineData("?%FF=1")]
    public void Text_that_is_not_strict_utf8_is_malformed(string raw)
    {
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused(raw));
    }

    [Theory]
    [InlineData("?a=%00")]
    [InlineData("?a=%0A")]
    [InlineData("?a=%0D")]
    [InlineData("?a=%09")]
    [InlineData("?a=%7F")]
    [InlineData("?a=%C2%85")] // a C1 control
    [InlineData("?%0A=1")]
    [InlineData("?a=x%00y")]
    public void A_control_character_after_decoding_is_malformed(string raw)
    {
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused(raw));
    }

    [Fact]
    public void Nothing_is_trimmed_normalised_or_re_cased()
    {
        Assert.Equal("a=  x ", Flat(Parsed("?a=++x+")));
        Assert.Equal("a=e\u0301", Flat(Parsed("?a=e%CC%81"))); // a combining mark stays as sent: no NFC
        Assert.Equal("VNP_Amount=1|vnp_amount=2", Flat(Parsed("?VNP_Amount=1&vnp_amount=2")));
    }

    // ---- limits ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_size_limit_is_4096_bytes_after_the_question_mark()
    {
        var atLimit = "a=" + new string('x', VnpayIpnQueryParser.MaxQueryLength - 2);
        var overLimit = atLimit + "x";

        Assert.Equal(4096, atLimit.Length);
        Assert.Equal(4094, Parsed("?" + atLimit).Single().Value.Length); // exactly at the limit is accepted
        Assert.Equal(VnpayIpnQueryFailure.TooLarge, Refused("?" + overLimit));
    }

    [Fact]
    public void The_pair_limit_is_64()
    {
        string Pairs(int count) => "?" + string.Join('&', Enumerable.Range(0, count).Select(i => $"n{i}=v"));

        Assert.Equal(64, Parsed(Pairs(64)).Count);
        Assert.Equal(VnpayIpnQueryFailure.TooLarge, Refused(Pairs(65)));
    }

    [Fact]
    public void The_size_limit_is_checked_before_the_characters_and_the_pair_count_after_them()
    {
        // Over the size AND with a bad character: the size decides, before any character is looked at.
        Assert.Equal(VnpayIpnQueryFailure.TooLarge, Refused("?a=" + new string('x', 4094) + " "));

        // Over the pair limit AND with a bad raw character anywhere: the single pass reports the character (Malformed), never a partial result.
        var raw = "?" + string.Join('&', Enumerable.Range(0, 65).Select(i => $"n{i}=v")) + "&z=ñ";
        Assert.Equal(VnpayIpnQueryFailure.Malformed, Refused(raw));

        // 65 empty segments are 65 pairs: too many, whatever they hold.
        Assert.Equal(VnpayIpnQueryFailure.TooLarge, Refused("?" + new string('&', 64)));
    }

    [Fact]
    public void A_failure_names_only_its_kind_and_never_carries_the_input()
    {
        const string secretLooking = "SECRET-VALUE-9f3a";

        foreach (var raw in new[] { "?" + secretLooking + "=%ZZ", "?a=" + secretLooking + new string('x', 5000) })
        {
            Assert.False(VnpayIpnQueryParser.TryParse(raw, out var pairs, out var failure));
            Assert.Null(pairs);
            Assert.DoesNotContain(secretLooking, failure.ToString(), StringComparison.Ordinal);
        }

        Assert.Equal(["Malformed", "TooLarge"], Enum.GetNames<VnpayIpnQueryFailure>().Order().ToArray());
    }

    [Fact]
    public void The_parser_is_a_pure_static_class_with_one_entry_point()
    {
        Assert.True(typeof(VnpayIpnQueryParser).IsAbstract && typeof(VnpayIpnQueryParser).IsSealed);
        Assert.Equal(["TryParse"], typeof(VnpayIpnQueryParser).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly).Select(m => m.Name).ToArray());
    }

    // ---- raw query -> verifier ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_signed_raw_query_goes_through_the_parser_to_the_verifier()
    {
        var raw = "?" + V1Query + "&vnp_SecureHash=" + V1Hash;

        Assert.True(VnpayIpnVerifier.TryVerify(Parsed(raw), Tmn, Key, out var callback, out var rejection), rejection.ToString());
        Assert.Equal(new VnpayIpnCallback("bha_0123456789abcdef0123456789abcdef", Tmn, 10_000, "00", "00", "14226112", "20231207170112"), callback);
    }

    [Fact]
    public void The_order_of_the_wire_fields_and_a_foreign_parameter_do_not_change_the_verdict()
    {
        var fields = (V1Query + "&vnp_SecureHash=" + V1Hash).Split('&');
        var raw = "?utm_source=x&" + string.Join('&', fields.Reverse()) + "&utm_source=y";

        Assert.True(VnpayIpnVerifier.TryVerify(Parsed(raw), Tmn, Key, out var callback, out _));
        Assert.Equal(10_000, callback!.AmountVnd);
    }

    [Fact]
    public void Reserved_characters_and_utf8_reach_the_verifier_as_the_vector_was_signed()
    {
        var raw = "?" + V3Query + "&vnp_SecureHash=" + V3Hash;

        Assert.Equal("a&b=c+d%e/f ñ", Parsed(raw).Single(p => p.Key == "vnp_OrderInfo").Value);
        Assert.True(VnpayIpnVerifier.TryVerify(Parsed(raw), Tmn, Key, out _, out var rejection), rejection.ToString());
    }

    [Fact]
    public void A_value_decoded_twice_would_not_verify_so_the_parser_decodes_once()
    {
        // The vector's value contains "%25" (a percent sign). Decoding twice would turn "%e" into a failure or a different text; once keeps what was signed.
        var raw = "?" + V3Query + "&vnp_SecureHash=" + V3Hash;
        var once = Parsed(raw).Single(p => p.Key == "vnp_OrderInfo").Value;

        Assert.Contains("%e", once, StringComparison.Ordinal);
    }

    [Fact]
    public void Names_that_collide_after_decoding_are_kept_and_the_verifier_refuses_them()
    {
        var raw = "?" + V1Query + "&vnp_%41mount=1000000&vnp_SecureHash=" + V1Hash;
        var pairs = Parsed(raw);

        Assert.Equal(2, pairs.Count(p => p.Key == "vnp_Amount"));
        Assert.False(VnpayIpnVerifier.TryVerify(pairs, Tmn, Key, out _, out var rejection));
        Assert.Equal(VnpayIpnRejection.DuplicateField, rejection);
    }

    [Fact]
    public void A_tampered_raw_query_is_parsed_and_then_refused_by_the_signature()
    {
        var raw = "?" + V1Query.Replace("vnp_Amount=1000000", "vnp_Amount=1000100", StringComparison.Ordinal) + "&vnp_SecureHash=" + V1Hash;

        Assert.False(VnpayIpnVerifier.TryVerify(Parsed(raw), Tmn, Key, out _, out var rejection));
        Assert.Equal(VnpayIpnRejection.SignatureMismatch, rejection);
    }
}
