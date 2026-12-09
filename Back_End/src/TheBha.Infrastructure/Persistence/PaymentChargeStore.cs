using Microsoft.EntityFrameworkCore;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR16D: the first durable write of a provider-reported Paid transaction (S2 §4.5 steps D/I up to, not including, any decision). ONE READ COMMITTED transaction, no provider call: takes <see cref="BookingAdvisoryLockKeys.ForPaymentAttempt"/> first when an attempt was matched, then
/// <see cref="BookingAdvisoryLockKeys.ForPaymentTransaction"/>, never the other way round, then re-reads the owner of the reference under them. If it is not the owner the observation assumed, the transaction ends with nothing written and <see cref="PaymentChargeRecordStatus.AttemptChanged"/> is
/// returned (a lock on an attempt is never requested while the charge's lock is held). Under the locks the evidence is looked up by <c>(Provider, ProviderTransactionId)</c>:
/// <list type="bullet">
/// <item>none: the evidence is written (with the observation's time, which is the first-detection time), and, in a SECOND save of the same transaction, the Pending Charge when the observation says every ground exists, so both rows commit or neither does;</item>
/// <item>one that provably reports the same data (every field stored and equal), or one already marked as conflicting: nothing changes (the stored time stays). PR16G: the provider's paid-at is the one exception. When the row has none, carries no conflict mark and the observation provably reports it and
/// brings one, it is stored ONCE (still under the same locks, with the first-observed time, the Charge and every other row untouched, and no Charge made for an evidence-only row); when both know it and the instants differ, that is a contradiction like any other;</item>
/// <item>one that reports other data, an observation that contradicts itself, or any comparison that involves a field stored as NULL (a dropped value proves nothing about what was sent, not even against another dropped value): the review mark is set once and blocks any automatic money application. The evidence and the Charge are otherwise left as they were.</item>
/// </list>
/// Writes no booking, folio, outbox row, attempt, inbox row or refund. Public because the test assembly has no access to internals; nothing registers it.
/// </summary>
public sealed class PaymentChargeStore(TheBhaDbContext dbContext) : IPaymentChargeStore
{
    public async Task<PaymentChargeRecordStatus> RecordAsync(PaymentChargeObservation observation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        // Forget anything the scoped context kept: what is read below must be the latest committed row, not a copy.
        dbContext.ChangeTracker.Clear();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (observation.AttemptId is { } attemptId)
            {
                await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentAttempt(attemptId), cancellationToken);
            }

            await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentTransaction(observation.Provider, observation.ProviderTransactionId), cancellationToken);

            var owner = await dbContext.PaymentAttempts.AsNoTracking()
                .Where(attempt => attempt.Provider == observation.Provider && attempt.ProviderReference == observation.ProviderReference)
                .Select(attempt => (Guid?)attempt.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (owner != observation.AttemptId)
            {
                await transaction.RollbackAsync(cancellationToken);
                return PaymentChargeRecordStatus.AttemptChanged;
            }

            var evidence = await dbContext.PaymentChargeEvidence.SingleOrDefaultAsync(
                row => row.Provider == observation.Provider && row.ProviderTransactionId == observation.ProviderTransactionId, cancellationToken);
            PaymentChargeRecordStatus status;
            if (evidence is null)
            {
                dbContext.PaymentChargeEvidence.Add(PaymentChargeEvidence.Record(
                    Guid.NewGuid(), observation.Provider, observation.ProviderTransactionId, observation.ProviderReference, observation.ReportedAmount,
                    observation.ReportedCurrency, observation.ReportedMerchant, observation.Review, observation.Conflicting, observation.ObservedAtUtc, observation.ProviderPaidAtUtc));
                await dbContext.SaveChangesAsync(cancellationToken);
                status = PaymentChargeRecordStatus.EvidenceRecorded;
                if (observation.ChargeGrounded && !observation.Conflicting)
                {
                    dbContext.PaymentTransactions.Add(PaymentTransaction.NewCharge(
                        Guid.NewGuid(), observation.Provider, observation.ProviderReference, observation.ProviderTransactionId, observation.ReportedAmount,
                        observation.ReportedCurrency, observation.AttemptId, observation.ObservedAtUtc));
                    await dbContext.SaveChangesAsync(cancellationToken);
                    status = PaymentChargeRecordStatus.ChargeRecorded;
                }
            }
            else
            {
                var same = !observation.Conflicting && evidence.Reports(observation.ProviderReference, observation.ReportedAmount, observation.ReportedCurrency, observation.ReportedMerchant);
                status = PaymentChargeRecordStatus.Replayed;
                if ((!same || evidence.PaidAtDiffersFrom(observation.ProviderPaidAtUtc)) && evidence.MarkConflict(observation.ObservedAtUtc))
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                    status = PaymentChargeRecordStatus.ConflictMarked;
                }
                else if (same && evidence.ConflictObservedAtUtc is null && observation.ProviderPaidAtUtc is { } paidAt && evidence.FillProviderPaidAt(paidAt))
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                    status = PaymentChargeRecordStatus.ProviderPaidAtRecorded;
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return status;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            dbContext.ChangeTracker.Clear();
            throw;
        }
    }
}
