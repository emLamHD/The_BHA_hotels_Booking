using TheBha.Domain.Common;

namespace TheBha.Domain.Bookings;

public enum ArrivalRequestKind
{
    /// <summary>Arriving on the check-in date strictly before the Property's check-in time.</summary>
    EarlyCheckIn,

    /// <summary>Arriving after the no-show cut-off of the check-in date (22:00, exclusive), up to but not including the check-out time on the check-out date.</summary>
    AfterHoursArrival
}

/// <summary>
/// What the guest intake (PR12C) and the Staff queue (PR12D) publish: a request they show is always <see cref="Pending"/> = received, not decided. Frozen on purpose: the decided states live in <see cref="ArrivalRequestState"/>,
/// so those two published contracts do not grow values they never return.
/// </summary>
public enum ArrivalRequestStatus
{
    Pending
}

/// <summary>BHA-CHECKOUT-001-PR12E: the stored state of a request. <see cref="Approved"/> and <see cref="Declined"/> are only ever written by a Manager's decision on an <see cref="ArrivalRequestKind.AfterHoursArrival"/> request.</summary>
public enum ArrivalRequestState
{
    Pending,
    Approved,
    Declined
}

/// <summary>What a Manager decides on a Pending after-hours request. The two names exactly as written, nothing else.</summary>
public enum ArrivalRequestDecision
{
    Approve,
    Decline
}

/// <summary>Why a requested arrival cannot be taken. <see cref="None"/> means the date and time fit the request's kind.</summary>
public enum ArrivalRequestRefusal
{
    None,

    /// <summary>The date is outside what the kind allows.</summary>
    Date,

    /// <summary>The wall-clock time is outside what the kind allows.</summary>
    Time,

    /// <summary>The wall-clock time does not exist in the Property's zone (the hour skipped when clocks go forward).</summary>
    Nonexistent,

    /// <summary>The wall-clock time occurs twice in the Property's zone (clocks go back): no single instant is meant.</summary>
    Ambiguous
}

/// <summary>
/// BHA-CHECKOUT-001-PR12C: when an early check-in or an after-hours arrival may be requested, on the Property's wall clock. One pure function for the store and its tests. The requested time and the no-show deadline are two
/// separate facts: nothing here moves the deadline (<see cref="ReservationNoShowRules"/>) or opens the check-in window (<see cref="ReservationCheckInRules"/>).
/// <para>
/// <see cref="ArrivalRequestKind.EarlyCheckIn"/>: the check-in date, strictly before the Property's check-in time. <see cref="ArrivalRequestKind.AfterHoursArrival"/>: the check-in date or the day after, strictly after
/// <see cref="ReservationNoShowRules.DefaultCutoff"/> of the check-in date (at exactly 22:00 the existing no-show cut-off applies, so it is not a guest's after-hours time) and strictly before the check-out date at the
/// check-out time. A wall time that does not exist or occurs twice in the zone is refused for both kinds, so the instant that is stored is never a guess.
/// </para>
/// </summary>
public static class ReservationArrivalRequestRules
{
    /// <summary>
    /// Checks the wall-clock date and time against the kind and the stay and, when they fit, returns the UTC instant they mean. It does not ask whether that instant is still ahead: that is a separate decision
    /// (<see cref="IsAhead"/>) taken only for a request that is new, because a replay answers with what was stored even after its time has passed.
    /// </summary>
    public static ArrivalRequestRefusal Resolve(
        ArrivalRequestKind kind,
        DateOnly checkIn,
        DateOnly checkOut,
        TimeOnly checkInTime,
        TimeOnly checkOutTime,
        TimeZoneInfo timeZone,
        DateOnly date,
        TimeOnly time,
        out DateTimeOffset arrivalAtUtc)
    {
        arrivalAtUtc = default;
        var dateFits = kind == ArrivalRequestKind.EarlyCheckIn ? date == checkIn : date == checkIn || date == checkIn.AddDays(1);
        if (!dateFits)
        {
            return ArrivalRequestRefusal.Date;
        }

        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(local))
        {
            return ArrivalRequestRefusal.Nonexistent;
        }

