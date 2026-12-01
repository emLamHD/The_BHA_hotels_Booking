using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TheBha.Application.Bookings;
using TheBha.Application.Notifications;
using TheBha.Domain.Bookings;
using TheBha.Domain.Notifications;

namespace TheBha.Infrastructure.Persistence.Notifications;

/// <summary>What <see cref="NoShowReviewRevalidation"/> found. <see cref="StaleCode"/> is null when the event is still current; otherwise a fixed safe word saying why it no longer is.</summary>
internal sealed record NoShowReviewState(string? StaleCode, string PropertyName, string TimeZoneId, string DeadlineText, DateTimeOffset WindowEndUtc)
{
    public static NoShowReviewState Stale(string code) => new(code, string.Empty, string.Empty, string.Empty, default);
}

/// <summary>
/// BHA-CHECKOUT-001-PR11E: the ONE place that decides whether a <c>ReservationNoShowReviewDue</c> event is still true. The fan-out handler and the pre-send guard both call it, so they cannot disagree. It only reads (nothing is
/// tracked, no transaction is opened here) and everything is scoped by Property AND reservation. The event is current only if: the Property is active and listed in the reminder, Arrivals and no-show lists; the reservation is
/// Confirmed, not checked in and not ended; its check-in is the Property-local date of <paramref name="nowUtc"/> or the day before; and its CURRENT deadline (<see cref="ReservationNoShowRules.DeadlineUtc"/>, from the check-in
/// date, the Property's zone and the approved extension; never the guest's estimate, never the stored historical deadline) is the deadline the event names and has been reached (<see cref="ReservationNoShowRules.IsDue"/>).
/// The window ends at the start of the Property-local day after check-in + 1, i.e. check-in + 2 days. A zone that cannot be established closes the check with <c>time-zone-unavailable</c>: no zone is guessed.
/// </summary>
internal static class NoShowReviewRevalidation
{
    public static async Task<NoShowReviewState> CheckAsync(
        TheBhaDbContext db, NoShowReminderSettings settings, ArrivalsPilot arrivals, NoShowPilot noShow,
        Guid propertyId, Guid reservationId, DateTimeOffset eventDeadlineUtc, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (!settings.Lists(propertyId) || !arrivals.Allows(propertyId) || !noShow.Allows(propertyId)) return NoShowReviewState.Stale("property-not-enabled");

        var property = await db.Properties.AsNoTracking()
            .Where(item => item.Id == propertyId && item.IsActive)
            .Select(item => new { item.Name, item.TimeZone })
            .SingleOrDefaultAsync(cancellationToken);
        if (property is null) return NoShowReviewState.Stale("property-inactive");

        var row = await db.Reservations.AsNoTracking()
            .Where(item => item.Id == reservationId && item.PropertyId == propertyId)
            .Select(item => new { item.Status, item.CheckedInAtUtc, item.NoShowAtUtc, item.CheckIn, item.ArrivalDeadlineExtendedUntilUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null) return NoShowReviewState.Stale("reservation-not-found");
        if (row.NoShowAtUtc is not null) return NoShowReviewState.Stale("reservation-ended");
        if (row.CheckedInAtUtc is not null) return NoShowReviewState.Stale("reservation-checked-in");
        if (row.Status != ReservationStatus.Confirmed) return NoShowReviewState.Stale("reservation-not-confirmed");

        TimeZoneInfo zone;
        DateTimeOffset deadline;
        DateTimeOffset? windowEnd;
        DateOnly today;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(property.TimeZone);
            today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
            deadline = ReservationNoShowRules.DeadlineUtc(row.CheckIn, zone, row.ArrivalDeadlineExtendedUntilUtc);
            windowEnd = FirstInstantOfLocalDate(zone, row.CheckIn.AddDays(2));
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return NoShowReviewState.Stale("time-zone-unavailable");
        }

        if (windowEnd is null) return NoShowReviewState.Stale("time-zone-unavailable"); // no safe end could be established: close, never guess

        if (row.CheckIn != today && row.CheckIn != today.AddDays(-1)) return NoShowReviewState.Stale("window-closed");
        if (nowUtc >= windowEnd.Value) return NoShowReviewState.Stale("window-closed");
        if (BookingEmailEvents.DeadlineText(deadline) != BookingEmailEvents.DeadlineText(eventDeadlineUtc)) return NoShowReviewState.Stale("deadline-changed");
        if (!ReservationNoShowRules.IsDue(nowUtc, deadline)) return NoShowReviewState.Stale("not-due");

        var local = TimeZoneInfo.ConvertTime(deadline, zone);
        var deadlineText = $"{BookingEmailFormat.Time(TimeOnly.FromDateTime(local.DateTime))} {BookingEmailFormat.Date(DateOnly.FromDateTime(local.DateTime))}";
        return new NoShowReviewState(null, property.Name, property.TimeZone, deadlineText, windowEnd.Value);
    }

