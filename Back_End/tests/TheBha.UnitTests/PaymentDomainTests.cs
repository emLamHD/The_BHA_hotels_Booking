using System.Reflection;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;
using TheBha.Domain.Payments;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR14 P1: the amount rules (Full, 30% deposit rounded up to a đồng), the attempt, the money rows and the provider event keep to S2 §4.2–4.4. No policy (D5, D8, D12) is exercised: none is implemented.</summary>
public sealed class PaymentDomainTests
{
    private const long Max = PaymentAmountRules.MaxTotalAmount;
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 3, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', 64);
    private static readonly Guid Property = Guid.Parse("10000000-0000-0000-0000-000000000001");

    // ---- amounts ----

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 1)]
    [InlineData(7, 3)]
    [InlineData(10, 3)]
    [InlineData(100, 30)]
    [InlineData(101, 31)]
    [InlineData(1_000_001, 300_001)]
    [InlineData(Max, 3_000_000_000_000_000)]
    public void The_deposit_is_thirty_percent_rounded_up_to_a_dong_and_never_above_the_total(long total, long deposit)
    {
        Assert.Equal(deposit, PaymentAmountRules.Deposit(total));
        Assert.Equal(new PaymentQuote(PaymentOption.Deposit30, total, deposit, 1), PaymentAmountRules.Quote(PaymentOption.Deposit30, total));
        Assert.Equal(new PaymentQuote(PaymentOption.Full, total, total, 1), PaymentAmountRules.Quote(PaymentOption.Full, total));
    }

    [Fact]
    public void The_integer_formula_agrees_with_exact_decimal_rounding_for_every_small_total()
    {
        for (long total = 1; total <= 5_000; total++)
        {
            Assert.Equal((long)decimal.Ceiling(total * 0.3m), PaymentAmountRules.Deposit(total));
            Assert.InRange(PaymentAmountRules.Deposit(total), 1, total);
        }
    }

    [Theory]
    [InlineData("0", "VND")]
    [InlineData("-1", "VND")]
    [InlineData("100.5", "VND")]
    [InlineData("10000000000000000", "VND")] // the maximum plus one
    [InlineData("79228162514264337593543950335", "VND")] // decimal.MaxValue
    [InlineData("1000", "USD")]
    [InlineData("1000", "")]
    public void A_total_that_is_not_a_positive_whole_dong_in_range_and_vnd_is_refused_not_rounded(string total, string currency)
    {
        Assert.Throws<DomainException>(() => PaymentAmountRules.Quote(PaymentOption.Deposit30, decimal.Parse(total), currency));
    }

    [Fact]
    public void A_decimal_total_with_zero_fraction_is_accepted_in_any_letter_case_and_the_option_must_be_defined()
    {
        Assert.Equal(1_500_000, PaymentAmountRules.ToTotal(1_500_000.00m, "vnd"));
        Assert.Equal(Max, PaymentAmountRules.ToTotal(Max, "VND"));
        Assert.Throws<DomainException>(() => PaymentAmountRules.Quote((PaymentOption)9, 100));
        Assert.Throws<DomainException>(() => PaymentAmountRules.Deposit(0));
        Assert.Throws<DomainException>(() => PaymentAmountRules.Deposit(Max + 1));
    }

    // ---- attempt ----

    private static InventoryHold NewHold(decimal unit = 1_000_001m, Guid? customerAccountId = null, string? guestHash = null, DateTimeOffset? at = null) =>
        new(Guid.NewGuid(), Property, Guid.NewGuid(), 1, customerAccountId, "Guest", "guest@example.com", "+84 912 345 678", new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 21), 1, 0, "VND",
            at ?? Now, Hash, Hash, customerAccountId is null ? guestHash ?? Hash : null, [new NightlyCommitmentSnapshot(new DateOnly(2026, 12, 20), Guid.NewGuid(), unit)]);

    private static PaymentAttempt NewAttempt(InventoryHold? hold = null, PaymentOption option = PaymentOption.Deposit30, Guid? customer = null, string? guest = null) =>
        new(Guid.NewGuid(), hold ?? NewHold(), option, customer, customer is null ? guest ?? Hash : null, Hash, Hash, Hash, "fake", "ref-1", Now);

    [Fact]
    public void An_attempt_takes_its_amounts_and_expiry_from_the_hold_and_copies_no_prices()
    {
        var hold = NewHold(1_000_001m);
        var attempt = NewAttempt(hold);

        Assert.Equal((hold.Id, hold.PropertyId, PaymentAttemptStatus.Initiated), (attempt.HoldId, attempt.PropertyId, attempt.Status));
        Assert.Equal((1_000_001L, 300_001L, 1), (attempt.TotalAmount, attempt.PayableAmount, attempt.RulesVersion));
        Assert.Equal(new PaymentQuote(PaymentOption.Deposit30, 1_000_001, 300_001, 1), attempt.Quote);
        Assert.Equal((hold.CreatedAtUtc, hold.ExpiresAtUtc, "VND"), (attempt.CreatedAtUtc, attempt.ExpiresAtUtc, attempt.CurrencyCode));
        Assert.Equal(hold.CreatedAtUtc + InventoryHold.Lifetime, attempt.ExpiresAtUtc);
        Assert.True(attempt.SnapshotAppliesAt(attempt.ExpiresAtUtc.AddTicks(-1)));
        Assert.False(attempt.SnapshotAppliesAt(attempt.ExpiresAtUtc));
        Assert.Equal(300_001L, NewAttempt(hold).PayableAmount); // the hold is read, not changed
        Assert.Equal(1_000_001L, NewAttempt(hold, PaymentOption.Full).PayableAmount);
    }

    [Fact]
    public void The_amounts_expiry_and_hold_of_an_attempt_have_no_public_setter_so_the_snapshot_cannot_be_recomputed()
    {
        foreach (var name in new[] { "HoldId", "PropertyId", "Option", "CurrencyCode", "TotalAmount", "PayableAmount", "RulesVersion", "ExpiresAtUtc", "CreatedAtUtc", "CustomerAccountId", "GuestAccessTokenHash", "ProviderReference", "Status", "ReservationId" })
        {
            Assert.False(typeof(PaymentAttempt).GetProperty(name)!.SetMethod!.IsPublic, name);
        }

        Assert.DoesNotContain(typeof(PaymentAttempt).GetMethods(BindingFlags.Public | BindingFlags.Instance), method => method.Name is "Requote" or "Recalculate" or "SetAmount");
    }

    [Fact]
    public void An_attempt_needs_an_active_unexpired_hold_that_no_customer_account_owns_and_exactly_one_owner_of_its_own()
    {
        Assert.Throws<DomainException>(() => NewAttempt(NewHold(customerAccountId: Guid.NewGuid()))); // a signed-in owner of the hold could cancel it through the public route
        var cancelled = NewHold();
        cancelled.Cancel();
        Assert.Throws<DomainException>(() => NewAttempt(cancelled));
        var old = NewHold(at: Now - InventoryHold.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Throws<DomainException>(() => NewAttempt(old));

        var owned = NewAttempt(customer: Guid.NewGuid());
        Assert.True(owned.CustomerAccountId.HasValue && owned.GuestAccessTokenHash is null);
        var guest = NewAttempt();
        Assert.True(guest.CustomerAccountId is null && guest.GuestAccessTokenHash == Hash);
        Assert.Throws<DomainException>(() => new PaymentAttempt(Guid.NewGuid(), NewHold(), PaymentOption.Full, Guid.NewGuid(), Hash, Hash, Hash, Hash, "fake", "r", Now)); // both
        Assert.Throws<DomainException>(() => new PaymentAttempt(Guid.NewGuid(), NewHold(), PaymentOption.Full, null, null, Hash, Hash, Hash, "fake", "r", Now)); // neither
        Assert.Throws<DomainException>(() => new PaymentAttempt(Guid.NewGuid(), NewHold(), PaymentOption.Full, null, Hash, "not-a-hash", Hash, Hash, "fake", "r", Now));
        Assert.Throws<DomainException>(() => new PaymentAttempt(Guid.NewGuid(), NewHold(), PaymentOption.Full, null, Hash, Hash, Hash, Hash, " ", "r", Now));
    }

    [Fact]
    public void A_bound_merchant_is_set_only_by_the_constructor_exactly_as_given_and_a_blank_overlong_or_control_one_is_refused()
    {
        Assert.Null(NewAttempt().ProviderMerchant);
        var bound = new PaymentAttempt(Guid.NewGuid(), NewHold(), PaymentOption.Full, null, Hash, Hash, Hash, Hash, "fake", "ref-1", Now, "TESTMRC1");
        Assert.Equal("TESTMRC1", bound.ProviderMerchant);
        Assert.False(typeof(PaymentAttempt).GetProperty(nameof(PaymentAttempt.ProviderMerchant))!.SetMethod!.IsPublic);

        bound.RecordSession("session-1", Now.AddMinutes(1));
        bound.Expire(Now.AddMinutes(16));
        Assert.Equal("TESTMRC1", bound.ProviderMerchant); // no later step touches it

        foreach (var refused in new[] { string.Empty, "   ", new string('a', 129), "TEST\nMRC" })
        {
            Assert.Throws<DomainException>(() => new PaymentAttempt(Guid.NewGuid(), NewHold(), PaymentOption.Full, null, Hash, Hash, Hash, Hash, "fake", "ref-1", Now, refused));
        }
    }

    [Fact]
    public void Only_the_edges_of_the_state_diagram_are_allowed_and_confirmed_cancelled_and_failed_are_final()
    {
        var allowed = new HashSet<(PaymentAttemptStatus, PaymentAttemptStatus)>
        {
            (PaymentAttemptStatus.Initiated, PaymentAttemptStatus.AwaitingPayment), (PaymentAttemptStatus.Initiated, PaymentAttemptStatus.Confirmed), (PaymentAttemptStatus.Initiated, PaymentAttemptStatus.Failed), (PaymentAttemptStatus.Initiated, PaymentAttemptStatus.Expired), (PaymentAttemptStatus.Initiated, PaymentAttemptStatus.NeedsReview),
            (PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Confirmed), (PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Expired), (PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Cancelled),
            (PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Failed), (PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.NeedsReview),
            (PaymentAttemptStatus.Expired, PaymentAttemptStatus.Confirmed), (PaymentAttemptStatus.Expired, PaymentAttemptStatus.NeedsReview),
            (PaymentAttemptStatus.NeedsReview, PaymentAttemptStatus.Confirmed), (PaymentAttemptStatus.NeedsReview, PaymentAttemptStatus.Cancelled)
        };
        var all = Enum.GetValues<PaymentAttemptStatus>();
        foreach (var from in all)
        {
            foreach (var to in all)
            {
                Assert.Equal(allowed.Contains((from, to)), PaymentAttemptStatusRules.CanTransition(from, to));
            }
        }

        Assert.All([PaymentAttemptStatus.Confirmed, PaymentAttemptStatus.Cancelled, PaymentAttemptStatus.Failed], status => Assert.True(PaymentAttemptStatusRules.IsFinal(status)));
        Assert.All([PaymentAttemptStatus.Initiated, PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Expired, PaymentAttemptStatus.NeedsReview], status => Assert.False(PaymentAttemptStatusRules.IsFinal(status)));
        Assert.Equal([PaymentAttemptStatus.Initiated, PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Expired, PaymentAttemptStatus.NeedsReview], all.Where(PaymentAttemptStatusRules.CanStillConfirm));
    }

    [Fact]
    public void A_stored_link_and_its_date_are_kept_with_the_reference_exactly_as_given_once_and_only_as_a_pair()
    {
        const string Url = "https://pay.example/p?a=1&b=%2F";
        var attempt = NewAttempt();
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-1", Now.AddSeconds(1), Url, null)); // half a pair, either half
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-1", Now.AddSeconds(1), null, "20250102030405"));
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-1", Now.AddSeconds(1), Url, "2025010203040"));
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-1", Now.AddSeconds(1), Url, "2025010203040x"));
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-1", Now.AddSeconds(1), " ", "20250102030405"));
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-1", Now.AddSeconds(1), new string('a', 2049), "20250102030405"));
        Assert.Equal((PaymentAttemptStatus.Initiated, null, null, 0), (attempt.Status, attempt.CheckoutUrl, attempt.CheckoutTransactionDate, attempt.Version)); // nothing was kept

        attempt.RecordSession("sess-1", Now.AddSeconds(1), Url, "20250102030405");
        Assert.Equal((PaymentAttemptStatus.AwaitingPayment, Url, "20250102030405", 1), (attempt.Status, attempt.CheckoutUrl, attempt.CheckoutTransactionDate, attempt.Version));
        attempt.RecordSession("sess-1", Now.AddSeconds(2), Url, "20250102030405"); // the same session again changes nothing
        Assert.Equal(1, attempt.Version);
        Assert.True(attempt.HoldsSession("sess-1", Url, "20250102030405"));
        Assert.False(attempt.HoldsSession("sess-1", null, null));
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-1", Now.AddSeconds(3), Url + "&x=1", "20250102030405"));
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-1", Now.AddSeconds(3), Url, "20260102030405"));
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-1", Now.AddSeconds(3)));
        Assert.Equal((Url, "20250102030405", 1), (attempt.CheckoutUrl, attempt.CheckoutTransactionDate, attempt.Version));

        var plain = NewAttempt(); // a reference-only session cannot be given a link later
        plain.RecordSession("sess-1", Now.AddSeconds(1));
        Assert.Throws<DomainException>(() => plain.RecordSession("sess-1", Now.AddSeconds(2), Url, "20250102030405"));
        Assert.Null(plain.CheckoutUrl);
    }

    [Fact]
    public void An_attempt_moves_forward_only_confirms_with_its_reservation_and_a_wrong_move_changes_nothing()
    {
        var attempt = NewAttempt();
        Assert.Throws<DomainException>(() => attempt.Cancel(Now)); // no Initiated → Cancelled edge in S2
        Assert.Equal((PaymentAttemptStatus.Initiated, 0), (attempt.Status, attempt.Version));

        attempt.RecordSession("sess-1", Now.AddSeconds(1));
        Assert.Equal((PaymentAttemptStatus.AwaitingPayment, "sess-1", 1), (attempt.Status, attempt.ProviderSessionRef, attempt.Version));
        attempt.RecordSession("sess-1", Now.AddSeconds(2)); // the same reference again changes nothing
        Assert.Equal(1, attempt.Version);
        Assert.Throws<DomainException>(() => attempt.RecordSession("sess-2", Now.AddSeconds(3)));
        Assert.Throws<DomainException>(() => attempt.Confirm(Guid.Empty, Now.AddSeconds(3)));
        Assert.Throws<DomainException>(() => attempt.Expire(Now.AddSeconds(-5))); // the clock cannot go back

        var reservation = Guid.NewGuid();
        attempt.Confirm(reservation, Now.AddSeconds(4));
        Assert.Equal((PaymentAttemptStatus.Confirmed, reservation), (attempt.Status, attempt.ReservationId));
        attempt.RecordSession("sess-1", Now.AddSeconds(5)); // late: the status is not touched
        Assert.Equal(PaymentAttemptStatus.Confirmed, attempt.Status);
        Assert.Throws<DomainException>(() => attempt.Fail(Now.AddSeconds(6)));
        Assert.Throws<DomainException>(() => attempt.Expire(Now.AddSeconds(6)));
    }

    [Fact]
    public void Money_before_the_session_is_saved_confirms_an_initiated_attempt_and_a_late_session_does_not_lower_it()
    {
        var attempt = NewAttempt();
        attempt.Confirm(Guid.NewGuid(), Now.AddSeconds(1));
        attempt.RecordSession("sess-late", Now.AddSeconds(2));
        Assert.Equal((PaymentAttemptStatus.Confirmed, "sess-late"), (attempt.Status, attempt.ProviderSessionRef));

        var expired = NewAttempt();
        expired.Expire(Now.AddMinutes(16));
        expired.Confirm(Guid.NewGuid(), Now.AddMinutes(17)); // the graph edge only; whether stock allows it is PR16 and D5
        Assert.Equal(PaymentAttemptStatus.Confirmed, expired.Status);
    }

    [Fact]
    public void The_observed_paid_total_only_rises()
    {
        var attempt = NewAttempt();
        attempt.ObservePaidTotal(500, Now.AddSeconds(1));
        attempt.ObservePaidTotal(400, Now.AddSeconds(2)); // lower: ignored
        Assert.Equal((500L, Now.AddSeconds(1)), (attempt.ObservedPaidTotal, attempt.ObservedAtUtc));
        attempt.ObservePaidTotal(800, Now.AddSeconds(3));
        Assert.Equal(800L, attempt.ObservedPaidTotal);
        Assert.Throws<DomainException>(() => attempt.ObservePaidTotal(0, Now.AddSeconds(4)));
    }

    // ---- charges and refunds ----

    private static PaymentTransaction Charge(long amount = 1_000, Guid? attempt = null, string txn = "txn-1") =>
        PaymentTransaction.NewCharge(Guid.NewGuid(), "fake", "ref-1", txn, amount, "VND", attempt, Now);

    [Fact]
    public void A_charge_has_its_gateway_transaction_id_starts_pending_and_refuses_a_bad_amount_currency_or_id()
    {
        var charge = Charge(attempt: null);
        Assert.Equal((PaymentTransactionKind.Charge, PaymentDisposition.Pending, "txn-1", 0L, 0L), (charge.Kind, charge.Disposition, charge.ProviderTransactionId, charge.RefundReservedTotal, charge.RefundedTotal));
        Assert.Null(charge.AttemptId);
        Assert.Null(charge.RefundStatus);
        Assert.Throws<DomainException>(() => Charge(0));
        Assert.Throws<DomainException>(() => Charge(Max + 1));
        Assert.Throws<DomainException>(() => Charge(txn: " "));
        Assert.Throws<DomainException>(() => PaymentTransaction.NewCharge(Guid.NewGuid(), "fake", "r", "t", 1, "USD", null, Now));
        Assert.Throws<DomainException>(() => PaymentTransaction.NewCharge(Guid.NewGuid(), "fake", "r", "t", 1, "VND", Guid.Empty, Now));
    }

    [Fact]
    public void A_charge_disposition_only_moves_along_the_table_and_applied_and_failed_are_final()
    {
        var attempt = Guid.NewGuid();
        var applied = Charge(attempt: attempt);
        applied.MarkApplicable(Now.AddSeconds(1));
        Assert.Equal(Now.AddSeconds(1), applied.VerifiedAtUtc);
        Assert.Throws<DomainException>(() => applied.MarkFailed(Now.AddSeconds(2))); // money confirmed cannot become "no money"
        var entry = Guid.NewGuid();
        applied.Apply(entry, Now.AddSeconds(2));
        Assert.Equal((PaymentDisposition.Applied, entry), (applied.Disposition, applied.FolioEntryId));
        Assert.Throws<DomainException>(() => applied.MarkUnderReview(PaymentReviewReason.SecondCharge, Now.AddSeconds(3)));
        Assert.Throws<DomainException>(() => applied.Apply(Guid.NewGuid(), Now.AddSeconds(3)));
        Assert.Throws<DomainException>(() => applied.MarkApplicable(Now.AddSeconds(3)));

        var failed = Charge(attempt: attempt, txn: "txn-2");
        failed.MarkFailed(Now.AddSeconds(1));
        Assert.Throws<DomainException>(() => failed.MarkApplicable(Now.AddSeconds(2)));
        Assert.Throws<DomainException>(() => failed.Apply(Guid.NewGuid(), Now.AddSeconds(2)));

        var pending = Charge(attempt: attempt, txn: "txn-3");
        Assert.Throws<DomainException>(() => pending.Apply(Guid.NewGuid(), Now.AddSeconds(1))); // not verified yet
    }

    [Fact]
    public void A_charge_without_an_attempt_cannot_be_applied_and_links_to_one_only_once()
    {
        var unmatched = Charge();
        unmatched.MarkUnderReview(PaymentReviewReason.UnknownReference, Now.AddSeconds(1));
        Assert.Equal((PaymentDisposition.UnderReview, PaymentReviewReason.UnknownReference), (unmatched.Disposition, unmatched.ReviewReason));
        Assert.Throws<DomainException>(() => unmatched.Apply(Guid.NewGuid(), Now.AddSeconds(2)));
        var attempt = Guid.NewGuid();
        unmatched.LinkToAttempt(attempt, Now.AddSeconds(2));
        unmatched.LinkToAttempt(attempt, Now.AddSeconds(3)); // again: no-op
        Assert.Throws<DomainException>(() => unmatched.LinkToAttempt(Guid.NewGuid(), Now.AddSeconds(4)));
        Assert.Throws<DomainException>(() => unmatched.Apply(Guid.NewGuid(), Now.AddSeconds(4))); // still UnknownReference: refund only
    }

    [Theory]
    [InlineData(PaymentReviewReason.AttemptTerminal)]
    [InlineData(PaymentReviewReason.SecondCharge)]
    [InlineData(PaymentReviewReason.Mismatch)]
    [InlineData(PaymentReviewReason.UnknownReference)]
    [InlineData(PaymentReviewReason.OutsideWindow)]
    [InlineData(PaymentReviewReason.StopSell)]
    [InlineData(PaymentReviewReason.CheckInPassed)]
    [InlineData(PaymentReviewReason.InconsistentHold)]
    [InlineData(PaymentReviewReason.SnapshotMismatch)]
    [InlineData(PaymentReviewReason.PaidAtOutOfRange)]
    public void Money_under_review_for_any_reason_but_no_stock_late_can_only_be_refunded(PaymentReviewReason reason)
    {
        var charge = Charge(attempt: Guid.NewGuid());
        charge.MarkApplicable(Now.AddSeconds(1));
        charge.MarkUnderReview(reason, Now.AddSeconds(2));
        Assert.Throws<DomainException>(() => charge.Apply(Guid.NewGuid(), Now.AddSeconds(3)));
        Assert.Equal(PaymentDisposition.UnderReview, charge.Disposition);
        charge.RequestRefund(Guid.NewGuid(), "key-1", Hash, 1_000, Now.AddSeconds(4)); // refund is open to it
    }

    [Fact]
    public void A_no_stock_late_charge_is_applied_only_while_no_refund_is_reserved_and_a_refund_then_blocks_it()
    {
        var free = Charge(attempt: Guid.NewGuid());
        free.MarkUnderReview(PaymentReviewReason.NoStockLate, Now.AddSeconds(1));
        var entry = Guid.NewGuid();
        free.Apply(entry, Now.AddSeconds(2));
        Assert.Equal((PaymentDisposition.Applied, null, entry), (free.Disposition, free.ReviewReason, free.FolioEntryId));

        var reserved = Charge(attempt: Guid.NewGuid(), txn: "txn-2");
        reserved.MarkUnderReview(PaymentReviewReason.NoStockLate, Now.AddSeconds(1));
        var refund = reserved.RequestRefund(Guid.NewGuid(), "key-1", Hash, 100, Now.AddSeconds(2));
        Assert.Throws<DomainException>(() => reserved.Apply(Guid.NewGuid(), Now.AddSeconds(3)));
        refund.Cancel(reserved, Now.AddSeconds(4)); // the reservation is released: the booking can be confirmed after all
        reserved.Apply(Guid.NewGuid(), Now.AddSeconds(5));
        Assert.Equal(PaymentDisposition.Applied, reserved.Disposition);
    }

    // ---- PR16J: what a pending charge waits for ----

    [Fact]
    public void A_pending_charge_stores_what_it_waits_for_once_and_a_replay_changes_neither_version_nor_time()
    {
        var charge = Charge(attempt: Guid.NewGuid());
        Assert.Null(charge.WaitReason);

        Assert.True(charge.RecordWait(PaymentWaitReason.GatewayTimeMissing, Now.AddSeconds(1)));
        var (version, updated) = (charge.Version, charge.UpdatedAtUtc);
        Assert.False(charge.RecordWait(PaymentWaitReason.GatewayTimeMissing, Now.AddSeconds(5))); // the same reason again is not a write
        Assert.Equal((PaymentWaitReason.GatewayTimeMissing, version, updated), (charge.WaitReason, charge.Version, charge.UpdatedAtUtc));

        Assert.True(charge.RecordWait(PaymentWaitReason.PropertyInactive, Now.AddSeconds(6))); // another cause replaces it
        Assert.Equal((PaymentWaitReason.PropertyInactive, PaymentDisposition.Pending), (charge.WaitReason, charge.Disposition));
        Assert.Throws<DomainException>(() => charge.RecordWait(PaymentWaitReason.RoomTypeInactive, Now)); // the clock never goes back
        Assert.Throws<DomainException>(() => charge.RecordWait((PaymentWaitReason)99, Now.AddSeconds(7)));
    }

    [Fact]
    public void Only_a_pending_charge_can_wait_and_a_wait_is_forgotten_when_the_charge_leaves_pending_any_way_but_an_expired_wait()
    {
        var applicable = Charge(attempt: Guid.NewGuid());
        applicable.RecordWait(PaymentWaitReason.HoldValidStockShort, Now.AddSeconds(1));
        applicable.MarkApplicable(Now.AddSeconds(2));
        Assert.Null(applicable.WaitReason);
        var entry = Guid.NewGuid();
        applicable.Apply(entry, Now.AddSeconds(3));
        Assert.Null(applicable.WaitReason);
        Assert.Throws<DomainException>(() => applicable.RecordWait(PaymentWaitReason.PropertyInactive, Now.AddSeconds(4))); // Applied: no wait

        foreach (var reason in new[] { PaymentReviewReason.NoStockLate, PaymentReviewReason.OutsideWindow, PaymentReviewReason.StopSell, PaymentReviewReason.CheckInPassed })
        {
            var reviewed = Charge(attempt: Guid.NewGuid(), txn: $"txn-{reason}");
            reviewed.RecordWait(PaymentWaitReason.RoomTypeInactive, Now.AddSeconds(1));
            reviewed.MarkUnderReview(reason, Now.AddSeconds(2));
            Assert.Equal((reason, null), (reviewed.ReviewReason, reviewed.WaitReason));
            Assert.Throws<DomainException>(() => reviewed.RecordWait(PaymentWaitReason.PropertyInactive, Now.AddSeconds(3)));
        }

        var failed = Charge(attempt: Guid.NewGuid(), txn: "txn-failed");
        failed.RecordWait(PaymentWaitReason.PropertyInactive, Now.AddSeconds(1));
        failed.MarkFailed(Now.AddSeconds(2));
        Assert.Null(failed.WaitReason);
    }

    [Fact]
    public void An_expired_wait_keeps_the_stored_cause_or_takes_the_one_just_seen_and_is_refund_only()
    {
        var stored = Charge(attempt: Guid.NewGuid());
        stored.RecordWait(PaymentWaitReason.GatewayTimeMissing, Now.AddSeconds(1));
        stored.MarkWaitExpired(PaymentWaitReason.PropertyInactive, Now.AddSeconds(2)); // the cause that was waited for, not the latest sight
        Assert.Equal((PaymentDisposition.UnderReview, PaymentReviewReason.WaitExpired, PaymentWaitReason.GatewayTimeMissing, Now.AddSeconds(2)), (stored.Disposition, stored.ReviewReason, stored.WaitReason, stored.VerifiedAtUtc));
        Assert.Throws<DomainException>(() => stored.Apply(Guid.NewGuid(), Now.AddSeconds(3)));
        Assert.Throws<DomainException>(() => stored.MarkWaitExpired(PaymentWaitReason.PropertyInactive, Now.AddSeconds(4))); // not pending any more
        stored.RequestRefund(Guid.NewGuid(), "key-1", Hash, 1_000, Now.AddSeconds(5));

        var first = Charge(attempt: Guid.NewGuid(), txn: "txn-2"); // met a wait reason for the first time at or after the deadline
        first.MarkWaitExpired(PaymentWaitReason.RoomTypeInactive, Now.AddSeconds(1));
        Assert.Equal((PaymentReviewReason.WaitExpired, PaymentWaitReason.RoomTypeInactive), (first.ReviewReason, first.WaitReason));

        Assert.Throws<DomainException>(() => Charge(txn: "txn-3").MarkUnderReview(PaymentReviewReason.WaitExpired, Now.AddSeconds(1))); // never without its cause
        Assert.Throws<DomainException>(() => Charge(txn: "txn-4").MarkWaitExpired((PaymentWaitReason)99, Now.AddSeconds(1)));
        var applicable = Charge(attempt: Guid.NewGuid(), txn: "txn-5");
        applicable.MarkApplicable(Now.AddSeconds(1));
        Assert.Throws<DomainException>(() => applicable.MarkWaitExpired(PaymentWaitReason.PropertyInactive, Now.AddSeconds(2)));
    }

    [Fact]
    public void A_refund_never_waits_and_the_wait_reasons_fit_their_column()
    {
        var charge = Charge(attempt: Guid.NewGuid());
        charge.MarkUnderReview(PaymentReviewReason.StopSell, Now.AddSeconds(1));
        Assert.Null(charge.RequestRefund(Guid.NewGuid(), "key-1", Hash, 100, Now.AddSeconds(2)).WaitReason);
        Assert.Throws<DomainException>(() => charge.RequestRefund(Guid.NewGuid(), "key-2", Hash, 100, Now.AddSeconds(3)).RecordWait(PaymentWaitReason.PropertyInactive, Now.AddSeconds(4)));
        Assert.All(Enum.GetNames<PaymentWaitReason>().Concat(Enum.GetNames<PaymentReviewReason>()), name => Assert.InRange(name.Length, 1, 20)); // varchar(20)
    }

    [Fact]
    public void A_refund_is_a_separate_row_that_points_at_its_charge_and_reserves_part_of_it()
    {
        var charge = Charge(1_000);
        Assert.Throws<DomainException>(() => charge.RequestRefund(Guid.NewGuid(), "k", Hash, 100, Now)); // Pending: not refundable
        charge.MarkApplicable(Now.AddSeconds(1));
        Assert.Throws<DomainException>(() => charge.RequestRefund(Guid.NewGuid(), "k", Hash, 100, Now.AddSeconds(2))); // Applicable: not yet
        charge.MarkUnderReview(PaymentReviewReason.SecondCharge, Now.AddSeconds(2));

        var refund = charge.RequestRefund(Guid.NewGuid(), "key-1", Hash, 400, Now.AddSeconds(3));
        Assert.Equal((PaymentTransactionKind.Refund, PaymentRefundStatus.Requested, charge.Id, PaymentTransactionKind.Charge, "key-1", 400L), (refund.Kind, refund.RefundStatus, refund.OriginalTransactionId, refund.OriginalKind, refund.RefundRequestKey, refund.Amount));
        Assert.Equal((charge.Provider, charge.ProviderReference, "VND", null), (refund.Provider, refund.ProviderReference, refund.CurrencyCode, refund.ProviderTransactionId));
        Assert.Null(refund.Disposition);
        Assert.Null(refund.RefundReservedTotal);
        Assert.Equal((400L, 0L, PaymentRefundView.RefundOpen), (charge.RefundReservedTotal, charge.RefundedTotal, charge.RefundView));
        Assert.Throws<DomainException>(() => refund.MarkApplicable(Now)); // a refund has no charge disposition
        Assert.Throws<DomainException>(() => _ = refund.RefundView);
    }

    [Fact]
    public void Refund_totals_never_pass_the_charge_whatever_the_number_of_requests_and_a_failed_one_frees_its_part()
    {
        var charge = Charge(1_000);
        charge.MarkUnderReview(PaymentReviewReason.AttemptTerminal, Now.AddSeconds(1));
        var first = charge.RequestRefund(Guid.NewGuid(), "k1", Hash, 600, Now.AddSeconds(2));
        Assert.Throws<DomainException>(() => charge.RequestRefund(Guid.NewGuid(), "k2", Hash, 401, Now.AddSeconds(3))); // only 400 is left
        Assert.Throws<DomainException>(() => charge.RequestRefund(Guid.NewGuid(), "k2", Hash, 0, Now.AddSeconds(3)));
        var second = charge.RequestRefund(Guid.NewGuid(), "k2", Hash, 400, Now.AddSeconds(3));
        Assert.Equal(1_000L, charge.RefundReservedTotal);
        Assert.Throws<DomainException>(() => charge.RequestRefund(Guid.NewGuid(), "k3", Hash, 1, Now.AddSeconds(4)));

        first.MarkSubmitted(Now.AddSeconds(5));
        first.MarkSucceeded(charge, Now.AddSeconds(6));
        Assert.Equal((600L, 1_000L, PaymentRefundView.RefundOpen), (charge.RefundedTotal, charge.RefundReservedTotal, charge.RefundView)); // 400 is still open
        Assert.Throws<DomainException>(() => first.MarkSucceeded(charge, Now.AddSeconds(7))); // a repeated confirmation is not applied twice
        Assert.Equal(600L, charge.RefundedTotal);

        second.MarkSubmitted(Now.AddSeconds(8));
        second.MarkFailed(charge, Now.AddSeconds(9)); // the gateway refused: 400 is free again
        Assert.Equal((600L, 600L, PaymentRefundView.PartiallyRefunded), (charge.RefundedTotal, charge.RefundReservedTotal, charge.RefundView)); // not final: more can be asked
        Assert.Throws<DomainException>(() => second.Cancel(charge, Now.AddSeconds(10))); // already ended

        var third = charge.RequestRefund(Guid.NewGuid(), "k3", Hash, 400, Now.AddSeconds(11));
        third.MarkSubmitted(Now.AddSeconds(12));
        third.MarkSucceeded(charge, Now.AddSeconds(13));
        Assert.Equal((1_000L, PaymentRefundView.FullyRefunded), (charge.RefundedTotal, charge.RefundView));
        Assert.Throws<DomainException>(() => charge.RequestRefund(Guid.NewGuid(), "k4", Hash, 1, Now.AddSeconds(14))); // nothing left
    }

    [Fact]
    public void A_refund_row_moves_only_along_requested_submitted_and_its_end_states_and_needs_its_own_charge()
    {
        var charge = Charge(1_000);
        charge.MarkUnderReview(PaymentReviewReason.Mismatch, Now.AddSeconds(1));
        var other = Charge(1_000, txn: "txn-9");
        other.MarkUnderReview(PaymentReviewReason.Mismatch, Now.AddSeconds(1));
        var refund = charge.RequestRefund(Guid.NewGuid(), "k1", Hash, 300, Now.AddSeconds(2));

        Assert.Throws<DomainException>(() => refund.MarkSucceeded(charge, Now.AddSeconds(3))); // not submitted yet
        Assert.Throws<DomainException>(() => refund.MarkRefundMismatch(Now.AddSeconds(3)));
        refund.MarkSubmitted(Now.AddSeconds(3));
        Assert.Throws<DomainException>(() => refund.Cancel(charge, Now.AddSeconds(4))); // withdrawing is only before submission
        Assert.Throws<DomainException>(() => refund.MarkSucceeded(other, Now.AddSeconds(4))); // another charge
        Assert.Throws<DomainException>(() => refund.MarkSucceeded(refund, Now.AddSeconds(4)));
        refund.AssignProviderTransactionId("refund-77", Now.AddSeconds(4));
        refund.AssignProviderTransactionId("refund-77", Now.AddSeconds(5));
        Assert.Throws<DomainException>(() => refund.AssignProviderTransactionId("refund-78", Now.AddSeconds(5)));
        refund.MarkRefundMismatch(Now.AddSeconds(6));
        Assert.Equal((PaymentRefundStatus.Submitted, PaymentReviewReason.RefundMismatch, 0L), (refund.RefundStatus, refund.ReviewReason, charge.RefundedTotal)); // no total moved

        var withdrawn = charge.RequestRefund(Guid.NewGuid(), "k2", Hash, 100, Now.AddSeconds(7));
        withdrawn.Cancel(charge, Now.AddSeconds(8));
        Assert.Equal((PaymentRefundStatus.Cancelled, 300L), (withdrawn.RefundStatus, charge.RefundReservedTotal));
        Assert.Throws<DomainException>(() => withdrawn.MarkSubmitted(Now.AddSeconds(9)));
    }

    [Fact]
    public void A_clock_that_goes_back_changes_neither_the_refund_nor_its_charge()
    {
        var charge = Charge(1_000);
        charge.MarkUnderReview(PaymentReviewReason.Mismatch, Now.AddSeconds(10));
        var refund = charge.RequestRefund(Guid.NewGuid(), "k1", Hash, 300, Now.AddSeconds(11));
        refund.MarkSubmitted(Now.AddSeconds(12));
        var (before, version) = (charge.RefundReservedTotal, charge.Version);

        Assert.Throws<DomainException>(() => refund.MarkFailed(charge, Now.AddSeconds(5)));
        Assert.Equal((before, version, PaymentRefundStatus.Submitted), (charge.RefundReservedTotal, charge.Version, refund.RefundStatus));
    }

    // ---- provider event ----

    [Fact]
    public void A_notification_is_kept_as_a_hash_and_its_outcome_is_final_and_a_bad_signature_is_never_processed()
    {
        var good = new PaymentProviderEvent(Guid.NewGuid(), "fake", "evt-1", true, Hash, Now);
        Assert.Equal((PaymentEventProcessingStatus.Received, null), (good.ProcessingStatus, good.AttemptId));
        var attempt = Guid.NewGuid();
        good.MarkProcessed(attempt);
        Assert.Equal((PaymentEventProcessingStatus.Processed, attempt), (good.ProcessingStatus, good.AttemptId));
        Assert.Throws<DomainException>(() => good.MarkIgnored());
        Assert.Throws<DomainException>(() => good.MarkProcessed(null));

        var bad = new PaymentProviderEvent(Guid.NewGuid(), "fake", "evt-2", false, Hash, Now);
        Assert.Equal(PaymentEventProcessingStatus.Rejected, bad.ProcessingStatus);
        Assert.Throws<DomainException>(() => bad.MarkProcessed(null));
        Assert.Throws<DomainException>(() => new PaymentProviderEvent(Guid.NewGuid(), "fake", "evt-3", true, "short", Now));
        Assert.Throws<DomainException>(() => new PaymentProviderEvent(Guid.NewGuid(), "fake", " ", true, Hash, Now));
        Assert.Null(good.ProviderReference);
    }

    [Fact]
    public void A_provider_event_keeps_its_merchant_reference_exactly_or_has_none()
    {
        Assert.Equal("Ref_Mixed.Case-1", new PaymentProviderEvent(Guid.NewGuid(), "fake", "evt-1", true, Hash, Now, "Ref_Mixed.Case-1").ProviderReference);
        Assert.Equal(new string('r', 64), new PaymentProviderEvent(Guid.NewGuid(), "fake", "evt-1", true, Hash, Now, new string('r', 64)).ProviderReference);
        foreach (var refused in new[] { "", "  ", " ref", "ref ", "re\nf", new string('r', 65) })
        {
            Assert.Throws<DomainException>(() => new PaymentProviderEvent(Guid.NewGuid(), "fake", "evt-1", true, Hash, Now, refused));
        }
    }
}
