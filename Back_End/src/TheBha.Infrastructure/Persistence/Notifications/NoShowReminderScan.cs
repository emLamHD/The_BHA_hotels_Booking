using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TheBha.Application.Bookings;
using TheBha.Application.Notifications;
using TheBha.Domain.Bookings;

namespace TheBha.Infrastructure.Persistence.Notifications;

/// <summary>
/// BHA-CHECKOUT-001-PR11D: the producer of <c>ReservationNoShowReviewDue</c> outbox events (<see cref="BookingEmailEvents.NoShowReviewDueEvent"/>). One scan = one server instant; for each Property that is active, listed in
/// <c>Booking:NoShowReminders:PropertyIds</c> AND in both the Arrivals and the no-show pilot, it finds the Confirmed, not-checked-in, not-ended reservations whose check-in is the Property-local date or the day before and whose
/// deadline (<see cref="ReservationNoShowRules.DeadlineUtc"/> from the check-in date and the approved extension, never the stored historical one) has been reached (<see cref="ReservationNoShowRules.IsDue"/>), and queues one
/// event each. Candidates are read by Property and date in the database, as a minimal projection, in keyset pages (ordered by check-in, then id) until the window is exhausted: an event that already exists is a no-op and the scan goes
/// on past it, so it can never starve a later booking.
/// <para>
/// Each event is queued in its own short transaction: (1) the booking's transition lock, the one every cancel, check-in and no-show takes first (<c>ForHoldTransition</c> for a Hold-sourced booking, <c>ForReservationTransition</c> for
/// a Direct one; <c>pg_advisory_xact_lock</c>, released at commit or rollback); (2) under it, the booking and the Property are read again and the window and the deadline are re-decided with a clock read after the lock; (3) the outbox
/// insert on the same transaction; (4) commit. It takes no other lock (no unit, inventory or folio lock), so it cannot take part in a lock cycle with the booking flows, and it changes no reservation, inventory, assignment,
/// folio or Calendar row and publishes no hint. A concurrent producer, or a transition that commits first, is therefore serialized: the second finds the event already there (Duplicate) or a booking that is no longer eligible (skipped).
/// </para>
/// </summary>
internal sealed class NoShowReminderScan(
    TheBhaDbContext dbContext,
    TimeProvider timeProvider,
    IEmailOutbox outbox,
    NoShowReminderSettings settings,
    ArrivalsPilot arrivals,
    NoShowPilot noShow,
    ILogger<NoShowReminderScan> logger) : INoShowReminderScan
{
    /// <summary>Candidates read per page (an internal constant, not a setting). The scan pages until the window is exhausted and moves its cursor past every candidate it read, whatever became of it, so this only bounds memory.</summary>
    private const int PageSize = 100;

    private sealed record Candidate(Guid Id, DateOnly CheckIn, DateTimeOffset? Extension);

    public async Task<NoShowReminderScanResult> ScanAsync(CancellationToken cancellationToken)
    {
        var listed = settings.PropertyIds.Where(id => arrivals.Allows(id) && noShow.Allows(id)).ToArray();
        if (listed.Length == 0)
        {
            return NoShowReminderScanResult.None;
        }

        var properties = await dbContext.Properties.AsNoTracking()
            .Where(property => listed.Contains(property.Id) && property.IsActive)
            .OrderBy(property => property.Id)
            .Select(property => new { property.Id, property.TimeZone })
            .ToListAsync(cancellationToken);
        var nowUtc = timeProvider.GetUtcNow();
        int candidates = 0, due = 0, enqueued = 0, duplicates = 0, conflicts = 0, skipped = 0;
        foreach (var property in properties)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(property.TimeZone);
            var (earliest, latest) = Window(nowUtc, zone);
            Candidate? after = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var query = dbContext.Reservations.AsNoTracking()
                    .Where(reservation => reservation.PropertyId == property.Id
                        && reservation.Status == ReservationStatus.Confirmed
                        && reservation.CheckedInAtUtc == null
                        && reservation.NoShowAtUtc == null
                        && reservation.CheckIn >= earliest && reservation.CheckIn <= latest);
                if (after is not null)
                {
                    var (day, id) = (after.CheckIn, after.Id);
                    query = query.Where(reservation => reservation.CheckIn > day || (reservation.CheckIn == day && reservation.Id.CompareTo(id) > 0));
                }

                var page = await query
                    .OrderBy(reservation => reservation.CheckIn).ThenBy(reservation => reservation.Id)
                    .Take(PageSize)
                    .Select(reservation => new Candidate(reservation.Id, reservation.CheckIn, reservation.ArrivalDeadlineExtendedUntilUtc))
                    .ToListAsync(cancellationToken);
                foreach (var candidate in page)
                {
                    candidates++;
                    if (!ReservationNoShowRules.IsDue(nowUtc, ReservationNoShowRules.DeadlineUtc(candidate.CheckIn, zone, candidate.Extension)))
                    {
                        skipped++;
                        continue;
                    }

                    due++;
                    switch (await EnqueueAsync(property.Id, zone, candidate.Id, cancellationToken))
                    {
                        case EmailOutboxEnqueueStatus.Enqueued: enqueued++; break;
                        case EmailOutboxEnqueueStatus.Duplicate: duplicates++; break;
                        case EmailOutboxEnqueueStatus.Conflict: conflicts++; break;
                        case null: skipped++; break;
                    }
                }

                if (page.Count < PageSize)
                {
                    break;
                }

                after = page[^1];
            }
        }

        return new NoShowReminderScanResult(properties.Count, candidates, due, enqueued, duplicates, conflicts, skipped);
    }

    /// <summary>The check-in dates worth reading: yesterday, and today only once today's standard deadline (the earliest any deadline can be) has been reached.</summary>
    private static (DateOnly Earliest, DateOnly Latest) Window(DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
        return (today.AddDays(-1), ReservationNoShowRules.IsDue(nowUtc, ReservationNoShowRules.DeadlineUtc(today, zone, null)) ? today : today.AddDays(-1));
    }

    /// <summary>Queues the event for one booking if, under its transition lock, it is still eligible. <c>null</c>: it no longer is.</summary>
    private async Task<EmailOutboxEnqueueStatus?> EnqueueAsync(Guid propertyId, TimeZoneInfo zone, Guid reservationId, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Only to choose the lock; every decision is re-made under it. Scoped by Property, so another Property's booking is never found.
        var origin = await dbContext.Reservations.AsNoTracking()
            .Where(reservation => reservation.Id == reservationId && reservation.PropertyId == propertyId)
            .Select(reservation => new { reservation.Source, reservation.SourceHoldId })
            .SingleOrDefaultAsync(cancellationToken);
        if (origin is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await AdvisoryLockCoordinator.AcquireKeyAsync(
            dbContext,
            origin switch
            {
                { Source: ReservationSource.Hold, SourceHoldId: { } holdId } => BookingAdvisoryLockKeys.ForHoldTransition(holdId),
                { Source: ReservationSource.Direct, SourceHoldId: null } => BookingAdvisoryLockKeys.ForReservationTransition(reservationId),
                _ => throw new InvalidOperationException("The Reservation source and its hold id disagree.")
            },
            cancellationToken);

        var row = await dbContext.Reservations.AsNoTracking()
            .Where(reservation => reservation.Id == reservationId && reservation.PropertyId == propertyId)
            .Select(reservation => new { reservation.Status, reservation.CheckedInAtUtc, reservation.NoShowAtUtc, reservation.CheckIn, reservation.ArrivalDeadlineExtendedUntilUtc })
            .SingleOrDefaultAsync(cancellationToken);
        var active = await dbContext.Properties.AsNoTracking().AnyAsync(property => property.Id == propertyId && property.IsActive, cancellationToken);
        var nowUtc = timeProvider.GetUtcNow(); // read after the lock, like the no-show command
        if (row is null || !active || row.Status != ReservationStatus.Confirmed || row.CheckedInAtUtc is not null || row.NoShowAtUtc is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var (earliest, latest) = Window(nowUtc, zone);
        var deadline = ReservationNoShowRules.DeadlineUtc(row.CheckIn, zone, row.ArrivalDeadlineExtendedUntilUtc);
        if (row.CheckIn < earliest || row.CheckIn > latest || !ReservationNoShowRules.IsDue(nowUtc, deadline))
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var status = await outbox.EnqueueAsync(BookingEmailEvents.NoShowReviewDueEvent(propertyId, reservationId, deadline), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (status == EmailOutboxEnqueueStatus.Conflict)
        {
            // The stored event with this id has other content; it is left as it is and no other id is tried. Internal ids and a code only.
            logger.LogWarning("no-show-reminder-event-conflict for reservation {ReservationId}.", reservationId);
        }

        return status;
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR11D: the host's timer for <see cref="INoShowReminderScan"/>. Off unless <c>Booking:NoShowReminders:WorkerEnabled</c> is true. When on: one scan at start-up, then one every
/// <see cref="NoShowReminderSettings.ScanInterval"/>, never two at once in this process (the next wait starts after a scan ends). Every other process, instance or restart may scan too: the event id is derived from the
/// business fact, so the outcome is the same. A failed scan is only logged by type; the next one tries again.
/// </summary>
internal sealed class NoShowReminderWorker(IServiceScopeFactory scopes, NoShowReminderSettings settings, TimeProvider timeProvider, ILogger<NoShowReminderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.WorkerEnabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<INoShowReminderScan>().ScanAsync(stoppingToken);
                if (result.Enqueued > 0 || result.Conflicts > 0)
                {
                    logger.LogInformation(
                        "No-show reminder scan: {Properties} properties, {Candidates} candidates, {Due} due, {Enqueued} queued, {Duplicates} already queued, {Conflicts} conflicts, {Skipped} skipped.",
                        result.Properties, result.Candidates, result.Due, result.Enqueued, result.Duplicates, result.Conflicts, result.Skipped);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("{Reason} in the no-show reminder worker.", exception.GetType().Name);
            }

            try { await Task.Delay(NoShowReminderSettings.ScanInterval, timeProvider, stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }
}
