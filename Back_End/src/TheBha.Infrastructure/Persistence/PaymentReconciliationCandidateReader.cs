using Microsoft.EntityFrameworkCore;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001: <see cref="IPaymentReconciliationCandidateReader"/> on PostgreSQL. One untracked read; the status filter, the window, the keyset and the limit are all the database's. It is public because the test assembly has no access to internals; nothing registers it
/// and nothing but a test calls it.
/// </summary>
public sealed class PaymentReconciliationCandidateReader(TheBhaDbContext dbContext) : IPaymentReconciliationCandidateReader
{
    public Task<PaymentReconciliationCandidate?> FindAsync(Guid attemptId, CancellationToken cancellationToken) =>
        dbContext.PaymentAttempts.AsNoTracking().Where(attempt => attempt.Id == attemptId)
            .Select(attempt => new PaymentReconciliationCandidate(attempt.Id, attempt.Provider, attempt.ProviderReference, attempt.Status, attempt.ExpiresAtUtc))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<PaymentReconciliationCandidate>> ReadAsync(DateTimeOffset asOfUtc, PaymentReconciliationCandidateKey? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IPaymentReconciliationCandidateReader.MaxPageSize);

        // The stored expiry is on the microsecond grid, so cutting the instant down to it (never up) keeps both ends exact: E <= t and t < E + 168 h hold for t exactly when they hold for the cut value.
        var asOf = PaymentChargeEvidence.NormalizeInstant(asOfUtc);
        var windowStart = asOf - PaymentChargeTriageRules.Window;

        // Row-value comparison on purpose, and the uuid order is PostgreSQL's (not Guid.CompareTo's): the cursor and the order must be the same comparison.
        var rows = after is null
            ? dbContext.PaymentAttempts.FromSql(
                $"""SELECT * FROM "PaymentAttempts" WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed') AND "ExpiresAtUtc" <= {asOf} AND "ExpiresAtUtc" > {windowStart}""")
            : dbContext.PaymentAttempts.FromSql(
                $"""SELECT * FROM "PaymentAttempts" WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed') AND "ExpiresAtUtc" <= {asOf} AND "ExpiresAtUtc" > {windowStart} AND ("ExpiresAtUtc", "Id") > ({PaymentChargeEvidence.NormalizeInstant(after.ExpiresAtUtc)}, {after.AttemptId})""");

        return await rows.AsNoTracking().OrderBy(attempt => attempt.ExpiresAtUtc).ThenBy(attempt => attempt.Id).Take(limit)
            .Select(attempt => new PaymentReconciliationCandidate(attempt.Id, attempt.Provider, attempt.ProviderReference, attempt.Status, attempt.ExpiresAtUtc))
            .ToListAsync(cancellationToken);
    }
}
