using Microsoft.EntityFrameworkCore;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR16F: the first slice of Tx D, the part that only asks (S2 §4.5 row D, ADR 0012 D5). ONE READ COMMITTED transaction that is always rolled back, no provider call, no repricing and no write of any kind.
/// The Charge's attempt is read WITHOUT a lock to know which locks to take; then, in this order and never another: <see cref="BookingAdvisoryLockKeys.ForPaymentAttempt"/> (when there is an attempt),
/// <see cref="BookingAdvisoryLockKeys.ForPaymentTransaction"/>, and, only when the PR16E gate says "wait for Tx D", <see cref="BookingAdvisoryLockKeys.ForHoldTransition"/> of the attempt's Hold, then the RoomType scope and the
/// nightly inventory locks of <see cref="BookingOfferEvaluator.BuildLockPlan"/>. Everything decided is read again after the lock that protects it; the clock is read once, after the last lock. A Charge linked to an attempt this
/// call did not lock ends the transaction (which frees every lock) and starts again, up to <see cref="MaxRounds"/> times.
/// <list type="bullet">
/// <item>The PR16E rules are the gate, unchanged: Pending, consistent evidence, no conflict mark, an attempt that can still settle. Anything else is reported as <see cref="PaymentChargeEligibilityStatus.NotEligible"/>.</item>
/// <item>The Hold is the stay snapshot: its nights and rooms are checked with the stock formula Direct and Hold use (<see cref="BookingOfferEvaluator.CheckInventoryAsync"/>), with the attempt's own Hold left out by id and every other Hold and Reservation counted.</item>
/// <item>An "eligible" answer is only about this locked read; it is not stored and is no right to settle once the locks are gone.</item>
/// </list>
/// Public because the test assembly has no access to internals; nothing registers it.
/// </summary>
public sealed class PaymentChargeEligibilityStore(TheBhaDbContext dbContext, TimeProvider timeProvider) : IPaymentChargeEligibilityStore
{
    private const int MaxRounds = 3;

    public async Task<PaymentChargeEligibilityResult> CheckAsync(string provider, string providerTransactionId, CancellationToken cancellationToken)
    {
        // An identity that cannot be stored cannot belong to a row: no query and no lock for it.
        if (!PaymentChargeEvidence.CanStore(provider, PaymentFieldLimits.Provider) || !PaymentChargeEvidence.CanStore(providerTransactionId, PaymentFieldLimits.ProviderTransactionId))
        {
            return new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.NotFound);
        }

        for (var round = 0; round < MaxRounds; round++)
        {
            // Forget anything the scoped context kept: what is read below must be the latest committed row.
            dbContext.ChangeTracker.Clear();
            var attemptHint = await dbContext.PaymentTransactions.AsNoTracking()
                .Where(row => row.Kind == PaymentTransactionKind.Charge && row.Provider == provider && row.ProviderTransactionId == providerTransactionId)
                .Select(row => row.AttemptId)
                .SingleOrDefaultAsync(cancellationToken);
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var read = await PaymentChargeLockedReader.ReadAsync(dbContext, timeProvider, provider, providerTransactionId, attemptHint, track: false, cancellationToken);
                // Always rolled back: this check writes nothing and its answer is only about the moment of the read. A changed link ends the transaction too, which frees every lock, and the next round starts in the right order.
                await transaction.RollbackAsync(cancellationToken);
                if (read.LinkChanged)
                {
                    continue;
                }

                return read.Result;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                dbContext.ChangeTracker.Clear();
                throw;
            }
        }

        return new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.LinkChanged);
    }
}
