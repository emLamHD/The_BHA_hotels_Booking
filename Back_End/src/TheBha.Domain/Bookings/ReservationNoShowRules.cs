namespace TheBha.Domain.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR10B: from when Staff may confirm a no-show. The deadline is the LATER of the standard cut-off (22:00 of the check-in date on the Property's wall clock for Riverside) and the extension a Staff
/// member approved (PR12 writes it; <c>null</c> means none). Reaching it writes nothing by itself, and the guest's own arrival estimate never moves it, even one after midnight. One function for the command (PR10B),
/// the Arrivals list and its check job (PR11) and the approval flow (PR12), so they cannot disagree.
/// </summary>
public static class ReservationNoShowRules
{
    public static readonly TimeOnly DefaultCutoff = new(22, 0);

    /// <summary>The UTC instant at and after which a no-show may be confirmed. A cut-off that falls in a clock gap (spring forward) is moved to the first valid instant after it.</summary>
    public static DateTimeOffset DeadlineUtc(DateOnly checkIn, TimeZoneInfo timeZone, DateTimeOffset? approvedUntilUtc, TimeOnly? cutoff = null)
    {
        var local = checkIn.ToDateTime(cutoff ?? DefaultCutoff);
        if (timeZone.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        var standard = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, timeZone), TimeSpan.Zero);
        return approvedUntilUtc is { } approved && approved.ToUniversalTime() > standard ? approved.ToUniversalTime() : standard;
    }
}
