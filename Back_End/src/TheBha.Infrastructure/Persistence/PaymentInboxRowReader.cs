using Microsoft.EntityFrameworkCore;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-4: the part of ONE committed inbox row an observation needs, as the row holds it: no body, no signature, no attempt. <see cref="ProviderReference"/> is null on a row written before it was kept. BHA-CHECKOUT-001-PR17A9-5: <see cref="Source"/> is the source the writer proved, as stored (null for every other row). <see cref="object.ToString"/> prints no member.
/// </summary>
public sealed record PaymentInboxRow(Guid Id, string Provider, string ProviderEventId, string PayloadHash, bool SignatureValid, PaymentEventProcessingStatus ProcessingStatus, string? ProviderReference, PaymentProviderEventSource? Source)
{
    private bool PrintMembers(System.Text.StringBuilder builder) => false;
}

/// <summary>A narrow, read-only view of one inbox row by its id. A single finished read: no transaction or lock stays open when it returns.</summary>
public interface IPaymentInboxRowReader
{
    /// <summary>The committed row with exactly this id, whatever its status, or null when there is none. It claims nothing, scans nothing and changes nothing.</summary>
    Task<PaymentInboxRow?> FindAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-4: one untracked projection of one <c>PaymentProviderEvents</c> row by its primary key, in one statement. No transaction, no lock, no write, no clock; <see cref="PaymentProviderEventStore"/> and the recovery reader are untouched.
/// Public because the test assembly has no access to internals; nothing registers it.
/// </summary>
public sealed class PaymentInboxRowReader(TheBhaDbContext dbContext) : IPaymentInboxRowReader
{
    public Task<PaymentInboxRow?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.PaymentProviderEvents.AsNoTracking().Where(row => row.Id == id)
            .Select(row => new PaymentInboxRow(row.Id, row.Provider, row.ProviderEventId, row.PayloadHash, row.SignatureValid, row.ProcessingStatus, row.ProviderReference, row.Source))
            .FirstOrDefaultAsync(cancellationToken);
}
