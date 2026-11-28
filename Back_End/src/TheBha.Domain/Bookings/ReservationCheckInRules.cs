namespace TheBha.Domain.Bookings;

public enum CheckInWindow
{
    Open,
    TooEarly,
    Past
}

/// <summary>
/// BHA-CHECKOUT-001-PR10A: when Staff may record a check-in, on the Property's wall clock. The window is half-open, from the check-in date at the standard check-in time up to (not including) the
/// check-out date at the check-out time: a guest arriving at 00:30 of the next day still checks in against the original dates, even for a one-night stay. Early check-in is not decided here.
/// </summary>
public static class ReservationCheckInRules
{
    public static CheckInWindow Evaluate(DateOnly checkIn, DateOnly checkOut, TimeOnly checkInTime, TimeOnly checkOutTime, DateTime propertyLocalNow)
    {
        if (propertyLocalNow < checkIn.ToDateTime(checkInTime))
        {
            return CheckInWindow.TooEarly;
        }

        return propertyLocalNow >= checkOut.ToDateTime(checkOutTime) ? CheckInWindow.Past : CheckInWindow.Open;
    }
}
