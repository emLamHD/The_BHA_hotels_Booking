using Microsoft.EntityFrameworkCore;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-5: what a committed inbox row says about itself, read back after a unique violation: its hash, its reference and the source the writer proved (null for a row written by any other path). Nothing else of the row leaves the store.
/// </summary>
public sealed record PaymentInboxCommittedEvent(string PayloadHash, string? ProviderReference, PaymentProviderEventSource? Source);

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-5: the ONE write that gives an inbox row a source. It takes the evidence the bound-merchant authenticator returned (nothing outside the assembly can make one) and refuses any that is not <see cref="VnpayIpnRelation.BoundMerchantMatched"/>; the source is
/// <see cref="PaymentProviderEventSource.VnpayAuthenticatedIpn"/> and cannot be chosen by the caller, a request or a raw query. Every other writer of the inbox uses <see cref="IPaymentProviderEventStore"/> and leaves the source null.
/// </summary>
public interface IPaymentAuthenticatedIpnInbox
{
    /// <summary>Writes one <see cref="PaymentEventProcessingStatus.Received"/> row, with event id, digest and reference of the evidence AND the source, in the one INSERT, and commits it. Returns null for the new row; only when a committed row already has the key, that row's hash, reference and source, read back after its commit. Any other failure is thrown.</summary>
    Task<PaymentInboxCommittedEvent?> TryRecordAuthenticatedIpnAsync(string provider, VnpayIpnAuthenticEvidence evidence, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken);
}

/// <summary>
/// BHA-CHECKOUT-001-PR16A: one <c>Add</c> and one <c>SaveChanges</c> (its own transaction commits before this returns), no advisory lock: the unique <c>(Provider, ProviderEventId)</c> index is the only guard. A unique violation of exactly that
/// index is a duplicate only after the committed row is read back (PostgreSQL raises it once the other writer has committed); any other error, including a unique violation of another constraint, is not recovered. It is public because the
/// test assembly has no access to internals; nothing registers it. BHA-CHECKOUT-001-PR17A9-5: both writes go through one private insert, so the insert and the read-back after the unique violation exist once; the generic write leaves the source null and
/// <see cref="TryRecordAuthenticatedIpnAsync"/> is the only one that sets it.
/// </summary>
public sealed class PaymentProviderEventStore(TheBhaDbContext dbContext) : IPaymentProviderEventStore, IPaymentAuthenticatedIpnInbox, IPaymentInboxReader
{
    private const string UniqueEventIndex = "IX_PaymentProviderEvents_Provider_ProviderEventId";

    public async Task<PaymentInboxStoredEvent?> TryRecordReceivedAsync(string provider, string providerEventId, string providerReference, string payloadHash, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken)
    {
        var committed = await RecordAsync(provider, providerEventId, providerReference, payloadHash, receivedAtUtc, null, cancellationToken);
        return committed is null ? null : new PaymentInboxStoredEvent(committed.PayloadHash, committed.ProviderReference);
    }

    public Task<PaymentInboxCommittedEvent?> TryRecordAuthenticatedIpnAsync(string provider, VnpayIpnAuthenticEvidence evidence, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (evidence.Relation != VnpayIpnRelation.BoundMerchantMatched)
        {
            throw new ArgumentException("Only a callback that matched the merchant bound to an attempt is kept in the inbox.", nameof(evidence));
        }

        return RecordAsync(provider, evidence.ProviderEventId, evidence.ProviderReference, evidence.PayloadHash, receivedAtUtc, PaymentProviderEventSource.VnpayAuthenticatedIpn, cancellationToken);
    }

    private async Task<PaymentInboxCommittedEvent?> RecordAsync(string provider, string providerEventId, string providerReference, string payloadHash, DateTimeOffset receivedAtUtc, PaymentProviderEventSource? source, CancellationToken cancellationToken)
    {
        var row = new PaymentProviderEvent(Guid.NewGuid(), provider, providerEventId, true, payloadHash, receivedAtUtc, providerReference);
        dbContext.PaymentProviderEvents.Add(row);
        if (source is { } stamped)
        {
            // The entity takes no source from a caller; the one dedicated write stamps its constant on the mapped property, so it goes out in this same INSERT.
            dbContext.Entry(row).Property(e => e.Source).CurrentValue = stamped;
        }

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: UniqueEventIndex })
        {
            dbContext.ChangeTracker.Clear();
            // Only the hash, the reference and the source of the committed row leave here, so the caller can tell a replay of the same notification from a different one under the same key.
            var committed = await dbContext.PaymentProviderEvents.AsNoTracking().Where(row => row.Provider == provider && row.ProviderEventId == providerEventId)
                .Select(row => new PaymentInboxCommittedEvent(row.PayloadHash, row.ProviderReference, row.Source)).FirstOrDefaultAsync(cancellationToken);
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