    /// <summary>
    /// The FIRST UTC instant at which the Property-local date reaches <paramref name="date"/> (the window's end is the start of check-in + 2). An ordinary midnight is that midnight, converted as before. Where the zone does something
    /// at that midnight the first instant is found from the zone's own conversion, never from a gap length or an offset written here: a skipped midnight (a gap) is the first valid instant of that date (the end of the gap); a whole
    /// skipped date is the first instant of the next local day that exists; a repeated midnight is its EARLIER occurrence in UTC, so a window that has closed never opens again. The search walks hourly through the 60 hours around
    /// the date (the local date is below the target at the start and has reached it at the end, whatever the offsets) to the first hour in which it is reached, then halves that hour to the tick. <c>null</c> when it is not reached.
    /// </summary>
    internal static DateTimeOffset? FirstInstantOfLocalDate(TimeZoneInfo zone, DateOnly date)
    {
        var midnight = date.ToDateTime(TimeOnly.MinValue); // Unspecified
        if (!zone.IsInvalidTime(midnight) && !zone.IsAmbiguousTime(midnight))
        {
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(midnight, zone), TimeSpan.Zero);
        }

        bool Reached(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone)) >= date;

        var anchor = DateTime.SpecifyKind(midnight, DateTimeKind.Utc);
        var previous = anchor.AddHours(-30);
        if (Reached(previous)) return null;
        for (var hour = -29; hour <= 30; hour++)
        {
            var current = anchor.AddHours(hour);
            if (Reached(current))
            {
                var (low, high) = (previous.Ticks, current.Ticks); // not reached at low, reached at high, and the date moves only once inside one hour
                while (high - low > 1)
                {
                    var middle = low + ((high - low) / 2);
                    if (Reached(new DateTime(middle, DateTimeKind.Utc))) high = middle; else low = middle;
                }

                return new DateTimeOffset(high, TimeSpan.Zero);
            }

            previous = current;
        }

        return null;
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR11F: fans one <c>ReservationNoShowReviewDigest</c> v1 event out into the digest mails: ONE delivery per current recipient of the Property. It runs inside the dispatcher's fan-out transaction and only
/// READS: it takes no lock (neither a booking transition lock nor an advisory one), so it can never wait on, or be waited on by, the producer or a booking flow. It reads the digest's members (the sources the collector sealed in),
/// re-checks each with <see cref="NoShowReviewRevalidation"/> (the PR11E/C1 rules, on the clock read now) and counts the DISTINCT reservations that are still due. A member that is stale or whose booking is gone is simply left out of
/// the count; only a defect of the digest itself (payload, event id, no members at all) is refused with a safe code. Nothing still due, or nobody to tell (no recipient and no fallback), completes with no delivery; the reason is
/// logged as a fixed code with the event id. The count in the mail is this snapshot: nothing re-renders it later.
/// Registered only when <c>Booking:NoShowReminders:DeliveryEnabled</c> is true and the outbox provider is configured.
/// </summary>
internal sealed class NoShowReviewDigestHandler(
    TheBhaDbContext db,
    IBookingNotificationRecipients recipients,
    NoShowReminderSettings settings,
    ArrivalsPilot arrivals,
    NoShowPilot noShow,
    TimeProvider timeProvider,
    ILogger<NoShowReviewDigestHandler> logger) : IEmailOutboxEventHandler
{
    public string EventType => BookingEmailEvents.ReservationNoShowReviewDigest;

    public int SchemaVersion => BookingEmailEvents.ReservationNoShowReviewDigestSchemaVersion;

    public async Task<IReadOnlyList<EmailDeliveryDraft>> HandleAsync(EmailOutboxEventContext context, CancellationToken cancellationToken)
    {
        NoShowReviewEmail.ReadDigestPayload(context.Payload, context.EventId, context.PropertyId);
        var members = await NoShowReviewDigestMembers.ReadAsync(db, context.EventId, context.PropertyId, cancellationToken);
        if (members.Count == 0) throw new EmailOutboxEventRejectedException("digest-empty");

        var nowUtc = timeProvider.GetUtcNow();
        var due = await NoShowReviewDigestMembers.StillDueAsync(db, settings, arrivals, noShow, context.PropertyId, members, nowUtc, cancellationToken);
        if (due.Reservations.Count == 0)
        {
            logger.LogInformation("No-show review digest {EventId} queued no mail ({Reason}).", context.EventId, due.StaleSummary);
            return [];
        }

        var current = (await recipients.ResolveAsync(context.PropertyId, cancellationToken)).Recipients;
        // Every recipient gets a delivery; if they cannot all fit in one fan-out the event is refused (counted, then Failed, visible by Property), never silently trimmed.
        if (current.Count > EmailOutboxLimits.DeliveriesPerEvent) throw new EmailOutboxEventRejectedException("recipients-exceed-limit");
        if (current.Count == 0)
        {
            logger.LogInformation("No-show review digest {EventId} queued no mail (no-recipients).", context.EventId);
            return [];
        }

        var model = new Dictionary<string, string>
        {
            ["propertyName"] = due.PropertyName,
            ["count"] = due.Reservations.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["arrivalsUrl"] = NoShowReviewEmail.ArrivalsUrl(settings.AdminWebOrigin ?? throw new InvalidOperationException("The reminder e-mail needs its Admin_Web origin."))
        };
        return [.. current.Select(recipient => new EmailDeliveryDraft(NoShowReviewEmail.DigestStaffPurpose, recipient.Key, recipient.Email, NoShowReviewEmail.Locale, NoShowReviewEmail.DigestStaffTemplate, model))];
    }
}

