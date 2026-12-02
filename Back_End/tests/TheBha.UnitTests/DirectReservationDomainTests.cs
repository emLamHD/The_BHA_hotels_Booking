using TheBha.Domain.Bookings;
using TheBha.Domain.Common;
using TheBha.Domain.Promotions;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR01 T-04: the Direct (no source Hold) Reservation aggregate and the promotion snapshot ids.</summary>
public sealed class DirectReservationDomainTests
{
    private static readonly Guid PropertyId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid RoomTypeId = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid RatePlanId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid CustomerId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly DateOnly CheckIn = new(2026, 8, 1);
    private static readonly DateOnly CheckOut = new(2026, 8, 3);
    private static readonly DateTimeOffset Now = new(2026, 7, 23, 10, 0, 0, TimeSpan.Zero);
    private static readonly string GuestHash = new('a', BookingFieldLimits.Sha256Hash);
    private static readonly string OtherHash = new('b', BookingFieldLimits.Sha256Hash);
    private static readonly AppliedPromotionSnapshot Promotion =
        new(Guid.NewGuid(), 3, "summer", "Summer", PromotionDiscountKind.Percent, 10m, null);

    [Fact]
    public void Direct_reservation_has_no_hold_no_source_items_and_the_total_of_its_saved_nights()
    {
        var reservation = Direct(guestHash: GuestHash, units: [Unit(100m), Unit(100m)]);

        Assert.Equal(ReservationSource.Direct, reservation.Source);
        Assert.Null(reservation.SourceHoldId);
        Assert.Equal(ReservationStatus.Confirmed, reservation.Status);
        Assert.All(reservation.Units, unit => Assert.Null(unit.SourceInventoryHoldItemId));
        Assert.Equal(400m, reservation.TotalAmount);
        Assert.Null(reservation.PromotionApplication);
    }

    [Fact]
    public void Direct_reservation_rejects_a_unit_that_names_a_source_hold_item()
    {
        var unit = new ReservationUnitPlan(Guid.NewGuid(), RoomTypeId, Nights(100m));

        Assert.Throws<DomainException>(() => Direct(guestHash: GuestHash, units: [unit]));
    }

    [Fact]
    public void Direct_reservation_needs_exactly_one_owner()
    {
        Assert.Throws<DomainException>(() => Direct(customerId: CustomerId, guestHash: GuestHash, units: [Unit(100m)]));
        Assert.Throws<DomainException>(() => Direct(units: [Unit(100m)]));
        Assert.Equal(CustomerId, Direct(customerId: CustomerId, units: [Unit(100m)]).CustomerAccountId);
    }

    [Fact]
    public void Direct_reservation_keeps_the_shared_date_and_unit_guards()
    {
        Assert.Throws<DomainException>(() => Direct(guestHash: GuestHash, units: []));
        Assert.Throws<DomainException>(() => Direct(guestHash: GuestHash, checkOut: CheckIn, units: [Unit(100m)]));
        Assert.Throws<DomainException>(() => Direct(guestHash: GuestHash, units: [new ReservationUnitPlan(null, RoomTypeId, [new NightlyCommitmentSnapshot(CheckIn, RatePlanId, 100m)])]));
    }

    [Fact]
    public void A_discounted_night_without_the_promotion_that_priced_it_is_rejected()
    {
        var discounted = new ReservationUnitPlan(null, RoomTypeId, Nights(90m, 100m));

        var error = Assert.Throws<DomainException>(() => Direct(guestHash: GuestHash, units: [discounted]));
        Assert.Contains("promotion", error.Message);
    }

    [Fact]
    public void A_discounted_direct_reservation_saves_its_promotion_snapshot_against_the_saved_prices()
    {
        var reservation = Direct(guestHash: GuestHash, units: [new ReservationUnitPlan(null, RoomTypeId, Nights(90m, 100m))], promotion: Promotion);

        var saved = reservation.PromotionApplication!;
        Assert.NotEqual(Guid.Empty, saved.Id);
        Assert.Null(saved.HoldId);
        Assert.Equal(reservation.Id, saved.ReservationId);
        Assert.Equal(200m, saved.ListTotalAmount);
        Assert.Equal(20m, saved.DiscountTotalAmount);
        Assert.Equal(180m, reservation.TotalAmount);
        Assert.Equal(Promotion.PromotionVersion, saved.PromotionVersion);
    }

