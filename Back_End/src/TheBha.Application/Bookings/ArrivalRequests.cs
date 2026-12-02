using TheBha.Domain.Bookings;

namespace TheBha.Application.Bookings;

/// <summary>
/// What a guest sent and the store kept, with no secret and no personal data: the id, the kind, the Property's wall-clock date and time with the zone they are read in, when it was received and its status.
/// <see cref="ArrivalRequestStatus.Pending"/> means received, not approved: nothing here promises a room, a check-in or an extended deadline.
/// </summary>
public sealed record ArrivalRequestDto(
    Guid RequestId,
    ArrivalRequestKind Kind,
    DateOnly ArrivalDate,
    string ArrivalTime,
    string PropertyTimeZoneId,
    DateTimeOffset SubmittedAtUtc,
    ArrivalRequestStatus Status);

public enum ArrivalRequestOutcome
{
    /// <summary>A new Pending request was stored (201).</summary>
    Created,

    /// <summary>The same kind and the same date and time were already Pending: the stored request is returned unchanged (200).</summary>
    Replayed,

    /// <summary>The kind, date or time is malformed, or does not fit the stay (400).</summary>
    Invalid,

    /// <summary>A guest without a live management session, or an invalid account session (401).</summary>
    Unauthorized,

    /// <summary>An account that does not own the booking, or a booking outside the gate or at an inactive Property (404).</summary>
    NotFound,

    /// <summary>The booking is checked in, cancelled or ended as a no-show (409).</summary>
    NotAllowed,

    /// <summary>A Pending request of this kind exists with a different time; this slice has no edit, replace or withdraw (409).</summary>
    Exists,

    /// <summary>The Property's time zone cannot be resolved, so no instant can be decided: nothing is written (409, fail closed).</summary>
    Unavailable
}

public sealed record ArrivalRequestResult(ArrivalRequestOutcome Outcome, ArrivalRequestDto? Request, string? Error)
{
    public static ArrivalRequestResult Created(ArrivalRequestDto request) => new(ArrivalRequestOutcome.Created, request, null);

    public static ArrivalRequestResult Replayed(ArrivalRequestDto request) => new(ArrivalRequestOutcome.Replayed, request, null);

    public static ArrivalRequestResult Of(ArrivalRequestOutcome outcome, string error) => new(outcome, null, error);
}

public static class ArrivalRequestKinds
{
    /// <summary>The two names exactly as written (ordinal): no number, no other casing, no whitespace.</summary>
    public static bool TryParse(string? text, out ArrivalRequestKind kind)
    {
        kind = text switch
        {
            nameof(ArrivalRequestKind.EarlyCheckIn) => ArrivalRequestKind.EarlyCheckIn,
            nameof(ArrivalRequestKind.AfterHoursArrival) => ArrivalRequestKind.AfterHoursArrival,
            _ => (ArrivalRequestKind)(-1)
        };
        return Enum.IsDefined(kind);
    }

    /// <summary>The words a refusal of the rule answers with.</summary>
    public static string Describe(ArrivalRequestRefusal refusal, ArrivalRequestKind kind) => refusal switch
    {
        ArrivalRequestRefusal.Date => kind == ArrivalRequestKind.EarlyCheckIn
            ? "arrivalDate must be the check-in date for an early check-in."
            : "arrivalDate must be the check-in date or the day after it for an after-hours arrival.",
        ArrivalRequestRefusal.Time => kind == ArrivalRequestKind.EarlyCheckIn
            ? "arrivalTime must be before the property's check-in time for an early check-in."
            : "arrivalTime must be after 22:00 on the check-in date and before the check-out time for an after-hours arrival.",
        ArrivalRequestRefusal.Nonexistent => "That time does not exist at the property on that date.",
        ArrivalRequestRefusal.Ambiguous => "That time happens twice at the property on that date, so it cannot be requested.",
        _ => "The arrival request is not valid."
    };
}
