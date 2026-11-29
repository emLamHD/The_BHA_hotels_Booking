namespace TheBha.Application.Bookings;

public enum ReservationNoShowStatus
{
    /// <summary>This request recorded the no-show.</summary>
    NoShow,

    /// <summary>The Reservation was already a no-show: nothing was written, the original facts are returned.</summary>
    Replayed,

    /// <summary>No such Reservation in this Property.</summary>
    NotFound,

    /// <summary>Not due yet, checked in, cancelled by another path, or a stale version.</summary>
    Conflict
}

/// <summary>The facts of a recorded no-show: when (server clock, UTC), the deadline that applied, and the version of the row to use next.</summary>
public sealed record ReservationNoShowOutcome(Guid ReservationId, DateTimeOffset NoShowAtUtc, DateTimeOffset DeadlineUtc, uint Version);

public sealed record ReservationNoShowResult(ReservationNoShowStatus Status, ReservationNoShowOutcome? Outcome, string? Error)
{
    public static ReservationNoShowResult Done(ReservationNoShowOutcome outcome) => new(ReservationNoShowStatus.NoShow, outcome, null);

    public static ReservationNoShowResult Replay(ReservationNoShowOutcome outcome) => new(ReservationNoShowStatus.Replayed, outcome, null);

    public static ReservationNoShowResult NotFound() => new(ReservationNoShowStatus.NotFound, null, "The requested Reservation does not exist.");

    public static ReservationNoShowResult Conflict(string error) => new(ReservationNoShowStatus.Conflict, null, error);
}

public interface IReservationNoShowStore
{
    /// <summary>Ends the commitment of a guest who did not arrive, once. <paramref name="staffId"/> is the verified session actor and <paramref name="reason"/> is already trimmed and within its limit; the time and the deadline are the server's.</summary>
    Task<ReservationNoShowResult> NoShowAsync(Guid propertyId, Guid reservationId, Guid staffId, uint expectedVersion, string reason, CancellationToken cancellationToken);
}