    [Fact]
    public void A_promotion_that_discounts_nothing_or_names_another_currency_is_rejected()
    {
        Assert.Throws<DomainException>(() => Direct(guestHash: GuestHash, units: [Unit(100m)], promotion: Promotion));
        var discounted = new ReservationUnitPlan(null, RoomTypeId, Nights(90m, 100m));
        var usd = Promotion with { Kind = PromotionDiscountKind.FixedAmount, CurrencyCode = "USD" };
        Assert.Throws<DomainException>(() => Direct(guestHash: GuestHash, units: [discounted], promotion: usd));
    }

    [Fact]
    public void A_hold_sourced_reservation_keeps_the_hold_and_a_confirmed_promotion_links_both_ids()
    {
        var hold = new InventoryHold(
            Guid.NewGuid(), PropertyId, RoomTypeId, 1, null, "Guest", "guest@example.com", "+84 900 000 000", CheckIn, CheckOut, 2, 0, "VND", Now,
            new string('c', 64), new string('d', 64), GuestHash, Nights(90m, 100m), Promotion);
        var holdPromotion = hold.PromotionApplication!;
        Assert.Equal(hold.Id, holdPromotion.HoldId);
        Assert.Null(holdPromotion.ReservationId);
        Assert.NotEqual(Guid.Empty, holdPromotion.Id);

        var reservation = hold.Confirm(Guid.NewGuid(), "BHA-HOLD-0001", Now);

        Assert.Equal(ReservationSource.Hold, reservation.Source);
        Assert.Equal(hold.Id, reservation.SourceHoldId);
        Assert.Same(holdPromotion, reservation.PromotionApplication);
        Assert.Equal(hold.Id, holdPromotion.HoldId);
        Assert.Equal(reservation.Id, holdPromotion.ReservationId);
        Assert.True(hold.IsCoherentReservation(reservation));
    }

    [Fact]
    public void A_direct_reservation_is_never_a_coherent_confirmation_of_a_hold()
    {
        var hold = new InventoryHold(
            Guid.NewGuid(), PropertyId, RoomTypeId, 1, null, "Guest", "guest@example.com", "+84 900 000 000", CheckIn, CheckOut, 2, 0, "VND", Now,
            new string('c', 64), new string('d', 64), GuestHash, Nights(100m));
        hold.Confirm(Guid.NewGuid(), "BHA-HOLD-0002", Now);

        Assert.False(hold.IsCoherentReservation(Direct(guestHash: GuestHash, units: [Unit(100m)])));
    }

    private static readonly TimeZoneInfo Hcm = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.Parse("2026-08-01T07:00:00Z"); // 14:00 on the check-in date, +07:00

