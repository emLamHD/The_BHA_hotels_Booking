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
                if (attemptHint is { } hinted)
                {
                    await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentAttempt(hinted), cancellationToken);
                }

                await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentTransaction(provider, providerTransactionId), cancellationToken);

                var charge = await dbContext.PaymentTransactions.AsNoTracking().SingleOrDefaultAsync(
                    row => row.Kind == PaymentTransactionKind.Charge && row.Provider == provider && row.ProviderTransactionId == providerTransactionId, cancellationToken);
                if (charge?.AttemptId != attemptHint)
                {
                    // Linked since the unlocked read: the attempt's lock cannot be taken now. End this transaction, which frees the Charge's lock, and start again in the right order.
                    await transaction.RollbackAsync(cancellationToken);
                    continue;
                }

                var evidence = await dbContext.PaymentChargeEvidence.AsNoTracking().SingleOrDefaultAsync(
                    row => row.Provider == provider && row.ProviderTransactionId == providerTransactionId, cancellationToken);
                if (charge is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new PaymentChargeEligibilityResult(evidence is null ? PaymentChargeEligibilityStatus.NotFound : PaymentChargeEligibilityStatus.EvidenceOnly);
                }

                var attempt = attemptHint is { } linked ? await dbContext.PaymentAttempts.AsNoTracking().SingleOrDefaultAsync(row => row.Id == linked, cancellationToken) : null;
                var anotherApplied = attempt?.Status == PaymentAttemptStatus.Confirmed
                    && await dbContext.PaymentTransactions.AsNoTracking().AnyAsync(
                        row => row.Kind == PaymentTransactionKind.Charge && row.AttemptId == attempt.Id && row.Id != charge.Id && row.Disposition == PaymentDisposition.Applied, cancellationToken);
                var referenceOwnerExists = attempt is null && evidence is not null && charge.Disposition == PaymentDisposition.Pending
                    && await dbContext.PaymentAttempts.AsNoTracking().AnyAsync(
                        row => row.Provider == evidence.Provider && row.ProviderReference == evidence.ProviderReference, cancellationToken);

                var gate = PaymentChargeEligibilityRules.Gate(PaymentChargeTriageRules.Decide(charge, evidence, attempt, anotherApplied, referenceOwnerExists));
                if (gate is not null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return gate;
                }

                // "Wait for Tx D" means a linked attempt and consistent evidence: both are there. Next in the fixed order: the attempt's Hold.
                var linkedAttempt = attempt!;
                var linkedEvidence = evidence!;
                await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForHoldTransition(linkedAttempt.HoldId), cancellationToken);
                var hold = await dbContext.InventoryHolds.AsNoTracking()
                    .Include(item => item.Items)
                    .ThenInclude(item => item.Nights)
                    .SingleOrDefaultAsync(item => item.Id == linkedAttempt.HoldId, cancellationToken);
                if (PaymentChargeEligibilityRules.CheckHold(linkedAttempt, hold) is { } issue)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.InconsistentData, HoldIssue: issue);
                }

                var stay = hold!;
                var roomTypeId = stay.Items[0].RoomTypeId;
                await AdvisoryLockCoordinator.AcquireAsync(dbContext, BookingOfferEvaluator.BuildLockPlan(stay.PropertyId, roomTypeId, stay.CheckIn, stay.CheckOut), cancellationToken);

                // Read once, after the last lock: every row below is protected by a lock this call holds, and the instant is never earlier than a row those locks protect.
                var now = timeProvider.GetUtcNow().ToUniversalTime();
                var holdIsValid = PaymentChargeEligibilityRules.HoldIsValid(stay, now);
                var outsideWindow = PaymentChargeEligibilityRules.Window(holdIsValid, linkedAttempt, linkedEvidence);
                if (outsideWindow is not null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return outsideWindow;
                }

                var property = await dbContext.Properties.AsNoTracking()
                    .Where(item => item.Id == stay.PropertyId)
                    .Select(item => new { item.IsActive, item.TimeZone })
                    .SingleOrDefaultAsync(cancellationToken);
                var roomTypeActive = await dbContext.RoomTypes.AsNoTracking()
                    .AnyAsync(item => item.Id == roomTypeId && item.PropertyId == stay.PropertyId && item.IsActive, cancellationToken);
                var localToday = property is null ? default : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(property.TimeZone)).DateTime);
                var notQualifying = PaymentChargeEligibilityRules.Stay(property?.IsActive == true, roomTypeActive, stay.CheckIn, localToday);
                if (notQualifying is not null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return notQualifying;
                }

                var inventory = await BookingOfferEvaluator.CheckInventoryAsync(
                    dbContext, stay.PropertyId, roomTypeId, stay.CheckIn, stay.CheckOut, stay.Items.Count, now, stay.Id, cancellationToken);
                await transaction.RollbackAsync(cancellationToken);
                return PaymentChargeEligibilityRules.Stock(holdIsValid, inventory.StopSellNights, inventory.ShortNights);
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