        if (timeZone.IsAmbiguousTime(local))
        {
            return ArrivalRequestRefusal.Ambiguous;
        }

        var timeFits = kind == ArrivalRequestKind.EarlyCheckIn
            ? time < checkInTime
            : local > checkIn.ToDateTime(ReservationNoShowRules.DefaultCutoff) && local < checkOut.ToDateTime(checkOutTime);
        if (!timeFits)
        {
            return ArrivalRequestRefusal.Time;
        }

        arrivalAtUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, timeZone), TimeSpan.Zero);
        return ArrivalRequestRefusal.None;
    }

    /// <summary>A new request must name an instant strictly after the one it is decided at.</summary>
    public static bool IsAhead(DateTimeOffset arrivalAtUtc, DateTimeOffset decidedAtUtc) => arrivalAtUtc > decidedAtUtc;

    /// <summary>
    /// BHA-CHECKOUT-001-PR12E: the no-show deadline that applies once an after-hours request is approved, and whether the booking's stored extension must move. The stored <paramref name="arrivalAtUtc"/> is re-checked against
    /// the stay and the Property's zone as they are now (it must still mean the same instant), and the standard 22:00 cut-off must exist exactly once in that zone, so a deadline is never a guess. <c>false</c> = refuse and write
    /// nothing. The deadline never gets shorter: it is the later of what applies today (<see cref="ReservationNoShowRules.DeadlineUtc"/>) and the requested instant, with no allowance added.
    /// </summary>
    public static bool TryApprovedDeadline(
        DateOnly checkIn,
        DateOnly checkOut,
        TimeOnly checkInTime,
        TimeOnly checkOutTime,
        TimeZoneInfo timeZone,
        DateOnly arrivalDate,
        TimeOnly arrivalTime,
        DateTimeOffset arrivalAtUtc,
        DateTimeOffset? extendedUntilUtc,
        out DateTimeOffset deadlineUtc,
        out bool extends)
    {
        deadlineUtc = default;
        extends = false;
        var cutoff = checkIn.ToDateTime(ReservationNoShowRules.DefaultCutoff, DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(cutoff) || timeZone.IsAmbiguousTime(cutoff) ||
            Resolve(ArrivalRequestKind.AfterHoursArrival, checkIn, checkOut, checkInTime, checkOutTime, timeZone, arrivalDate, arrivalTime, out var resolved) != ArrivalRequestRefusal.None ||
            resolved != arrivalAtUtc)
        {
            return false;
        }

        var current = ReservationNoShowRules.DeadlineUtc(checkIn, timeZone, extendedUntilUtc);
        extends = arrivalAtUtc > current;
        deadlineUtc = extends ? arrivalAtUtc : current;
        return true;
    }
}

/// <summary>
/// A guest's request for an early check-in or an after-hours arrival, received and waiting (<see cref="ArrivalRequestState.Pending"/>). Operational data: the date and time are the Property's wall clock with the zone id
/// copied at write time, and <see cref="ArrivalAtUtc"/> is the instant they meant, decided once. At most one Pending request of each kind per reservation (a partial unique index). Nothing here approves, extends a deadline
/// or opens a check-in. PR12E: a Manager's decision (<see cref="Approve"/> / <see cref="Decline"/>) is written once, with the Staff actor, the server time and, for an approval, the deadline that then applied.
/// </summary>
public sealed class ReservationArrivalRequest
{
    private ReservationArrivalRequest()
    {
    }

