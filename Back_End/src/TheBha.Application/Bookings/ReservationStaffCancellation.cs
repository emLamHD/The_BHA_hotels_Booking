namespace TheBha.Application.Bookings;

public enum ReservationStaffCancellationStatus
{
    /// <summary>This request cancelled it.</summary>
    Cancelled,

    /// <summary>A Staff cancellation was already recorded: nothing was written, the original facts are returned.</summary>
    Replayed,

    /// <summary>No such Reservation in this Property.</summary>
    NotFound,

    /// <summary>Past its cutoff, checked in, no-show or cancelled by another path, or a stale version.</summary>
    Conflict
}

/// <summary>The facts of a recorded Staff cancellation: when (server clock, UTC) and the version of the row to use next.</summary>
public sealed record ReservationStaffCancellationOutcome(Guid ReservationId, DateTimeOffset CancelledAtUtc, uint Version);

public sealed record ReservationStaffCancellationResult(ReservationStaffCancellationStatus Status, ReservationStaffCancellationOutcome? Outcome, string? Error)
{
    public static ReservationStaffCancellationResult Done(ReservationStaffCancellationOutcome outcome) => new(ReservationStaffCancellationStatus.Cancelled, outcome, null);

    public static ReservationStaffCancellationResult Replay(ReservationStaffCancellationOutcome outcome) => new(ReservationStaffCancellationStatus.Replayed, outcome, null);

    public static ReservationStaffCancellationResult NotFound() => new(ReservationStaffCancellationStatus.NotFound, null, "The requested Reservation does not exist.");

    public static ReservationStaffCancellationResult Conflict(string error) => new(ReservationStaffCancellationStatus.Conflict, null, error);
}

public interface IReservationStaffCancellationStore
{
    /// <summary>Cancels a booking for the guest, once, under the same window as the guest's own cancellation (no override). <paramref name="staffId"/> is the verified session actor and <paramref name="reason"/> is already trimmed and within its limit; the time is the server's.</summary>
    Task<ReservationStaffCancellationResult> CancelAsync(Guid propertyId, Guid reservationId, Guid staffId, uint expectedVersion, string reason, CancellationToken cancellationToken);
}
