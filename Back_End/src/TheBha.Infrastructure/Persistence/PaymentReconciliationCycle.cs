using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// What the CALLER keeps between two cycles, in memory: where the scan pass stands (null: no pass is in progress, the next scan starts one), the retries that are active, and the candidates whose retries are used up in this pass (the "exhausted" marks, which only stop a candidate
/// being given fresh retries inside the same pass). An attempt holds at most one slot, active or exhausted, and the two together are at most <see cref="MaxSlots"/>. The state is immutable: the constructor copies what it is given, the lists cannot be changed through the state,
/// and every transition returns a new state and leaves this one as it was.
/// </summary>
public sealed class PaymentReconciliationCycleState
{
    /// <summary>The most slots, active and exhausted together; a state built over it is refused (nothing is trimmed). At the cap a candidate that has no slot is not admitted (it is counted as rejected); a slot that exists is still updated, replaced and cleared.</summary>
    public const int MaxSlots = 200;

    public static PaymentReconciliationCycleState Empty { get; } = new(null, [], []);

    public PaymentReconciliationCycleState(
        PaymentReconciliationScanContinuation? continuation, IEnumerable<PaymentReconciliationRetryItem> retries, IEnumerable<PaymentReconciliationCandidate> exhausted)
    {
        ArgumentNullException.ThrowIfNull(retries);
        ArgumentNullException.ThrowIfNull(exhausted);
        var active = retries.ToArray();
        var marks = exhausted.ToArray();
        if (active.Any(item => item is null) || marks.Any(candidate => candidate is null) ||
            active.Select(item => item.AttemptId).Concat(marks.Select(candidate => candidate.AttemptId)).Distinct().Count() != active.Length + marks.Length)
        {
            throw new ArgumentException("An attempt holds one slot, active or exhausted.");
        }

        if (active.Length + marks.Length > MaxSlots)
        {
            throw new ArgumentException($"A cycle state holds at most {MaxSlots} slots, active and exhausted together.");
        }

        Continuation = continuation;
        Retries = Array.AsReadOnly(active);
        Exhausted = Array.AsReadOnly(marks);
    }

    public PaymentReconciliationScanContinuation? Continuation { get; }

    public IReadOnlyList<PaymentReconciliationRetryItem> Retries { get; }

    public IReadOnlyList<PaymentReconciliationCandidate> Exhausted { get; }

    public int Slots => Retries.Count + Exhausted.Count;

    public PaymentReconciliationCycleState WithContinuation(PaymentReconciliationScanContinuation? continuation) => new(continuation, Retries, Exhausted);

    /// <summary>The end of a pass: the exhausted marks go (the next pass may give those candidates retries again); the active retries stay.</summary>
    public PaymentReconciliationCycleState WithoutExhausted() => new(Continuation, Retries, []);

    /// <summary>Drops the slots whose attempt is out of the window (<c>ExpiresAtUtc + Window &lt;= now</c>): nothing more can be asked of them.</summary>
    public PaymentReconciliationCycleState Prune(DateTimeOffset nowUtc) =>
        new(Continuation, Retries.Where(item => Open(item.Candidate, nowUtc)), Exhausted.Where(candidate => Open(candidate, nowUtc)));

    private static bool Open(PaymentReconciliationCandidate candidate, DateTimeOffset nowUtc) => nowUtc < candidate.ExpiresAtUtc + PaymentChargeTriageRules.Window;

    /// <summary>What the retry phase finished: the next item replaces the item, an outcome that ends it removes it, and one whose retries ran out becomes an exhausted mark of the same candidate. An item the phase did not finish is left as it is.</summary>
    public PaymentReconciliationCycleState Apply(PaymentReconciliationRetryPhaseResult retry)
    {
        ArgumentNullException.ThrowIfNull(retry);
        var active = Retries.ToList();
        var marks = Exhausted.ToList();
        foreach (var update in retry.Updates)
        {
            var at = active.FindIndex(item => item.AttemptId == update.Item.AttemptId);
            if (at < 0)
            {
                throw new ArgumentException("The retry phase answered for an attempt that has no active retry.", nameof(retry));
            }

            if (update.Next is { } next)
            {
                active[at] = next;
            }
            else
            {
                active.RemoveAt(at);
                if (update.Exhausted)
                {
                    marks.Add(update.Item.Candidate);
                }
            }
        }

        return new(Continuation, active, marks);
    }

    /// <summary>
    /// The slot an item the retry phase faulted on is put off: when an active slot is still EXACTLY <paramref name="faulted"/> its due time becomes the later of its own and <paramref name="notBeforeUtc"/>; candidate, group, counter and place are kept. Anything else (no such slot,
    /// or one the scan changed meanwhile) leaves the state as it is. No slot is added and no exhausted mark is made.
    /// </summary>
    public PaymentReconciliationCycleState Defer(PaymentReconciliationRetryItem faulted, DateTimeOffset notBeforeUtc)
    {
        ArgumentNullException.ThrowIfNull(faulted);
        var at = Retries.ToList().FindIndex(item => item == faulted);
        if (at < 0 || faulted.DueAtUtc >= notBeforeUtc)
        {
            return this;
        }

        var active = Retries.ToList();
        active[at] = faulted with { DueAtUtc = notBeforeUtc };
        return new(Continuation, active, Exhausted);
    }

