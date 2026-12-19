using System.Security.Cryptography;
using System.Text;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8A: the pure merchant configuration selector. No database, no network, no real credential: both merchants, their keys and the callbacks are made up. Every test is a Fact (a theory row is named after its data and the gate that compares
/// what the build lists with what ran needs the same name on both sides).
/// </summary>
public sealed class VnpayMerchantConfigSelectorTests
{
    private const string Pay = "TESTMRC1"; // issues PAY and is still listed for IPN and QueryDR
    private const string Retired = "TESTMRC2"; // stopped issuing PAY, kept for IPN and QueryDR of what it issued
    private const string KeyPay = "TEST_ONLY_FAKE_KEY_A8A_PAY_01";
    private const string KeyRetired = "TEST_ONLY_FAKE_KEY_A8A_OLD_02";

    private const VnpayMerchantUse Issue = VnpayMerchantUse.IssuePay;
    private const VnpayMerchantUse Ipn = VnpayMerchantUse.AuthenticateIpn;
    private const VnpayMerchantUse Query = VnpayMerchantUse.SignQueryDr;
    private static readonly VnpayMerchantUse[] Uses = [Issue, Ipn, Query];

    private static readonly VnpayMerchantConfig PayConfig = new(Pay, KeyPay, Issue | Ipn | Query);
    private static readonly VnpayMerchantConfig RetiredConfig = new(Retired, KeyRetired, Ipn | Query);

    private static VnpayMerchantConfigSelector Two() => new([PayConfig, RetiredConfig]);

    [Fact]
    public void The_permission_table_of_five_merchants_is_exactly_what_each_one_declared_and_a_selection_carries_that_merchants_own_configuration()
    {
        var onlyIssue = new VnpayMerchantConfig("ONLYISS1", "TEST_ONLY_FAKE_KEY_A8A_ISS_03", Issue);
        var onlyIpn = new VnpayMerchantConfig("ONLYIPN1", "TEST_ONLY_FAKE_KEY_A8A_IPN_04", Ipn);
        var onlyQuery = new VnpayMerchantConfig("ONLYQDR1", "TEST_ONLY_FAKE_KEY_A8A_QDR_05", Query);
        var selector = new VnpayMerchantConfigSelector([PayConfig, RetiredConfig, onlyIssue, onlyIpn, onlyQuery]);
        var table = new (VnpayMerchantConfig Config, bool Issue, bool Ipn, bool Query)[]
        {
            (PayConfig, true, true, true), (RetiredConfig, false, true, true), (onlyIssue, true, false, false), (onlyIpn, false, true, false), (onlyQuery, false, false, true),
        };

        foreach (var (config, issue, ipn, query) in table)
        {
            foreach (var (use, allowed) in new[] { (Issue, issue), (Ipn, ipn), (Query, query) })
            {
                var outcome = selector.TrySelect(config.TmnCode, use, out var selected);

                Assert.Equal(allowed ? VnpayMerchantSelectionOutcome.Selected : VnpayMerchantSelectionOutcome.NotPermitted, outcome);
                if (allowed)
                {
                    Assert.Same(config, selected); // that merchant's own code and key, not a neighbour's
                }
                else
                {
                    Assert.Null(selected);
                }
            }
        }
    }

    [Fact]
    public void A_merchant_that_stopped_issuing_PAY_is_refused_for_PAY_and_still_selected_for_IPN_and_QueryDR_with_its_own_key()
    {
        var selector = Two();

        Assert.Equal(VnpayMerchantSelectionOutcome.NotPermitted, selector.TrySelect(Retired, Issue, out var forPay));
        Assert.Null(forPay);
        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, selector.TrySelect(Retired, Ipn, out var forIpn));
        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, selector.TrySelect(Retired, Query, out var forQuery));
        Assert.Equal((Retired, KeyRetired, Retired, KeyRetired), (forIpn!.TmnCode, forIpn.HashSecret, forQuery!.TmnCode, forQuery.HashSecret));
        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, selector.TrySelect(Pay, Issue, out var current));
        Assert.Equal((Pay, KeyPay), (current!.TmnCode, current.HashSecret));
        Assert.NotEqual(current.HashSecret, forIpn.HashSecret);
    }

    [Fact]
    public void A_missing_merchant_a_wrong_case_and_any_padding_or_look_alike_select_nothing_for_every_use()
    {
        var selector = Two();
        var inputs = new string?[]
        {
            null, string.Empty, " ", "TESTMRC", "TESTMRC12", "UNKNOWN1", "testmrc1", "Testmrc1", " TESTMRC1", "TESTMRC1 ", "TESTMRC1\n", "\tTESTMRC1", "TESTMRC1\0", "TESTMRC\uFF11", "TESTMRC1,TESTMRC2", "TESTMRC1|TESTMRC2",
        };

        foreach (var input in inputs)
        {
            foreach (var use in Uses)
            {
                Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, selector.TrySelect(input, use, out var selected));
                Assert.Null(selected);
            }
        }
    }

    [Fact]
    public void Codes_that_differ_only_in_case_are_two_merchants_and_each_exact_code_gets_its_own_key()
    {
        var upper = new VnpayMerchantConfig("ABCD1234", "TEST_ONLY_FAKE_KEY_A8A_UP_06", Ipn);
        var lower = new VnpayMerchantConfig("abcd1234", "TEST_ONLY_FAKE_KEY_A8A_LOW_07", Ipn);
        var selector = new VnpayMerchantConfigSelector([upper, lower]);

        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, selector.TrySelect("ABCD1234", Ipn, out var first));
        Assert.Equal(VnpayMerchantSelectionOutcome.Selected, selector.TrySelect("abcd1234", Ipn, out var second));
        Assert.Same(upper, first);
        Assert.Same(lower, second);
        Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, selector.TrySelect("Abcd1234", Ipn, out _));
    }

    [Fact]
    public void There_is_no_default_merchant_an_empty_selector_and_a_single_merchant_selector_choose_nothing_for_another_code()
    {
        Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, new VnpayMerchantConfigSelector([]).TrySelect(Pay, Ipn, out var none));
        Assert.Null(none);

        var single = new VnpayMerchantConfigSelector([PayConfig]);
        foreach (var use in Uses)
        {
            Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, single.TrySelect(Retired, use, out var other));
            Assert.Null(other);
            Assert.Equal(VnpayMerchantSelectionOutcome.NoConfiguration, single.TrySelect(null, use, out _));
        }
    }

    [Fact]
    public void Two_configurations_with_one_code_are_refused_when_the_selector_is_built_whatever_else_they_differ_in_and_the_message_holds_no_key()
    {
        var same = new VnpayMerchantConfig(Pay, "TEST_ONLY_FAKE_KEY_A8A_SAME_08", Query);
        foreach (var pair in new VnpayMerchantConfig[][] { [PayConfig, PayConfig], [PayConfig, same], [RetiredConfig, PayConfig, same] })
        {
            var failure = Assert.Throws<ArgumentException>(() => new VnpayMerchantConfigSelector(pair));

            Assert.DoesNotContain(KeyPay, failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("TEST_ONLY_FAKE_KEY_A8A_SAME_08", failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Pay, failure.Message, StringComparison.Ordinal);
        }

        Assert.Throws<ArgumentNullException>(() => new VnpayMerchantConfigSelector(null!));
        Assert.Throws<ArgumentNullException>(() => new VnpayMerchantConfigSelector([PayConfig, null!]));
    }

    [Fact]
    public void A_configuration_with_a_bad_code_a_bad_key_or_no_known_use_is_refused_at_once_and_the_message_holds_neither_value()
    {
        const string Secret = "TEST_ONLY_FAKE_KEY_A8A_BAD_09";
        foreach (var code in new string?[] { null, string.Empty, "TESTMRC", "TESTMRC12", "TEST MRC", "TESTMRC-", "TESTMRC\u00E9", "TESTMRC\uFF11", "TESTMRC\n" })
        {
            var failure = Assert.Throws<ArgumentException>(() => new VnpayMerchantConfig(code!, Secret, Issue));

            Assert.DoesNotContain(Secret, failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("TESTMRC12", failure.Message, StringComparison.Ordinal);
        }

        foreach (var key in new string?[] { null, string.Empty, " ", "\t", "BAD\nKEY_A8A_10", "BAD\tKEY_A8A_11", "BAD\0KEY_A8A_12" })
        {
            var failure = Assert.Throws<ArgumentException>(() => new VnpayMerchantConfig(Pay, key!, Issue));

            Assert.False(key is { Length: > 3 } && failure.Message.Contains(key, StringComparison.Ordinal));
        }

        foreach (var uses in new[] { VnpayMerchantUse.None, (VnpayMerchantUse)8, Issue | (VnpayMerchantUse)8, (VnpayMerchantUse)(-1), (VnpayMerchantUse)16 })
        {
            Assert.Throws<ArgumentException>(() => new VnpayMerchantConfig(Pay, Secret, uses));
        }
    }

    [Fact]
    public void A_selection_is_for_exactly_one_use_and_anything_else_is_a_programming_error_not_an_outcome()
    {
        var selector = Two();

        foreach (var use in new[] { VnpayMerchantUse.None, Issue | Ipn, Issue | Ipn | Query, (VnpayMerchantUse)8, (VnpayMerchantUse)(-1) })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => selector.TrySelect(Pay, use, out _));
        }
    }

    [Fact]
    public void No_secret_appears_in_ToString_of_a_configuration_a_selector_or_an_outcome()
    {
        var selector = Two();
        var text = PayConfig + "|" + RetiredConfig + "|" + selector + "|" + selector.TrySelect(Retired, Issue, out _) + "|" + selector.TrySelect(Pay, Issue, out _);

        Assert.DoesNotContain(KeyPay, text, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyRetired, text, StringComparison.Ordinal);
        Assert.DoesNotContain("TEST_ONLY_FAKE_KEY", text, StringComparison.Ordinal);
    }

    // ---- a selection is a candidate, not an authentication ----------------------------------------------------------------------------------------------------------------------------------

    private static string Sign(IEnumerable<KeyValuePair<string, string>> pairs, string key)
    {
        string Enc(string s) => Uri.EscapeDataString(s).Replace("%20", "+", StringComparison.Ordinal);
        var canonical = string.Join('&', pairs.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{Enc(p.Key)}={Enc(p.Value)}"));
        return Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static List<KeyValuePair<string, string>> Callback(string tmnCode, string signingKey)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("vnp_Amount", "1000000"), new("vnp_BankCode", "NCB"), new("vnp_OrderInfo", "BHA hotel booking payment"), new("vnp_ResponseCode", "00"), new("vnp_TmnCode", tmnCode),
            new("vnp_TransactionNo", "14226112"), new("vnp_TransactionStatus", "00"), new("vnp_TxnRef", "bha0123456789abcdef0123456789abcdef"),
        };
        fields.Add(new("vnp_SecureHash", Sign(fields, signingKey)));
        return fields;
    }

    [Fact]
    public void The_key_selected_by_the_code_a_callback_claims_is_only_a_candidate_a_callback_signed_with_another_merchants_key_is_still_refused_by_the_verifier()
    {
        var selector = Two();
        var forgeries = new[] { Callback(Pay, KeyRetired), Callback(Retired, KeyPay), Callback(Pay, "TEST_ONLY_FAKE_KEY_A8A_NOBODY_13") };
        var claims = new[] { Pay, Retired, Pay };
        for (var i = 0; i < forgeries.Length; i++)
        {
            Assert.Equal(VnpayMerchantSelectionOutcome.Selected, selector.TrySelect(claims[i], Ipn, out var candidate)); // the claimed code finds a candidate ...

            Assert.False(VnpayIpnVerifier.TryVerify(forgeries[i], candidate!.TmnCode, candidate.HashSecret, out var callback, out var rejection)); // ... and the candidate does not vouch for it
            Assert.Null(callback);
            Assert.Equal(VnpayIpnRejection.SignatureMismatch, rejection);
        }

        foreach (var (code, key) in new[] { (Pay, KeyPay), (Retired, KeyRetired) })
        {
            Assert.Equal(VnpayMerchantSelectionOutcome.Selected, selector.TrySelect(code, Ipn, out var candidate));
            Assert.True(VnpayIpnVerifier.TryVerify(Callback(code, key), candidate!.TmnCode, candidate.HashSecret, out var callback, out _)); // authentic only once the verifier accepts it with that key
            Assert.Equal(code, callback!.TmnCode);
        }
    }
}
