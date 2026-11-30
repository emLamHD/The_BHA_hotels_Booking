using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TheBha.Application.Notifications;

/// <summary>
/// BHA-CHECKOUT-001-PR05: the identity of the booking events written to the e-mail outbox (<see cref="IEmailOutbox"/>), so the writer and the handlers PR07 adds agree on them without sharing strings.
/// <para>
/// <b>ReservationConfirmed</b>, schema version 1: written once per Direct Reservation, in the transaction that creates it. The envelope carries the PropertyId; the payload is only
/// <c>{"reservationId":"&lt;guid&gt;"}</c>: no guest name, address, phone, amount or token. A handler reads whatever else it needs from the database. A Hold-sourced Reservation writes no such event in this release.
/// </para>
/// <para>
/// <b>EventId convention.</b> The id is derived from the business fact, not random, so the same fact can never be queued twice: the first 16 bytes of
/// SHA-256(<c>thebha:email-outbox:event:v1:{EventType}:{subject}</c>) with the UUID version-5 and variant bits set. It is not the reservation id itself, so a later event type about the same
/// reservation gets a different id by the same rule.
/// </para>
/// </summary>
public static class BookingEmailEvents
{
    public const string ReservationConfirmed = "ReservationConfirmed";
    public const int ReservationConfirmedSchemaVersion = 1;

    /// <summary>
    /// BHA-CHECKOUT-001-PR11D: <b>ReservationNoShowReviewDue</b>, schema version 1: a booking's no-show deadline has been reached, so Staff should review it. The envelope carries the PropertyId; the payload is only
    /// <c>{"reservationId":"&lt;guid&gt;","deadlineUtc":"&lt;yyyy-MM-ddTHH:mm:ss.ffffffZ&gt;"}</c>: the deadline in force (UTC, whole microseconds), no scan time, guest name, confirmation number, address or token. The EventId is derived from
    /// the tuple (event type, PropertyId, reservationId, deadlineUtc as written above), so the same tuple is the same event across restarts, retries and instances, and a later deadline (an approved extension that is
    /// also reached) is a new event. A handler (PR11E) must re-check the Property, the booking's state, the deadline and the window, and resolve recipients, before it sends anything.
    /// </summary>
    public const string ReservationNoShowReviewDue = "ReservationNoShowReviewDue";
    public const int ReservationNoShowReviewDueSchemaVersion = 1;

    /// <summary>The one written form of a deadline: UTC, truncated to whole microseconds (PostgreSQL's precision), culture-invariant.</summary>
    public static string DeadlineText(DateTimeOffset deadlineUtc)
    {
        var utc = deadlineUtc.ToUniversalTime();
        return new DateTime(utc.UtcTicks - utc.UtcTicks % 10, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static Guid NoShowReviewDueEventId(Guid propertyId, Guid reservationId, DateTimeOffset deadlineUtc) =>
        EventId(ReservationNoShowReviewDue, $"{propertyId:D}:{reservationId:D}:{DeadlineText(deadlineUtc)}");

    public static EmailOutboxEventRequest NoShowReviewDueEvent(Guid propertyId, Guid reservationId, DateTimeOffset deadlineUtc) => new(
        NoShowReviewDueEventId(propertyId, reservationId, deadlineUtc),
        ReservationNoShowReviewDue,
        ReservationNoShowReviewDueSchemaVersion,
        propertyId,
        JsonSerializer.Serialize(new Dictionary<string, string> { ["reservationId"] = reservationId.ToString("D"), ["deadlineUtc"] = DeadlineText(deadlineUtc) }));

    /// <summary>
    /// BHA-CHECKOUT-001-PR11F: <b>ReservationNoShowReviewDigest</b>, schema version 1: ONE e-mail event per Property per 5-minute UTC slot that gathers the due <see cref="ReservationNoShowReviewDue"/> events of that slot. The envelope
    /// carries the PropertyId; the payload is only <c>{"slotStartUtc":"yyyy-MM-ddTHH:mm:ss.ffffffZ"}</c> (the start of the slot that was closed, on a 5-minute boundary). The EventId is derived from (digest event type, PropertyId,
    /// slotStartUtc as written), so one Property and slot are one primary key: a second collector, a restart or a retry can never make a second digest. The source events keep their own id and payload (PR11D); which of them a digest
    /// gathered is the <c>NoShowReminderDigestMembers</c> table, never the payload.
    /// </summary>
    public const string ReservationNoShowReviewDigest = "ReservationNoShowReviewDigest";
    public const int ReservationNoShowReviewDigestSchemaVersion = 1;

    /// <summary>The length of one digest slot (UTC).</summary>
    public static readonly TimeSpan DigestSlot = TimeSpan.FromMinutes(5);

    /// <summary>The start of the 5-minute UTC slot that contains <paramref name="instantUtc"/>.</summary>
    public static DateTimeOffset SlotStart(DateTimeOffset instantUtc)
    {
        var ticks = instantUtc.UtcTicks;
        return new DateTimeOffset(ticks - ticks % DigestSlot.Ticks, TimeSpan.Zero);
    }

    public static Guid NoShowReviewDigestEventId(Guid propertyId, DateTimeOffset slotStartUtc) =>
        EventId(ReservationNoShowReviewDigest, $"{propertyId:D}:{DeadlineText(slotStartUtc)}");

    public static EmailOutboxEventRequest NoShowReviewDigestEvent(Guid propertyId, DateTimeOffset slotStartUtc) => new(
        NoShowReviewDigestEventId(propertyId, slotStartUtc),
        ReservationNoShowReviewDigest,
        ReservationNoShowReviewDigestSchemaVersion,
        propertyId,
        JsonSerializer.Serialize(new Dictionary<string, string> { ["slotStartUtc"] = DeadlineText(slotStartUtc) }));

    public static Guid EventId(string eventType, Guid reservationId) => EventId(eventType, reservationId.ToString("D"));

    private static Guid EventId(string eventType, string subject)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"thebha:email-outbox:event:v1:{eventType}:{subject}"));
        Span<byte> bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    public static EmailOutboxEventRequest ReservationConfirmedEvent(Guid propertyId, Guid reservationId) => new(
        EventId(ReservationConfirmed, reservationId),
        ReservationConfirmed,
        ReservationConfirmedSchemaVersion,
        propertyId,
        JsonSerializer.Serialize(new Dictionary<string, string> { ["reservationId"] = reservationId.ToString("D") }));
}
