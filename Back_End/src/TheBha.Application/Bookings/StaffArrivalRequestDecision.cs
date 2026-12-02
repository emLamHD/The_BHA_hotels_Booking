using TheBha.Domain.Bookings;

namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR12E: what a Manager's decision answers. <c>noShowDeadlineUtc</c> is the no-show deadline that applied right after an approval (<c>null</c> for a decline, present rather than omitted);
/// <c>replayed</c> is true when the request was already decided the same way: nothing was written and every value is the original one. No actor, reason, fee, guest data or booking state.
/// </summary>
public sealed record StaffArrivalRequestDecisionDto(Guid RequestId, Guid ReservationId, ArrivalRequestState Status, DateTimeOffset DecidedAtUtc, DateTimeOffset? NoShowDeadlineUtc, bool Replayed);

public enum StaffArrivalRequestDecisionStatus
{
    /// <summary>This request recorded the decision (200).</summary>
    Decided,

    /// <summary>The request was already decided the same way: stored facts returned, nothing written (200).</summary>
    Replayed,

    /// <summary>Not an after-hours request of a Direct booking at this Property, the gate is closed or the Property is inactive (404, nothing disclosed).</summary>
    NotFound,

    /// <summary>The request is decided the other way, its time has come, the booking is no longer open, or the stay and zone no longer give a safe deadline (409).</summary>
    Conflict
}

public sealed record StaffArrivalRequestDecisionResult(StaffArrivalRequestDecisionStatus Status, StaffArrivalRequestDecisionDto? Decision, string? Error)
{
    public static StaffArrivalRequestDecisionResult Done(StaffArrivalRequestDecisionDto decision) => new(StaffArrivalRequestDecisionStatus.Decided, decision, null);

    public static StaffArrivalRequestDecisionResult Replay(StaffArrivalRequestDecisionDto decision) => new(StaffArrivalRequestDecisionStatus.Replayed, decision, null);

    public static StaffArrivalRequestDecisionResult NotFound() => new(StaffArrivalRequestDecisionStatus.NotFound, null, "The requested arrival request does not exist.");

    public static StaffArrivalRequestDecisionResult Conflict(string error) => new(StaffArrivalRequestDecisionStatus.Conflict, null, error);
}

public static class ArrivalRequestDecisions
{
    /// <summary>The two names exactly as written (ordinal): no number, no other casing, no whitespace.</summary>
    public static bool TryParse(string? text, out ArrivalRequestDecision decision)
    {
        decision = text switch
        {
            nameof(ArrivalRequestDecision.Approve) => ArrivalRequestDecision.Approve,
            nameof(ArrivalRequestDecision.Decline) => ArrivalRequestDecision.Decline,
            _ => (ArrivalRequestDecision)(-1)
        };
        return Enum.IsDefined(decision);
    }
}

/// <summary>BHA-CHECKOUT-001-PR12E: decides one Pending after-hours arrival request, once.</summary>
public interface IStaffArrivalRequestDecisionStore
{
    /// <summary><paramref name="staffId"/> is the verified session actor; the time, the deadline and the audit are the server's. The caller has already proven the gate and an active Property; the store judges both again under the lock.</summary>
    Task<StaffArrivalRequestDecisionResult> DecideAsync(Guid propertyId, Guid requestId, Guid staffId, ArrivalRequestDecision decision, CancellationToken cancellationToken);
}
