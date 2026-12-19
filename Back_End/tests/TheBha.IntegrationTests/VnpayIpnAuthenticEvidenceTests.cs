using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-1: the offline contract of the evidence <see cref="VnpayIpnBoundMerchantAuthenticator"/> hands back. No database, no network, no clock. Every evidence here is made THE ONLY WAY the product makes one: a signed query goes through the authenticator, with a fake reader, so it exists only after the verifier accepted the callback
/// (the factory is internal, and nothing but the authenticator calls it). The three digests below were computed OUTSIDE this code base (Python hashlib, checked with <c>openssl dgst -sha256</c>) over the texts written next to them. Queries are signed by <see cref="VnpayIpnBoundSupport"/>, which takes nothing from the code under test.
/// Every code, key and reference is made up.
/// </summary>
public sealed class VnpayIpnAuthenticEvidenceTests
{
    private const string A = "TESTMRC1";
    private const string B = "TESTMRC2";
    private const string KeyA = "TEST_ONLY_FAKE_SECRET_A9D1";
    private const string KeyB = "TEST_ONLY_FAKE_SECRET_A9D2";
    private const string Reference = "bha_0123456789abcdef0123456789abcdef";
    private const string TxnRef = "bha0123456789abcdef0123456789abcdef";
    private const string OtherReference = "bha_ffffffffffffffffffffffffffffffff";
    private const string OtherTxnRef = "bhaffffffffffffffffffffffffffffffff";

    // v1|bha_0123456789abcdef0123456789abcdef|TESTMRC1|15000|00|00|14098765|20261219235812
    private const string DigestFull = "b28efc3802f2c6371316a349134be4736b3c42dec294efd89c396f1cc1716b5b";

    // v1|bha_0123456789abcdef0123456789abcdef|TESTMRC1|15000|24|02|0|   (no payDate: the text ends after the last delimiter)
    private const string DigestNoPayDate = "48db025922e70d4747c12b89498849c1b30fb46b31ca79fadd4b56cd1b2c6c0a";

    // v1|bha_ffffffffffffffffffffffffffffffff|TESTMRC2|200|00|00|000|20261219000000
    private const string DigestZeros = "49caa89587ae47637f816916e6cc2cb32c62d14e9e0f9cdbe15283d57c846d5c";

    private static VnpayMerchantConfigSelector Selector() => new(
    [
        new VnpayMerchantConfig(A, KeyA, VnpayMerchantUse.AuthenticateIpn),
        new VnpayMerchantConfig(B, KeyB, VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.IssuePay),
    ]);

    /// <summary>The fields of a callback that names A and the reference of the fixture; <paramref name="change"/> edits them before they are signed.</summary>
    private static List<KeyValuePair<string, string>> Wire(Action<List<KeyValuePair<string, string>>>? change = null)
    {
        var fields = VnpayIpnBoundSupport.Fields(A, TxnRef, "1500000");
        change?.Invoke(fields);
        return fields;
    }

    private static void Set(List<KeyValuePair<string, string>> fields, string name, string? value)
    {
        fields.RemoveAll(field => field.Key == name);
        if (value is not null)
        {
            fields.Add(new(name, value));
        }
    }

    /// <summary>A reader that knows an attempt for every reference (of <paramref name="stored"/>'s merchant), or none.</summary>
    private static VnpayIpnBoundSupport.CountingReader Reader(string? stored = A, bool exists = true) =>
        new((_, _) => exists ? new PaymentAttemptQuerySession(15_000, "20261219170000", stored) : null);

    private static Task<VnpayIpnBoundResult> RunAsync(string? raw, VnpayIpnBoundSupport.CountingReader reader, VnpayMerchantConfigSelector? selector = null) =>
        new VnpayIpnBoundMerchantAuthenticator(selector ?? Selector(), reader).AuthenticateAsync("vnpay", raw);

    /// <summary>The evidence of a signed callback, which the authenticator must have made (the verifier accepted it, and one attempt was read).</summary>
    private static async Task<VnpayIpnAuthenticEvidence> EvidenceAsync(IEnumerable<KeyValuePair<string, string>> fields, string key = KeyA, string? stored = A, bool exists = true)
    {
        var reader = Reader(stored, exists);
        var result = await RunAsync(VnpayIpnBoundSupport.Raw(fields, key), reader);
        Assert.Single(reader.Asked); // the verifier accepted it and exactly one attempt was read
        return Assert.IsType<VnpayIpnAuthenticEvidence>(result.Evidence);
    }

