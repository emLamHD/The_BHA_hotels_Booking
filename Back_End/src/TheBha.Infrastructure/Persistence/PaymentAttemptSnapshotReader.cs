using Microsoft.EntityFrameworkCore;
using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR16C: one untracked read of the attempt that owns a merchant reference, by the exact <c>(Provider, ProviderReference)</c> (the unique index; PostgreSQL compares these varchar values case-sensitively and without trimming). No transaction, no lock,
/// no write. It is public because the test assembly has no access to internals; nothing registers it.
/// </summary>
public sealed class PaymentAttemptSnapshotReader(TheBhaDbContext dbContext) : IPaymentAttemptSnapshotReader
{
    public Task<PaymentAttemptSnapshot?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken) =>
        dbContext.PaymentAttempts.AsNoTracking()
            .Where(attempt => attempt.Provider == provider && attempt.ProviderReference == providerReference)
            .Select(attempt => new PaymentAttemptSnapshot(attempt.Id, attempt.PropertyId, attempt.PayableAmount))
            .FirstOrDefaultAsync(cancellationToken);
}
