using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR10A.1: reads the check-in state of one Reservation. <c>xmin</c> is not mapped on Reservation (no model change, and no concurrency token on the cancellation path), so the row is read with one
/// raw statement scoped by Property AND id: the payload and the version it carries come from the same snapshot, which a separate version read could not promise.
/// </summary>
internal sealed class ReservationCheckInStore(TheBhaDbContext dbContext) : IReservationCheckInStore
{
    public async Task<ReservationCheckInState?> ReadAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken)
    {
        var row = await dbContext.Database
            .SqlQuery<StateRow>(
                $"""SELECT "Source", "Status", "CheckIn", "CheckOut", xmin::text::bigint AS "Version", "CheckedInAtUtc" FROM "Reservations" WHERE "Id" = {reservationId} AND "PropertyId" = {propertyId}""")
            .SingleOrDefaultAsync(cancellationToken);
        return row is null
            ? null
            : new ReservationCheckInState(
                reservationId,
                Enum.Parse<ReservationSource>(row.Source),
                Enum.Parse<ReservationStatus>(row.Status),
                row.CheckIn,
                row.CheckOut,
                (uint)row.Version,
                row.CheckedInAtUtc);
    }

    private sealed class StateRow
    {
        public string Source { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateOnly CheckIn { get; set; }
        public DateOnly CheckOut { get; set; }
        public long Version { get; set; }
        public DateTimeOffset? CheckedInAtUtc { get; set; }
    }
}