/// <summary>What a digest's members look like now: the distinct reservations still due, the latest end of their windows, and why the others are not (fixed codes).</summary>
internal sealed record NoShowReviewDigestDue(IReadOnlySet<Guid> Reservations, DateTimeOffset LatestWindowEndUtc, string PropertyName, string StaleSummary);

/// <summary>Reads a digest's members and re-checks each of them; shared by the handler and the guard so they cannot disagree. Read only, no lock.</summary>
internal static class NoShowReviewDigestMembers
{
    public static async Task<List<NoShowReminderDigestMember>> ReadAsync(TheBhaDbContext db, Guid digestEventId, Guid propertyId, CancellationToken cancellationToken) =>
        await db.NoShowReminderDigestMembers.AsNoTracking()
            .Where(member => member.DigestEventId == digestEventId && member.PropertyId == propertyId)
            .OrderBy(member => member.SourceEventId)
            .ToListAsync(cancellationToken);

    public static async Task<NoShowReviewDigestDue> StillDueAsync(
        TheBhaDbContext db, NoShowReminderSettings settings, ArrivalsPilot arrivals, NoShowPilot noShow,
        Guid propertyId, IReadOnlyList<NoShowReminderDigestMember> members, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var due = new HashSet<Guid>();
        var staleCodes = new SortedSet<string>(StringComparer.Ordinal);
        var latestEnd = DateTimeOffset.MinValue;
        var propertyName = string.Empty;
        foreach (var member in members)
        {
            var state = await NoShowReviewRevalidation.CheckAsync(db, settings, arrivals, noShow, propertyId, member.ReservationId, member.DeadlineUtc, nowUtc, cancellationToken);
            if (state.StaleCode is not null)
            {
                staleCodes.Add(state.StaleCode);
                continue;
            }

            due.Add(member.ReservationId);
            propertyName = state.PropertyName;
            if (state.WindowEndUtc > latestEnd) latestEnd = state.WindowEndUtc;
        }

        return new NoShowReviewDigestDue(due, latestEnd, propertyName, staleCodes.Count == 0 ? "none-stale" : staleCodes.Count == 1 ? staleCodes.Single() : "sources-stale");
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR11F: the last check before the provider is called, on EVERY attempt (a retry included), for the purpose <c>no-show-reminder.digest.staff</c>. Registered whether or not the handler is, so a digest delivery
/// fanned out earlier is still judged after the feature is switched off (it stops it: <c>delivery-disabled</c>). Otherwise it re-reads the digest event (same id, Property, type, version and payload), re-reads its members, re-checks
/// each with <see cref="NoShowReviewRevalidation"/> on the dispatcher's clock, and lets the delivery go only if AT LEAST ONE source is still due AND the Property's roster now holds the SAME recipient key with the frozen address.
/// It returns <c>SendUntil(the latest window end among the sources still due)</c>, so the dispatcher re-checks that on a fresh clock right before the call, and it refuses outright when even the latest window would end before
/// the call can finish. The mail already rendered (its count is the fan-out snapshot) is never rebuilt: when only some sources went stale the same message is sent or the delivery is stopped; a retry keeps the delivery id,
/// idempotency key and message. A stop is final. It only reads: no transaction or lock is held across the provider call, so it narrows the race with booking changes but cannot close it.
/// </summary>
internal sealed class NoShowReviewDigestStillDueGuard(
    TheBhaDbContext db,
    IBookingNotificationRecipients recipients,
    NoShowReminderSettings settings,
    ArrivalsPilot arrivals,
    NoShowPilot noShow) : IEmailDeliveryPreSendGuard
{
    public string Purpose => NoShowReviewEmail.DigestStaffPurpose;

    public async Task<EmailPreSendVerdict> CheckAsync(EmailPreSendContext context, CancellationToken cancellationToken)
    {
        if (!settings.DeliveryEnabled) return EmailPreSendVerdict.Stop("delivery-disabled");

        var stored = await db.EmailOutboxEvents.AsNoTracking()
            .Where(item => item.Id == context.EventId && item.PropertyId == context.PropertyId && item.EventType == BookingEmailEvents.ReservationNoShowReviewDigest
                           && item.SchemaVersion == BookingEmailEvents.ReservationNoShowReviewDigestSchemaVersion)
            .Select(item => item.PayloadJson)
            .SingleOrDefaultAsync(cancellationToken);
        if (stored is null) return EmailPreSendVerdict.Stop("event-not-found");
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(stored);
            NoShowReviewEmail.ReadDigestPayload(document.RootElement, context.EventId, context.PropertyId);
        }
        catch (Exception exception) when (exception is EmailOutboxEventRejectedException or System.Text.Json.JsonException)
        {
            return EmailPreSendVerdict.Stop("event-invalid");
        }

        var members = await NoShowReviewDigestMembers.ReadAsync(db, context.EventId, context.PropertyId, cancellationToken);
        if (members.Count == 0) return EmailPreSendVerdict.Stop("digest-empty");
        var due = await NoShowReviewDigestMembers.StillDueAsync(db, settings, arrivals, noShow, context.PropertyId, members, context.NowUtc, cancellationToken);
        if (due.Reservations.Count == 0) return EmailPreSendVerdict.Stop(due.StaleSummary);

        // Same key AND same frozen address: the key names who, the address which of their addresses; neither alone is enough.
        var roster = (await recipients.ResolveAsync(context.PropertyId, cancellationToken)).Recipients;
        if (!roster.Any(recipient => recipient.Key == context.RecipientKey && BookingRecipientPolicy.SameAddress(recipient.Email, context.Recipient))) return EmailPreSendVerdict.Stop("recipient-revoked");

        if (context.NowUtc + context.CallTimeout >= due.LatestWindowEndUtc) return EmailPreSendVerdict.Stop("window-closed"); // not enough time left, even for the latest window
        return EmailPreSendVerdict.SendUntil(due.LatestWindowEndUtc, "window-closed"); // enforced by the dispatcher on a fresh clock right before the call
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR11F: PR11E's per-booking mail (<c>no-show-reminder.staff</c>) is retired: no handler creates it any more. This guard is registered ALWAYS and stops, unconditionally, any delivery of that purpose that was
/// already queued (<c>legacy-retired</c>: <c>Failed</c> when no attempt can have reached the provider, <c>NeedsReconciliation</c> when one may have). History and payloads are kept; nothing is deleted or re-sent as a digest.
/// </summary>
internal sealed class NoShowReviewLegacyRetiredGuard : IEmailDeliveryPreSendGuard
{
    public string Purpose => NoShowReviewEmail.StaffPurpose;

    public Task<EmailPreSendVerdict> CheckAsync(EmailPreSendContext context, CancellationToken cancellationToken) => Task.FromResult(EmailPreSendVerdict.Stop("legacy-retired"));
}
