using System.Globalization;
using System.Text.Json;

namespace TheBha.Application.Notifications;

/// <summary>
/// BHA-CHECKOUT-001-PR11E: the identity and the text of the no-show REVIEW reminder mail. The mail only asks Staff to look at the Arrivals list: it never says a no-show was confirmed (that stays the Manager's command, PR10B),
/// never carries a guest name, contact, booking id, confirmation number, payment fact or token, and its one link is <c>{Admin_Web origin}/arrivals</c> with no query or fragment.
/// </summary>
public static class NoShowReviewEmail
{
    /// <summary>One delivery per recipient of the Property (the booking-notification recipients). Its own purpose, so its pre-send guard is its own.</summary>
    public const string StaffPurpose = "no-show-reminder.staff";

    public const string StaffTemplate = "no-show-reminder-staff";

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
}

/// <summary>The reminder text (Vietnamese only). Placeholders: the Property's name, the deadline on the Property's clock, that clock's name and the Arrivals link. Nothing else is available to it.</summary>
public sealed class NoShowReviewEmailTemplate : IEmailTemplate
{
    public string Key => NoShowReviewEmail.StaffTemplate;

    public string DefaultLocale => NoShowReviewEmail.Locale;

    public IReadOnlyDictionary<string, EmailTemplateText> Locales { get; } = new Dictionary<string, EmailTemplateText>
    {
        [NoShowReviewEmail.Locale] = Make(
            "Cần kiểm tra khách chưa đến - {{propertyName}}",
            [
                "Có đơn đặt phòng đã đến hạn kiểm tra khách chưa đến tại {{propertyName}}.", "",
                "Mốc đến hạn: {{deadline}} (giờ {{timeZone}})", "",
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
