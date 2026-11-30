namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR11B: the Properties whose Arrivals list Staff may read, bound from <c>Booking:Arrivals:PropertyIds</c> (default empty = off everywhere). Plain configuration frozen at start-up and independent
/// of <see cref="NoShowPilotOptions"/> and <see cref="CancellationPilotOptions"/>. The real list is the Owner's.
/// </summary>
public sealed class ArrivalsPilotOptions
{
    public const string SectionName = "Booking:Arrivals";

    public string[] PropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public ArrivalsPilot Build() => new(PropertyAllowlist.Parse(PropertyIds, $"{SectionName}:PropertyIds"));
}

/// <summary>The validated, immutable form of <see cref="ArrivalsPilotOptions"/>.</summary>
public sealed class ArrivalsPilot(IReadOnlySet<Guid> propertyIds)
{
    public static ArrivalsPilot Default { get; } = new(new HashSet<Guid>());

    public bool Allows(Guid propertyId) => propertyIds.Contains(propertyId);
}
