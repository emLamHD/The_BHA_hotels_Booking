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

    /// <summary>
    /// BHA-CHECKOUT-001-PR11E: whether the reminder e-mail itself exists (the handler, the template and the permission to send). Default off and separate from <see cref="WorkerEnabled"/>, which only drives the producer:
    /// with the worker off and delivery on, events already queued that are still valid are still fanned out and sent. Needs <see cref="AdminWebOrigin"/>, and the outbox provider to be configured.
    /// </summary>
    public bool DeliveryEnabled { get; set; }

    /// <summary>The Admin_Web https origin (no path, query, fragment or user info) the e-mail's Arrivals link points at. Configured, never read from a request; empty by default.</summary>
    public string? AdminWebOrigin { get; set; }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public NoShowReminderSettings Build()
    {
        var origin = NormalizeOrigin(AdminWebOrigin);
        if (DeliveryEnabled && origin is null)
        {
            throw new InvalidOperationException($"{SectionName}:AdminWebOrigin is required while {SectionName}:DeliveryEnabled is true.");
        }

        return new(WorkerEnabled, PropertyAllowlist.Parse(PropertyIds, $"{SectionName}:PropertyIds"), DeliveryEnabled, origin);
    }

    /// <summary>The origin as it is written into a link (no trailing slash), or null when none is configured. A malformed one throws a message that names the setting and never the value.</summary>
    private static string? NormalizeOrigin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        if (value.Contains('?') || value.Contains('#') || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo) || value.Contains('@'))
        {
            throw new InvalidOperationException($"{SectionName}:AdminWebOrigin must be a plain https origin (no path, query, fragment or user info).");
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }
}

/// <summary>The validated, immutable form of <see cref="NoShowReminderOptions"/>.</summary>
public sealed class NoShowReminderSettings(bool workerEnabled, IReadOnlySet<Guid> propertyIds, bool deliveryEnabled = false, string? adminWebOrigin = null)
{
    /// <summary>How long the hosted worker waits between two scans (after one at start-up). Not configurable.</summary>
    public static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(5);

    public static NoShowReminderSettings Default { get; } = new(false, new HashSet<Guid>());

    public bool WorkerEnabled { get; } = workerEnabled;

    public IReadOnlySet<Guid> PropertyIds { get; } = propertyIds;

    /// <summary>PR11E: the reminder e-mail may be fanned out and sent. Independent of <see cref="WorkerEnabled"/>.</summary>
    public bool DeliveryEnabled { get; } = deliveryEnabled;

    /// <summary>PR11E: the validated Admin_Web origin without a trailing slash, or null.</summary>
    public string? AdminWebOrigin { get; } = adminWebOrigin;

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