    /// <summary>
    /// The entries of finished scan pages, in order. An outcome with no retry removes the slot of that attempt. A candidate with no slot gets a new item with 0 retries done (the scan itself is not a retry), unless the cap is reached (then it is counted as rejected);
    /// a candidate that differs from the one holding the slot (the attempt changed) replaces it, an exhausted mark included, with a new item; an equal candidate keeps its due time and counter and only takes the group of the new outcome, becoming an exhausted
    /// mark when its counter is already past that group's table; an equal candidate that is exhausted keeps its mark.
    /// </summary>
    public (PaymentReconciliationCycleState State, int Rejected) Admit(IEnumerable<PaymentReconciliationPageEntry> entries, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var active = Retries.ToList();
        var marks = Exhausted.ToList();
        var rejected = 0;
        foreach (var (candidate, result) in entries.Select(entry => (entry.Candidate, entry.Result)))
        {
            var at = active.FindIndex(item => item.AttemptId == candidate.AttemptId);
            var marked = marks.FindIndex(mark => mark.AttemptId == candidate.AttemptId);
            if (PaymentReconciliationRetryPolicy.GroupOf(result) is not { } group)
            {
                if (at >= 0)
                {
                    active.RemoveAt(at);
                }

                if (marked >= 0)
                {
                    marks.RemoveAt(marked);
                }
            }
            else if (at < 0 && marked < 0)
            {
                if (active.Count + marks.Count >= MaxSlots)
                {
                    rejected++;
                }
                else
                {
                    active.Add(PaymentReconciliationRetryPolicy.Next(candidate, result, 0, nowUtc)!);
                }
            }
            else if (at >= 0 && active[at].Candidate == candidate)
            {
                if (active[at].RetriesDone >= PaymentReconciliationRetryPolicy.Delays(group).Count)
                {
                    active.RemoveAt(at);
                    marks.Add(candidate);
                }
                else
                {
                    active[at] = active[at] with { Group = group };
                }
            }
            else if (marked >= 0 && marks[marked] == candidate)
            {
                // the same candidate, exhausted in this pass: the mark stays and it is not given retries again
            }
            else if (at >= 0)
            {
                active[at] = PaymentReconciliationRetryPolicy.Next(candidate, result, 0, nowUtc)!;
            }
            else
            {
                marks.RemoveAt(marked);
                active.Add(PaymentReconciliationRetryPolicy.Next(candidate, result, 0, nowUtc)!);
            }
        }

        return (new(Continuation, active, marks), rejected);
    }
}

/// <summary>Why the scan did not run in a cycle: the budget the retry phase left was already used (the hard one is read first).</summary>
public enum PaymentReconciliationCycleScanSkip
{
    SoftBudgetUsed,
    HardBudgetUsed,

    /// <summary>The outage breaker opened in the retry phase: the scan is not started and its continuation and exhausted marks are kept.</summary>
    OutageBreakerOpen
}

