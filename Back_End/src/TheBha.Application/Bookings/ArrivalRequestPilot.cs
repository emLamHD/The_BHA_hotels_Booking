namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR12C: the Properties where a guest may send an early-check-in or after-hours-arrival request through <c>POST /api/v1/reservations/{id}/manage/arrival-requests</c>, bound from
/// <c>Booking:ReservationManagement:ArrivalRequests:PropertyIds</c> (default empty = off everywhere). Its own gate, independent of the self-cancel and cancellation lists. The real list is the Owner's and is never committed.
/// </summary>
public sealed class ArrivalRequestPilotOptions
{
    public const string SectionName = "Booking:ReservationManagement:ArrivalRequests";

    public string[] PropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public ArrivalRequestPilot Build() => new(PropertyAllowlist.Parse(PropertyIds, $"{SectionName}:PropertyIds"));
}

/// <summary>The validated, immutable form of <see cref="ArrivalRequestPilotOptions"/>.</summary>
public sealed class ArrivalRequestPilot(IReadOnlySet<Guid> propertyIds)
{
    public static ArrivalRequestPilot Default { get; } = new(new HashSet<Guid>());

    public bool Allows(Guid propertyId) => propertyIds.Contains(propertyId);
}
