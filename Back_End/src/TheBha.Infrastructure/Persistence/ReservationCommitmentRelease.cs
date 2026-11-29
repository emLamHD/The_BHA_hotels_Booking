using Microsoft.EntityFrameworkCore;
using TheBha.Domain.Bookings;
using TheBha.Domain.Scheduling;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// The part of ending a Reservation's commitment that does not depend on why it ends: the lock sequence behind the transition lock, the load of its Effective assignments, and their cancellation with append-only audit
/// evidence. Moved here unchanged, statement for statement, from <see cref="ReservationCancellationStore"/> (BHA-CHECKOUT-001-PR10B-B) so that every path that ends a commitment takes the same locks in the same order.
/// The caller owns the transaction, the transition lock, every precondition, the domain transition, <c>SaveChanges</c>, the activity and the COMMIT. Call <see cref="LockAndLoadAssignmentsAsync"/>, then the domain
/// method, then <see cref="CancelAssignments"/>.
/// </summary>
internal static class ReservationCommitmentRelease
{
    /// <summary>Takes the ReservationUnit locks, then the RoomType-scope and inventory locks of every sold and every actual RoomType for the booked dates, and returns the Effective assignment segments of the Reservation's Units.</summary>
    public static async Task<IReadOnlyList<RoomOccupancySegment>> LockAndLoadAssignmentsAsync(
        TheBhaDbContext dbContext, Reservation reservation, CancellationToken cancellationToken)
    {
        // Lock-class order (PMS-BE-001.2 §7.1): ReservationUnit locks must be acquired
        // before the RoomType-scope keys they gate discovery of. Locking the units
        // here first blocks every concurrent assignment mutation for them, so the
        // Effective-assignment query below is authoritative — nothing can create,
        // move, or cancel a segment for these units while these locks are held.
        var unitIds = reservation.Units.Select(unit => unit.Id).ToList();
        await AdvisoryLockCoordinator.AcquireAsync(
            dbContext,
            new LockPlanBuilder().WithReservationUnits(unitIds).Build(),
            cancellationToken);

        var effectiveSegments = await dbContext.RoomOccupancySegments
            .Where(segment =>
                segment.PropertyId == reservation.PropertyId &&
                segment.Type == RoomOccupancySegmentType.ReservationAssignment &&
                segment.Status == RoomOccupancySegmentStatus.Effective &&
                segment.ReservationUnitId != null &&
                unitIds.Contains(segment.ReservationUnitId!.Value))
            .ToListAsync(cancellationToken);
        var actualRoomTypeById = await dbContext.PhysicalRooms
            .AsNoTracking()
            .Where(room => room.PropertyId == reservation.PropertyId)
            .Select(room => new { room.Id, room.RoomTypeId })
            .ToDictionaryAsync(room => room.Id, room => room.RoomTypeId, cancellationToken);
        var effectiveAssignments = effectiveSegments
            .Select(segment => new { Segment = segment, ActualRoomTypeId = actualRoomTypeById[segment.PhysicalRoomId] })
            .ToList();

        var soldRoomTypeIds = reservation.Units.Select(unit => unit.RoomTypeId);
        var actualRoomTypeIds = effectiveAssignments.Select(row => row.ActualRoomTypeId);
        var affectedRoomTypeIds = soldRoomTypeIds.Concat(actualRoomTypeIds).Distinct();
        var affectedStayDates = reservation.Units
            .SelectMany(unit => unit.Nights)
            .Select(night => night.StayDate)
            .Distinct()
            .ToArray();

        var lockPlanBuilder = new LockPlanBuilder();
        foreach (var affectedRoomTypeId in affectedRoomTypeIds)
        {
            lockPlanBuilder
                .WithRoomTypeScope(reservation.PropertyId, affectedRoomTypeId)
                .WithInventory(reservation.PropertyId, affectedRoomTypeId, affectedStayDates);
        }

        await AdvisoryLockCoordinator.AcquireAsync(dbContext, lockPlanBuilder.Build(), cancellationToken);
        return effectiveAssignments.Select(row => row.Segment).ToList();
    }

    /// <summary>Cancels every returned segment and appends one <c>Cancelled</c> audit row each, in one mutation group, naming <paramref name="actorReference"/> and <paramref name="reason"/>. Writes nothing until the caller saves.</summary>
    public static void CancelAssignments(
        TheBhaDbContext dbContext, Reservation reservation, IReadOnlyList<RoomOccupancySegment> segments, string actorReference, string? reason, DateTimeOffset utcNow)
    {
        // Cancellation is a demand-removal, not a transfer (blueprint §7 rules 19, 27,
        // 30): every Effective assignment referencing one of this Reservation's Units
        // is atomically cancelled/superseded in the same transaction, with append-only
        // audit evidence naming the actor the caller passes: the system for a public cancellation, the Staff
        // member for a no-show.
        var mutationGroupId = Guid.NewGuid();
        foreach (var segment in segments)
        {
            segment.Cancel();
            dbContext.RoomOccupancySegmentAudits.Add(new RoomOccupancySegmentAudit(
                Guid.NewGuid(),
                reservation.PropertyId,
                segment.Id,
                mutationGroupId,
                RoomOccupancySegmentAuditEventType.Cancelled,
                actorReference,
                null,
                reason,
                utcNow));
        }
    }
}
