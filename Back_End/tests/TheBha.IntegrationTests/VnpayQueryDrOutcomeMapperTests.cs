using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A7E1: offline contract of <see cref="VnpayQueryDrOutcomeMapper"/>. Pure: no database, no HTTP, no clock. Every test is a Fact with plain ASCII (no theory row is named after its data: the gate that compares what the build lists with what ran needs one name on both sides).
/// The two literals at the top are the signed R1 and R2 responses of the A7B tests (their checksums were computed outside the verifier), so the mapper is also fed what the real verifier hands out.
/// </summary>
public sealed class VnpayQueryDrOutcomeMapperTests
{
    private const string Secret = "TEST_ONLY_FAKE_SECRET_QDRRESP_01";

    private const string R1Hash = "da91602beb55bf8845c6cca11475bdc227fc8a2d0d0afe318544d1332144dd02c9578b189a3e85df0520971b3a22a7d402b1fd70303c765a5f7ed5115d3986fa";

    private const string R1Json = "{\"vnp_ResponseId\":\"RESP20261231A001\",\"vnp_Command\":\"querydr\",\"vnp_ResponseCode\":\"00\",\"vnp_Message\":\"Query Success\",\"vnp_TmnCode\":\"TESTTMN1\",\"vnp_TxnRef\":\"bha0123456789abcdef0123456789abcdef\"," +
        "\"vnp_Amount\":\"150000000\",\"vnp_BankCode\":\"NCB\",\"vnp_PayDate\":\"20261231235812\",\"vnp_TransactionNo\":\"14012345\",\"vnp_TransactionType\":\"01\",\"vnp_TransactionStatus\":\"00\"," +
        "\"vnp_OrderInfo\":\"Pay booking bha-0001: deposit, night 2\",\"vnp_PromotionCode\":\"\",\"vnp_PromotionAmount\":\"\",\"vnp_SecureHash\":\"" + R1Hash + "\"}";

    private const string R2Hash = "fe5e72ea31f75ca8c89842ff992d5c0b232b0813ec24fb8cd5d8047a196ee22550e03cb07e2385dd874ad45905e7fd29b0e975bc2fa4f3f84c79e805724055a1";

    private const string R2Json = "{\"vnp_ResponseId\":\"Q2\",\"vnp_Command\":\"querydr\",\"vnp_ResponseCode\":\"00\",\"vnp_Message\":\"Query Success\",\"vnp_TmnCode\":\"TESTTMN1\",\"vnp_TxnRef\":\"bhafedcba9876543210fedcba9876543210\"," +
        "\"vnp_Amount\":\"2000000\",\"vnp_BankCode\":\"VNPAYQR\",\"vnp_PayDate\":\"\",\"vnp_TransactionNo\":\"0123\",\"vnp_TransactionType\":\"01\",\"vnp_TransactionStatus\":\"02\",\"vnp_OrderInfo\":\"q\"," +
        "\"vnp_PromotionCode\":\"PROMO12345AB\",\"vnp_PromotionAmount\":\"50000\",\"vnp_SecureHash\":\"" + R2Hash + "\"}";

    private static readonly string[] Statuses = ["00", "01", "02", "04", "05", "06", "07", "08", "09", "10", "11", "20"];

    private static VnpayQueryDrTransaction Tx(string status, string type = "01", string responseCode = "00", string transactionNo = "14012345", long amount = 1_500_000) =>
        new("bha_0123456789abcdef0123456789abcdef", "TESTTMN1", amount, responseCode, status, type, transactionNo, "20261231235812");

    private static void AssertCarriesNothing(VnpayQueryDrOutcome outcome)
    {
        Assert.Null(outcome.ProviderTransactionId);
        Assert.Null(outcome.AmountVnd);
    }

    private static void AssertUnresolved(VnpayQueryDrOutcome outcome, VnpayQueryDrUnresolvedReason reason)
    {
        Assert.Equal(VnpayQueryDrOutcomeKind.Unresolved, outcome.Kind);
        Assert.Equal(reason, outcome.Reason);
        AssertCarriesNothing(outcome);
    }

    [Fact]
    public void Only_response_00_type_01_status_00_with_a_usable_number_is_a_reported_payment_and_it_keeps_number_and_amount()
    {
        var outcome = VnpayQueryDrOutcomeMapper.Map(Tx("00", amount: 20_000));

        Assert.Equal(VnpayQueryDrOutcomeKind.PaymentReported, outcome.Kind);
        Assert.Equal("14012345", outcome.ProviderTransactionId);
        Assert.Equal(20_000L, outcome.AmountVnd);
        Assert.Null(outcome.Reason);
    }

    [Fact]
    public void A_transaction_number_is_kept_character_for_character_with_its_leading_zeros()
    {
        foreach (var number in new[] { "0123", "000000000000001", "1", "100", "999999999999999" })
        {
            Assert.Equal(number, VnpayQueryDrOutcomeMapper.Map(Tx("00", transactionNo: number)).ProviderTransactionId);
        }
    }

    [Fact]
    public void A_paid_status_with_an_empty_zero_or_malformed_number_is_unresolved_and_names_no_payment()
    {
        // empty, all zeros (1 and 15 long), 16 digits, a letter, a space either side, a line feed, full-width digits, a sign, a dot
        foreach (var number in new[] { "", "0", "000", "000000000000000", "1234567890123456", "12a4", " 123", "123 ", "123\n", "\uFF11\uFF12\uFF13", "-123", "1.5" })
        {
            AssertUnresolved(VnpayQueryDrOutcomeMapper.Map(Tx("00", transactionNo: number)), VnpayQueryDrUnresolvedReason.InvalidTransactionNo);
        }
    }

