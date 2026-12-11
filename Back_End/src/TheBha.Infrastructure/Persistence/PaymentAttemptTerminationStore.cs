using Microsoft.EntityFrameworkCore;
using TheBha.Application.Payments;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR16L, Tx C2 (S2 §4.5 row C2, ADR 0012 D5.4): ends an attempt as Failed or Cancelled and cancels its Active Hold. ONE READ COMMITTED transaction, no provider call. In this order and never another:
/// <see cref="BookingAdvisoryLockKeys.ForPaymentAttempt"/>; the attempt is read under it and the outcomes that need no Hold (not found, replay, edge not allowed, money already recorded) are answered before any Hold lock;
/// then <see cref="BookingAdvisoryLockKeys.ForHoldTransition"/> and the Hold is checked with <see cref="PaymentChargeEligibilityRules.CheckHold"/>; then, only for an Active Hold, the RoomType scope and nightly inventory locks of
/// <see cref="BookingOfferEvaluator.BuildLockPlan"/> (the same keys the public Hold cancel and Tx D take: a deliberate addition to the C2 row, which names only the attempt and the Hold). It takes no <see cref="BookingAdvisoryLockKeys.ForPaymentTransaction"/> and no folio lock.
/// <list type="bullet">
/// <item>Money first: a Capture of a matched observation takes the attempt's lock before it writes, and an observation whose reference has an owner is refused otherwise, so under this lock the committed evidence is complete. The attempt's mark, a Charge of the attempt, or Paid evidence stored for the attempt's
/// own (Provider, ProviderReference) (evidence-only too; an unindexed exact match, accepted by Owner for this work item) stops the call with nothing written. Whether that money is valid is not judged here.</item>
/// <item>The edge comes from the persisted status and only the three approved edges apply. A valid command still applies after the expiry; an Expired attempt, <c>Initiated → Cancelled</c>, <c>NeedsReview → Cancelled</c> (the refund edge) and any other terminal are refused, and an earlier decision never changes.</item>
/// <item>The clock is read after the last lock; a clock earlier than the attempt's last update is answered, not thrown.</item>
/// <item>The attempt and the Hold are saved once and committed together, or neither changes. Nothing the context tracked before is used to decide.</item>
/// </list>
/// Public because the test assembly has no access to internals; nothing registers it.
/// </summary>
public sealed class PaymentAttemptTerminationStore(TheBhaDbContext dbContext, TimeProvider timeProvider) : IPaymentAttemptTerminationStore
{
    public async Task<PaymentAttemptTerminationResult> TerminateAsync(Guid attemptId, PaymentAttemptTerminationIntent intent, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(intent))
        {
            throw new ArgumentOutOfRangeException(nameof(intent), intent, "Unknown termination intent.");
        }

        if (attemptId == Guid.Empty)
        {
            return new PaymentAttemptTerminationResult(PaymentAttemptTerminationStatus.NotFound);
        }

        // Forget anything the scoped context kept: what is decided below must be the latest committed row, not a copy.
        dbContext.ChangeTracker.Clear();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentAttempt(attemptId), cancellationToken);
            var attempt = await dbContext.PaymentAttempts.SingleOrDefaultAsync(row => row.Id == attemptId, cancellationToken);
            if (attempt is null)
            {
                return await EndAsync(transaction, new PaymentAttemptTerminationResult(PaymentAttemptTerminationStatus.NotFound), cancellationToken);
            }

            var target = intent == PaymentAttemptTerminationIntent.Failure ? PaymentAttemptStatus.Failed : PaymentAttemptStatus.Cancelled;
            if (attempt.Status == target)
            {
                return await EndAsync(transaction, new PaymentAttemptTerminationResult(PaymentAttemptTerminationStatus.Replayed, attempt.Status), cancellationToken);
            }

            // Only the three approved edges, not every edge of the domain: NeedsReview → Cancelled is the refund edge and stays closed here.
            if (!Allowed(attempt.Status, target))
            {
                return await EndAsync(transaction, new PaymentAttemptTerminationResult(PaymentAttemptTerminationStatus.StatusNotAllowed, attempt.Status), cancellationToken);
            }

            var paid = attempt.ObservedPaidTotal is not null
                || await dbContext.PaymentTransactions.AsNoTracking().AnyAsync(row => row.Kind == PaymentTransactionKind.Charge && row.AttemptId == attempt.Id, cancellationToken)
                || await dbContext.PaymentChargeEvidence.AsNoTracking().AnyAsync(row => row.Provider == attempt.Provider && row.ProviderReference == attempt.ProviderReference, cancellationToken);
            if (paid)
            {
                return await EndAsync(transaction, new PaymentAttemptTerminationResult(PaymentAttemptTerminationStatus.PaidEvidencePresent, attempt.Status), cancellationToken);
            }

            await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForHoldTransition(attempt.HoldId), cancellationToken);
            var hold = await dbContext.InventoryHolds
                .Include(item => item.Items)
                .ThenInclude(item => item.Nights)
                .SingleOrDefaultAsync(item => item.Id == attempt.HoldId, cancellationToken);
            if (PaymentChargeEligibilityRules.CheckHold(attempt, hold) is { } issue)
            {
                return await EndAsync(transaction, new PaymentAttemptTerminationResult(PaymentAttemptTerminationStatus.InconsistentHold, attempt.Status, issue), cancellationToken);
            }

            var stay = hold!;
            var release = stay.Status == BookingHoldStatus.Active;
            if (release)
            {
                await AdvisoryLockCoordinator.AcquireAsync(dbContext, BookingOfferEvaluator.BuildLockPlan(stay.PropertyId, stay.Items[0].RoomTypeId, stay.CheckIn, stay.CheckOut), cancellationToken);
            }

            // Read once, after the last lock; the domain would throw for an earlier instant, so it is answered first.
            var now = timeProvider.GetUtcNow().ToUniversalTime();
            if (now < attempt.UpdatedAtUtc)
            {
                return await EndAsync(transaction, new PaymentAttemptTerminationResult(PaymentAttemptTerminationStatus.ClockBehindStoredRow, attempt.Status), cancellationToken);
            }

            if (intent == PaymentAttemptTerminationIntent.Failure)
            {
                attempt.Fail(now);
            }
            else
            {
                attempt.Cancel(now);
            }

            if (release)
            {
                stay.Cancel();
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new PaymentAttemptTerminationResult(PaymentAttemptTerminationStatus.Applied, attempt.Status, HoldReleased: release);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    private static bool Allowed(PaymentAttemptStatus from, PaymentAttemptStatus to) =>
        (from, to) is (PaymentAttemptStatus.Initiated, PaymentAttemptStatus.Failed) or (PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Failed) or (PaymentAttemptStatus.AwaitingPayment, PaymentAttemptStatus.Cancelled);

    private static async Task<PaymentAttemptTerminationResult> EndAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, PaymentAttemptTerminationResult result, CancellationToken cancellationToken)
    {
        await transaction.RollbackAsync(cancellationToken);
        return result;
    }
}
