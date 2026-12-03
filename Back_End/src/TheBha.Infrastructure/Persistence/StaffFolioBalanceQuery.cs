using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR13A: the scope of the Staff folio balance read, then <see cref="IFolioReader"/> for the numbers. Active Property, and a Direct VND Reservation of exactly that Property: anything else is
/// <see cref="StaffFolioBalanceStatus.NotFound"/> alike. The booking's status is not looked at (a checked-in, cancelled or no-show booking keeps its ledger) and nothing is written or locked.
/// </summary>
internal sealed class StaffFolioBalanceQuery(TheBhaDbContext dbContext, IFolioReader reader) : IStaffFolioBalanceQuery
{
    private static readonly StaffFolioBalanceResult Closed = new(StaffFolioBalanceStatus.NotFound, null);

    public async Task<StaffFolioBalanceResult> GetAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken)
    {
        if (!await dbContext.Properties.AsNoTracking().AnyAsync(property => property.Id == propertyId && property.IsActive, cancellationToken))
        {
            return Closed;
        }

        if (!await dbContext.Reservations.AsNoTracking().AnyAsync(
                reservation => reservation.PropertyId == propertyId && reservation.Id == reservationId &&
                               reservation.Source == ReservationSource.Direct && reservation.CurrencyCode == FolioEntry.Vnd,
                cancellationToken))
        {
            return Closed;
        }

        var result = await reader.GetBalanceAsync(propertyId, reservationId, cancellationToken);
        if (result.Status != FolioBalanceStatus.Found || result.Balance is not { } balance)
        {
            return Closed;
        }

        static string? Text(long? amount) => amount?.ToString(CultureInfo.InvariantCulture);
        return new StaffFolioBalanceResult(
            StaffFolioBalanceStatus.Found,
            new StaffFolioBalanceDto(reservationId, "VND", balance.State, Text(balance.ReceivableAmount), Text(balance.CollectedAmount), Text(balance.BalanceDueAmount)));
    }
}
