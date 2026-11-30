namespace TheBha.Application.Bookings;

/// <summary>The guest's own estimated arrival as stored: the wall-clock date and time in the zone it was given in. Informational only; it never moves a deadline. <c>time</c> is <c>HH:mm</c>.</summary>
public sealed record ArrivalEstimateDto(DateOnly Date, string Time, string TimeZoneId);

/// <summary>
/// One booking due to arrive. <c>noShowDeadlineUtc</c> and <c>isNoShowDue</c> are <c>null</c> (present, not omitted) while the Property is outside <c>Booking:NoShow:PropertyIds</c>; <c>isNoShowDue</c> is only a signal
/// for Staff to review, it changes nothing.
/// </summary>
public sealed record ReservationArrivalItemDto(
    Guid ReservationId,
    string ConfirmationNumber,
    string GuestDisplayName,
    DateOnly CheckIn,
    DateOnly CheckOut,
    ArrivalEstimateDto? EstimatedArrival,
    DateTimeOffset? NoShowDeadlineUtc,
    bool? IsNoShowDue);

/// <summary><c>localDate</c> is today on the Property's clock at the single instant this read used.</summary>
public sealed record ReservationArrivalsDto(Guid PropertyId, DateOnly LocalDate, string TimeZoneId, IReadOnlyList<ReservationArrivalItemDto> Items);

/// <summary>BHA-CHECKOUT-001-PR11B: the read-only Arrivals list of one Property.</summary>
public interface IReservationArrivalsQuery
{
    /// <summary><c>null</c> when the Property does not exist (or is inactive, as for the board).</summary>
    Task<ReservationArrivalsDto?> GetAsync(Guid propertyId, CancellationToken cancellationToken);
}