    public ReservationArrivalRequest(
        Guid id,
        Guid propertyId,
        Guid reservationId,
        ArrivalRequestKind kind,
        DateOnly arrivalDate,
        TimeOnly arrivalTime,
        string timeZoneId,
        DateTimeOffset arrivalAtUtc,
        DateTimeOffset submittedAtUtc)
    {
        Id = DomainGuard.RequiredId(id, nameof(id));
        PropertyId = DomainGuard.RequiredId(propertyId, nameof(propertyId));
        ReservationId = DomainGuard.RequiredId(reservationId, nameof(reservationId));
        Kind = Enum.IsDefined(kind) ? kind : throw new DomainException("kind is not a known arrival request kind.");
        ArrivalDate = arrivalDate;
        ArrivalTime = arrivalTime.Second == 0 && arrivalTime.Millisecond == 0 && arrivalTime.Microsecond == 0
            ? arrivalTime
            : throw new DomainException("arrivalTime must be a whole minute.");
        TimeZoneId = DomainGuard.Required(timeZoneId, nameof(timeZoneId), 100);
        ArrivalAtUtc = BookingGuard.RequireUtc(arrivalAtUtc, nameof(arrivalAtUtc));
        SubmittedAtUtc = BookingGuard.RequireUtc(submittedAtUtc, nameof(submittedAtUtc));
        if (ArrivalAtUtc <= SubmittedAtUtc)
        {
            throw new DomainException("A new arrival request must name an instant after the one it was submitted at.");
        }

        Status = ArrivalRequestState.Pending;
    }

    public Guid Id { get; private set; }
    public Guid PropertyId { get; private set; }
    public Guid ReservationId { get; private set; }
    public ArrivalRequestKind Kind { get; private set; }
    public DateOnly ArrivalDate { get; private set; }
    public TimeOnly ArrivalTime { get; private set; }
    public string TimeZoneId { get; private set; } = string.Empty;
    public DateTimeOffset ArrivalAtUtc { get; private set; }
    public DateTimeOffset SubmittedAtUtc { get; private set; }
    public ArrivalRequestState Status { get; private set; }

    /// <summary>The Staff member who decided it (the audit actor); <c>null</c> while <see cref="ArrivalRequestState.Pending"/>. Internal: no guest-facing contract returns it.</summary>
    public Guid? DecidedByStaffId { get; private set; }

    /// <summary>When it was decided (server clock, UTC); <c>null</c> while Pending.</summary>
    public DateTimeOffset? DecidedAtUtc { get; private set; }

    /// <summary>The no-show deadline that applied right after an approval, kept so a replay and an audit show it even if the booking changes later; <c>null</c> unless Approved.</summary>
    public DateTimeOffset? ApprovedNoShowDeadlineUtc { get; private set; }

    /// <summary>Approves a Pending after-hours request. <paramref name="decidedAtUtc"/> is the server clock and <paramref name="noShowDeadlineUtc"/> comes from <see cref="ReservationArrivalRequestRules.TryApprovedDeadline"/>; neither is request data.</summary>
    public void Approve(Guid staffId, DateTimeOffset decidedAtUtc, DateTimeOffset noShowDeadlineUtc)
    {
        var deadline = BookingGuard.RequireUtc(noShowDeadlineUtc, nameof(noShowDeadlineUtc));
        if (deadline < ArrivalAtUtc)
        {
            throw new DomainException("An approved deadline cannot be earlier than the requested arrival.");
        }

        Decide(ArrivalRequestState.Approved, staffId, decidedAtUtc);
        ApprovedNoShowDeadlineUtc = deadline;
    }

    public void Decline(Guid staffId, DateTimeOffset decidedAtUtc) => Decide(ArrivalRequestState.Declined, staffId, decidedAtUtc);

    private void Decide(ArrivalRequestState terminal, Guid staffId, DateTimeOffset decidedAtUtc)
    {
        if (Status != ArrivalRequestState.Pending || Kind != ArrivalRequestKind.AfterHoursArrival)
        {
            throw new DomainException("Only a Pending after-hours arrival request can be decided.");
        }

        var at = BookingGuard.RequireUtc(decidedAtUtc, nameof(decidedAtUtc));
        if (at < SubmittedAtUtc || !ReservationArrivalRequestRules.IsAhead(ArrivalAtUtc, at))
        {
            throw new DomainException("A request is decided after it was submitted and before its requested arrival.");
        }

        DecidedByStaffId = DomainGuard.RequiredId(staffId, nameof(staffId));
        DecidedAtUtc = at;
        Status = terminal;
    }
}