    [Fact]
    public void Status_01_and_02_on_a_payment_report_no_collection_and_carry_no_data_of_the_transaction()
    {
        foreach (var status in new[] { "01", "02" })
        {
            var outcome = VnpayQueryDrOutcomeMapper.Map(Tx(status));

            Assert.Equal(VnpayQueryDrOutcomeKind.NoCollectionReported, outcome.Kind);
            Assert.Null(outcome.Reason);
            AssertCarriesNothing(outcome);
        }
    }

    [Fact]
    public void No_collection_does_not_depend_on_the_number_because_it_names_nothing()
    {
        foreach (var number in new[] { "0", "", "0123", "14012345" })
        {
            Assert.Equal(VnpayQueryDrOutcomeKind.NoCollectionReported, VnpayQueryDrOutcomeMapper.Map(Tx("01", transactionNo: number)).Kind);
        }
    }

    [Fact]
    public void A_refund_or_any_other_type_is_never_a_payment_whatever_its_status_or_number()
    {
        foreach (var type in new[] { "02", "03", "04", "00", "", "1", "001", "ab" })
        {
            foreach (var status in Statuses)
            {
                AssertUnresolved(VnpayQueryDrOutcomeMapper.Map(Tx(status, type)), VnpayQueryDrUnresolvedReason.NotPaymentTransaction);
            }
        }
    }

    [Fact]
    public void A_payment_with_a_status_that_is_not_00_01_or_02_is_unresolved_including_the_codes_of_one_source_only()
    {
        // 04 reversal, 07 suspected fraud, 05/06/09 refund-only, 08/10/11/20 only in the PDF, and codes in neither table
        foreach (var status in new[] { "04", "05", "06", "07", "08", "09", "10", "11", "20", "03", "12", "99", "", "0", "000", "ab" })
        {
            AssertUnresolved(VnpayQueryDrOutcomeMapper.Map(Tx(status)), VnpayQueryDrUnresolvedReason.StatusNotMapped);
        }
    }

    [Fact]
    public void A_response_code_other_than_00_stops_everything_even_with_a_paid_status()
    {
        foreach (var code in new[] { "02", "03", "08", "91", "94", "97", "99", "", "0", "000", "0 " })
        {
            foreach (var type in new[] { "01", "02", "03" })
            {
                foreach (var status in Statuses)
                {
                    AssertUnresolved(VnpayQueryDrOutcomeMapper.Map(Tx(status, type, code)), VnpayQueryDrUnresolvedReason.QueryNotSuccessful);
                }
            }
        }
    }

    [Fact]
    public void The_matrix_of_every_known_type_and_status_has_exactly_one_reported_payment_and_two_no_collections()
    {
        var kinds = new List<(string Type, string Status, VnpayQueryDrOutcomeKind Kind)>();
        foreach (var type in new[] { "01", "02", "03" })
        {
            foreach (var status in Statuses)
            {
                kinds.Add((type, status, VnpayQueryDrOutcomeMapper.Map(Tx(status, type)).Kind));
            }
        }

        Assert.Equal(36, kinds.Count);
        Assert.Equal([("01", "00")], kinds.Where(k => k.Kind == VnpayQueryDrOutcomeKind.PaymentReported).Select(k => (k.Type, k.Status)).ToArray());
        Assert.Equal([("01", "01"), ("01", "02")], kinds.Where(k => k.Kind == VnpayQueryDrOutcomeKind.NoCollectionReported).Select(k => (k.Type, k.Status)).ToArray());
        Assert.Equal(33, kinds.Count(k => k.Kind == VnpayQueryDrOutcomeKind.Unresolved));
    }

    [Fact]
    public void An_outcome_prints_no_member_and_a_null_transaction_is_refused()
    {
        var reported = VnpayQueryDrOutcomeMapper.Map(Tx("00", transactionNo: "14012345", amount: 1_500_000));

        Assert.DoesNotContain("14012345", reported.ToString());
        Assert.DoesNotContain("1500000", reported.ToString());
        Assert.Throws<ArgumentNullException>(() => VnpayQueryDrOutcomeMapper.Map(null!));
    }

    [Fact]
    public void What_the_real_verifier_hands_out_maps_a_paid_response_to_a_payment_and_an_errored_one_to_no_collection()
    {
        Assert.True(VnpayQueryDrResponseVerifier.TryVerify(R1Json, new VnpayQueryDrExpectation("TESTTMN1", "bha_0123456789abcdef0123456789abcdef", 1_500_000), Secret, out var paid, out _));
        var reported = VnpayQueryDrOutcomeMapper.Map(paid!);
        Assert.Equal(VnpayQueryDrOutcomeKind.PaymentReported, reported.Kind);
        Assert.Equal("14012345", reported.ProviderTransactionId);
        Assert.Equal(1_500_000L, reported.AmountVnd);

        // R2: status 02 and TransactionNo "0123" (a leading zero): no collection, and the number is not carried
        Assert.True(VnpayQueryDrResponseVerifier.TryVerify(R2Json, new VnpayQueryDrExpectation("TESTTMN1", "bha_fedcba9876543210fedcba9876543210", 20_000), Secret, out var errored, out _));
        var none = VnpayQueryDrOutcomeMapper.Map(errored!);
        Assert.Equal(VnpayQueryDrOutcomeKind.NoCollectionReported, none.Kind);
        AssertCarriesNothing(none);
    }
}
