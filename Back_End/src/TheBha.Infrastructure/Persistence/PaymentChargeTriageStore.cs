using Microsoft.EntityFrameworkCore;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR16E: the first classification of a durably recorded Charge (S2 §4.5 steps D/I up to, not including, Tx D). ONE READ COMMITTED transaction, no provider call. The Charge's attempt is read WITHOUT a lock to know which locks to take; then, under
/// <see cref="BookingAdvisoryLockKeys.ForPaymentAttempt"/> (when there is an attempt) and then <see cref="BookingAdvisoryLockKeys.ForPaymentTransaction"/>, never the other way round, the Charge, its evidence and its attempt are read again and the decision is made from THOSE rows. If the Charge
/// has been linked to an attempt this call did not lock, the transaction ends (which releases every lock) and a new one is tried, up to <see cref="MaxRounds"/> times; a lock on an attempt is never requested while the Charge's lock is held.
/// <list type="bullet">
/// <item>Classifying a Pending Charge changes the Charge and, only for a Mismatch on an attempt that is not NeedsReview yet, the attempt, in ONE <c>SaveChanges</c>: both or neither.</item>
/// <item>A Charge that is not Pending, or one that cannot be classified safely, is answered from the stored rows and left untouched, the stored times included.</item>
/// <item>A Pending Charge with no attempt is an unknown reference only if no attempt owns its exact (Provider, ProviderReference) in the latest committed data under the Charge's lock; if one does, the Charge stays Pending and unlinked and the result says it waits for a link review.</item>
/// <item>The clock is read after the locks, so it is never earlier than a row the locks protect.</item>
/// </list>
/// Writes no booking, hold, folio, outbox row, refund or inbox row, and never decides the stay or the stock (that is Tx D's). Public because the test assembly has no access to internals; nothing registers it.
/// </summary>
public sealed class PaymentChargeTriageStore(TheBhaDbContext dbContext, TimeProvider timeProvider) : IPaymentChargeTriageStore
{
    private const int MaxRounds = 3;

    public async Task<PaymentChargeTriageResult> TriageAsync(string provider, string providerTransactionId, CancellationToken cancellationToken)
    {
        // An identity that cannot be stored cannot belong to a row: no query and no lock for it.
        if (!PaymentChargeEvidence.CanStore(provider, PaymentFieldLimits.Provider) || !PaymentChargeEvidence.CanStore(providerTransactionId, PaymentFieldLimits.ProviderTransactionId))
        {
            return new PaymentChargeTriageResult(PaymentChargeTriageStatus.NotFound);
        }

        for (var round = 0; round < MaxRounds; round++)
        {
            // Forget anything the scoped context kept: what is read below must be the latest committed row, not a copy.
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

                var charge = await dbContext.PaymentTransactions.SingleOrDefaultAsync(
                    row => row.Kind == PaymentTransactionKind.Charge && row.Provider == provider && row.ProviderTransactionId == providerTransactionId, cancellationToken);
                if (charge?.AttemptId != attemptHint)
                {
                    // Linked (or created already linked) since the unlocked read: the attempt's lock cannot be taken now. End this transaction, which frees the Charge's lock, and start again in the right order.
                    await transaction.RollbackAsync(cancellationToken);
                    continue;
                }

                var evidence = await dbContext.PaymentChargeEvidence.AsNoTracking().SingleOrDefaultAsync(
                    row => row.Provider == provider && row.ProviderTransactionId == providerTransactionId, cancellationToken);
                if (charge is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new PaymentChargeTriageResult(
                        evidence is null ? PaymentChargeTriageStatus.NotFound : PaymentChargeTriageStatus.EvidenceOnly, ConflictMarked: evidence?.ConflictObservedAtUtc is not null);
                }

                var attempt = attemptHint is { } linked ? await dbContext.PaymentAttempts.SingleOrDefaultAsync(row => row.Id == linked, cancellationToken) : null;
                var anotherApplied = attempt?.Status == PaymentAttemptStatus.Confirmed
                    && await dbContext.PaymentTransactions.AsNoTracking().AnyAsync(
                        row => row.Kind == PaymentTransactionKind.Charge && row.AttemptId == attempt.Id && row.Id != charge.Id && row.Disposition == PaymentDisposition.Applied, cancellationToken);

                // No attempt on a Pending Charge: look for the owner of its reference in the latest committed data. A plain read: no lock on the attempt is taken while the Charge's lock is held.
                var referenceOwnerExists = attempt is null && evidence is not null && charge.Disposition == PaymentDisposition.Pending
                    && await dbContext.PaymentAttempts.AsNoTracking().AnyAsync(
                        row => row.Provider == evidence.Provider && row.ProviderReference == evidence.ProviderReference, cancellationToken);

                var result = PaymentChargeTriageRules.Decide(charge, evidence, attempt, anotherApplied, referenceOwnerExists);
                if (result.Status == PaymentChargeTriageStatus.Classified)
                {
                    var now = timeProvider.GetUtcNow().ToUniversalTime();
                    charge.MarkUnderReview(result.Reason!.Value, now);
                    if (result.AttemptMovedToReview)
                    {
                        attempt!.MarkNeedsReview(now);
                    }

                    await dbContext.SaveChangesAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                dbContext.ChangeTracker.Clear();
                throw;
            }
        }

        return new PaymentChargeTriageResult(PaymentChargeTriageStatus.LinkChanged);
    }
}
