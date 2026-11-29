namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR10B: the Properties where Staff may confirm a no-show, bound from <c>Booking:NoShow:PropertyIds</c> (default empty = off everywhere). Plain configuration frozen at start-up, like
/// <see cref="BookingIntakeOptions"/>, and independent of it: <c>Booking:DirectCheckout</c> only decides whether a NEW reservation is taken, never whether an existing one can be ended. The real list is the Owner's.
/// </summary>
public sealed class NoShowPilotOptions
{
    public const string SectionName = "Booking:NoShow";

    public string[] PropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public NoShowPilot Build()
    {
        var ids = new HashSet<Guid>();
        foreach (var raw in PropertyIds ?? [])
        {
            if (!Guid.TryParse(raw?.Trim(), out var id) || id == Guid.Empty)
            {
                throw new InvalidOperationException("Booking:NoShow:PropertyIds must contain only non-empty Property ids (GUIDs).");
            }

            if (!ids.Add(id))
            {
                throw new InvalidOperationException("Booking:NoShow:PropertyIds lists the same Property twice.");
            }
        }

        return new NoShowPilot(ids);
    }
}

/// <summary>The validated, immutable form of <see cref="NoShowPilotOptions"/>.</summary>
public sealed class NoShowPilot(IReadOnlySet<Guid> propertyIds)
{
    public static NoShowPilot Default { get; } = new(new HashSet<Guid>());

    public bool Allows(Guid propertyId) => propertyIds.Contains(propertyId);
}
