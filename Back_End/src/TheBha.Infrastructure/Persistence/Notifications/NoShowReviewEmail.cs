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
/// BHA-CHECKOUT-001-PR11E: fans one <c>ReservationNoShowReviewDue</c> v1 event out into the reminder mails. It runs INSIDE the dispatcher's fan-out transaction on that scope's own <c>TheBhaDbContext</c>; it takes the booking's
/// transition lock (the Hold's for a Hold-sourced booking, the Reservation's for a Direct one: the lock every cancel, check-in and no-show takes first), re-checks the event through <see cref="NoShowReviewRevalidation"/> and returns drafts.
/// <list type="bullet">
/// <item>An event that is not the PR11D contract (payload, event id, or a reservation that does not exist in its Property) is REJECTED with a safe code; a valid event that is simply no longer true (handled, changed, not due, window over,
/// Property no longer listed or inactive) completes with no delivery.</item>
/// <item>One draft per CURRENT recipient of the Property (<see cref="IBookingNotificationRecipients"/>: opt-outs, address de-duplication and the Property's own fallback only when nobody else remains). Nobody, and no fallback, completes
/// with no delivery; a recipient added later never reopens a completed event. No Staff login address, guest address or other Property's address is ever used.</item>
/// </list>
/// Registered only when <c>Booking:NoShowReminders:DeliveryEnabled</c> is true and the outbox provider is configured; otherwise the event has no handler, stays Pending and costs nothing.
/// </summary>
internal sealed class NoShowReviewEmailHandler(
    TheBhaDbContext db,
    IBookingNotificationRecipients recipients,
    NoShowReminderSettings settings,
    ArrivalsPilot arrivals,
    NoShowPilot noShow,
    TimeProvider timeProvider,
    ILogger<NoShowReviewEmailHandler> logger) : IEmailOutboxEventHandler
{
    public string EventType => BookingEmailEvents.ReservationNoShowReviewDue;

    public int SchemaVersion => BookingEmailEvents.ReservationNoShowReviewDueSchemaVersion;

    public async Task<IReadOnlyList<EmailDeliveryDraft>> HandleAsync(EmailOutboxEventContext context, CancellationToken cancellationToken)
    {
        var (reservationId, deadline) = NoShowReviewEmail.ReadPayload(context.Payload, context.EventId, context.PropertyId);

        var origin = await db.Reservations.AsNoTracking()
            .Where(item => item.Id == reservationId && item.PropertyId == context.PropertyId)
            .Select(item => new { item.Source, item.SourceHoldId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new EmailOutboxEventRejectedException("reservation-not-found");
        await AdvisoryLockCoordinator.AcquireKeyAsync(
            db,
            origin switch
            {
                { Source: ReservationSource.Hold, SourceHoldId: { } holdId } => BookingAdvisoryLockKeys.ForHoldTransition(holdId),
                { Source: ReservationSource.Direct, SourceHoldId: null } => BookingAdvisoryLockKeys.ForReservationTransition(reservationId),
                _ => throw new EmailOutboxEventRejectedException("reservation-source-invalid")
            },
            cancellationToken);

        var state = await NoShowReviewRevalidation.CheckAsync(db, settings, arrivals, noShow, context.PropertyId, reservationId, deadline, timeProvider.GetUtcNow(), cancellationToken); // the clock is read after the lock
        if (state.StaleCode == "reservation-not-found") throw new EmailOutboxEventRejectedException("reservation-not-found");
        if (state.StaleCode is not null)
        {
            // The dispatcher only records "fanned-out": the reason a valid event sent nothing is logged here, as a fixed code with the event id (no name, address or booking data).
            logger.LogInformation("No-show review event {EventId} queued no mail ({Reason}).", context.EventId, state.StaleCode);
            return [];
        }

        var current = (await recipients.ResolveAsync(context.PropertyId, cancellationToken)).Recipients;
        // Every recipient gets a delivery; if they cannot all fit in one fan-out the event is refused (counted, then Failed, visible by Property), never silently trimmed.
        if (current.Count > EmailOutboxLimits.DeliveriesPerEvent) throw new EmailOutboxEventRejectedException("recipients-exceed-limit");
        if (current.Count == 0)
        {
            logger.LogInformation("No-show review event {EventId} queued no mail (no-recipients).", context.EventId);
            return [];
        }

        var model = new Dictionary<string, string>
        {
            ["propertyName"] = state.PropertyName,
            ["deadline"] = state.DeadlineText,
            ["timeZone"] = state.TimeZoneId,
            ["arrivalsUrl"] = NoShowReviewEmail.ArrivalsUrl(settings.AdminWebOrigin ?? throw new InvalidOperationException("The reminder e-mail needs its Admin_Web origin."))
        };
        return [.. current.Select(recipient => new EmailDeliveryDraft(NoShowReviewEmail.StaffPurpose, recipient.Key, recipient.Email, NoShowReviewEmail.Locale, NoShowReviewEmail.StaffTemplate, model))];
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR11E: the last check before the provider is called, on EVERY attempt (a retry included), for the purpose <c>no-show-reminder.staff</c>. It is registered whether or not the handler is (a delivery queued earlier is
/// still judged after the feature is switched off): with <c>DeliveryEnabled</c> off it stops the delivery. Otherwise it reads the event again (same id, Property, type and version, and the PR11D payload), revalidates the booking, the
/// deadline and the window with <see cref="NoShowReviewRevalidation"/>, resolves the Property's roster NOW and lets the delivery go only if a current recipient has the SAME recipient key AND the frozen address (compared by the existing
/// rule). A changed address, an opt-out, a disabled Staff member, a lost membership or a fallback that no longer applies stops THIS delivery; it is never moved to anybody else. The verdict carries the window's end so the dispatcher
/// re-checks it on a fresh clock right before the call. A stop is final (Failed when nothing can have reached the provider, NeedsReconciliation otherwise: the dispatcher's rule).
/// <para>It only reads: no transaction and no lock is held across the provider call. The revalidation narrows the race, it cannot close it: a change that commits after this read can still precede the provider's receipt.</para>
/// </summary>
internal sealed class NoShowReviewStillDueGuard(
    TheBhaDbContext db,
    IBookingNotificationRecipients recipients,
    NoShowReminderSettings settings,
    ArrivalsPilot arrivals,
    NoShowPilot noShow) : IEmailDeliveryPreSendGuard
{
    public string Purpose => NoShowReviewEmail.StaffPurpose;

    public async Task<EmailPreSendVerdict> CheckAsync(EmailPreSendContext context, CancellationToken cancellationToken)
    {
        if (!settings.DeliveryEnabled) return EmailPreSendVerdict.Stop("delivery-disabled");

        var stored = await db.EmailOutboxEvents.AsNoTracking()
            .Where(item => item.Id == context.EventId && item.PropertyId == context.PropertyId && item.EventType == BookingEmailEvents.ReservationNoShowReviewDue
                           && item.SchemaVersion == BookingEmailEvents.ReservationNoShowReviewDueSchemaVersion)
            .Select(item => item.PayloadJson)
            .SingleOrDefaultAsync(cancellationToken);
        if (stored is null) return EmailPreSendVerdict.Stop("event-not-found");
        Guid reservationId;
        DateTimeOffset deadline;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(stored);
            (reservationId, deadline) = NoShowReviewEmail.ReadPayload(document.RootElement, context.EventId, context.PropertyId);
        }
        catch (Exception exception) when (exception is EmailOutboxEventRejectedException or System.Text.Json.JsonException)
        {
            return EmailPreSendVerdict.Stop("event-invalid");
        }

        var state = await NoShowReviewRevalidation.CheckAsync(db, settings, arrivals, noShow, context.PropertyId, reservationId, deadline, context.NowUtc, cancellationToken);
        if (state.StaleCode is not null) return EmailPreSendVerdict.Stop(state.StaleCode);

        // Same key AND same frozen address: the key names who, the address which of their addresses; neither alone is enough.
        var roster = (await recipients.ResolveAsync(context.PropertyId, cancellationToken)).Recipients;
        if (!roster.Any(recipient => recipient.Key == context.RecipientKey && BookingRecipientPolicy.SameAddress(recipient.Email, context.Recipient))) return EmailPreSendVerdict.Stop("recipient-revoked");

        if (context.NowUtc + context.CallTimeout >= state.WindowEndUtc) return EmailPreSendVerdict.Stop("window-closed"); // not enough time left for the call itself
        return EmailPreSendVerdict.SendUntil(state.WindowEndUtc, "window-closed"); // enforced by the dispatcher on a fresh clock right before the provider call
    }
}
