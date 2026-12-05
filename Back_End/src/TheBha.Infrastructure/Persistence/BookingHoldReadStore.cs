using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;

namespace TheBha.Infrastructure.Persistence;

internal sealed class BookingHoldReadStore(TheBhaDbContext dbContext) : IBookingHoldReadStore
{
    public async Task<BookingHoldReadResult> GetAsync(
        Guid holdId,
        Guid? customerAccountId,
        string? guestAccessTokenHash,
        CancellationToken cancellationToken)
    {
        var hold = await dbContext.InventoryHolds
            .AsNoTracking()
            .Include(item => item.Items)
            .ThenInclude(item => item.Nights)
            .Include(x => x.PromotionApplication)
            .Where(item => item.Id == holdId)
            // The hold of a payment attempt is internal (S2 §4.5): it answers as a hold that does not exist, whoever asks.
            .Where(item => !dbContext.PaymentAttempts.Any(attempt => attempt.HoldId == item.Id))
            .Where(item =>
                (customerAccountId != null && item.CustomerAccountId == customerAccountId) ||
                (guestAccessTokenHash != null &&
                 item.GuestAccessTokenHash == guestAccessTokenHash))
            .SingleOrDefaultAsync(cancellationToken);

        return hold is null
            ? BookingHoldReadResult.NotFound("The requested Hold does not exist.")
            : BookingHoldReadResult.Found(BookingHoldCreationStore.Map(hold, null));
    }
}