/// <summary>
/// What one cycle did: the state to keep (the input state is untouched), what the retry phase did (<see cref="PaymentReconciliationRetryPhaseResult.Failure"/> included), what the scan did, or why it did not run, and how many candidates were not admitted
/// to the retry state because it was full. <see cref="OutageOpened"/> says the cycle's outage breaker was open when the cycle left, whatever ended the phases (it is the pace signal; the end of each phase says what was kept).
/// </summary>
public sealed record PaymentReconciliationCycleResult(
    PaymentReconciliationCycleState State, PaymentReconciliationRetryPhaseResult Retry, PaymentReconciliationScanCycleResult? Scan, PaymentReconciliationCycleScanSkip? ScanSkipped, int RetryRejected, bool OutageOpened = false);

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation, sixth part (scheduler preflight #233 §5 and §6, ADR 0012 D5.3): ONE cycle by a direct call, the two phases in order: the retry-first phase (#236) over the active retries, then one bounded scan cycle (#235, #237) from the
/// continuation. The caller owns the <see cref="PaymentReconciliationCycleState"/> and hands it in; the cycle never changes it and answers with the state to keep. Both phases are measured on one monotonic mark of the same <see cref="TimeProvider"/>: just before each call the time
/// already spent is taken from the soft 120 s and the hard 180 s, and each phase gets what is left (the retry phase still has its own 24 s and 20 items, the scan still at most two page reads and 100 candidates). The scan does not run when, after the retry phase, the caller was
/// cancelled (raised), the hard budget is used or the soft budget is used (the hard one first); the continuation and the exhausted marks are then kept and the retry updates that were accepted are returned. The caller's token goes to both phases as it is; the budgets
/// reach them as durations, not as a token, so a page that finished before the deadline is returned with the cursor the scan contract gives. A deadline is a cooperative cancellation.
/// <para>
/// State. A retry phase that faulted keeps the updates it finished, reports the failure and the scan still runs when it has budget. The item it faulted on (<see cref="PaymentReconciliationRetryPhaseResult.FaultedItem"/>) is put off by <see cref="RetryFaultDeferral"/> from the moment the cycle handles the failure
/// (<see cref="PaymentReconciliationCycleState.Defer"/>, after the updates are applied, whether the scan runs or not): same candidate, group, counter and slot, a later due time, no exhausted mark. The scan does not skip that candidate and does not move its cursor for it. Only entries of scan pages that FINISHED are admitted, in page and entry order (see <see cref="PaymentReconciliationCycleState.Admit"/>);
/// a page that failed or was stopped contributes none and moves no cursor. The slots whose window has ended are dropped before the retry phase and after the scan. A short or empty page ends the pass: its entries are handled first, then the expired slots are dropped, the exhausted
/// marks are cleared, the active retries stay and the continuation is null. The <c>AsOfUtc</c> of a pass is read on the clock when a call starts the scan of a NEW pass, and kept by the continuation for every later call; a scan that did not run, or stopped before its first page,
/// leaves the continuation as it was. A cancellation of the caller is raised (it wins when a budget ends at the same time): the caller keeps the state it handed in, what a lookup committed stays, and the replay goes through the lookup and the idempotent money path. Nothing here
/// is a host, a timer, a lease, a registration or a stored state, and nothing calls it but tests.
/// </para>
/// <para>
/// Outage. One <see cref="PaymentReconciliationOutageBreaker"/> is made for each cycle and shared by both phases, so its count runs through the retry answers and on into the scan, for each provider. When it opens, no lookup of this cycle starts: in the retry phase the update that opened it is kept with those before it
/// and the items not run are untouched, the scan is not started (<see cref="PaymentReconciliationCycleScanSkip.OutageBreakerOpen"/>, the continuation and the exhausted marks stay); in the scan the prefix is admitted like any finished page, the continuation is the last candidate handled with the same <c>AsOfUtc</c>,
/// and the pass is not closed (the exhausted marks stay). <see cref="PaymentReconciliationCycleResult.OutageOpened"/> is true whenever the breaker is open when the cycle leaves, whatever else ended the phases. The next cycle has a new breaker.
/// </para>
/// </summary>
public sealed class PaymentReconciliationCycle(PaymentReconciliationRetryFirstPhase retryFirst, PaymentReconciliationScanCycle scan, TimeProvider clock)
{
    public static readonly TimeSpan SoftBudget = TimeSpan.FromSeconds(120);

    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(180);

    /// <summary>How long an item is put off after the retry phase faulted on it (an unexpected failure, not an outcome of the lookup: those follow the retry tables).</summary>
    public static readonly TimeSpan RetryFaultDeferral = TimeSpan.FromMinutes(10);

    public async Task<PaymentReconciliationCycleResult> RunAsync(PaymentReconciliationCycleState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        cancellationToken.ThrowIfCancellationRequested();
        var begun = clock.GetTimestamp();
        var breaker = new PaymentReconciliationOutageBreaker(); // one counter for this cycle, shared by both phases; the next cycle makes its own

        var working = state.Prune(clock.GetUtcNow());
        var spent = clock.GetElapsedTime(begun);
        var retry = await retryFirst.RunAsync([.. working.Retries], SoftBudget - spent, Deadline - spent, cancellationToken, breaker);
        working = working.Apply(retry);

        cancellationToken.ThrowIfCancellationRequested();
        if (retry.FaultedItem is { } faulted)
        {
            working = working.Defer(faulted, clock.GetUtcNow() + RetryFaultDeferral);
        }

        if (breaker.IsOpen)
        {
            return new(working, retry, null, PaymentReconciliationCycleScanSkip.OutageBreakerOpen, 0, true);
        }

        spent = clock.GetElapsedTime(begun);
        if (spent >= Deadline || spent >= SoftBudget)
        {
            return new(working, retry, null, spent >= Deadline ? PaymentReconciliationCycleScanSkip.HardBudgetUsed : PaymentReconciliationCycleScanSkip.SoftBudgetUsed, 0);
        }

        var start = working.Continuation ?? new PaymentReconciliationScanContinuation(clock.GetUtcNow(), null);
        spent = clock.GetElapsedTime(begun);
        var result = await scan.RunAsync(start, SoftBudget - spent, Deadline - spent, cancellationToken, breaker);
        cancellationToken.ThrowIfCancellationRequested();

        var nowUtc = clock.GetUtcNow();
        var (admitted, rejected) = working.Admit(result.Pages.SelectMany(page => page.Entries), nowUtc);
        // No page and no failure: the scan stopped before its first page, so a pass that has not begun has not taken its AsOfUtc.
        var next = admitted.Prune(nowUtc).WithContinuation(result.Pages.Count == 0 && result.Failure is null ? working.Continuation : result.Continuation);
        return new(result.End == PaymentReconciliationScanCycleEnd.PassFinished ? next.WithoutExhausted() : next, retry, result, null, rejected, breaker.IsOpen);
    }
}
