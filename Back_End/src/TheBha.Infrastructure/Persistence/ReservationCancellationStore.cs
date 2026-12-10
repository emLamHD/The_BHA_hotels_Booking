using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;
using TheBha.Domain.Scheduling;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-ADMIN-BADGE-001-PR12 (ADR 0011 §D, decision D1): a real cancellation removes its Committed units from the Calendar board, so it appends ONE <c>calendar</c> event per such unit
/// (<c>Public</c> actor, no Staff id: a guest or customer caused it) as the last statement before COMMIT, and hints only after it. A replay, a refusal and a rollback record nothing.
/// </summary>
internal sealed class ReservationCancellationStore(
    TheBhaDbContext dbContext,
    TimeProvider timeProvider,
    IAdminActivityRecorder recorder,
    IAdminActivityHint hint) : IReservationCancellationStore
{
    public async Task<ReservationCancellationResult> CancelAsync(
        Guid reservationId,
        Guid? customerAccountId,
        string? guestAccessTokenHash,
        string reason,
        CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            cancellationToken);

        // Projecting a row (not a bare nullable id) keeps "no such Reservation for this caller" (null) apart from "a Direct Reservation, which has no Hold" (SourceHoldId null).
        var origin = await dbContext.Reservations
            .AsNoTracking()
            .Where(item => item.Id == reservationId)
            .Where(item =>
                (customerAccountId != null && item.CustomerAccountId == customerAccountId) ||
                (guestAccessTokenHash != null &&
                 item.GuestAccessTokenHash == guestAccessTokenHash))
            .Select(item => new { item.Source, item.SourceHoldId })
            .SingleOrDefaultAsync(cancellationToken);
        if (origin is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCancellationResult.NotFound(
                "The requested Reservation does not exist.");
        }

        // CK_Reservations_Source guarantees the pairing; anything else is corrupt data, never a guess.
        await AcquireLockAsync(
            origin switch
            {
                { Source: ReservationSource.Hold, SourceHoldId: { } holdId } => BookingAdvisoryLockKeys.ForHoldTransition(holdId),
                { Source: ReservationSource.Direct, SourceHoldId: null } => BookingAdvisoryLockKeys.ForReservationTransition(reservationId),
                _ => throw new InvalidOperationException("The Reservation source and its hold id disagree.")
            },
            cancellationToken);

        // Re-run the same bounded ownership+identity predicate under the lock rather
        // than trusting the pre-lock read: this both revalidates ownership and picks
        // up any Status a concurrent transaction committed while this request waited.
        var reservation = await dbContext.Reservations
            .Include(item => item.Units)
            .ThenInclude(unit => unit.Nights)
            .Include(x => x.PromotionApplication)
            .Where(item => item.Id == reservationId)
            .Where(item =>
                (customerAccountId != null && item.CustomerAccountId == customerAccountId) ||
                (guestAccessTokenHash != null &&
                 item.GuestAccessTokenHash == guestAccessTokenHash))
            .SingleOrDefaultAsync(cancellationToken);
        if (reservation is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCancellationResult.NotFound(
                "The requested Reservation does not exist.");
        }

        // D12 (PR16I): owner proven and the transition lock held, before the replay and before any unit, assignment or inventory lock. There is no session here, so nothing to judge before refusing.
        if (await OnlinePaidReservation.IsAsync(dbContext, reservation.PropertyId, reservation.Id, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCancellationResult.OnlineSelfCancelUnavailable();
        }

        if (reservation.Status == ReservationStatus.Cancelled)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCancellationResult.Replayed(
                BookingHoldConfirmationStore.Map(reservation));
        }

        return await CompleteAsync(transaction, reservation, reason, sessionExpiresAtUtc: null, cancellationToken);
    }

    /// <summary>
    /// The part of a cancellation that runs once the caller holds the Reservation's transition lock and has loaded it (Units, Nights, PromotionApplication) as a Confirmed, not-yet-cancelled one: the one place
    /// that releases the commitment and assignments, records the Public Calendar activity and hints after commit. Shared by the booking-token cancel and PR12A's <c>/manage/cancel</c>, so they can not drift. The clock
    /// is read after every wait, and nothing awaits between that read and the domain decision. <paramref name="sessionExpiresAtUtc"/> (a guest management session) is judged at that same instant: expired means
    /// nothing is written and the answer is Unauthorized.
    /// </summary>
    internal async Task<ReservationCancellationResult> CompleteAsync(
        IDbContextTransaction transaction,
        Reservation reservation,
        string reason,
        DateTimeOffset? sessionExpiresAtUtc,
        CancellationToken cancellationToken)
    {
        var effectiveSegments = await ReservationCommitmentRelease.LockAndLoadAssignmentsAsync(dbContext, reservation, cancellationToken);

        // After every lock and every read that can wait: the window is judged at this one instant, read with no I/O between it and the domain decision.
        var timeZoneId = await dbContext.Properties
            .AsNoTracking()
            .Where(property => property.Id == reservation.PropertyId)
            .Select(property => property.TimeZone)
            .SingleAsync(cancellationToken);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var utcNow = timeProvider.GetUtcNow().ToUniversalTime();
        if (sessionExpiresAtUtc is { } expiresAt && utcNow >= expiresAt)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCancellationResult.Unauthorized("A valid reservation management session is required.");
        }

        var propertyLocalDate = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTime(utcNow, timeZone).DateTime);

        // The units the board shows today: only a Committed unit is removed by this cancellation (a unit already Cancelled is not on the board).
        var removedUnits = reservation.Units.Where(unit => unit.CommitmentStatus == CommitmentStatus.Committed).OrderBy(unit => unit.Id).ToList();

        try
        {
            reservation.Cancel(reason, utcNow, propertyLocalDate);
        }
        catch (DomainException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCancellationResult.Conflict(
                $"The Reservation cannot be cancelled: {exception.Message}");
        }

        ReservationCommitmentRelease.CancelAssignments(dbContext, reservation, effectiveSegments, SystemActorReferences.ReservationCancellationCleanup, reason, utcNow);

        await dbContext.SaveChangesAsync(cancellationToken);
        foreach (var unit in removedUnits)
        {
            // Dates only: never the guest, the confirmation number or the cancellation reason.
            var nights = unit.Nights.Select(night => night.StayDate).ToList();
            await CalendarActivity.RecordPublicAsync(
                recorder, reservation.PropertyId, "Cancelled", CalendarEntityKinds.ReservationUnit, unit.Id,
                nights.Count == 0 ? "Reservation" : CalendarActivity.Title("Reservation", nights.Min(), nights.Max().AddDays(1)),
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        if (removedUnits.Count > 0)
        {
            await CalendarActivity.HintAsync(hint, reservation.PropertyId);
        }

        return ReservationCancellationResult.Cancelled(
            BookingHoldConfirmationStore.Map(reservation));
    }

    private Task AcquireLockAsync(long lockKey, CancellationToken cancellationToken) =>
        AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, lockKey, cancellationToken);
}
