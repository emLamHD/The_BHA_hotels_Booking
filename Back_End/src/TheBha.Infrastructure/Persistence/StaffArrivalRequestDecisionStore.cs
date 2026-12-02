using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR12E: a Manager approves or declines one Pending after-hours request. The request is scoped (this Property, after-hours, a Direct booking of this Property) before any lock, so nothing outside that scope
/// waits or is disclosed. Then the Direct Reservation's transition lock (the one check-in, cancellation and no-show take) is acquired, the Reservation row is locked in the same read that shows its state, and the request, the Property's
/// gate, flag and zone are read again; the one clock read comes after all of it. Everything is written in one transaction: the request's decision and audit, and, only when an approval lengthens it, the booking's extended no-show
/// deadline. A decline or an approval that does not lengthen the deadline writes no Reservation row (so its version does not move); nothing else is touched: no check-in time, cancel cut-off, estimate, price, folio, inventory,
/// assignment, Calendar activity or outbox. A request that is already decided answers from what was stored, before any booking or clock test.
/// </summary>
internal sealed class StaffArrivalRequestDecisionStore(TheBhaDbContext dbContext, TimeProvider timeProvider, ArrivalRequestPilot pilot) : IStaffArrivalRequestDecisionStore
{
    private const string Locked =
        """
        SELECT "Status", "CheckedInAtUtc", "NoShowAtUtc", "CheckIn", "CheckOut", "ArrivalDeadlineExtendedUntilUtc"
        FROM "Reservations" WHERE "Id" = {0} AND "PropertyId" = {1} FOR NO KEY UPDATE
        """;

    public async Task<StaffArrivalRequestDecisionResult> DecideAsync(Guid propertyId, Guid requestId, Guid staffId, ArrivalRequestDecision decision, CancellationToken cancellationToken)
    {
        if (!pilot.Allows(propertyId))
        {
            return StaffArrivalRequestDecisionResult.NotFound();
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Only to choose the lock; everything is read again under it.
        var reservationId = await dbContext.ReservationArrivalRequests
            .AsNoTracking()
            .Where(request => request.Id == requestId && request.PropertyId == propertyId && request.Kind == ArrivalRequestKind.AfterHoursArrival
                && dbContext.Reservations.Any(reservation => reservation.PropertyId == request.PropertyId && reservation.Id == request.ReservationId
                    && reservation.Source == ReservationSource.Direct && reservation.SourceHoldId == null))
            .Select(request => (Guid?)request.ReservationId)
            .SingleOrDefaultAsync(cancellationToken);
        if (reservationId is not { } reservationKey)
        {
            await transaction.RollbackAsync(cancellationToken);
            return StaffArrivalRequestDecisionResult.NotFound();
        }

        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForReservationTransition(reservationKey), cancellationToken);

        var row = await dbContext.Database.SqlQueryRaw<StateRow>(Locked, reservationKey, propertyId).SingleOrDefaultAsync(cancellationToken);
        var request = await dbContext.ReservationArrivalRequests.SingleOrDefaultAsync(
            item => item.Id == requestId && item.PropertyId == propertyId && item.ReservationId == reservationKey && item.Kind == ArrivalRequestKind.AfterHoursArrival, cancellationToken);
        var property = await dbContext.Properties.AsNoTracking()
            .Where(item => item.Id == propertyId && item.IsActive)
            .Select(item => new { item.TimeZone, item.CheckInTime, item.CheckOutTime })
            .SingleOrDefaultAsync(cancellationToken);
        if (!pilot.Allows(propertyId) || row is null || request is null || property is null) // the gate is read again under the lock, like the flag (its set is frozen at start-up)
        {
            await transaction.RollbackAsync(cancellationToken);
            return StaffArrivalRequestDecisionResult.NotFound();
        }

        // The one clock read, after every query that could have waited.
        var now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        var result = await DecideAsync();
        if (result.Status != StaffArrivalRequestDecisionStatus.Decided)
        {
            await transaction.RollbackAsync(cancellationToken);
            return result;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;

        async Task<StaffArrivalRequestDecisionResult> DecideAsync()
        {
            // Terminal already: the stored facts, whatever the booking or the clock say now. The other decision is a conflict.
            if (request.Status != ArrivalRequestState.Pending)
            {
                var same = decision == ArrivalRequestDecision.Approve ? request.Status == ArrivalRequestState.Approved : request.Status == ArrivalRequestState.Declined;
                return same
                    ? StaffArrivalRequestDecisionResult.Replay(ToDto(request, replayed: true))
                    : StaffArrivalRequestDecisionResult.Conflict($"The request was already {request.Status.ToString().ToLowerInvariant()}.");
            }

            if (row.Status != nameof(ReservationStatus.Confirmed) || row.CheckedInAtUtc is not null || row.NoShowAtUtc is not null)
            {
                return StaffArrivalRequestDecisionResult.Conflict("The booking is cancelled, ended as a no-show or has checked in, so the request cannot be decided.");
            }

            if (!ReservationArrivalRequestRules.IsAhead(request.ArrivalAtUtc, now))
            {
                return StaffArrivalRequestDecisionResult.Conflict("The requested arrival time has come, so the request can no longer be decided.");
            }

            try
            {
                if (decision == ArrivalRequestDecision.Decline)
                {
                    request.Decline(staffId, now);
                    return StaffArrivalRequestDecisionResult.Done(ToDto(request, replayed: false));
                }

                if (!TimeZoneInfo.TryFindSystemTimeZoneById(property.TimeZone, out var zone) ||
                    !ReservationArrivalRequestRules.TryApprovedDeadline(
                        row.CheckIn, row.CheckOut, property.CheckInTime, property.CheckOutTime, zone, request.ArrivalDate, request.ArrivalTime, request.ArrivalAtUtc, row.ArrivalDeadlineExtendedUntilUtc, out var deadline, out var extends))
                {
                    return StaffArrivalRequestDecisionResult.Conflict("The requested time no longer fits the stay at this property, so no no-show deadline can be set safely.");
                }

                request.Approve(staffId, now, deadline);
                if (extends)
                {
                    (await dbContext.Reservations.SingleAsync(reservation => reservation.Id == reservationKey && reservation.PropertyId == propertyId, cancellationToken)).ExtendArrivalDeadline(deadline);
                }

                return StaffArrivalRequestDecisionResult.Done(ToDto(request, replayed: false));
            }
            catch (DomainException exception)
            {
                return StaffArrivalRequestDecisionResult.Conflict($"The request cannot be decided: {exception.Message}");
            }
        }
    }

    private static StaffArrivalRequestDecisionDto ToDto(ReservationArrivalRequest request, bool replayed) =>
        new(request.Id, request.ReservationId, request.Status, request.DecidedAtUtc!.Value, request.ApprovedNoShowDeadlineUtc, replayed);

    private sealed class StateRow
    {
        public string Status { get; set; } = string.Empty;
        public DateTimeOffset? CheckedInAtUtc { get; set; }
        public DateTimeOffset? NoShowAtUtc { get; set; }
        public DateOnly CheckIn { get; set; }
        public DateOnly CheckOut { get; set; }
        public DateTimeOffset? ArrivalDeadlineExtendedUntilUtc { get; set; }
    }
}
