using Microsoft.EntityFrameworkCore;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR17A7D: the values a provider lookup of ONE attempt needs, read from the SAME committed row: the amount the attempt asks for (<c>PayableAmount</c>, whole VND) and the transaction date stored with its checkout link
/// (<c>CheckoutTransactionDate</c>, 14 digits, exactly as it was stored; null when the attempt has no stored session). BHA-CHECKOUT-001-PR17A8C adds <c>ProviderMerchant</c>, the merchant bound to the attempt in Tx A (null for an attempt that has none), from the same row too.
/// <see cref="object.ToString"/> prints no member.
/// </summary>
public sealed record PaymentAttemptQuerySession(long PayableAmount, string? CheckoutTransactionDate, string? ProviderMerchant = null)
{
    private bool PrintMembers(System.Text.StringBuilder builder) => false;
}

/// <summary>A narrow, read-only view of one attempt for a provider lookup. A single finished read: no transaction or lock stays open when it returns.</summary>
public interface IPaymentAttemptQuerySessionReader
{
    /// <summary>The attempt that owns exactly this <c>(Provider, ProviderReference)</c> (no case folding, no trimming), or null when there is none, which also covers an attempt of another provider.</summary>
    Task<PaymentAttemptQuerySession?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken);
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A7D: one untracked projection of <c>PayableAmount</c>, <c>CheckoutTransactionDate</c> and (A8C) <c>ProviderMerchant</c> by the unique <c>(Provider, ProviderReference)</c>, in one statement (so both come from one row). No transaction, no lock, no write, no clock;
/// <c>IPaymentAttemptSnapshotReader</c> and its callers are untouched. Public because the test assembly has no access to internals; nothing registers it.
/// </summary>
public sealed class PaymentAttemptQuerySessionReader(TheBhaDbContext dbContext) : IPaymentAttemptQuerySessionReader
{
    public Task<PaymentAttemptQuerySession?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken) =>
        dbContext.PaymentAttempts.AsNoTracking()
            .Where(attempt => attempt.Provider == provider && attempt.ProviderReference == providerReference)
            .Select(attempt => new PaymentAttemptQuerySession(attempt.PayableAmount, attempt.CheckoutTransactionDate, attempt.ProviderMerchant))
            .FirstOrDefaultAsync(cancellationToken);
}
