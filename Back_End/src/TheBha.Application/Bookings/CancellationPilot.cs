namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR10C: the Properties where a newly confirmed Direct booking saves its cancellation cutoff and where Staff may cancel for a guest, bound from <c>Booking:Cancellation:PropertyIds</c> (default empty
/// = off everywhere). Plain configuration frozen at start-up and independent of <see cref="BookingIntakeOptions"/> and <see cref="NoShowPilotOptions"/>. Turning it off stops new snapshots; a booking that already
/// has one keeps its stored cutoff. The real list is the Owner's.
/// </summary>
public sealed class CancellationPilotOptions
{
    public const string SectionName = "Booking:Cancellation";

    public string[] PropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public CancellationPilot Build() => new(PropertyAllowlist.Parse(PropertyIds, $"{SectionName}:PropertyIds"));
}

/// <summary>The validated, immutable form of <see cref="CancellationPilotOptions"/>.</summary>
public sealed class CancellationPilot(IReadOnlySet<Guid> propertyIds)
{
    public static CancellationPilot Default { get; } = new(new HashSet<Guid>());

    public bool Allows(Guid propertyId) => propertyIds.Contains(propertyId);
}

/// <summary>Parses a configured list of Property ids: only non-empty GUIDs, each at most once.</summary>
internal static class PropertyAllowlist
{
    public static HashSet<Guid> Parse(IEnumerable<string>? raw, string setting)
    {
        var ids = new HashSet<Guid>();
        foreach (var value in raw ?? [])
        {
            if (!Guid.TryParse(value?.Trim(), out var id) || id == Guid.Empty)
            {
                throw new InvalidOperationException($"{setting} must contain only non-empty Property ids (GUIDs).");
            }

            if (!ids.Add(id))
            {
                throw new InvalidOperationException($"{setting} lists the same Property twice.");
            }
        }

        return ids;
    }
}
