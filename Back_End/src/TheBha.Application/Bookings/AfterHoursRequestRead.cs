using TheBha.Domain.Bookings;

namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR12G: the guest's own after-hours arrival request as stored (PR12C intake, PR12E decision): the id, the state, the Property's wall-clock date and time with the zone snapshot taken at intake, when it was
/// received and, once a Manager decided, when. <see cref="ApprovedNoShowDeadlineUtc"/> is the value STORED at the decision (the deadline that applied then); it is never the booking's current deadline, which a later
/// extension may have moved. No Staff actor, note, contact or payment data. There is no "expired" state: a Pending request past its time is still Pending, as the intake treats it.
/// </summary>
public sealed record AfterHoursRequestDto(
    Guid RequestId,
    ArrivalRequestState Status,
    DateOnly ArrivalDate,
    string ArrivalTime,
    string TimeZoneId,
    DateTimeOffset SubmittedAtUtc,
    DateTimeOffset? DecidedAtUtc,
    DateTimeOffset? ApprovedNoShowDeadlineUtc);

/// <summary>
/// <see cref="Request"/> is <c>null</c> while the reservation has no after-hours request; otherwise its Pending one, or else the latest decided one. <see cref="CanStartAfterHoursRequest"/> is only a hint that a form may be
/// offered (the booking is Confirmed, has not checked in and has nothing Pending): <c>POST /manage/arrival-requests</c> still judges the actual time and decides.
/// </summary>
public sealed record AfterHoursRequestStateDto(Guid ReservationId, bool CanStartAfterHoursRequest, AfterHoursRequestDto? Request);

/// <summary>Reuses <see cref="ReservationManagementStatus"/>: only <c>Found</c>, <c>Unauthorized</c> (a guest without a live session, or an invalid account session) and <c>NotFound</c> occur.</summary>
public sealed record AfterHoursRequestReadResult(ReservationManagementStatus Status, AfterHoursRequestStateDto? State, string? Error)
{
    public static AfterHoursRequestReadResult Found(AfterHoursRequestStateDto state) => new(ReservationManagementStatus.Found, state, null);

    public static AfterHoursRequestReadResult Unauthorized(string error) => new(ReservationManagementStatus.Unauthorized, null, error);

    public static AfterHoursRequestReadResult NotFound(string error) => new(ReservationManagementStatus.NotFound, null, error);
}
