namespace TheBha.Domain.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR10C: the per-booking cancellation cutoff, saved on a Direct Reservation when it is confirmed at a Property in the cancellation pilot. It is 14:00 of the check-in date on the Property's wall
/// clock at that moment, converted to UTC, and never recalculated: a later change of the Property's time zone or of the configuration does not move it.
/// </summary>
public static class ReservationCancellationRules
{
    public static readonly TimeOnly DefaultCutoff = new(14, 0);

    /// <summary>The UTC instant from which the booking can no longer be cancelled. shortcut: 14:00 is assumed to exist on the check-in date in <paramref name="timeZone"/> (true for Riverside); a zone that skips or repeats 14:00 is outside the pilot and not handled or tested here.</summary>
    public static DateTimeOffset CutoffUtc(DateOnly checkIn, TimeZoneInfo timeZone) =>
        new(TimeZoneInfo.ConvertTimeToUtc(checkIn.ToDateTime(DefaultCutoff), timeZone), TimeSpan.Zero);
}
