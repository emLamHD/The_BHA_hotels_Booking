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

    public async Task<bool> TryRecordReceivedAsync(string provider, string providerEventId, string providerReference, string payloadHash, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken)
    {
        dbContext.PaymentProviderEvents.Add(new PaymentProviderEvent(Guid.NewGuid(), provider, providerEventId, true, payloadHash, receivedAtUtc, providerReference));
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: UniqueEventIndex })
        {
            dbContext.ChangeTracker.Clear();
            if (await dbContext.PaymentProviderEvents.AsNoTracking().AnyAsync(row => row.Provider == provider && row.ProviderEventId == providerEventId, cancellationToken))
            {
                return false;
            }

            throw;
        }
    }

    public async Task<PaymentInboxKey?> ReadUpperBoundAsync(CancellationToken cancellationToken) =>
        await Received().OrderByDescending(row => row.ReceivedAtUtc).ThenByDescending(row => row.Id)
            .Select(row => new PaymentInboxKey(row.ReceivedAtUtc, row.Id)).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<PaymentInboxEntry>> ReadReceivedAsync(PaymentInboxKey? after, PaymentInboxKey bound, int limit, CancellationToken cancellationToken)
    {
        var query = Received().Where(row => row.ReceivedAtUtc < bound.ReceivedAtUtc || (row.ReceivedAtUtc == bound.ReceivedAtUtc && row.Id.CompareTo(bound.Id) <= 0));
        if (after is not null)
        {
            query = query.Where(row => row.ReceivedAtUtc > after.ReceivedAtUtc || (row.ReceivedAtUtc == after.ReceivedAtUtc && row.Id.CompareTo(after.Id) > 0));
        }

        // One finished read: the connection is back in the pool when this returns, so nothing is open while the caller then asks the provider.
        return await query.OrderBy(row => row.ReceivedAtUtc).ThenBy(row => row.Id).Take(limit)
            .Select(row => new PaymentInboxEntry(row.Id, row.Provider, row.ProviderEventId, row.ProviderReference, row.ReceivedAtUtc))
            .ToListAsync(cancellationToken);
    }

    private IQueryable<PaymentProviderEvent> Received() =>
        dbContext.PaymentProviderEvents.AsNoTracking().Where(row => row.ProcessingStatus == PaymentEventProcessingStatus.Received && row.SignatureValid);
}
