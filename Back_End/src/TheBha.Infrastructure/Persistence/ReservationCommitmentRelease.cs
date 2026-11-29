using Microsoft.EntityFrameworkCore;
using TheBha.Domain.Bookings;
using TheBha.Domain.Scheduling;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// The part of ending a Reservation's commitment that both a cancellation and a no-show (BHA-CHECKOUT-001-PR10B) must do identically, moved here unchanged from <see cref="ReservationCancellationStore"/> so the lock
/// order cannot drift between them. Call <see cref="LockAndLoadAssignmentsAsync"/> under the Reservation's transition lock, then the domain method that ends the commitment, then
/// <see cref="CancelAssignments"/>, and save. Nothing here deletes a unit, a night or an audit row.
/// </summary>
internal static class ReservationCommitmentRelease
{
    /// <summary>
    /// Lock-class order (PMS-BE-001.2 §7.1): ReservationUnit locks must be acquired before the RoomType-scope keys they gate discovery of. Locking the units first blocks every concurrent assignment mutation for them,
    /// so the Effective-assignment query is authoritative — nothing can create, move, or cancel a segment for these units while these locks are held. Then the scope and inventory keys of every sold RoomType AND every
    /// RoomType a segment actually sits in (a cross-RoomType assignment), for the booked dates, sorted by the coordinator.
    /// </summary>
    public static async Task<IReadOnlyList<RoomOccupancySegment>> LockAndLoadAssignmentsAsync(
        TheBhaDbContext dbContext, Reservation reservation, CancellationToken cancellationToken)
    {
        var unitIds = reservation.Units.Select(unit => unit.Id).ToList();
        await AdvisoryLockCoordinator.AcquireAsync(dbContext, new LockPlanBuilder().WithReservationUnits(unitIds).Build(), cancellationToken);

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

        var affectedRoomTypeIds = reservation.Units.Select(unit => unit.RoomTypeId)
            .Concat(effectiveSegments.Select(segment => actualRoomTypeById[segment.PhysicalRoomId]))
            .Distinct();
        var affectedStayDates = reservation.Units.SelectMany(unit => unit.Nights).Select(night => night.StayDate).Distinct().ToArray();
        var lockPlanBuilder = new LockPlanBuilder();
        foreach (var affectedRoomTypeId in affectedRoomTypeIds)
        {
            lockPlanBuilder
                .WithRoomTypeScope(reservation.PropertyId, affectedRoomTypeId)
                .WithInventory(reservation.PropertyId, affectedRoomTypeId, affectedStayDates);
        }

        await AdvisoryLockCoordinator.AcquireAsync(dbContext, lockPlanBuilder.Build(), cancellationToken);
        return effectiveSegments;
    }

    /// <summary>
    /// Cancellation is a demand-removal, not a transfer (blueprint §7 rules 19, 27, 30): every Effective assignment referencing one of this Reservation's Units is atomically cancelled/superseded in the same
    /// transaction, with append-only audit evidence naming <paramref name="actorReference"/> as the actor.
    /// </summary>
    public static void CancelAssignments(
        TheBhaDbContext dbContext, Reservation reservation, IReadOnlyList<RoomOccupancySegment> segments, string actorReference, string? reason, DateTimeOffset utcNow)
    {
        var mutationGroupId = Guid.NewGuid();
        foreach (var segment in segments)
        {
            segment.Cancel();
            dbContext.RoomOccupancySegmentAudits.Add(new RoomOccupancySegmentAudit(
                Guid.NewGuid(), reservation.PropertyId, segment.Id, mutationGroupId, RoomOccupancySegmentAuditEventType.Cancelled, actorReference, null, reason, utcNow));
        }
    }
}