    [Fact]
    public async Task The_digest_matches_three_values_computed_outside_and_the_event_id_is_ipn1_and_the_whole_digest()
    {
        var full = await EvidenceAsync(Wire());
        var noPayDate = await EvidenceAsync(Wire(fields =>
        {
            Set(fields, "vnp_ResponseCode", "24");
            Set(fields, "vnp_TransactionStatus", "02");
            Set(fields, "vnp_TransactionNo", "0");
            Set(fields, "vnp_PayDate", null);
        }));
        var zeros = await EvidenceAsync(
            Wire(fields =>
            {
                Set(fields, "vnp_TmnCode", B);
                Set(fields, "vnp_TxnRef", OtherTxnRef);
                Set(fields, "vnp_Amount", "20000");
                Set(fields, "vnp_TransactionNo", "000");
                Set(fields, "vnp_PayDate", "20261219000000");
            }),
            KeyB);

        Assert.Equal((DigestFull, DigestNoPayDate, DigestZeros), (full.PayloadHash, noPayDate.PayloadHash, zeros.PayloadHash));
        Assert.All(new[] { full, noPayDate, zeros }, evidence => Assert.Equal("ipn1:" + evidence.PayloadHash, evidence.ProviderEventId));
        Assert.Null(noPayDate.PayDate);
        Assert.Equal((OtherReference, B, 200L), (zeros.ProviderReference, zeros.TmnCode, zeros.AmountVnd));
    }

    [Fact]
    public async Task Changing_any_one_of_the_seven_fields_changes_the_digest_and_changing_the_relation_does_not()
    {
        var baseline = (await EvidenceAsync(Wire())).PayloadHash;
        var changes = new (Action<List<KeyValuePair<string, string>>> Change, string Key)[]
        {
            (fields => Set(fields, "vnp_TxnRef", "bha" + new string('a', 32)), KeyA),
            (fields => Set(fields, "vnp_TmnCode", B), KeyB),
            (fields => Set(fields, "vnp_Amount", "1500100"), KeyA),
            (fields => Set(fields, "vnp_ResponseCode", "01"), KeyA),
            (fields => Set(fields, "vnp_TransactionStatus", "01"), KeyA),
            (fields => Set(fields, "vnp_TransactionNo", "14098766"), KeyA),
            (fields => Set(fields, "vnp_PayDate", "20261219235813"), KeyA),
            (fields => Set(fields, "vnp_PayDate", null), KeyA),
        };
        var changed = new List<string>();
        foreach (var (change, key) in changes)
        {
            changed.Add((await EvidenceAsync(Wire(change), key)).PayloadHash);
        }

        Assert.DoesNotContain(baseline, changed);
        Assert.Equal(changed.Count, changed.Distinct().Count()); // and no two changes meet

        var relations = new[]
        {
            await EvidenceAsync(Wire(), stored: A, exists: false), // no attempt
            await EvidenceAsync(Wire(), stored: null),             // an attempt with no merchant
            await EvidenceAsync(Wire(), stored: B),                // another merchant's attempt
            await EvidenceAsync(Wire(), stored: A),                // the same merchant's attempt
        };
        Assert.Equal(
            [VnpayIpnRelation.NoAttempt, VnpayIpnRelation.MerchantNotBound, VnpayIpnRelation.MerchantMismatch, VnpayIpnRelation.BoundMerchantMatched],
            relations.Select(evidence => evidence.Relation));
        Assert.Equal(baseline, Assert.Single(relations.Select(evidence => evidence.PayloadHash).Distinct()));
        Assert.Single(relations.Select(evidence => evidence.ProviderEventId).Distinct());
    }

    [Fact]
    public async Task A_replay_with_another_parameter_order_and_another_url_encoding_has_the_same_digest_and_event_id()
    {
        var plain = VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, "1500000");
        var reordered = VnpayIpnBoundSupport.Raw(VnpayIpnBoundSupport.Fields(A, TxnRef, "1500000").AsEnumerable().Reverse(), KeyA)
            .Replace("Pay+booking+test", "Pay%20booking%20test", StringComparison.Ordinal).Replace("vnp_BankCode=NCB", "vnp_BankCode=%4eCB", StringComparison.Ordinal);
        Assert.NotEqual(plain, reordered); // different bytes on the wire

        var first = await RunAsync(plain, Reader());
        var second = await RunAsync(reordered, Reader());

