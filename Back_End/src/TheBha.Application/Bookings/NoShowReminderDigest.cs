namespace TheBha.Application.Bookings;

/// <summary>What one digest collection did. Counts only: no id, name or address.</summary>
public sealed record NoShowReminderDigestResult(int Properties, int Sources, int Digests, int Gathered, int Closed, int Malformed, int Sealed, int Failures)
{
    public static NoShowReminderDigestResult None { get; } = new(0, 0, 0, 0, 0, 0, 0, 0);

    public NoShowReminderDigestResult Plus(NoShowReminderDigestResult other) => new(
        Properties + other.Properties, Sources + other.Sources, Digests + other.Digests, Gathered + other.Gathered, Closed + other.Closed, Malformed + other.Malformed, Sealed + other.Sealed, Failures + other.Failures);
}

/// <summary>
/// BHA-CHECKOUT-001-PR11F: one pass of the digest collector. For each Property that is active and listed in the reminder, Arrivals and no-show pilots, and only while <c>DeliveryEnabled</c>, the outbox dispatch and the provider are
/// on, it seals at most ONE <c>ReservationNoShowReviewDigest</c> event for the 5-minute UTC slot that has just closed, gathering the Pending, valid <c>ReservationNoShowReviewDue</c> events committed before that slot's end
/// (stale ones are closed, malformed ones recorded as failures, none of them blocking the rest). The hosted worker calls it every minute; a test calls it once, with no timer.
/// </summary>
public interface INoShowReminderDigestCollector
{
    Task<NoShowReminderDigestResult> CollectAsync(CancellationToken cancellationToken);
}
