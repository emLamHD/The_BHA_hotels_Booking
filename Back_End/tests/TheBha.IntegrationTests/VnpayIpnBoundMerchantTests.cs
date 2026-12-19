using System.Reflection;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8D: the offline contract of <see cref="VnpayIpnBoundMerchantAuthenticator"/>. No database, no network. Callbacks are signed by <see cref="VnpayIpnBoundSupport"/>, which takes nothing from the code under test; the reader is a counting fake, so "no attempt was read" is a number.
/// Every code, key and reference is made up.
/// </summary>
public sealed class VnpayIpnBoundMerchantTests
{
    private const string A = "TESTMRC1";
    private const string B = "TESTMRC2";
    private const string KeyA = "TEST_ONLY_FAKE_SECRET_A8D1";
    private const string KeyB = "TEST_ONLY_FAKE_SECRET_A8D2";
    private const string Provider = "vnpay";
    private const string Reference = "bha_0123456789abcdef0123456789abcdef";
    private const string TxnRef = "bha0123456789abcdef0123456789abcdef";
    private const string Amount = "1500000"; // vnp_Amount: 15 000 VND x 100

    private static readonly VnpayMerchantUse Everything = VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr;

    private static VnpayMerchantConfigSelector Selector(VnpayMerchantUse usesOfA = VnpayMerchantUse.AuthenticateIpn) => new([new VnpayMerchantConfig(A, KeyA, usesOfA), new VnpayMerchantConfig(B, KeyB, Everything)]);

    private static VnpayIpnBoundSupport.CountingReader Reader(string? merchant = A, long payable = 15_000) =>
        new((_, reference) => reference == Reference ? new PaymentAttemptQuerySession(payable, "20261219170000", merchant) : null);

    private static Task<VnpayIpnBoundResult> RunAsync(string? raw, VnpayIpnBoundSupport.CountingReader reader, VnpayMerchantConfigSelector? selector = null) =>
        new VnpayIpnBoundMerchantAuthenticator(selector ?? Selector(), reader).AuthenticateAsync(Provider, raw);

    private static void AssertNothingCarried(VnpayIpnBoundResult result)
    {
        Assert.Null(result.Callback);
    }

    [Fact]
    public async Task A_callback_signed_by_its_merchant_for_an_attempt_of_that_merchant_matches_and_each_merchant_uses_its_own_key()
    {
        foreach (var (merchant, key) in new[] { (A, KeyA), (B, KeyB) })
        {
            var reader = Reader(merchant);

            var result = await RunAsync(VnpayIpnBoundSupport.Raw(key, merchant, TxnRef, Amount), reader);

            Assert.Equal(VnpayIpnBoundOutcome.BoundMerchantMatched, result.Outcome);
            Assert.Equal((Reference, merchant, 15_000L, "00", "00", "14098765", "20261219235812"), (result.Callback!.ProviderReference, result.Callback.TmnCode, result.Callback.AmountVnd, result.Callback.ResponseCode, result.Callback.TransactionStatus, result.Callback.TransactionNo, result.Callback.PayDate));
            Assert.Null(result.Rejection);
            Assert.Equal((Provider, Reference), Assert.Single(reader.Asked)); // the provider the caller named and the reference the verifier read
        }
    }

