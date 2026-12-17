using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>Which table of delays an item of the retry list follows: the outcome that put it there.</summary>
public enum PaymentReconciliationRetryGroup
{
    /// <summary>The provider answered and a step of the money path could not decide (<c>Processed</c> with a <c>RetryLater</c> entry). Due before the others.</summary>
    RetryLater,

    /// <summary>A timeout, a temporary error or an answer the adapter cannot judge.</summary>
    Unavailable,

    /// <summary>The gateway failed in another way or gave no answer.</summary>
    Failed
}

/// <summary>
/// One entry of the retry list, which the CALLER owns (in memory) and hands to the phase: the candidate exactly as the page read it (the identity the single lookup compares), the group that put it there, when it is due and how many retries have FINISHED.
/// The scan itself puts an item in with <see cref="RetriesDone"/> 0.
/// </summary>
public sealed record PaymentReconciliationRetryItem(PaymentReconciliationCandidate Candidate, PaymentReconciliationRetryGroup Group, DateTimeOffset DueAtUtc, int RetriesDone)
{
    public Guid AttemptId => Candidate.AttemptId;
}

/// <summary>
/// BHA-CHECKOUT-001 retry-first policy (scheduler preflight #233 §6): which outcomes are asked again, after how long, how many times, and in what order. A pure function of the outcome and of the retries already finished: nothing here reads a clock or a store.
/// One counter serves an item whatever outcome it comes back with; the table that picks the next delay is the NEW outcome's, indexed by that counter, and the end of the table is the end of the retries.
/// </summary>
public static class PaymentReconciliationRetryPolicy
{
    /// <summary>The most items one phase runs.</summary>
    public const int MaxItemsPerPhase = 20;

    private static readonly TimeSpan[] RetryLaterDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];
    private static readonly TimeSpan[] UnavailableDelays = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];
    private static readonly TimeSpan[] FailedDelays = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    public static IReadOnlyList<TimeSpan> Delays(PaymentReconciliationRetryGroup group) =>
        group switch
        {
            PaymentReconciliationRetryGroup.RetryLater => RetryLaterDelays,
            PaymentReconciliationRetryGroup.Unavailable => UnavailableDelays,
            _ => FailedDelays
        };

    /// <summary>The group an outcome belongs to, or null when the item is finished (no gateway, every skip, a window that ended, a <c>Processed</c> with no <c>RetryLater</c> entry).</summary>
    public static PaymentReconciliationRetryGroup? GroupOf(PaymentReconciliationLookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Outcome switch
        {
            PaymentReconciliationLookupOutcome.Unavailable => PaymentReconciliationRetryGroup.Unavailable,
            PaymentReconciliationLookupOutcome.Failed => PaymentReconciliationRetryGroup.Failed,
            PaymentReconciliationLookupOutcome.Processed when result.Processing?.Entries.Any(entry => entry.Status == PaymentChargeProcessingStatus.RetryLater) == true => PaymentReconciliationRetryGroup.RetryLater,
            _ => null
        };
    }

    /// <summary>
    /// The item to keep after <paramref name="result"/> (null: done, or no retries left). <paramref name="retriesDone"/> counts the retries that have finished, the one that gave this result included (0 for a result of the main scan); the delay runs from
    /// <paramref name="nowUtc"/>, the moment the result is handled.
    /// </summary>
    public static PaymentReconciliationRetryItem? Next(PaymentReconciliationCandidate candidate, PaymentReconciliationLookupResult result, int retriesDone, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentOutOfRangeException.ThrowIfNegative(retriesDone);
        if (GroupOf(result) is not { } group)
        {
            return null;
        }

        var delays = Delays(group);
        return retriesDone < delays.Count ? new PaymentReconciliationRetryItem(candidate, group, nowUtc + delays[retriesDone], retriesDone) : null;
    }
}

/// <summary>What the phase did with one item: the item as it was handed in, what the single lookup said, and the item to put in its place (null: the caller drops it, because it is done or has no retries left).</summary>
public sealed record PaymentReconciliationRetryUpdate(PaymentReconciliationRetryItem Item, PaymentReconciliationLookupResult Result, PaymentReconciliationRetryItem? Next)
{
    /// <summary>The outcome would be asked again but the retries are used up.</summary>
    public bool Exhausted => Next is null && PaymentReconciliationRetryPolicy.GroupOf(Result) is not null;
}

public enum PaymentReconciliationRetryPhaseEnd
{
    /// <summary>Every due item (at most the cap) was run, or none was due.</summary>
    Completed,

    /// <summary>The cap of items ran and more were due; they keep their due time and counter.</summary>
    CapReached,

    /// <summary>The phase's own 24 s stopped it: no new item, or the running one asked to stop.</summary>
    PhaseBudgetUsed,

