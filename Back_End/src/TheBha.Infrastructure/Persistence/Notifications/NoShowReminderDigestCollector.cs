using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TheBha.Application.Bookings;
using TheBha.Application.Notifications;
using TheBha.Domain.Notifications;

namespace TheBha.Infrastructure.Persistence.Notifications;

/// <summary>
/// BHA-CHECKOUT-001-PR11F: gathers the due no-show review events (PR11D source events) into at most one <c>ReservationNoShowReviewDigest</c> event per Property per 5-minute UTC slot. Runs only while
/// <c>DeliveryEnabled</c>, the outbox dispatch and the provider are on, for Properties that are active and listed in the reminder, Arrivals and no-show pilots. For each such Property, in ONE transaction:
/// <list type="number">
/// <item>the Property's collector lock (<see cref="BookingAdvisoryLockKeys.ForNoShowReminderDigest"/>), the first and only advisory lock taken; the clock is read AFTER it, and <c>T</c> is the start of the current 5-minute UTC
/// slot, so the slot just closed is <c>[T - 5 min, T)</c>;</item>
/// <item>the digest's own id (Property + slot) already exists → the slot is sealed: nothing is added to it, later sources wait for the next slot;</item>
/// <item>the candidates: Pending <c>ReservationNoShowReviewDue</c> v1 events of this Property, <c>CreatedAtUtc &lt; T</c>, in no digest yet, read in keyset pages (CreatedAtUtc, then Id) of 100 until none is left, so a source
/// that is gathered, stale or malformed never hides one behind it. Each is read strictly (<see cref="NoShowReviewEmail.ReadPayload"/>) and re-checked with <see cref="NoShowReviewRevalidation"/>; this takes no booking transition lock,
/// so the collector never holds an event row while waiting on a booking lock;</item>
/// <item>the writes, all counted: the digest event (through <see cref="IEmailOutbox"/>, must be <c>Enqueued</c>), one member row per valid source (the primary key refuses a second digest for a source), and every source marked
/// (<c>Completed</c> / <c>digested</c>; stale: <c>Completed</c> / <c>stale-…</c>; malformed: <c>Failed</c> / a safe code), each update restricted to <c>Pending</c> rows. If any count is not exactly what was expected the whole group
/// rolls back and the next pass tries again.</item>
/// </list>
/// A slot in which nothing is valid creates no digest (no mail); its stale and malformed sources are still closed. No state lives in memory: a restart, a retry or a second worker finds the same facts in the database.
/// Lock order: collector lock → rows of this Property's source events and the new digest rows. The producer (booking transition lock → INSERT … ON CONFLICT), the fan-out handler and the guard (reads only) and the dispatcher
/// (digest event row only) never take the collector lock, and the collector never takes a booking lock, so no cycle can form.
/// </summary>
internal sealed class NoShowReminderDigestCollector(
    TheBhaDbContext db,
    TimeProvider timeProvider,
    IEmailOutbox outbox,
    EmailOutboxOptions outboxOptions,
    NoShowReminderSettings settings,
    ArrivalsPilot arrivals,
    NoShowPilot noShow,
    ILogger<NoShowReminderDigestCollector> logger) : INoShowReminderDigestCollector
{
    private const int PageSize = 100;

    private sealed record Candidate(Guid Id, string PayloadJson, DateTimeOffset CreatedAtUtc);

    private sealed record Closure(Guid Id, string Status, string Outcome);

    public async Task<NoShowReminderDigestResult> CollectAsync(CancellationToken cancellationToken)
    {
        if (!settings.DeliveryEnabled || !outboxOptions.DispatchEnabled || !outboxOptions.Resend.IsConfigured) return NoShowReminderDigestResult.None;
        var listed = settings.PropertyIds.Where(id => arrivals.Allows(id) && noShow.Allows(id)).ToArray();
        if (listed.Length == 0) return NoShowReminderDigestResult.None;

        var properties = await db.Properties.AsNoTracking()
            .Where(property => listed.Contains(property.Id) && property.IsActive)
            .OrderBy(property => property.Id)
            .Select(property => property.Id)
            .ToListAsync(cancellationToken);
        var total = NoShowReminderDigestResult.None;
        foreach (var propertyId in properties)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                total = total.Plus(await CollectPropertyAsync(propertyId, cancellationToken));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The transaction was disposed (rolled back) with the failed group; the next pass tries again. Only the type and the Property id are logged.
                db.ChangeTracker.Clear();
                logger.LogWarning("{Reason} while gathering the no-show review digest of Property {PropertyId}.", exception.GetType().Name, propertyId);
                total = total.Plus(NoShowReminderDigestResult.None with { Properties = 1, Failures = 1 });
            }
        }

        return total;
    }

    private async Task<NoShowReminderDigestResult> CollectPropertyAsync(Guid propertyId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AdvisoryLockCoordinator.AcquireKeyAsync(db, BookingAdvisoryLockKeys.ForNoShowReminderDigest(propertyId), cancellationToken);

        var nowUtc = timeProvider.GetUtcNow(); // after the lock
        var cutoff = BookingEmailEvents.SlotStart(nowUtc);
        var slotStart = cutoff - BookingEmailEvents.DigestSlot;
        var digest = BookingEmailEvents.NoShowReviewDigestEvent(propertyId, slotStart);
        if (await db.EmailOutboxEvents.AsNoTracking().AnyAsync(item => item.Id == digest.EventId, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return NoShowReminderDigestResult.None with { Properties = 1, Sealed = 1 };
        }

        var valid = new List<NoShowReminderDigestMember>();
        var closures = new List<Closure>();
        var read = 0;
        Candidate? after = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var query = db.EmailOutboxEvents.AsNoTracking()
                .Where(item => item.PropertyId == propertyId && item.EventType == BookingEmailEvents.ReservationNoShowReviewDue && item.SchemaVersion == BookingEmailEvents.ReservationNoShowReviewDueSchemaVersion
                               && item.Status == EmailOutboxEvent.StatusPending && item.CreatedAtUtc < cutoff
                               && !db.NoShowReminderDigestMembers.Any(member => member.SourceEventId == item.Id));
            if (after is not null)
            {
                var (createdAt, id) = (after.CreatedAtUtc, after.Id);
                query = query.Where(item => item.CreatedAtUtc > createdAt || (item.CreatedAtUtc == createdAt && item.Id.CompareTo(id) > 0));
            }

            var page = await query
                .OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.Id)
                .Take(PageSize)
                .Select(item => new Candidate(item.Id, item.PayloadJson, item.CreatedAtUtc))
                .ToListAsync(cancellationToken);
            foreach (var candidate in page)
            {
                read++;
                var outcome = await JudgeAsync(propertyId, candidate, nowUtc, cancellationToken);
                if (outcome.Pause)
                {
                    await transaction.RollbackAsync(cancellationToken); // the Property just left a gate: leave every source exactly as it was
                    return NoShowReminderDigestResult.None with { Properties = 1, Sources = read };
                }

                if (outcome.Member is not null) valid.Add(new NoShowReminderDigestMember(candidate.Id, digest.EventId, propertyId, outcome.Member.Value.Reservation, outcome.Member.Value.Deadline, nowUtc));
                else closures.Add(new Closure(candidate.Id, outcome.Status!, outcome.Outcome!));
            }

            if (page.Count < PageSize) break;
            after = page[^1];
        }

        if (valid.Count == 0 && closures.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return NoShowReminderDigestResult.None with { Properties = 1 };
        }

        if (valid.Count > 0)
        {
            var status = await outbox.EnqueueAsync(digest, cancellationToken);
            if (status != EmailOutboxEnqueueStatus.Enqueued) throw new InvalidOperationException("The digest event could not be written as new."); // Duplicate or Conflict: roll the group back
            db.NoShowReminderDigestMembers.AddRange(valid);
            if (await db.SaveChangesAsync(cancellationToken) != valid.Count) throw new InvalidOperationException("Not every digest member was written.");
            var ids = valid.Select(member => member.SourceEventId).ToArray();
            var gathered = await db.EmailOutboxEvents
                .Where(item => ids.Contains(item.Id) && item.PropertyId == propertyId && item.Status == EmailOutboxEvent.StatusPending)
                .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, EmailOutboxEvent.StatusCompleted).SetProperty(item => item.CompletedAtUtc, (DateTimeOffset?)nowUtc).SetProperty(item => item.LastOutcome, "digested"), cancellationToken);
            if (gathered != valid.Count) throw new InvalidOperationException("Not every gathered source could be marked.");
        }

        foreach (var closure in closures)
        {
            var (closedId, closedStatus, closedOutcome) = (closure.Id, closure.Status, closure.Outcome);
            DateTimeOffset? completedAt = closedStatus == EmailOutboxEvent.StatusCompleted ? nowUtc : null; // a Failed source has no completion time (the table's own rule)
            var closed = await db.EmailOutboxEvents
                .Where(item => item.Id == closedId && item.PropertyId == propertyId && item.Status == EmailOutboxEvent.StatusPending)
                .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, closedStatus).SetProperty(item => item.CompletedAtUtc, completedAt).SetProperty(item => item.LastOutcome, closedOutcome), cancellationToken);
            if (closed != 1) throw new InvalidOperationException("A source could not be closed.");
        }

        await transaction.CommitAsync(cancellationToken);
        var malformed = closures.Count(closure => closure.Status == EmailOutboxEvent.StatusFailed);
        return new NoShowReminderDigestResult(1, read, valid.Count > 0 ? 1 : 0, valid.Count, closures.Count - malformed, malformed, 0, 0);
    }

    private readonly record struct Judgement((Guid Reservation, DateTimeOffset Deadline)? Member, string? Status, string? Outcome, bool Pause);

    /// <summary>A valid source becomes a member; a stale one is closed (<c>Completed</c>); a malformed one is a recorded failure (<c>Failed</c>); a Property that is no longer enabled pauses the whole pass.</summary>
    private async Task<Judgement> JudgeAsync(Guid propertyId, Candidate candidate, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        Guid reservationId;
        DateTimeOffset deadline;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(candidate.PayloadJson);
            (reservationId, deadline) = NoShowReviewEmail.ReadPayload(document.RootElement, candidate.Id, propertyId);
        }
        catch (Exception exception) when (exception is EmailOutboxEventRejectedException or System.Text.Json.JsonException)
        {
            var code = exception is EmailOutboxEventRejectedException rejected ? rejected.Code : "payload-invalid";
            logger.LogWarning("No-show review source {EventId} is malformed ({Reason}).", candidate.Id, code);
            return new Judgement(null, EmailOutboxEvent.StatusFailed, code, false);
        }

        var state = await NoShowReviewRevalidation.CheckAsync(db, settings, arrivals, noShow, propertyId, reservationId, deadline, nowUtc, cancellationToken);
        if (state.StaleCode is null) return new Judgement((reservationId, deadline), null, null, false);
        if (state.StaleCode is "property-not-enabled" or "property-inactive") return new Judgement(null, null, null, true);
        if (state.StaleCode == "reservation-not-found")
        {
            logger.LogWarning("No-show review source {EventId} names no booking of this Property (reservation-not-found).", candidate.Id);
            return new Judgement(null, EmailOutboxEvent.StatusFailed, "reservation-not-found", false);
        }

        return new Judgement(null, EmailOutboxEvent.StatusCompleted, $"stale-{state.StaleCode}", false);
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR11F: the host's timer for <see cref="INoShowReminderDigestCollector"/>. It does nothing unless <c>Booking:NoShowReminders:DeliveryEnabled</c> is true, the outbox dispatch is on and the provider is configured
/// (<c>Booking:NoShowReminders:WorkerEnabled</c> still drives only the PR11D producer). When on: one pass at start-up, then one every minute, never two at once in this process. A pass is idempotent (a sealed slot is skipped), so the
/// poll only decides how soon after a slot closes its digest is made. A failed pass is only logged by type; the next one tries again.
/// </summary>
internal sealed class NoShowReminderDigestWorker(
    IServiceScopeFactory scopes, NoShowReminderSettings settings, EmailOutboxOptions outbox, TimeProvider timeProvider, ILogger<NoShowReminderDigestWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.DeliveryEnabled || !outbox.DispatchEnabled || !outbox.Resend.IsConfigured) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<INoShowReminderDigestCollector>().CollectAsync(stoppingToken);
                if (result.Digests > 0 || result.Failures > 0 || result.Malformed > 0)
                {
                    logger.LogInformation(
                        "No-show review digest pass: {Properties} properties, {Sources} sources, {Digests} digests, {Gathered} gathered, {Closed} closed, {Malformed} malformed, {Sealed} sealed, {Failures} failures.",
                        result.Properties, result.Sources, result.Digests, result.Gathered, result.Closed, result.Malformed, result.Sealed, result.Failures);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("{Reason} in the no-show review digest worker.", exception.GetType().Name);
            }

            try { await Task.Delay(PollInterval, timeProvider, stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }
}