    [Fact]
    public async Task A_query_that_is_not_well_formed_or_has_a_missing_repeated_or_case_varied_merchant_field_stops_before_the_selector_verifier_and_reader()
    {
        var good = VnpayIpnBoundSupport.Fields(A, TxnRef, Amount);
        var cases = new (string Name, string? Raw, VnpayIpnBoundOutcome Expected)[]
        {
            ("null", null, VnpayIpnBoundOutcome.QueryRefused),
            ("empty", string.Empty, VnpayIpnBoundOutcome.QueryRefused),
            ("question mark only", "?", VnpayIpnBoundOutcome.QueryRefused),
            ("no question mark", VnpayIpnBoundSupport.Raw(good, KeyA)[1..], VnpayIpnBoundOutcome.QueryRefused),
            ("bad escape", "?vnp_TmnCode=TESTMRC1&vnp_Amount=%zz", VnpayIpnBoundOutcome.QueryRefused),
            ("too large", "?vnp_TmnCode=TESTMRC1&x=" + new string('a', 5000), VnpayIpnBoundOutcome.QueryRefused),
            ("no merchant field", VnpayIpnBoundSupport.Raw(good.Where(f => f.Key != "vnp_TmnCode"), KeyA), VnpayIpnBoundOutcome.MerchantFieldMissing),
            ("merchant field twice, equal values", VnpayIpnBoundSupport.Raw([.. good, new("vnp_TmnCode", A)], KeyA), VnpayIpnBoundOutcome.MerchantFieldDuplicate),
            ("merchant field twice, two merchants", VnpayIpnBoundSupport.Raw([.. good, new("vnp_TmnCode", B)], KeyA), VnpayIpnBoundOutcome.MerchantFieldDuplicate),
            ("a lower-case twin", VnpayIpnBoundSupport.Raw([.. good, new("vnp_tmncode", B)], KeyA), VnpayIpnBoundOutcome.MerchantFieldAmbiguous),
            ("an upper-case prefix twin", VnpayIpnBoundSupport.Raw([.. good, new("VNP_TmnCode", B)], KeyA), VnpayIpnBoundOutcome.MerchantFieldAmbiguous),
            ("only a case variant", VnpayIpnBoundSupport.Raw(good.Select(f => f.Key == "vnp_TmnCode" ? new KeyValuePair<string, string>("vnp_TMNCODE", f.Value) : f), KeyA), VnpayIpnBoundOutcome.MerchantFieldAmbiguous),
            ("an exact field and a case variant", VnpayIpnBoundSupport.Raw([.. good, new("vnp_TMNCODE", A)], KeyA), VnpayIpnBoundOutcome.MerchantFieldAmbiguous),
        };

        foreach (var (name, raw, expected) in cases)
        {
            var reader = Reader();

            var result = await RunAsync(raw, reader);

            Assert.True((expected, 0, null) == (result.Outcome, reader.Asked.Count, result.Rejection), name);
            AssertNothingCarried(result);
        }
    }

