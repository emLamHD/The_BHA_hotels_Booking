using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>Where a batch stopped: rows are read in <c>(ReceivedAtUtc, Id)</c> order and the next batch starts strictly after this one.</summary>
public sealed record PaymentInboxCursor(DateTimeOffset ReceivedAtUtc, Guid Id);

/// <summary>The part of a Received inbox row a lookup needs. The reference is null on a row written before it was kept.</summary>
public sealed record PaymentInboxEntry(Guid Id, string Provider, string ProviderEventId, string? ProviderReference, DateTimeOffset ReceivedAtUtc);

/// <summary>Reads the authenticated, still <see cref="PaymentEventProcessingStatus.Received"/> inbox rows, oldest first, and returns only when the read is finished (no connection, transaction or lock stays open).</summary>
public interface IPaymentInboxReader
{
    Task<IReadOnlyList<PaymentInboxEntry>> ReadReceivedAsync(PaymentInboxCursor? after, int limit, CancellationToken cancellationToken);
}

public enum PaymentInboxLookupOutcome
{
    /// <summary>The provider answered; <see cref="PaymentInboxLookup.Status"/> is what it said, uninterpreted.</summary>
    Looked,

    /// <summary>The row carries no reference (written before it was kept). Nothing is guessed.</summary>
    MissingReference,

    /// <summary>No single gateway answers to the row's provider name.</summary>
    NoGateway,

    /// <summary>A timeout, a temporary error or an outcome the adapter cannot judge: ask again later.</summary>
    Unavailable,

    /// <summary>The gateway failed in another way (or gave no answer); the batch goes on without it.</summary>
    Failed
}

/// <summary>One row and what became of its lookup. Nothing about the row changed, whatever the outcome.</summary>
public sealed record PaymentInboxLookup(PaymentInboxEntry Entry, PaymentInboxLookupOutcome Outcome, GatewayReferenceStatus? Status = null);

/// <summary>The rows of one batch with their outcomes, and the cursor to continue from (null when no row was read, i.e. the queue is drained).</summary>
public sealed record PaymentInboxRecoveryBatch(IReadOnlyList<PaymentInboxLookup> Lookups, PaymentInboxCursor? Next);

/// <summary>
/// BHA-CHECKOUT-001-PR16B, S2 §4.6 item 2 without any consequence: after a restart, reads a bounded batch of still-Received inbox rows from the database ALONE (not from the request, the intake's memory or a resent notification),
/// and only after that read has finished asks the provider named on each row about the reference stored on it, through <see cref="IPaymentGateway.QueryByReferenceAsync"/>: no transaction and no lock is held at that time.
/// A row without a reference, or without exactly one gateway for its provider, is reported and left as it is; a timeout, a temporary error or another gateway failure ends that row's lookup only, so the batch goes on, and the cursor
/// moves past every row read. The caller's cancellation is honoured and is never turned into an outcome. The lookup is an INPUT for a later slice: nothing is written, no row becomes Processed or Ignored, no attempt, charge, booking or folio is touched,
/// and no meaning (eligible, matching, late) is given to the answer. There is no endpoint, schedule or registration.
/// </summary>
public sealed class PaymentInboxRecovery(IPaymentInboxReader reader, IEnumerable<IPaymentGateway> gateways)
{
    public const int MaxBatchSize = 100;

    public async Task<PaymentInboxRecoveryBatch> RecoverAsync(PaymentInboxCursor? after, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, MaxBatchSize);

        var entries = await reader.ReadReceivedAsync(after, batchSize, cancellationToken);
        var lookups = new List<PaymentInboxLookup>(entries.Count);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lookups.Add(await LookupAsync(entry, cancellationToken));
        }

        var last = entries.Count == 0 ? null : entries[^1];
        return new PaymentInboxRecoveryBatch(lookups, last is null ? null : new PaymentInboxCursor(last.ReceivedAtUtc, last.Id));
    }

    private async Task<PaymentInboxLookup> LookupAsync(PaymentInboxEntry entry, CancellationToken cancellationToken)
    {
        if (entry.ProviderReference is not { } reference)
        {
            return new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.MissingReference);
        }

        var matching = gateways.Where(gateway => string.Equals(gateway.Provider, entry.Provider, StringComparison.Ordinal)).Take(2).ToList();
        if (matching.Count != 1)
        {
            return new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.NoGateway);
        }

        try
        {
            var status = await matching[0].QueryByReferenceAsync(reference, cancellationToken);
            return status is null ? new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.Failed) : new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.Looked, status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is PaymentGatewayUnavailableException or TimeoutException or OperationCanceledException)
        {
            return new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.Unavailable);
        }
        catch (Exception)
        {
            return new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.Failed);
        }
    }
}
