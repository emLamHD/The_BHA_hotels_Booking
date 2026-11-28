using TheBha.Domain.Bookings;

namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR10A.1: the operational state of one Reservation of one Property, as Staff read it. <see cref="Version"/> is the row's PostgreSQL <c>xmin</c> (the house pattern for Staff writes):
/// it moves on every write to the Reservation, and is what the check-in command of PR10A.2 will be sent against. No guest data and no Staff id.
/// </summary>
public sealed record ReservationCheckInState(
    Guid ReservationId,
    ReservationSource Source,
    ReservationStatus Status,
    DateOnly CheckIn,
    DateOnly CheckOut,
    uint Version,
    DateTimeOffset? CheckedInAtUtc);

public interface IReservationCheckInStore
{
    /// <summary>The state of one Reservation of this Property, or <c>null</c>. Reads only: one statement, so the payload and its version are one snapshot.</summary>
    Task<ReservationCheckInState?> ReadAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken);
}
