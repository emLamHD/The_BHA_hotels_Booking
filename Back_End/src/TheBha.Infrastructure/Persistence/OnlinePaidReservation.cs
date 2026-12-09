using Microsoft.EntityFrameworkCore;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR16I (ADR 0012 D12): the one definition of "this reservation was paid online". It is the link Tx D stores, a <c>PaymentAttempt</c> that points at this exact Reservation and Property
/// (<c>CK_PaymentAttempts_Reservation</c> ties that link to <c>Confirmed</c>). Direct, a folio with a Payment or a standalone cash payment is NOT enough, and no Applied charge is required: a link whose money
/// evidence is inconsistent still counts, so the guest path fails closed. Tx D writes the reservation and the link in one commit and <c>Confirmed</c> is final, so a plain read under the reservation's transition lock
/// is not racy; it takes no attempt or charge lock (S2 §4.5: cancel, no-show and check-in never do).
/// </summary>
internal static class OnlinePaidReservation
{
    public static Task<bool> IsAsync(TheBhaDbContext dbContext, Guid propertyId, Guid reservationId, CancellationToken cancellationToken) =>
        dbContext.PaymentAttempts.AsNoTracking().AnyAsync(attempt => attempt.PropertyId == propertyId && attempt.ReservationId == reservationId, cancellationToken);
}
