using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.UnitTests;

/// <summary>
/// BHA-CHECKOUT-001-PR12C Phase A: when an early check-in or an after-hours arrival may be requested (the pure function the store calls), on the Property's wall clock with real IANA zones: every edge of the check-in
/// time, the 22:00 no-show cut-off, midnight and the check-out time, the dates around the stay, and both daylight-saving transitions (a skipped hour and a repeated one).
/// </summary>
public sealed class ReservationArrivalRequestRulesTests
{
    private static readonly TimeZoneInfo Hcm = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); // UTC+7, no daylight saving
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly DateOnly CheckIn = new(2026, 12, 10);
    private static readonly DateOnly OneNight = new(2026, 12, 11);
    private static readonly TimeOnly In = new(14, 0);
    private static readonly TimeOnly Out = new(12, 0);

    private static ArrivalRequestRefusal Hcm1(ArrivalRequestKind kind, int dayOffset, string time, DateOnly? checkOut = null) =>
        ReservationArrivalRequestRules.Resolve(kind, CheckIn, checkOut ?? OneNight, In, Out, Hcm, CheckIn.AddDays(dayOffset), TimeOnly.Parse(time), out _);

    [Theory]
    [InlineData("00:00", ArrivalRequestRefusal.None)]
    [InlineData("13:59", ArrivalRequestRefusal.None)] // a minute before the check-in time
    [InlineData("14:00", ArrivalRequestRefusal.Time)] // at the check-in time it is simply check-in
    [InlineData("14:01", ArrivalRequestRefusal.Time)]
    [InlineData("22:30", ArrivalRequestRefusal.Time)]
    public void An_early_check_in_is_strictly_before_the_check_in_time_of_the_check_in_date(string time, ArrivalRequestRefusal expected) =>
        Assert.Equal(expected, Hcm1(ArrivalRequestKind.EarlyCheckIn, 0, time));

    [Theory]
    [InlineData(-1, "10:00")] // the day before
    [InlineData(1, "08:00")] // the day after is not an early check-in
    [InlineData(2, "08:00")]
    public void An_early_check_in_is_only_for_the_check_in_date(int dayOffset, string time) =>
        Assert.Equal(ArrivalRequestRefusal.Date, Hcm1(ArrivalRequestKind.EarlyCheckIn, dayOffset, time));

    [Theory]
    [InlineData(0, "21:59", ArrivalRequestRefusal.Time)]
    [InlineData(0, "22:00", ArrivalRequestRefusal.Time)] // exactly 22:00 is the existing no-show cut-off, not a guest's after-hours time
    [InlineData(0, "22:01", ArrivalRequestRefusal.None)]
    [InlineData(0, "23:59", ArrivalRequestRefusal.None)]
    [InlineData(1, "00:00", ArrivalRequestRefusal.None)] // across midnight
    [InlineData(1, "00:30", ArrivalRequestRefusal.None)] // 00:30 the next day keeps the booking's own dates
    [InlineData(1, "11:59", ArrivalRequestRefusal.None)] // a minute before the check-out time
    [InlineData(1, "12:00", ArrivalRequestRefusal.Time)] // at the check-out time the stay is over
    [InlineData(1, "12:01", ArrivalRequestRefusal.Time)]
    [InlineData(-1, "23:00", ArrivalRequestRefusal.Date)]
    [InlineData(2, "00:30", ArrivalRequestRefusal.Date)] // check-in + 2
    public void An_after_hours_arrival_is_after_22_00_of_the_check_in_date_and_before_the_check_out_time(int dayOffset, string time, ArrivalRequestRefusal expected) =>
        Assert.Equal(expected, Hcm1(ArrivalRequestKind.AfterHoursArrival, dayOffset, time));

    [Fact]
    public void On_a_longer_stay_the_day_after_check_in_is_open_all_day_but_the_check_out_date_is_not_reached()
    {
        var threeNights = new DateOnly(2026, 12, 13);
        Assert.Equal(ArrivalRequestRefusal.None, Hcm1(ArrivalRequestKind.AfterHoursArrival, 1, "13:00", threeNights)); // later than a one-night stay's check-out time, still before the stay ends
        Assert.Equal(ArrivalRequestRefusal.Date, Hcm1(ArrivalRequestKind.AfterHoursArrival, 2, "00:30", threeNights)); // the date window is the check-in date and the day after, as for the estimate
    }

    [Fact]
    public void The_instant_is_the_property_wall_time_converted_with_the_property_zone_and_never_the_servers()
    {
        Assert.Equal(ArrivalRequestRefusal.None, ReservationArrivalRequestRules.Resolve(ArrivalRequestKind.AfterHoursArrival, CheckIn, OneNight, In, Out, Hcm, OneNight, new TimeOnly(0, 30), out var after));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 17, 30, 0, TimeSpan.Zero), after); // 00:30 on the 11th at UTC+7
        Assert.Equal(ArrivalRequestRefusal.None, ReservationArrivalRequestRules.Resolve(ArrivalRequestKind.EarlyCheckIn, CheckIn, OneNight, In, Out, Hcm, CheckIn, new TimeOnly(9, 0), out var early));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 2, 0, 0, TimeSpan.Zero), early);
        Assert.Equal(TimeSpan.Zero, early.Offset);
    }

    [Fact]
    public void A_refused_request_names_no_instant() =>
        Assert.Equal(default, Instant(ArrivalRequestKind.EarlyCheckIn, CheckIn, "14:00"));

    private static DateTimeOffset Instant(ArrivalRequestKind kind, DateOnly date, string time)
    {
        ReservationArrivalRequestRules.Resolve(kind, CheckIn, OneNight, In, Out, Hcm, date, TimeOnly.Parse(time), out var instant);
        return instant;
    }

    [Theory]
    [InlineData(ArrivalRequestKind.EarlyCheckIn, 2026, 3, 8, 2026, 3, 8)] // the check-in day clocks go forward: 02:30 does not exist
    [InlineData(ArrivalRequestKind.AfterHoursArrival, 2026, 3, 7, 2026, 3, 8)] // the night between: the day after check-in
    public void A_wall_time_that_does_not_exist_in_the_zone_is_refused(ArrivalRequestKind kind, int cy, int cm, int cd, int ay, int am, int ad)
    {
        var checkIn = new DateOnly(cy, cm, cd);
        var refusal = ReservationArrivalRequestRules.Resolve(kind, checkIn, checkIn.AddDays(2), new TimeOnly(15, 0), new TimeOnly(11, 0), NewYork, new DateOnly(ay, am, ad), new TimeOnly(2, 30), out _);
        Assert.Equal(ArrivalRequestRefusal.Nonexistent, refusal);
    }

    [Theory]
    [InlineData(ArrivalRequestKind.EarlyCheckIn, 2026, 11, 1, 2026, 11, 1)] // 01:30 happens twice: no single instant is meant
    [InlineData(ArrivalRequestKind.AfterHoursArrival, 2026, 10, 31, 2026, 11, 1)]
    public void A_wall_time_that_occurs_twice_is_refused_unlike_the_estimate_which_keeps_it(ArrivalRequestKind kind, int cy, int cm, int cd, int ay, int am, int ad)
    {
        var checkIn = new DateOnly(cy, cm, cd);
        var refusal = ReservationArrivalRequestRules.Resolve(kind, checkIn, checkIn.AddDays(2), new TimeOnly(15, 0), new TimeOnly(11, 0), NewYork, new DateOnly(ay, am, ad), new TimeOnly(1, 30), out _);
        Assert.Equal(ArrivalRequestRefusal.Ambiguous, refusal);
    }

    [Fact]
    public void The_times_next_to_a_transition_are_accepted_and_converted_with_the_offset_in_force()
    {
        var spring = new DateOnly(2026, 3, 8);
        Assert.Equal(ArrivalRequestRefusal.None, ReservationArrivalRequestRules.Resolve(ArrivalRequestKind.EarlyCheckIn, spring, spring.AddDays(1), new TimeOnly(15, 0), new TimeOnly(11, 0), NewYork, spring, new TimeOnly(3, 0), out var afterGap));
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero), afterGap); // 03:00 EDT is 07:00Z
        var fall = new DateOnly(2026, 11, 1);
        Assert.Equal(ArrivalRequestRefusal.None, ReservationArrivalRequestRules.Resolve(ArrivalRequestKind.EarlyCheckIn, fall, fall.AddDays(1), new TimeOnly(15, 0), new TimeOnly(11, 0), NewYork, fall, new TimeOnly(2, 0), out var afterFold));
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 7, 0, 0, TimeSpan.Zero), afterFold); // 02:00 EST is 07:00Z
        Assert.Equal(ArrivalRequestRefusal.None, ReservationArrivalRequestRules.Resolve(ArrivalRequestKind.EarlyCheckIn, fall, fall.AddDays(1), new TimeOnly(15, 0), new TimeOnly(11, 0), NewYork, fall, new TimeOnly(0, 59), out var beforeFold));
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 4, 59, 0, TimeSpan.Zero), beforeFold); // 00:59 EDT
    }

    [Fact]
    public void A_new_request_must_name_an_instant_strictly_after_the_decision()
    {
        var at = new DateTimeOffset(2026, 12, 10, 3, 0, 0, TimeSpan.Zero);
        Assert.True(ReservationArrivalRequestRules.IsAhead(at.AddTicks(10), at));
        Assert.False(ReservationArrivalRequestRules.IsAhead(at, at)); // exactly now is not ahead
        Assert.False(ReservationArrivalRequestRules.IsAhead(at.AddTicks(-10), at));
    }

    [Fact]
    public void The_entity_keeps_the_wall_time_and_the_instant_together_and_refuses_what_the_database_would()
    {
        var submitted = new DateTimeOffset(2026, 12, 9, 3, 0, 0, TimeSpan.Zero);
        var arrival = new DateTimeOffset(2026, 12, 10, 17, 30, 0, TimeSpan.Zero);
        var request = new ReservationArrivalRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ArrivalRequestKind.AfterHoursArrival, OneNight, new TimeOnly(0, 30), "Asia/Ho_Chi_Minh", arrival, submitted);
        Assert.Equal(ArrivalRequestState.Pending, request.Status);
        Assert.Equal(new TimeOnly(0, 30), request.ArrivalTime);

        Assert.Throws<DomainException>(() => new ReservationArrivalRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ArrivalRequestKind.AfterHoursArrival, OneNight, new TimeOnly(0, 30), "Asia/Ho_Chi_Minh", submitted, submitted));
        Assert.Throws<DomainException>(() => new ReservationArrivalRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), (ArrivalRequestKind)7, OneNight, new TimeOnly(0, 30), "Asia/Ho_Chi_Minh", arrival, submitted));
        Assert.Throws<DomainException>(() => new ReservationArrivalRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ArrivalRequestKind.EarlyCheckIn, CheckIn, new TimeOnly(9, 0, 30), "Asia/Ho_Chi_Minh", arrival, submitted));
        Assert.Throws<DomainException>(() => new ReservationArrivalRequest(Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), ArrivalRequestKind.EarlyCheckIn, CheckIn, new TimeOnly(9, 0), "Asia/Ho_Chi_Minh", arrival, submitted));
        Assert.Throws<DomainException>(() => new ReservationArrivalRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ArrivalRequestKind.EarlyCheckIn, CheckIn, new TimeOnly(9, 0), " ", arrival, submitted));
    }

    // ---- BHA-CHECKOUT-001-PR12E: the deadline an approval sets, and the decision on the entity --------------------------------------

    private static (bool Ok, DateTimeOffset Deadline, bool Extends) Approved(string time, int dayOffset = 0, DateTimeOffset? extended = null, TimeZoneInfo? zone = null, DateTimeOffset? storedInstant = null, DateOnly? checkOut = null)
    {
        var date = CheckIn.AddDays(dayOffset);
        var wall = TimeOnly.Parse(time);
        var instant = storedInstant ?? new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(wall), Hcm), TimeSpan.Zero);
        var ok = ReservationArrivalRequestRules.TryApprovedDeadline(CheckIn, checkOut ?? OneNight, In, Out, zone ?? Hcm, date, wall, instant, extended, out var deadline, out var extends);
        return (ok, deadline, extends);
    }

    private static DateTimeOffset HcmAt(int dayOffset, string time) => new(TimeZoneInfo.ConvertTimeToUtc(CheckIn.AddDays(dayOffset).ToDateTime(TimeOnly.Parse(time)), Hcm), TimeSpan.Zero);

    [Theory]
    [InlineData("22:01", 0)] // just after the standard 22:00
    [InlineData("23:30", 0)]
    [InlineData("00:30", 1)] // past midnight
    [InlineData("11:59", 1)] // the last minute before the check-out time
    public void An_approval_sets_the_deadline_to_exactly_the_requested_instant_when_that_is_later_than_the_standard_one(string time, int dayOffset)
    {
        var (ok, deadline, extends) = Approved(time, dayOffset);
        Assert.True(ok);
        Assert.True(extends);
        Assert.Equal(HcmAt(dayOffset, time), deadline); // no allowance added, no time from the Manager
    }

    [Fact]
    public void An_approval_never_shortens_a_deadline_and_only_asks_for_a_write_when_it_lengthens_one()
    {
        var requested = HcmAt(0, "23:30");
        Assert.Equal((true, HcmAt(1, "06:00"), false), Approved("23:30", extended: HcmAt(1, "06:00"))); // a later one is kept
        Assert.Equal((true, requested, false), Approved("23:30", extended: requested)); // an equal one needs no write
        Assert.Equal((true, requested, true), Approved("23:30", extended: HcmAt(0, "22:30"))); // an earlier one is lengthened
        Assert.Equal((true, requested, true), Approved("23:30", extended: HcmAt(0, "21:00"))); // one below the standard cut-off counts as none
    }

    [Fact]
    public void An_approval_is_refused_when_the_stored_instant_no_longer_fits_the_stay_and_the_zone()
    {
        Assert.False(Approved("23:30", zone: TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo")).Ok); // the zone changed: the same wall time is another instant
        Assert.False(Approved("23:30", storedInstant: HcmAt(0, "23:31")).Ok);
        Assert.False(Approved("22:00").Ok); // at 22:00 the no-show cut-off applies, it is not an after-hours time
        Assert.False(Approved("12:00", 1).Ok); // at the check-out time the stay is over
        Assert.False(Approved("23:30", checkOut: CheckIn).Ok); // a stay that no longer has a night
        Assert.False(Approved("23:30", 2, checkOut: OneNight.AddDays(2)).Ok); // a date the stay does not allow
    }

    private static ReservationArrivalRequest AfterHours(DateTimeOffset? arrival = null, ArrivalRequestKind kind = ArrivalRequestKind.AfterHoursArrival) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), kind, CheckIn, new TimeOnly(23, 30), "Asia/Ho_Chi_Minh", arrival ?? HcmAt(0, "23:30"), HcmAt(-2, "10:00"));

    [Fact]
    public void A_decision_is_written_once_by_a_Staff_actor_before_the_requested_instant_and_a_refusal_changes_nothing()
    {
        var staff = Guid.NewGuid();
        var decidedAt = HcmAt(0, "22:30");
        var approved = AfterHours();
        approved.Approve(staff, decidedAt, HcmAt(0, "23:30"));
        Assert.Equal((ArrivalRequestState.Approved, staff, decidedAt, (DateTimeOffset?)HcmAt(0, "23:30")), (approved.Status, approved.DecidedByStaffId, approved.DecidedAtUtc, approved.ApprovedNoShowDeadlineUtc));
        Assert.Throws<DomainException>(() => approved.Decline(staff, decidedAt)); // once
        Assert.Throws<DomainException>(() => approved.Approve(staff, decidedAt, HcmAt(0, "23:30")));

        var declined = AfterHours();
        declined.Decline(staff, decidedAt);
        Assert.Equal((ArrivalRequestState.Declined, staff, (DateTimeOffset?)null), (declined.Status, declined.DecidedByStaffId, declined.ApprovedNoShowDeadlineUtc));

        void Refused(Action<ReservationArrivalRequest> act, ReservationArrivalRequest? target = null)
        {
            target ??= AfterHours();
            Assert.Throws<DomainException>(() => act(target));
            Assert.Equal((ArrivalRequestState.Pending, (Guid?)null, (DateTimeOffset?)null, (DateTimeOffset?)null), (target.Status, target.DecidedByStaffId, target.DecidedAtUtc, target.ApprovedNoShowDeadlineUtc));
        }

        Refused(request => request.Approve(Guid.Empty, decidedAt, HcmAt(0, "23:30")));
        Refused(request => request.Approve(staff, HcmAt(0, "23:30"), HcmAt(0, "23:30"))); // at the requested instant
        Refused(request => request.Decline(staff, HcmAt(0, "23:31"))); // after it
        Refused(request => request.Decline(staff, HcmAt(-2, "09:59"))); // before it was submitted
        Refused(request => request.Approve(staff, decidedAt, HcmAt(0, "23:29"))); // a deadline shorter than the requested arrival
        Refused(request => request.Approve(staff, decidedAt.ToOffset(TimeSpan.FromHours(7)), HcmAt(0, "23:30"))); // not UTC
        Refused(request => request.Approve(staff, decidedAt, HcmAt(0, "23:30").ToOffset(TimeSpan.FromHours(7))));
        Refused(request => request.Decline(staff, decidedAt), AfterHours(kind: ArrivalRequestKind.EarlyCheckIn, arrival: HcmAt(0, "09:00"))); // EarlyCheckIn is not decided here
    }
}