    [Fact]
    public void The_cancellation_cutoff_is_14_00_on_the_check_in_date_on_the_property_clock()
    {
        Assert.Equal(Cutoff, ReservationCancellationRules.CutoffUtc(CheckIn, Hcm));
        Assert.Equal(DateTimeOffset.Parse("2026-08-01T18:00:00Z"), ReservationCancellationRules.CutoffUtc(CheckIn, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"))); // 14:00 EDT
        Assert.Equal(TimeSpan.Zero, ReservationCancellationRules.CutoffUtc(CheckIn, Hcm).Offset);
    }

    [Fact]
    public void A_cancellation_cutoff_is_saved_once_only_for_a_Direct_reservation_and_only_as_UTC()
    {
        var direct = Direct(guestHash: GuestHash);
        Assert.Null(direct.CancellationCutoffUtc);
        Assert.Throws<DomainException>(() => direct.SnapshotCancellationCutoff(Cutoff.ToOffset(TimeSpan.FromHours(7))));
        Assert.Null(direct.CancellationCutoffUtc);

        direct.SnapshotCancellationCutoff(Cutoff);
        Assert.Equal(Cutoff, direct.CancellationCutoffUtc);
        Assert.Throws<DomainException>(() => direct.SnapshotCancellationCutoff(Cutoff.AddHours(1)));
        Assert.Equal(Cutoff, direct.CancellationCutoffUtc);

        var hold = new InventoryHold(
            Guid.NewGuid(), PropertyId, RoomTypeId, 1, null, "Guest", "guest@example.com", "+84 900 000 000", CheckIn, CheckOut, 2, 0, "VND", Now,
            new string('c', 64), new string('d', 64), GuestHash, Nights(100m));
        Assert.Throws<DomainException>(() => hold.Confirm(Guid.NewGuid(), "BHA-HOLD-0003", Now).SnapshotCancellationCutoff(Cutoff));
    }

    [Fact]
    public void A_snapshotted_reservation_is_cancellable_strictly_before_its_cutoff_even_on_the_check_in_day_and_an_unsnapshotted_one_is_not()
    {
        var snapshotted = Direct(guestHash: GuestHash);
        snapshotted.SnapshotCancellationCutoff(Cutoff);
        var plain = Direct(guestHash: GuestHash);

        snapshotted.Cancel("changed plans", Cutoff.AddTicks(-1), CheckIn); // on the check-in day, a tick before 14:00: the cutoff replaces the date rule
        Assert.Equal(ReservationStatus.Cancelled, snapshotted.Status);
        Assert.Equal(Cutoff.AddTicks(-1), snapshotted.CancelledAtUtc);
        Assert.Throws<DomainException>(() => plain.Cancel("changed plans", Cutoff.AddTicks(-1), CheckIn)); // the old rule: not on the check-in date
        Assert.Equal(ReservationStatus.Confirmed, plain.Status);
        plain.Cancel("changed plans", Cutoff.AddDays(-1), CheckIn.AddDays(-1)); // the evening before is still fine
        Assert.Equal(ReservationStatus.Cancelled, plain.Status);

        foreach (var at in new[] { Cutoff, Cutoff.AddTicks(1), Cutoff.AddDays(1) })
        {
            var late = Direct(guestHash: GuestHash);
            late.SnapshotCancellationCutoff(Cutoff);
            Assert.Throws<DomainException>(() => late.Cancel("changed plans", at, CheckIn.AddDays(-1))); // exactly at the cutoff and after: refused whatever the date says
            Assert.Equal(ReservationStatus.Confirmed, late.Status);
            Assert.All(late.Units, unit => Assert.Equal(CommitmentStatus.Committed, unit.CommitmentStatus));
        }

        var booked = Direct(guestHash: GuestHash); // booked after its own cutoff: the stored cutoff is already past
        booked.SnapshotCancellationCutoff(Now.AddDays(-1));
        Assert.Throws<DomainException>(() => booked.Cancel("changed plans", Now, CheckIn.AddDays(-5)));
    }

    [Fact]
    public void The_shared_window_predicate_agrees_with_Cancel_at_every_edge_of_both_rules()
    {
        var snapshotted = Direct(guestHash: GuestHash);
        snapshotted.SnapshotCancellationCutoff(Cutoff);
        var plain = Direct(guestHash: GuestHash);

        // A stored cutoff decides alone (strictly before it, whatever the date says); with none, the Property-local check-in date decides.
        Assert.True(snapshotted.IsWithinCancellationWindow(Cutoff.AddTicks(-1), CheckIn));
        Assert.False(snapshotted.IsWithinCancellationWindow(Cutoff, CheckIn.AddDays(-1)));
        Assert.False(snapshotted.IsWithinCancellationWindow(Cutoff.AddTicks(1), CheckIn.AddDays(-1)));
        Assert.True(plain.IsWithinCancellationWindow(Cutoff.AddDays(-1), CheckIn.AddDays(-1)));
        Assert.False(plain.IsWithinCancellationWindow(Cutoff.AddTicks(-1), CheckIn));
        Assert.False(plain.IsWithinCancellationWindow(Cutoff.AddDays(1), CheckIn.AddDays(1)));

        // Cancel throws exactly where the predicate says no, with the message of the rule that applied.
        Assert.Contains("cut-off", Assert.Throws<DomainException>(() => snapshotted.Cancel("changed plans", Cutoff, CheckIn.AddDays(-1))).Message);
        Assert.Contains("check-in date", Assert.Throws<DomainException>(() => plain.Cancel("changed plans", Cutoff.AddTicks(-1), CheckIn)).Message);
    }

    [Fact]
    public void A_Staff_cancellation_ends_the_commitment_with_a_fixed_public_reason_follows_the_same_window_and_refuses_what_it_must()
    {
        var staff = Guid.NewGuid();
        var reservation = Direct(guestHash: GuestHash, units: [Unit(100m), Unit(100m)]);
        reservation.SnapshotCancellationCutoff(Cutoff);
        var prices = reservation.Units.SelectMany(unit => unit.Nights.Select(night => night.UnitAmount)).ToList();

        void RefusedAndUnchanged(Reservation target, Action act)
        {
            var units = target.Units.Select(unit => unit.CommitmentStatus).ToList();
            var status = target.Status;
            Assert.Throws<DomainException>(act);
            Assert.Equal(status, target.Status);
            Assert.Equal(units, target.Units.Select(unit => unit.CommitmentStatus).ToList());
            Assert.Null(target.CancelledByStaffId);
            Assert.Null(target.StaffCancellationReason);
        }

        RefusedAndUnchanged(reservation, () => reservation.CancelByStaff(staff, "guest asked", Cutoff, CheckIn)); // at the cutoff: no override
        RefusedAndUnchanged(reservation, () => reservation.CancelByStaff(staff, "   ", Cutoff.AddMinutes(-1), CheckIn));
        RefusedAndUnchanged(reservation, () => reservation.CancelByStaff(staff, new string('x', BookingFieldLimits.CancellationReason + 1), Cutoff.AddMinutes(-1), CheckIn));
        RefusedAndUnchanged(reservation, () => reservation.CancelByStaff(Guid.Empty, "guest asked", Cutoff.AddMinutes(-1), CheckIn));
        RefusedAndUnchanged(reservation, () => reservation.CancelByStaff(staff, "guest asked", Cutoff.AddMinutes(-1).ToOffset(TimeSpan.FromHours(7)), CheckIn)); // not UTC
        RefusedAndUnchanged(reservation, () => reservation.CancelByStaff(staff, "guest asked", Now.AddMinutes(-1), CheckIn)); // before it was confirmed

        reservation.CancelByStaff(staff, "  guest asked by phone  ", Cutoff.AddMinutes(-1), CheckIn);

        Assert.Equal(ReservationStatus.Cancelled, reservation.Status);
        Assert.Equal(Cutoff.AddMinutes(-1), reservation.CancelledAtUtc);
        Assert.Equal(Reservation.StaffCancellationPublicReason, reservation.CancellationReason); // what a guest-facing contract can show
        Assert.Equal("guest asked by phone", reservation.StaffCancellationReason);
        Assert.DoesNotContain("phone", reservation.CancellationReason);
        Assert.Equal(staff, reservation.CancelledByStaffId);
        Assert.Null(reservation.NoShowAtUtc);
        Assert.All(reservation.Units, unit => Assert.Equal(CommitmentStatus.Cancelled, unit.CommitmentStatus));
        Assert.Equal(prices, reservation.Units.SelectMany(unit => unit.Nights.Select(night => night.UnitAmount)).ToList()); // nights and prices are kept
        Assert.Throws<DomainException>(() => reservation.CancelByStaff(staff, "again", Cutoff.AddMinutes(-1), CheckIn)); // a second one is the caller's replay

        var withoutSnapshot = Direct(guestHash: GuestHash); // no snapshot: the check-in date rule, same as the guest's
        RefusedAndUnchanged(withoutSnapshot, () => withoutSnapshot.CancelByStaff(staff, "guest asked", Now, CheckIn));
        withoutSnapshot.CancelByStaff(staff, "guest asked", Now, CheckIn.AddDays(-1));
        Assert.Equal(staff, withoutSnapshot.CancelledByStaffId);

        var checkedIn = Direct(guestHash: GuestHash);
        checkedIn.RecordCheckIn(staff, Now.AddDays(1));
        RefusedAndUnchanged(checkedIn, () => checkedIn.CancelByStaff(staff, "guest asked", Now, CheckIn.AddDays(-5)));

        var noShow = Direct(guestHash: GuestHash);
        noShow.RecordNoShow(staff, "did not come", ReservationNoShowRules.DeadlineUtc(CheckIn, Hcm, null), ReservationNoShowRules.DeadlineUtc(CheckIn, Hcm, null));
        Assert.Throws<DomainException>(() => noShow.CancelByStaff(staff, "guest asked", Now, CheckIn.AddDays(-5))); // already ended by another path
        Assert.Null(noShow.CancelledByStaffId);

        var guestCancelled = Direct(guestHash: GuestHash);
        guestCancelled.Cancel("changed plans", Now, CheckIn.AddDays(-5));
        Assert.Throws<DomainException>(() => guestCancelled.CancelByStaff(staff, "guest asked", Now, CheckIn.AddDays(-5)));
        Assert.Null(guestCancelled.CancelledByStaffId);
    }

    private static ReservationUnitPlan Unit(decimal nightly) => new(null, RoomTypeId, Nights(nightly));

    private static NightlyCommitmentSnapshot[] Nights(decimal unitAmount, decimal? list = null) =>
    [
        new(CheckIn, RatePlanId, unitAmount, list),
        new(CheckIn.AddDays(1), RatePlanId, unitAmount, list)
    ];

    private static Reservation Direct(
        Guid? customerId = null,
        string? guestHash = null,
        DateOnly? checkOut = null,
        IEnumerable<ReservationUnitPlan>? units = null,
        AppliedPromotionSnapshot? promotion = null) =>
        Reservation.CreateDirect(
            Guid.NewGuid(), "BHA-DIRECT-0001", PropertyId, customerId, "Guest", "guest@example.com", "+84 900 000 000",
            CheckIn, checkOut ?? CheckOut, 2, 0, "VND", Now, guestHash, units ?? [Unit(100m)], promotion);
}