    [Fact]
    public async Task A_code_with_no_configuration_or_without_the_IPN_use_stops_before_the_verifier_and_no_other_key_is_tried()
    {
        var onlyB = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(B, KeyB, Everything)]);
        var cases = new (string Name, string Raw, VnpayMerchantConfigSelector Selector, VnpayIpnBoundOutcome Expected)[]
        {
            ("A is not configured", VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, Amount), onlyB, VnpayIpnBoundOutcome.NoMerchantConfiguration),
            ("A is not configured, B's key signs", VnpayIpnBoundSupport.Raw(KeyB, A, TxnRef, Amount), onlyB, VnpayIpnBoundOutcome.NoMerchantConfiguration), // B's key is never tried for A's name
            ("A has no IPN use", VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, Amount), Selector(VnpayMerchantUse.IssuePay), VnpayIpnBoundOutcome.MerchantNotPermitted),
            ("A is only a QueryDR signer", VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, Amount), Selector(VnpayMerchantUse.SignQueryDr), VnpayIpnBoundOutcome.MerchantNotPermitted),
            ("code in lower case", VnpayIpnBoundSupport.Raw(KeyA, A.ToLowerInvariant(), TxnRef, Amount), Selector(), VnpayIpnBoundOutcome.NoMerchantConfiguration),
            ("code with a space", VnpayIpnBoundSupport.Raw(KeyA, " " + A, TxnRef, Amount), Selector(), VnpayIpnBoundOutcome.NoMerchantConfiguration),
            ("empty code", VnpayIpnBoundSupport.Raw(KeyA, string.Empty, TxnRef, Amount), Selector(), VnpayIpnBoundOutcome.NoMerchantConfiguration),
            ("a code of any length", VnpayIpnBoundSupport.Raw(KeyA, new string('Z', 300), TxnRef, Amount), Selector(), VnpayIpnBoundOutcome.NoMerchantConfiguration),
        };

        foreach (var (name, raw, selector, expected) in cases)
        {
            var reader = Reader();

            var result = await RunAsync(raw, reader, selector);

            Assert.True((expected, 0, null) == (result.Outcome, reader.Asked.Count, result.Rejection), name);
            AssertNothingCarried(result);
        }
    }

    [Fact]
    public async Task A_signature_made_with_the_wrong_key_is_refused_by_the_verifier_for_either_merchant_and_no_attempt_is_read()
    {
        var cases = new (string Name, string Raw)[]
        {
            ("names A, signed with B", VnpayIpnBoundSupport.Raw(KeyB, A, TxnRef, Amount)),
            ("names B, signed with A", VnpayIpnBoundSupport.Raw(KeyA, B, TxnRef, Amount)),
            ("names A, signed with a stranger", VnpayIpnBoundSupport.Raw("TEST_ONLY_FAKE_SECRET_NONE", A, TxnRef, Amount)),
        };

        foreach (var (name, raw) in cases)
        {
            var reader = Reader();

            var result = await RunAsync(raw, reader);

            Assert.True((VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.SignatureMismatch, 0) == (result.Outcome, result.Rejection, reader.Asked.Count), name);
            AssertNothingCarried(result);
        }

        var tampered = VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, Amount).Replace("vnp_Amount=1500000", "vnp_Amount=9900000", StringComparison.Ordinal);
        var tamperedReader = Reader();
        var other = await RunAsync(tampered, tamperedReader);
        Assert.Equal((VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.SignatureMismatch, 0), (other.Outcome, other.Rejection, tamperedReader.Asked.Count)); // a changed amount breaks the signature of the right merchant too
    }

    [Fact]
    public async Task After_authentication_an_unknown_reference_an_unbound_attempt_or_another_merchant_is_a_typed_refusal_without_the_callback()
    {
        var cases = new (string Name, string? Stored, bool Exists, VnpayIpnBoundOutcome Expected)[]
        {
            ("no attempt", A, false, VnpayIpnBoundOutcome.NoAttempt),
            ("attempt with no merchant", null, true, VnpayIpnBoundOutcome.MerchantNotBound),
            ("attempt of B", B, true, VnpayIpnBoundOutcome.MerchantMismatch),
            ("attempt of a in lower case", A.ToLowerInvariant(), true, VnpayIpnBoundOutcome.MerchantMismatch), // ordinal, no folding
            ("attempt with a padded merchant", A + " ", true, VnpayIpnBoundOutcome.MerchantMismatch),
        };

        foreach (var (name, stored, exists, expected) in cases)
        {
            var reader = new VnpayIpnBoundSupport.CountingReader((_, reference) => exists && reference == Reference ? new PaymentAttemptQuerySession(15_000, "20261219170000", stored) : null);

            var result = await RunAsync(VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, Amount), reader); // authentic and for A in every case

            Assert.True((expected, 1, null) == (result.Outcome, reader.Asked.Count, result.Rejection), name);
            AssertNothingCarried(result);
        }
    }

    [Fact]
    public async Task A_match_says_only_who_signed_it_not_the_amount_the_result_code_or_a_payment()
    {
        var reader = Reader(A, payable: 70_000); // the attempt asks for 70 000 VND; the callback says 15 000 and a failure code

        var result = await RunAsync(VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, Amount, responseCode: "24"), reader);

        Assert.Equal(VnpayIpnBoundOutcome.BoundMerchantMatched, result.Outcome); // not compared with PayableAmount, not read as a failure or as a success
        Assert.Equal((15_000L, "24", "02"), (result.Callback!.AmountVnd, result.Callback.ResponseCode, result.Callback.TransactionStatus)); // exactly as sent
        Assert.Equal(["Callback", "Evidence", "Outcome", "Rejection"], typeof(VnpayIpnBoundResult).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).Order(StringComparer.Ordinal)); // no amount verdict, no paid flag, no RspCode
        Assert.Equal(["AuthenticateAsync"], typeof(VnpayIpnBoundMerchantAuthenticator).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name));
        Assert.Equal(typeof(VnpayIpnBoundResult).ToString(), result.ToString()); // prints no member: no reference, no merchant, no amount
    }

    [Fact]
    public async Task The_constructor_refuses_nulls_and_the_call_refuses_blank_or_padded_providers()
    {
        var reader = Reader();

        Assert.Throws<ArgumentNullException>(() => new VnpayIpnBoundMerchantAuthenticator(null!, reader));
        Assert.Throws<ArgumentNullException>(() => new VnpayIpnBoundMerchantAuthenticator(Selector(), null!));
        var authenticator = new VnpayIpnBoundMerchantAuthenticator(Selector(), reader);
        foreach (var provider in new[] { string.Empty, " ", " vnpay", "vnpay " })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => authenticator.AuthenticateAsync(provider, VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, Amount)));
        }

        Assert.Empty(reader.Asked);
    }
}
