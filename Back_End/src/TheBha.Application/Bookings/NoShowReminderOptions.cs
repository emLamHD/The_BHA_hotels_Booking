namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR11D: the switches of the no-show review reminder PRODUCER, bound from <c>Booking:NoShowReminders</c>. Everything is off by default: <see cref="WorkerEnabled"/> starts the host's scan timer and
/// <see cref="PropertyIds"/> (default empty) lists the Properties it may look at. A Property is scanned only when it is ALSO in <c>Booking:Arrivals:PropertyIds</c> and <c>Booking:NoShow:PropertyIds</c>. The producer only queues
/// an internal outbox event; the handler, template, recipients and pre-send guards are PR11E, so nothing here may be switched on before then. The real list is the Owner's.
/// </summary>
public sealed class NoShowReminderOptions
{
    public const string SectionName = "Booking:NoShowReminders";

    public bool WorkerEnabled { get; set; }

    public string[] PropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public NoShowReminderSettings Build() => new(WorkerEnabled, PropertyAllowlist.Parse(PropertyIds, $"{SectionName}:PropertyIds"));
}

/// <summary>The validated, immutable form of <see cref="NoShowReminderOptions"/>.</summary>
public sealed class NoShowReminderSettings(bool workerEnabled, IReadOnlySet<Guid> propertyIds)
{
    /// <summary>How long the hosted worker waits between two scans (after one at start-up). Not configurable.</summary>
    public static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(5);

    public static NoShowReminderSettings Default { get; } = new(false, new HashSet<Guid>());

    public bool WorkerEnabled { get; } = workerEnabled;

    public IReadOnlySet<Guid> PropertyIds { get; } = propertyIds;

    public bool Lists(Guid propertyId) => PropertyIds.Contains(propertyId);
}

/// <summary>What one scan did. Counts only: no id, name or address.</summary>
public sealed record NoShowReminderScanResult(int Properties, int Candidates, int Due, int Enqueued, int Duplicates, int Conflicts, int Skipped)
{
    public static NoShowReminderScanResult None { get; } = new(0, 0, 0, 0, 0, 0, 0);
}

/// <summary>
/// One scan of the no-show review reminder producer: finds confirmed, not-yet-checked-in bookings whose no-show deadline has been reached (today's or yesterday's on the Property's clock) and queues one
/// <c>ReservationNoShowReviewDue</c> outbox event each. It writes nothing else. The hosted worker calls this every 5 minutes; a test calls it once, with no timer.
/// </summary>
public interface INoShowReminderScan
{
    Task<NoShowReminderScanResult> ScanAsync(CancellationToken cancellationToken);
}
