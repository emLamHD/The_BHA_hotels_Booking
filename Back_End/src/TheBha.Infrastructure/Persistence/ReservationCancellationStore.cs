using Microsoft.EntityFrameworkCore;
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

        if (reservation.Status == ReservationStatus.Cancelled)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationCancellationResult.Replayed(
                BookingHoldConfirmationStore.Map(reservation));
        }

        var effectiveSegments = await ReservationCommitmentRelease.LockAndLoadAssignmentsAsync(dbContext, reservation, cancellationToken);

        // After every lock and every read that can wait: the window is judged at this one instant, read with no I/O between it and the domain decision.
        var timeZoneId = await dbContext.Properties
            .AsNoTracking()
            .Where(property => property.Id == reservation.PropertyId)
            .Select(property => property.TimeZone)
            .SingleAsync(cancellationToken);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var utcNow = timeProvider.GetUtcNow().ToUniversalTime();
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