        Assert.Equal((VnpayIpnBoundOutcome.BoundMerchantMatched, VnpayIpnBoundOutcome.BoundMerchantMatched), (first.Outcome, second.Outcome));
        Assert.Equal((first.Evidence!.PayloadHash, first.Evidence.ProviderEventId), (second.Evidence!.PayloadHash, second.Evidence.ProviderEventId));
        Assert.Equal(DigestFull, first.Evidence.PayloadHash);
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plain))).ToLowerInvariant(), first.Evidence.PayloadHash); // not a hash of the query
    }

    [Fact]
    public async Task The_event_id_is_69_characters_and_the_domain_accepts_it_with_the_hash_in_memory()
    {
        var evidence = await EvidenceAsync(Wire());

        var inboxRow = new PaymentProviderEvent(Guid.NewGuid(), "vnpay", evidence.ProviderEventId, true, evidence.PayloadHash, new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero), evidence.ProviderReference);

        Assert.Equal(69, evidence.ProviderEventId.Length);
        Assert.Equal((evidence.ProviderEventId, evidence.PayloadHash, evidence.ProviderReference, PaymentEventProcessingStatus.Received), (inboxRow.ProviderEventId, inboxRow.PayloadHash, inboxRow.ProviderReference, inboxRow.ProcessingStatus));
        Assert.True(evidence.ProviderEventId.Length <= PaymentFieldLimits.ProviderEventId);
        Assert.Matches("^[0-9a-f]{64}$", evidence.PayloadHash);
        Assert.Matches("^ipn1:[0-9a-f]{64}$", evidence.ProviderEventId);
    }

    [Fact]
    public async Task A_transaction_number_of_only_zeros_is_kept_as_sent_is_not_usable_and_two_different_payloads_with_it_have_two_event_ids()
    {
        var zero = await EvidenceAsync(Wire(fields => Set(fields, "vnp_TransactionNo", "0")));
        var zeros = await EvidenceAsync(Wire(fields => Set(fields, "vnp_TransactionNo", "000000000000000")));
        var other = await EvidenceAsync(Wire(fields =>
        {
            Set(fields, "vnp_TransactionNo", "0");
            Set(fields, "vnp_Amount", "2000000");
        }));
        var again = await EvidenceAsync(Wire(fields => Set(fields, "vnp_TransactionNo", "0")));
        var leading = await EvidenceAsync(Wire(fields => Set(fields, "vnp_TransactionNo", "0001")));

        Assert.Equal(("0", "000000000000000"), (zero.TransactionNo, zeros.TransactionNo));
        Assert.False(zero.TransactionNoUsable);
        Assert.False(zeros.TransactionNoUsable);
        Assert.True(leading.TransactionNoUsable); // leading zeros are kept, and one non-zero digit is a number
        Assert.Equal("0001", leading.TransactionNo);
        Assert.NotEqual(zero.ProviderEventId, other.ProviderEventId); // same number, different content
        Assert.NotEqual(zero.ProviderEventId, zeros.ProviderEventId);
        Assert.Equal(zero.ProviderEventId, again.ProviderEventId); // same content, same identity
        Assert.True((await EvidenceAsync(Wire())).TransactionNoUsable);
    }

    [Fact]
    public async Task A_delimiter_in_any_of_the_seven_fields_never_reaches_evidence_because_the_verifier_or_the_selector_stops_it_first()
    {
        var cases = new (string Name, string Field, string Value, VnpayIpnBoundOutcome Outcome, VnpayIpnRejection? Why)[]
        {
            ("reference", "vnp_TxnRef", "bha0123456789abcdef0123456789abcd|", VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.MalformedReference),
            ("merchant", "vnp_TmnCode", "TESTMRC|", VnpayIpnBoundOutcome.NoMerchantConfiguration, null),
            ("amount", "vnp_Amount", "15|0", VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.MalformedAmount),
            ("response code", "vnp_ResponseCode", "0|", VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.MalformedField),
            ("transaction status", "vnp_TransactionStatus", "0|", VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.MalformedField),
            ("transaction number", "vnp_TransactionNo", "1|2", VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.MalformedField),
            ("payment date", "vnp_PayDate", "2026121923581|", VnpayIpnBoundOutcome.NotAuthentic, VnpayIpnRejection.MalformedField),
        };

        foreach (var (name, field, value, outcome, why) in cases)
        {
            var reader = Reader();

            var result = await RunAsync(VnpayIpnBoundSupport.Raw(Wire(fields => Set(fields, field, value)), KeyA), reader); // signed, so only the field itself is wrong

            Assert.True((outcome, why, null, null, 0) == (result.Outcome, result.Rejection, result.Evidence, result.Callback, reader.Asked.Count), name);
        }
    }

    [Fact]
    public async Task Evidence_comes_with_exactly_the_four_endings_after_authentication_and_the_callback_only_with_the_match()
    {
        var cases = new (string Name, string? Stored, bool Exists, VnpayIpnBoundOutcome Outcome, VnpayIpnRelation Relation)[]
        {
            ("no attempt", A, false, VnpayIpnBoundOutcome.NoAttempt, VnpayIpnRelation.NoAttempt),
            ("legacy attempt", null, true, VnpayIpnBoundOutcome.MerchantNotBound, VnpayIpnRelation.MerchantNotBound),
            ("attempt of B", B, true, VnpayIpnBoundOutcome.MerchantMismatch, VnpayIpnRelation.MerchantMismatch),
            ("attempt of A", A, true, VnpayIpnBoundOutcome.BoundMerchantMatched, VnpayIpnRelation.BoundMerchantMatched),
        };

        foreach (var (name, stored, exists, outcome, relation) in cases)
        {
            var reader = new VnpayIpnBoundSupport.CountingReader((_, reference) => exists && reference == Reference ? new PaymentAttemptQuerySession(70_000, "20261219170000", stored) : null);

            var result = await RunAsync(VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, "1500000", responseCode: "24"), reader);

            Assert.True((outcome, relation, 1, outcome == VnpayIpnBoundOutcome.BoundMerchantMatched) == (result.Outcome, result.Evidence?.Relation, reader.Asked.Count, result.Callback is not null), name);
            var evidence = result.Evidence!;
            Assert.Equal((Reference, A, 15_000L, "24", "02", "14098765", "20261219235812"), (evidence.ProviderReference, evidence.TmnCode, evidence.AmountVnd, evidence.ResponseCode, evidence.TransactionStatus, evidence.TransactionNo, evidence.PayDate)); // as sent, not compared with the attempt's 70 000
            Assert.Null(result.Rejection);
        }
    }

    [Fact]
    public async Task Every_refusal_before_the_verdict_has_no_evidence_and_reads_no_attempt()
    {
        var good = VnpayIpnBoundSupport.Fields(A, TxnRef, "1500000");
        var onlyB = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(B, KeyB, VnpayMerchantUse.AuthenticateIpn)]);
        var withoutIpn = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(A, KeyA, VnpayMerchantUse.IssuePay)]);
        var cases = new (string Name, string? Raw, VnpayMerchantConfigSelector Selector)[]
        {
            ("null query", null, Selector()),
            ("bad escape", "?vnp_TmnCode=TESTMRC1&vnp_Amount=%zz", Selector()),
            ("no merchant field", VnpayIpnBoundSupport.Raw(good.Where(f => f.Key != "vnp_TmnCode"), KeyA), Selector()),
            ("merchant field twice", VnpayIpnBoundSupport.Raw([.. good, new("vnp_TmnCode", A)], KeyA), Selector()),
            ("lower-case twin", VnpayIpnBoundSupport.Raw([.. good, new("vnp_tmncode", B)], KeyA), Selector()),
            ("not configured", VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, "1500000"), onlyB),
            ("no IPN use", VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, "1500000"), withoutIpn),
            ("signed with B, names A", VnpayIpnBoundSupport.Raw(KeyB, A, TxnRef, "1500000"), Selector()),
            ("amount changed after signing", VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, "1500000").Replace("vnp_Amount=1500000", "vnp_Amount=9900000", StringComparison.Ordinal), Selector()),
        };

        foreach (var (name, raw, selector) in cases)
        {
            var reader = Reader();

            var result = await RunAsync(raw, reader, selector);

            Assert.True((null, null, 0) == (result.Evidence, result.Callback, reader.Asked.Count), name);
        }
    }

    [Fact]
    public async Task The_evidence_holds_no_query_signature_or_key_prints_no_member_and_cannot_be_made_or_turned_into_a_charge_from_outside()
    {
        var raw = VnpayIpnBoundSupport.Raw(KeyA, A, TxnRef, "1500000");
        var signature = raw[(raw.IndexOf("vnp_SecureHash=", StringComparison.Ordinal) + "vnp_SecureHash=".Length)..];
        var result = await RunAsync(raw, Reader());
        var evidence = result.Evidence!;
        var type = typeof(VnpayIpnAuthenticEvidence);

        var values = type.GetProperties().Select(property => property.GetValue(evidence)?.ToString() ?? string.Empty).ToList();
        Assert.Equal( // the whole surface: nothing about a query, a signature, a key or a clock
            ["AmountVnd", "PayDate", "PayloadHash", "ProviderEventId", "ProviderReference", "Relation", "ResponseCode", "TmnCode", "TransactionNo", "TransactionNoUsable", "TransactionStatus"],
            type.GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(values, value => value.Contains(signature, StringComparison.Ordinal) || value.Contains(KeyA, StringComparison.Ordinal) || value.Contains("vnp_", StringComparison.Ordinal));
        Assert.Equal(type.ToString(), evidence.ToString());
        Assert.Equal(typeof(VnpayIpnBoundResult).ToString(), result.ToString());
        Assert.Empty(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)); // no constructor outside the assembly
        Assert.Empty(type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)); // no factory, operator or conversion outside the assembly
        Assert.DoesNotContain(type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), method => method.ReturnType == typeof(GatewayCharge) || method.Name.StartsWith("To", StringComparison.Ordinal));
        Assert.DoesNotContain(type.GetProperties(), property => property.PropertyType == typeof(GatewayCharge) || property.PropertyType == typeof(VnpayIpnCallback));
    }
}
