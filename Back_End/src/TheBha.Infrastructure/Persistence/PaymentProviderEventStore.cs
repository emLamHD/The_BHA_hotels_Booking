using Microsoft.EntityFrameworkCore;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR16A: one <c>Add</c> and one <c>SaveChanges</c> (its own transaction commits before this returns), no advisory lock: the unique <c>(Provider, ProviderEventId)</c> index is the only guard. A unique violation of exactly that
/// index is a duplicate only after the committed row is read back (PostgreSQL raises it once the other writer has committed); any other error, including a unique violation of another constraint, is not recovered. It is public because the
/// test assembly has no access to internals; nothing registers it.
/// </summary>
public sealed class PaymentProviderEventStore(TheBhaDbContext dbContext) : IPaymentProviderEventStore, IPaymentInboxReader
{
    private const string UniqueEventIndex = "IX_PaymentProviderEvents_Provider_ProviderEventId";

    public async Task<PaymentInboxStoredEvent?> TryRecordReceivedAsync(string provider, string providerEventId, string providerReference, string payloadHash, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken)
    {
        dbContext.PaymentProviderEvents.Add(new PaymentProviderEvent(Guid.NewGuid(), provider, providerEventId, true, payloadHash, receivedAtUtc, providerReference));
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: UniqueEventIndex })
        {
            dbContext.ChangeTracker.Clear();
            // Only the hash and the reference of the committed row leave here, so the caller can tell a replay of the same notification from a different one under the same key.
            var committed = await dbContext.PaymentProviderEvents.AsNoTracking().Where(row => row.Provider == provider && row.ProviderEventId == providerEventId)
                .Select(row => new PaymentInboxStoredEvent(row.PayloadHash, row.ProviderReference)).FirstOrDefaultAsync(cancellationToken);
            if (committed is not null)
            {
                return committed;
            }

            throw;
        }
    }

    public async Task<PaymentInboxKey?> ReadUpperBoundAsync(CancellationToken cancellationToken) =>
        await Received().OrderByDescending(row => row.ReceivedAtUtc).ThenByDescending(row => row.Id)
            .Select(row => new PaymentInboxKey(row.ReceivedAtUtc, row.Id)).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<PaymentInboxEntry>> ReadReceivedAsync(PaymentInboxKey? after, PaymentInboxKey bound, int limit, CancellationToken cancellationToken)
    {
        // Row-value comparison on purpose: PostgreSQL turns "(ReceivedAtUtc, Id) > cursor" into an index range, where the equivalent OR form is only a filter that reads the whole partial index (IX_PaymentProviderEvents_ReceivedAtUtc_Id_Received).
        // Same predicate as Received(), spelled the way the index states it. Both bounds are inclusive of the sweep bound and exclusive of the cursor, and Guid order is PostgreSQL's uuid order.
        var rows = after is null
            ? dbContext.PaymentProviderEvents.FromSql(
                $"""SELECT * FROM "PaymentProviderEvents" WHERE "ProcessingStatus" = 'Received' AND "SignatureValid" AND ("ReceivedAtUtc", "Id") <= ({bound.ReceivedAtUtc}, {bound.Id})""")
            : dbContext.PaymentProviderEvents.FromSql(
                $"""SELECT * FROM "PaymentProviderEvents" WHERE "ProcessingStatus" = 'Received' AND "SignatureValid" AND ("ReceivedAtUtc", "Id") > ({after.ReceivedAtUtc}, {after.Id}) AND ("ReceivedAtUtc", "Id") <= ({bound.ReceivedAtUtc}, {bound.Id})""");

        // One finished read: the connection is back in the pool when this returns, so nothing is open while the caller then asks the provider.
        return await rows.AsNoTracking().OrderBy(row => row.ReceivedAtUtc).ThenBy(row => row.Id).Take(limit)
            .Select(row => new PaymentInboxEntry(row.Id, row.Provider, row.ProviderEventId, row.ProviderReference, row.ReceivedAtUtc))
            .ToListAsync(cancellationToken);
    }

    private IQueryable<PaymentProviderEvent> Received() =>
        dbContext.PaymentProviderEvents.AsNoTracking().Where(row => row.ProcessingStatus == PaymentEventProcessingStatus.Received && row.SignatureValid);
}