    /// <summary>The parent's remaining budget (tighter than the phase's own) stopped it in the same way.</summary>
    ParentBudgetUsed,

    /// <summary>The outage breaker of the cycle opened on the answer of the last update (or was open already): no further item is started, the items not run keep their due time and counter, and the caller does not start the scan.</summary>
    OutageBreakerOpened,

    /// <summary>An item failed with something that is neither the caller's cancellation nor a budget (making its scope, resolving the lookup, the lookup, releasing the scope). <see cref="PaymentReconciliationRetryPhaseResult.Failure"/> is that exception and
    /// <see cref="PaymentReconciliationRetryPhaseResult.FaultedItem"/> the item; that item is not in the updates, it and the later ones were not changed, and nothing was retried inline.</summary>
    Faulted
}

/// <summary>
/// What one phase did: the items it FINISHED asking, in the order run, with the change to make to each; the reason it stopped; the failure when there was one. Items not in <see cref="Updates"/> are as they were.
/// <see cref="FaultedItem"/> is set only with <see cref="PaymentReconciliationRetryPhaseEnd.Faulted"/>: the item, exactly as it was handed in, that was being handled when the unexpected failure came. It is never one of the updates and never counted by the outage breaker;
/// what to do with it (the cycle puts it off) is the caller's.
/// </summary>
public sealed record PaymentReconciliationRetryPhaseResult(
    PaymentReconciliationRetryPhaseEnd End, IReadOnlyList<PaymentReconciliationRetryUpdate> Updates, Exception? Failure = null, PaymentReconciliationRetryItem? FaultedItem = null);

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation, fifth part (scheduler preflight #233 §6, ADR 0012 D5.3): the RETRY-FIRST phase of one cycle, as a single call. The caller hands in the retry list it owns; the phase runs the due items one after the other, at most
/// <see cref="PaymentReconciliationRetryPolicy.MaxItemsPerPhase"/>, in the order <c>RetryLater</c> before the others, then due time, then attempt id, each item ONCE and each in a scope of its own (resolved from it: <see cref="PaymentReconciliationLookup"/>), by the single
/// lookup that reads the attempt again and checks identity, status and window against the clock now. It returns what became of each finished item and the item to put in its place; the caller applies that. The list, its capacity, how pages of the scan feed it and its
/// clearing when a pass changes are the integration slice's; the phase knows no cursor and no <c>AsOfUtc</c> and is independent of <see cref="PaymentReconciliationScanCycle"/>.
/// <para>
/// A retry counts only when it came back with a result, its scope was released AND the hard deadline had not passed when its result was handled: the counter of that item goes up by one and the next delay is chosen from the new outcome. A retry that was stopped
/// (the budget, the caller), came back after the hard deadline or failed counts for nothing: the item keeps its due time and counter and is replayed by a later phase, which the idempotent money path makes safe. A failure other than a cancellation or a budget ends the phase with the exception
/// reported, the item named as <see cref="PaymentReconciliationRetryPhaseResult.FaultedItem"/> and nothing retried inline. A failure that comes once the hard deadline has been reached (a timer that has not reported yet included) is a budget stop, not a fault.
/// </para>
/// <para>
/// Time. "Due" is read once on <see cref="TimeProvider.GetUtcNow"/> when the phase starts, and the next delay runs from the moment a result is handled; the budgets are measured on the monotonic <see cref="TimeProvider.GetTimestamp"/>. The phase has its own
/// <see cref="PhaseDeadline"/> (24 s from its start: no item is started at or after it and the running one is asked to stop) and obeys the budget the parent has left: it starts nothing once the parent's remaining soft budget is used and asks the running item to stop
/// when the parent's remaining hard budget is used. Both are cooperative cancellations through a token linked to the caller's: the phase waits for the running lookup and its scope to leave, so a lookup that is slow to answer its token (its own provider timeout, a commit in
/// progress) overruns the budget by that much and no more, and an answer that comes back at or after the hard deadline (the smaller of the 24 s and the parent's remaining hard budget, read on the monotonic clock, so a timer that has not reported yet changes nothing) is not accepted: the item is left out
/// of the result with its due time and counter. The parent's soft budget never discards an answer. A cancellation of the CALLER is raised and wins when a budget comes with it. Nothing here is a host, a timer, a registration or a store.
/// </para>
/// </summary>
public sealed class PaymentReconciliationRetryFirstPhase(IServiceScopeFactory scopes, TimeProvider clock)
{
    public static readonly TimeSpan PhaseDeadline = TimeSpan.FromSeconds(24);

    /// <param name="breaker">The outage breaker of the cycle (null: none, as before). Each ACCEPTED update (its answer whole, its scope released, the cancellation and the hard deadline checked, the update kept) is taken by it; the one that opens it is the last item run, it is kept with every update before it and the
    /// phase answers <see cref="PaymentReconciliationRetryPhaseEnd.OutageBreakerOpened"/>. An answer that is discarded counts for nothing. A caller cancellation seen at that moment still wins. A breaker that is open already starts no item.</param>
    public async Task<PaymentReconciliationRetryPhaseResult> RunAsync(
        IReadOnlyCollection<PaymentReconciliationRetryItem> items, TimeSpan parentSoftRemaining, TimeSpan parentHardRemaining, CancellationToken cancellationToken,
        PaymentReconciliationOutageBreaker? breaker = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Any(item => item is null) || items.Select(item => item.AttemptId).Distinct().Count() != items.Count)
        {
            throw new ArgumentException("A retry list holds one item for each attempt.", nameof(items));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (breaker is { IsOpen: true })
        {
            return new PaymentReconciliationRetryPhaseResult(PaymentReconciliationRetryPhaseEnd.OutageBreakerOpened, []);
        }

        var begun = clock.GetTimestamp();
        var nowUtc = clock.GetUtcNow();
        var due = items.Where(item => item.DueAtUtc <= nowUtc)
            .OrderBy(item => item.Group == PaymentReconciliationRetryGroup.RetryLater ? 0 : 1).ThenBy(item => item.DueAtUtc).ThenBy(item => item.AttemptId).ToList();
        var batch = due.Take(PaymentReconciliationRetryPolicy.MaxItemsPerPhase).ToList();
        var softIsParents = parentSoftRemaining < PhaseDeadline;
        var hardIsParents = parentHardRemaining < PhaseDeadline;
        var gate = softIsParents ? parentSoftRemaining : PhaseDeadline;
        var hard = hardIsParents ? parentHardRemaining : PhaseDeadline;
        using var budget = new CancellationTokenSource(TimeSpan.FromTicks(Math.Max(hard.Ticks, 0)), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);

        var updates = new List<PaymentReconciliationRetryUpdate>();
        PaymentReconciliationRetryPhaseResult Stopped(bool parents) =>
            new(parents ? PaymentReconciliationRetryPhaseEnd.ParentBudgetUsed : PaymentReconciliationRetryPhaseEnd.PhaseBudgetUsed, updates);

        foreach (var item in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested || clock.GetElapsedTime(begun) >= hard)
            {
                return Stopped(hardIsParents);
            }

            if (clock.GetElapsedTime(begun) >= gate)
            {
                return Stopped(softIsParents);
            }

            PaymentReconciliationLookupResult result;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                result = await scope.ServiceProvider.GetRequiredService<PaymentReconciliationLookup>().ReconcileAsync(item.Candidate, linked.Token);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested(); // the caller's own cancellation, whatever it was wrapped in
                throw;
            }
            catch (Exception) when (budget.IsCancellationRequested || clock.GetElapsedTime(begun) >= hard)
            {
                cancellationToken.ThrowIfCancellationRequested(); // a cancellation of the caller reported while the scope was released still wins
                return Stopped(hardIsParents); // the stopped item counts for nothing: same due time, same counter
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new PaymentReconciliationRetryPhaseResult(PaymentReconciliationRetryPhaseEnd.Faulted, updates, exception, item);
            }

            // The scope is released and the answer is whole: only now can the retry count, and not for a caller that has been cancelled.
            cancellationToken.ThrowIfCancellationRequested();
            var update = new PaymentReconciliationRetryUpdate(item, result, PaymentReconciliationRetryPolicy.Next(item.Candidate, result, item.RetriesDone + 1, clock.GetUtcNow()));

            // An answer that comes back whole after the hard deadline (a lookup that did not answer its token, a scope that took long to leave, a timer that has not reported yet) is no result of this phase: the item keeps its due time and
            // counter, so it is not taken for the end of its retries. Read after the update was worked out, so the budget includes handling the result. The parent's SOFT budget does not come in here: it only keeps a new item from starting.
            if (budget.IsCancellationRequested || clock.GetElapsedTime(begun) >= hard)
            {
                return Stopped(hardIsParents);
            }

            updates.Add(update);
            if (breaker?.Observe(item.Candidate.Provider, result) == true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new PaymentReconciliationRetryPhaseResult(PaymentReconciliationRetryPhaseEnd.OutageBreakerOpened, updates);
            }
        }

        return new PaymentReconciliationRetryPhaseResult(due.Count > batch.Count ? PaymentReconciliationRetryPhaseEnd.CapReached : PaymentReconciliationRetryPhaseEnd.Completed, updates);
    }
}
