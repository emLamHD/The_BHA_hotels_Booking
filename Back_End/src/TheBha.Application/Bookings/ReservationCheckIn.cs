using TheBha.Domain.Bookings;

namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR10A.1: the operational state of one Reservation of one Property, as Staff read it. <see cref="Version"/> is the row's PostgreSQL <c>xmin</c> (the house pattern for Staff writes):
/// it moves on every write to the Reservation, and is what the check-in command (PR10A.2) is sent against. No guest data and no Staff id.
/// </summary>
public sealed record ReservationCheckInState(
    Guid ReservationId,
    ReservationSource Source,
    ReservationStatus Status,
    DateOnly CheckIn,
    DateOnly CheckOut,
    uint Version,
    DateTimeOffset? CheckedInAtUtc);

public enum ReservationCheckInStatus
{
    /// <summary>This request recorded the check-in.</summary>
    CheckedIn,

    /// <summary>The Reservation was already checked in: nothing was written, the original time is returned.</summary>
    Replayed,

    /// <summary>No such Reservation in this Property.</summary>
    NotFound,

    /// <summary>Cancelled, a stale version, or outside the check-in window.</summary>
    Conflict
}

public sealed record ReservationCheckInResult(ReservationCheckInStatus Status, ReservationCheckInState? State, string? Error)
{
    public static ReservationCheckInResult Done(ReservationCheckInState state) => new(ReservationCheckInStatus.CheckedIn, state, null);

    public static ReservationCheckInResult Replay(ReservationCheckInState state) => new(ReservationCheckInStatus.Replayed, state, null);

    public static ReservationCheckInResult NotFound() => new(ReservationCheckInStatus.NotFound, null, "The requested Reservation does not exist.");

    public static ReservationCheckInResult Conflict(string error) => new(ReservationCheckInStatus.Conflict, null, error);
}

public interface IReservationCheckInStore
{
    /// <summary>The state of one Reservation of this Property, or <c>null</c>. Reads only: one statement, so the payload and its version are one snapshot.</summary>
    Task<ReservationCheckInState?> ReadAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken);

    /// <summary>Records the check-in once; <paramref name="staffId"/> is the verified session actor, never request data.</summary>
    Task<ReservationCheckInResult> CheckInAsync(Guid propertyId, Guid reservationId, Guid staffId, uint expectedVersion, CancellationToken cancellationToken);
}
