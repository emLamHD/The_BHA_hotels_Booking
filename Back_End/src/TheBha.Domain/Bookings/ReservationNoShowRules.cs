namespace TheBha.Domain.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR10B: from when Staff may confirm a no-show. The deadline is the LATER of the standard cut-off (22:00 of the check-in date on the Property's wall clock) and the extension a Staff member
/// approved (PR12 writes it; <c>null</c> means none). Reaching it writes nothing by itself, and the guest's own arrival estimate never moves it, even one after midnight. One function for the command (PR10B),
/// the Arrivals list and its check job (PR11) and the approval flow (PR12), so they cannot disagree.
/// </summary>
public static class ReservationNoShowRules
{
    public static readonly TimeOnly DefaultCutoff = new(22, 0);

    /// <summary>
    /// The UTC instant at and after which a no-show may be confirmed. shortcut: 22:00 is assumed to exist on the check-in date in <paramref name="timeZone"/> (true for Riverside; a zone whose clock skips 22:00 is outside the pilot and
    /// not handled or tested here: the behaviour is whatever <c>ConvertTimeToUtc</c> does, and nothing shifts the cut-off), and an ambiguous 22:00 resolves to the standard-time instant; change the cut-off policy only through a decision that names it.
    /// </summary>
    public static DateTimeOffset DeadlineUtc(DateOnly checkIn, TimeZoneInfo timeZone, DateTimeOffset? approvedUntilUtc)
    {
        var standard = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(checkIn.ToDateTime(DefaultCutoff), timeZone), TimeSpan.Zero);
        return approvedUntilUtc is { } approved && approved.ToUniversalTime() > standard ? approved.ToUniversalTime() : standard;
    }

    /// <summary>BHA-CHECKOUT-001-PR11A: whether <paramref name="deadlineUtc"/> (from <see cref="DeadlineUtc"/>) has been reached: <c>false</c> before it, <c>true</c> at it and after. Time only; the caller keeps every other guard.</summary>
    public static bool IsDue(DateTimeOffset nowUtc, DateTimeOffset deadlineUtc) => nowUtc >= deadlineUtc;
}
