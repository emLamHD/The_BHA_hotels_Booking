namespace TheBha.Domain.Notifications;

/// <summary>
/// BHA-CHECKOUT-001-PR11F: one PR11D source event (<c>ReservationNoShowReviewDue</c>) gathered into one digest event (<c>ReservationNoShowReviewDigest</c>). <see cref="SourceEventId"/> is the key, so a source belongs to AT MOST
/// ONE digest (the database refuses a second); both ids are scoped to <see cref="PropertyId"/> by composite foreign keys to the outbox event's own (PropertyId, Id), so a digest never holds another Property's source. The reservation and
/// the deadline are copied from the source's own validated payload so the digest can be re-checked without reading the source again. No name, address, confirmation number or token is stored here. Written only in the transaction
/// that creates the digest event and marks the source, and never changed or deleted by the application.
/// </summary>
public sealed class NoShowReminderDigestMember
{
    private NoShowReminderDigestMember()
    {
    }

    public NoShowReminderDigestMember(Guid sourceEventId, Guid digestEventId, Guid propertyId, Guid reservationId, DateTimeOffset deadlineUtc, DateTimeOffset createdAtUtc)
    {
        SourceEventId = sourceEventId;
        DigestEventId = digestEventId;
        PropertyId = propertyId;
        ReservationId = reservationId;
        DeadlineUtc = deadlineUtc;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid SourceEventId { get; private set; }
    public Guid DigestEventId { get; private set; }
    public Guid PropertyId { get; private set; }
    public Guid ReservationId { get; private set; }
    public DateTimeOffset DeadlineUtc { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
}
