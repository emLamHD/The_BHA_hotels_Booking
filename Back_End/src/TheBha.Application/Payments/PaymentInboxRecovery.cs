using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>A row's place in the inbox order <c>(ReceivedAtUtc, Id)</c>.</summary>
public sealed record PaymentInboxKey(DateTimeOffset ReceivedAtUtc, Guid Id);

/// <summary>
/// Where ONE sweep has got to: the upper bound fixed when that sweep started (<see cref="Bound"/>) and where its last page stopped (<see cref="After"/>). It is only good for continuing the sweep it came from; it is never a checkpoint, and a finished
/// sweep hands none back.
/// </summary>
public sealed record PaymentInboxCursor(PaymentInboxKey Bound, PaymentInboxKey After);

/// <summary>The part of a Received inbox row a lookup needs. The reference is null on a row written before it was kept.</summary>
public sealed record PaymentInboxEntry(Guid Id, string Provider, string ProviderEventId, string? ProviderReference, DateTimeOffset ReceivedAtUtc);

/// <summary>Reads the authenticated, still <see cref="PaymentEventProcessingStatus.Received"/> inbox rows, oldest first. Each call returns only when its read is finished (no connection, transaction or lock stays open).</summary>
public interface IPaymentInboxReader
{
    /// <summary>The largest key among those rows that is visible now, or null when there is none.</summary>
    Task<PaymentInboxKey?> ReadUpperBoundAsync(CancellationToken cancellationToken);

    /// <summary>At most <paramref name="limit"/> rows with a key greater than <paramref name="after"/> (from the start when null) and not greater than <paramref name="bound"/>, in key order.</summary>
    Task<IReadOnlyList<PaymentInboxEntry>> ReadReceivedAsync(PaymentInboxKey? after, PaymentInboxKey bound, int limit, CancellationToken cancellationToken);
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

/// <summary>
/// The rows of one batch with their outcomes, and one of two answers about the sweep: <see cref="Next"/> is a cursor, so the caller continues THIS sweep with it; or <see cref="Next"/> is null, so the sweep is <see cref="Finished"/> and the
/// next call must start a new one (pass no cursor). Finished means only that the range this sweep fixed at its start was read: it does not say the inbox is processed, and a row that committed behind the cursor meanwhile is read by the next sweep.
/// </summary>
public sealed record PaymentInboxRecoveryBatch(IReadOnlyList<PaymentInboxLookup> Lookups, PaymentInboxCursor? Next)
{
    public bool Finished => Next is null;
}

/// <summary>
/// BHA-CHECKOUT-001-PR16B, S2 §4.6 item 2 without any consequence: after a restart, reads bounded batches of still-Received inbox rows from the database ALONE (not from the request, the intake's memory or a resent notification),
/// and only after each read has finished asks the provider named on each row about the reference stored on it, through <see cref="IPaymentGateway.QueryByReferenceAsync"/>: no transaction and no lock is held at that time.
/// <para>
/// A SWEEP is a run of batches. A call without a cursor starts one: it fixes the upper bound (the largest key visible then) and keeps it for the sweep's pages, so rows that arrive later with a larger key do not stretch the sweep. A call with the
/// cursor of the previous batch continues it. When the bound is reached (or the queue is empty) the batch comes back <see cref="PaymentInboxRecoveryBatch.Finished"/> with no cursor and the next call starts a new sweep from the beginning. A row that
/// commits after a page was read, with a key behind the cursor, is not in the running sweep but is in the next one; the same row, still Received, may be looked up again then. Nothing here is a durable checkpoint.
/// </para>
/// A row without a reference, or without exactly one gateway for its provider, is reported and left as it is; a timeout, a temporary error or another gateway failure ends that row's lookup only, so the batch goes on. The caller's cancellation is
/// honoured and is never turned into an outcome. The lookup is an INPUT for a later slice: nothing is written, no row becomes Processed or Ignored, no attempt, charge, booking or folio is touched, and no meaning (eligible, matching, late) is given
/// to the answer. There is no endpoint, schedule or registration.
/// <para>
/// BHA-CHECKOUT-001-PR16M: <paramref name="lookupTimeout"/> (null by default: nothing changes for a caller that gives none) limits EACH lookup, cooperatively: the gateway is given a token that the limit cancels, and its exit is awaited, so no lookup is left running in
/// the background (an adapter that ignores cancellation is outside this guarantee). When the limit has run out and the caller has not cancelled, the row is <see cref="PaymentInboxLookupOutcome.Unavailable"/> whatever the adapter threw or returned after that, and the
/// batch goes on. When the CALLER has cancelled, that wins over every outcome: the cancellation is raised even if the adapter wrapped it in another exception.
/// </para>
/// </summary>
public sealed class PaymentInboxRecovery(IPaymentInboxReader reader, IEnumerable<IPaymentGateway> gateways, TimeSpan? lookupTimeout = null)
{
    public const int MaxBatchSize = 100;

    /// <summary>The longest limit CancellationTokenSource.CancelAfter accepts (uint.MaxValue - 1 ms). A longer one is refused here, at construction, because CancelAfter would throw inside a lookup's setup, before its try, and fail the whole batch.</summary>
    public static readonly TimeSpan MaxLookupTimeout = TimeSpan.FromTicks(4_294_967_294L * TimeSpan.TicksPerMillisecond);

    private readonly TimeSpan? _lookupTimeout = lookupTimeout is { } limit && (limit <= TimeSpan.Zero || limit > MaxLookupTimeout)
        ? throw new ArgumentOutOfRangeException(nameof(lookupTimeout), "A lookup timeout is positive and at most MaxLookupTimeout, or null for none.")
        : lookupTimeout;

    public async Task<PaymentInboxRecoveryBatch> RecoverAsync(PaymentInboxCursor? sweep, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, MaxBatchSize);

        PaymentInboxKey bound;
        if (sweep is null)
        {
            if (await reader.ReadUpperBoundAsync(cancellationToken) is not { } start)
            {
                return new PaymentInboxRecoveryBatch([], null); // nothing to sweep: finished
            }

            bound = start;
        }
        else
        {
            bound = sweep.Bound;
        }

        var entries = await reader.ReadReceivedAsync(sweep?.After, bound, batchSize, cancellationToken);
        var lookups = new List<PaymentInboxLookup>(entries.Count);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lookups.Add(await LookupAsync(entry, cancellationToken));
        }

        var last = entries.Count == 0 ? null : new PaymentInboxKey(entries[^1].ReceivedAtUtc, entries[^1].Id);
        var finished = last is null || entries.Count < batchSize || last == bound;
        return new PaymentInboxRecoveryBatch(lookups, finished ? null : new PaymentInboxCursor(bound, last!));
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

        // With no limit the path below is the baseline's. With one, W3's order is applied once the adapter has ended, whether it answered or threw: the caller's cancellation, then only the limit having run out (Unavailable), then the usual classification.
        using var limit = _lookupTimeout is { } timeout ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        limit?.CancelAfter(_lookupTimeout!.Value);
        try
        {
            var status = await matching[0].QueryByReferenceAsync(reference, limit?.Token ?? cancellationToken);
            if (limit is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (limit.IsCancellationRequested)
                {
                    return new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.Unavailable); // an answer that came after the limit is not trusted
                }
            }

            return status is null ? new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.Failed) : new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.Looked, status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (limit is not null && cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested(); // the caller's cancellation wins, even when the adapter wrapped it
            throw;
        }
        catch (Exception) when (limit is { IsCancellationRequested: true })
        {
            return new PaymentInboxLookup(entry, PaymentInboxLookupOutcome.Unavailable);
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
