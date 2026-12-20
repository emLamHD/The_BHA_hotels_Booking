using Microsoft.EntityFrameworkCore;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001 PR17 P1A: <see cref="IPaymentExceptionQueueReader"/> on PostgreSQL. One untracked read. The Property is applied in the database by the inner join to the attempt, before the order and the limit,
/// so a Charge with no attempt or of another Property can neither appear nor move <c>HasMore</c>. The evidence is the one the store writes under: the same <c>(Provider, ProviderTransactionId)</c>, tested with
/// <c>EXISTS</c> so a Charge can never be returned twice. Public because the test assembly has no access to internals. Registered for the one Admin GET that is guarded by <c>PaymentExceptionQueueRead</c> and the Property allowlist <c>Booking:PaymentExceptionQueue:PropertyIds</c>; nothing else resolves it.
/// </summary>
public sealed class PaymentExceptionQueueReader(TheBhaDbContext dbContext) : IPaymentExceptionQueueReader
{
    public async Task<PaymentExceptionPage> ReadFirstPageAsync(Guid propertyId, int limit, CancellationToken cancellationToken)
    {
        if (propertyId == Guid.Empty)
        {
            throw new ArgumentException("A Property is required.", nameof(propertyId));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IPaymentExceptionQueueReader.MaxPageSize);

        var rows = await (
            from charge in dbContext.PaymentTransactions.AsNoTracking()
            join attempt in dbContext.PaymentAttempts.AsNoTracking() on charge.AttemptId equals (Guid?)attempt.Id
            let conflict = dbContext.PaymentChargeEvidence.Any(
                evidence => evidence.Provider == charge.Provider && evidence.ProviderTransactionId == charge.ProviderTransactionId && evidence.ConflictObservedAtUtc != null)
            where charge.Kind == PaymentTransactionKind.Charge && attempt.PropertyId == propertyId
                && (charge.Disposition == PaymentDisposition.UnderReview || (charge.Disposition == PaymentDisposition.Pending && conflict))
            orderby charge.CreatedAtUtc, charge.Id
            select new Row(charge.Id, attempt.Id, charge.Disposition, charge.ReviewReason, conflict))
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        return new PaymentExceptionPage(
            rows.Take(limit).Select(row => new PaymentExceptionItem(row.ChargeId, row.AttemptId, row.Disposition!.Value, row.ReviewReason, row.Conflict)).ToList(),
            rows.Count > limit);
    }

    private sealed record Row(Guid ChargeId, Guid AttemptId, PaymentDisposition? Disposition, PaymentReviewReason? ReviewReason, bool Conflict);
}
