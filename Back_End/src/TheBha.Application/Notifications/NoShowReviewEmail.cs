using System.Globalization;
using System.Text.Json;

namespace TheBha.Application.Notifications;

/// <summary>
/// BHA-CHECKOUT-001-PR11E: the identity and the text of the no-show REVIEW reminder mail. The mail only asks Staff to look at the Arrivals list: it never says a no-show was confirmed (that stays the Manager's command, PR10B),
/// never carries a guest name, contact, booking id, confirmation number, payment fact or token, and its one link is <c>{Admin_Web origin}/arrivals</c> with no query or fragment.
/// </summary>
public static class NoShowReviewEmail
{
    /// <summary>
    /// PR11E's per-booking mail, RETIRED by PR11F (no handler is registered for it any more). The purpose stays only so its pre-send guard can stop a delivery of it that was already queued: it is never sent.
    /// </summary>
    public const string StaffPurpose = "no-show-reminder.staff";

    /// <summary>PR11F: one digest delivery per recipient of the Property (the booking-notification recipients). Its own purpose, so its pre-send guard is its own.</summary>
    public const string DigestStaffPurpose = "no-show-reminder.digest.staff";

    public const string DigestStaffTemplate = "no-show-reminder-digest-staff";

    /// <summary>Only Vietnamese exists: the mail is internal and a Staff member has no stored locale.</summary>
    public const string Locale = "vi";

    private const string DeadlineFormat = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'";

    public static string ArrivalsUrl(string adminWebOrigin) => $"{adminWebOrigin}/arrivals";

    /// <summary>
    /// Reads exactly the payload PR11D wrote: an object with ONLY <c>reservationId</c> (a non-empty GUID in the "D" form) and <c>deadlineUtc</c> (the canonical UTC, whole-microsecond text, which must read back to itself). A repeated
    /// key, a third key, another JSON type, an empty GUID or a deadline that is not in that one form is <c>payload-invalid</c>; an event id that is not the one derived from (Property, reservation, deadline) is <c>event-id-mismatch</c>.
    /// Both are fixed safe words: nothing of the payload is ever echoed.
    /// </summary>
    public static (Guid ReservationId, DateTimeOffset DeadlineUtc) ReadPayload(JsonElement payload, Guid eventId, Guid propertyId)
    {
        if (payload.ValueKind != JsonValueKind.Object) throw new EmailOutboxEventRejectedException("payload-invalid");
        var fields = payload.EnumerateObject().ToList();
        if (fields.Count != 2 || fields.Select(field => field.Name).Order(StringComparer.Ordinal).SequenceEqual(["deadlineUtc", "reservationId"]) is false
            || fields.Any(field => field.Value.ValueKind != JsonValueKind.String))
        {
            throw new EmailOutboxEventRejectedException("payload-invalid");
        }

        var reservationText = fields.Single(field => field.Name == "reservationId").Value.GetString();
        var deadlineText = fields.Single(field => field.Name == "deadlineUtc").Value.GetString();
        if (!Guid.TryParseExact(reservationText, "D", out var reservationId) || reservationId == Guid.Empty || reservationId.ToString("D") != reservationText
            || !DateTimeOffset.TryParseExact(deadlineText, DeadlineFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var deadline)
            || BookingEmailEvents.DeadlineText(deadline) != deadlineText)
        {
            throw new EmailOutboxEventRejectedException("payload-invalid");
        }

        if (propertyId == Guid.Empty || BookingEmailEvents.NoShowReviewDueEventId(propertyId, reservationId, deadline) != eventId)
        {
            throw new EmailOutboxEventRejectedException("event-id-mismatch");
        }

        return (reservationId, deadline);
    }

    /// <summary>
    /// Reads exactly the PR11F digest payload: an object with ONLY <c>slotStartUtc</c> (the canonical UTC text, on a 5-minute boundary) whose event id is the one derived from (Property, slot). A repeated key, another field or
    /// type, or a slot that is not in that one form is <c>payload-invalid</c>; an id that is not the derived one is <c>event-id-mismatch</c>.
    /// </summary>
    public static DateTimeOffset ReadDigestPayload(JsonElement payload, Guid eventId, Guid propertyId)
    {
        if (payload.ValueKind != JsonValueKind.Object) throw new EmailOutboxEventRejectedException("payload-invalid");
        var fields = payload.EnumerateObject().ToList();
        if (fields.Count != 1 || fields[0].Name != "slotStartUtc" || fields[0].Value.ValueKind != JsonValueKind.String) throw new EmailOutboxEventRejectedException("payload-invalid");
        var text = fields[0].Value.GetString();
        if (!DateTimeOffset.TryParseExact(text, DeadlineFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var slot)
            || BookingEmailEvents.DeadlineText(slot) != text || BookingEmailEvents.SlotStart(slot) != slot)
        {
            throw new EmailOutboxEventRejectedException("payload-invalid");
        }

        if (propertyId == Guid.Empty || BookingEmailEvents.NoShowReviewDigestEventId(propertyId, slot) != eventId) throw new EmailOutboxEventRejectedException("event-id-mismatch");
        return slot;
    }
}

/// <summary>
/// The digest text (Vietnamese only). Placeholders: the Property's name, how many bookings were due when the digest was made (a snapshot at fan-out, never re-rendered by a retry) and the Arrivals link. Nothing else is
/// available to it: no booking, guest, contact or payment data.
/// </summary>
public sealed class NoShowReviewDigestEmailTemplate : IEmailTemplate
{
    public string Key => NoShowReviewEmail.DigestStaffTemplate;

    public string DefaultLocale => NoShowReviewEmail.Locale;

    public IReadOnlyDictionary<string, EmailTemplateText> Locales { get; } = new Dictionary<string, EmailTemplateText>
    {
        [NoShowReviewEmail.Locale] = Make(
            "Cần kiểm tra khách chưa đến - {{propertyName}}",
            [
                "Có {{count}} đơn đặt phòng đã đến hạn kiểm tra khách chưa đến tại {{propertyName}} (số đơn tại thời điểm tổng hợp).", "",
                "Mở danh sách Khách đến để xem các đơn này: {{arrivalsUrl}}", "",
                "Đây chỉ là nhắc kiểm tra. Chưa có no-show nào được xác nhận; việc xác nhận do Quản lý của cơ sở thực hiện sau khi kiểm tra."
            ])
    };

    private static EmailTemplateText Make(string subject, string[] lines)
    {
        var text = string.Join("\n", lines);
        var html = "<div style=\"font-family:Arial,Helvetica,sans-serif;font-size:15px;line-height:1.5;color:#222\">"
                   + string.Concat(lines.Select(line => line.Length == 0 ? string.Empty : $"<p style=\"margin:0 0 8px\">{line}</p>"))
                   + "</div>";
        return new EmailTemplateText(subject, text, html);
    }
}
