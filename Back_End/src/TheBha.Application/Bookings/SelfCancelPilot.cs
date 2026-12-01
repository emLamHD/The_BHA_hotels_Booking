namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR12A: the Properties where a Direct guest may cancel through <c>POST /api/v1/reservations/{id}/manage/cancel</c>, bound from <c>Booking:ReservationManagement:SelfCancel:PropertyIds</c> (default empty =
/// off everywhere). Its own gate: independent of <see cref="CancellationPilotOptions"/> (which decides who gets a stored cutoff and Staff cancel). The real list is the Owner's and is never committed.
/// </summary>
public sealed class SelfCancelPilotOptions
{
    public const string SectionName = "Booking:ReservationManagement:SelfCancel";

    public string[] PropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public SelfCancelPilot Build() => new(PropertyAllowlist.Parse(PropertyIds, $"{SectionName}:PropertyIds"));
}

/// <summary>The validated, immutable form of <see cref="SelfCancelPilotOptions"/>.</summary>
public sealed class SelfCancelPilot(IReadOnlySet<Guid> propertyIds)
{
    public static SelfCancelPilot Default { get; } = new(new HashSet<Guid>());

    public bool Allows(Guid propertyId) => propertyIds.Contains(propertyId);
}
