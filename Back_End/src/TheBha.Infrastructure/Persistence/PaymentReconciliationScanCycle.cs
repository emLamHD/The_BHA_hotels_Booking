using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001 reconciliation scan cycle: the limits of ONE cycle. The defaults are the values of the scheduler preflight (#233 §5) used to prove the cycle on an isolated stack; they are not deployment configuration, not bound to any
/// configuration section and not an SLA. <see cref="PageSize"/> asks the reader for that many candidates (never more than <see cref="MaxCandidates"/> still allowed); a page read counts even when it is empty.
/// </summary>
public sealed record PaymentReconciliationScanCycleOptions
{
    public int PageSize { get; init; } = 50;

    public int MaxPageReads { get; init; } = 2;

    public int MaxCandidates { get; init; } = 100;

    /// <summary>Checked before every page, the first included: once this much monotonic time has passed (or the soft budget a caller passes to <c>RunAsync</c>, when that is shorter), no further page is started. A page that is running is not stopped by it.</summary>
    public TimeSpan SoftBudget { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>Counted from the start of the cycle (or the hard budget a caller passes to <c>RunAsync</c>, when that is shorter): the page running then is asked to stop (cooperatively) through its token, and no page is started at or after it.</summary>
    public TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(180);

    public PaymentReconciliationScanCycleOptions Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(PageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PageSize, IPaymentReconciliationCandidateReader.MaxPageSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPageReads, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxCandidates, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(SoftBudget, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Deadline, SoftBudget);
        return this;
    }
}

/// <summary>
/// Where a scan pass stands, held by the CALLER between cycles: the instant every page of the pass is read as of, and the cursor to read after (null: from the start). A new pass is a new <see cref="AsOfUtc"/> with a null cursor, chosen by the caller.
/// </summary>
public sealed record PaymentReconciliationScanContinuation(DateTimeOffset AsOfUtc, PaymentReconciliationCandidateKey? After);

public enum PaymentReconciliationScanCycleEnd
{
    /// <summary>A page was short or empty: the pass is over. The cycle starts no new one.</summary>
    PassFinished,

    /// <summary>The last page was full and the page reads or the candidates of the cycle are used up. The pass goes on from the continuation.</summary>
    CountBudgetUsed,

    /// <summary>The soft time budget had passed before a page was started (the first page included). The pass goes on from the continuation.</summary>
    SoftBudgetPassed,

    /// <summary>
    /// The deadline had passed: it stopped the page that was running (its candidates committed earlier stay; <see cref="PaymentReconciliationScanCycleResult.Failure"/> is the exception that page ended with), or it had passed before a page was started, or at the moment a full
    /// page came back whole (the page is taken and the next one is not started); <see cref="PaymentReconciliationScanCycleResult.Failure"/> is then null. The pass goes on from the continuation.
    /// </summary>
    DeadlineReached,

    /// <summary>The page failed with something that is neither a cancellation of the caller nor the deadline. <see cref="PaymentReconciliationScanCycleResult.Failure"/> is that exception.</summary>
    PageFaulted,

    /// <summary>
    /// The outage breaker of the cycle opened (or was open when the scan was entered): no further page is started and the pass is NOT over. The last page is the PREFIX the breaker cut (its last entry is the answer that opened it), kept with the pages before it;
    /// the continuation is the key of the last candidate handled, with the same <c>AsOfUtc</c>, so the next call reads the candidates that were read and not asked. No failure.
    /// </summary>
    OutageBreakerOpened
}

/// <summary>
/// What one cycle did. <see cref="Pages"/> are the pages that FINISHED, in order, with every outcome of their candidates (Unavailable, Failed, NoGateway, RetryLater inside Processed, ...) for the caller to act on. <see cref="Continuation"/> is null when the pass
/// finished, and otherwise where the caller resumes: the cursor of the last finished page, or the cursor it handed in when no page finished. It never comes from a page that did not finish.
/// </summary>
public sealed record PaymentReconciliationScanCycleResult(
    PaymentReconciliationScanCycleEnd End, IReadOnlyList<PaymentReconciliationPage> Pages, PaymentReconciliationScanContinuation? Continuation, Exception? Failure = null)
{
    public int CandidatesRead => Pages.Sum(page => page.Entries.Count);
}

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation, fourth part (S2 §4.6 item 3 iii, ADR 0012 D5.3, preflight #233 §5 and §6): ONE bounded cycle of the main scan. It runs <see cref="PaymentReconciliationPageRunner"/> page after page, each page in a scope of its own
/// (never one that failed, never one of an earlier page or cycle), and stops at the first of: a short or empty page (the pass is over), the page reads or the candidates of the cycle used up, the soft time budget passed at a page boundary, the deadline, a failure.
/// It starts no second pass, reads no clock for the pass (the caller's <see cref="PaymentReconciliationScanContinuation.AsOfUtc"/> is used for every page, across cycles too), keeps no cursor and does not age one out: the caller holds the continuation.
/// <para>
/// Time is measured on the monotonic <see cref="TimeProvider.GetTimestamp"/> from the moment the cycle is entered. The budgets are the options' (soft 120 s, deadline 180 s) or, when a caller that spent some time already passes what it has LEFT, the shorter of the two; a value of zero or less
/// is a budget already used. Before every page, the first included, the cycle checks the caller's cancellation (raised), then the deadline, then the soft budget; when it stops before the first page it answers with the input continuation, no page, no failure and no scope.
/// The deadline is a cooperative cancellation of the running page through a token linked to the caller's: the cycle waits for the page to leave before it releases the scope and answers,
/// so a page that ignores its token is waited for. A page that comes back whole and whose scope is released normally is taken whatever the clock says (nothing is lost or asked again): when it ends the pass the answer is <c>PassFinished</c>, when it is full and the deadline has passed
/// (read on the monotonic clock, so a timer that has not reported changes nothing) the answer is <c>DeadlineReached</c> with the cursor just taken and no failure, and otherwise the order is the count limits, then the soft budget. A cancellation of the CALLER is raised (and wins when both happen, and when it is reported only while the scope of a finished page is released: no result, no continuation, no next page); nothing else is thrown for a page. A page that failed or was stopped contributes no cursor, no retry and no skipped candidate:
/// what its earlier candidates committed stays, and the caller resumes at the input cursor of that page with the same <c>AsOfUtc</c>, which the idempotent money path makes safe. Nothing here is a host, a timer, a stored cursor or a retry phase, and nothing calls it but tests.
/// </para>
/// </summary>
public sealed class PaymentReconciliationScanCycle(IServiceScopeFactory scopes, TimeProvider clock, PaymentReconciliationScanCycleOptions? options = null)
{
    private readonly PaymentReconciliationScanCycleOptions _options = (options ?? new PaymentReconciliationScanCycleOptions()).Validate();

    public Task<PaymentReconciliationScanCycleResult> RunAsync(PaymentReconciliationScanContinuation start, CancellationToken cancellationToken) =>
        RunAsync(start, _options.SoftBudget, _options.Deadline, cancellationToken);

    /// <summary>
    /// The same cycle with what a caller has LEFT of its own budget: the effective soft budget and deadline are the shorter of these and the options'. Zero or less is a budget used already. <paramref name="breaker"/> is the outage breaker of the caller's cycle (null: none, as before):
    /// the runner of every page takes it, and the page that opens it is kept as a prefix and ends the scan with <see cref="PaymentReconciliationScanCycleEnd.OutageBreakerOpened"/>, unless the hard deadline has passed when that page is taken (then the prefix and its cursor are kept
    /// all the same and the answer is <see cref="PaymentReconciliationScanCycleEnd.DeadlineReached"/>; the breaker is still open for the caller). A breaker that is open on entry starts no page.
    /// </summary>
    public async Task<PaymentReconciliationScanCycleResult> RunAsync(
        PaymentReconciliationScanContinuation start, TimeSpan softRemaining, TimeSpan hardRemaining, CancellationToken cancellationToken, PaymentReconciliationOutageBreaker? breaker = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        cancellationToken.ThrowIfCancellationRequested();
        var begun = clock.GetTimestamp();
        var soft = softRemaining < _options.SoftBudget ? softRemaining : _options.SoftBudget;
        var hard = hardRemaining < _options.Deadline ? hardRemaining : _options.Deadline;
        using var deadline = new CancellationTokenSource(TimeSpan.FromTicks(Math.Max(hard.Ticks, 0)), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        bool HardPassed() => deadline.IsCancellationRequested || clock.GetElapsedTime(begun) >= hard; // the clock too: a timer may not have reported yet

        var pages = new List<PaymentReconciliationPage>();
        var after = start.After;
        var candidates = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (breaker is { IsOpen: true })
            {
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.OutageBreakerOpened, pages, start with { After = after });
            }

            if (HardPassed())
            {
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.DeadlineReached, pages, start with { After = after });
            }

            if (clock.GetElapsedTime(begun) >= soft)
            {
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.SoftBudgetPassed, pages, start with { After = after });
            }

            PaymentReconciliationPage page;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                page = await scope.ServiceProvider.GetRequiredService<PaymentReconciliationPageRunner>()
                    .RunAsync(start.AsOfUtc, after, Math.Min(_options.PageSize, _options.MaxCandidates - candidates), linked.Token, breaker);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested(); // the caller's own cancellation, whatever it was wrapped in
                throw;
            }
            catch (Exception exception) when (deadline.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested(); // a cancellation of the caller reported while the scope was released still wins
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.DeadlineReached, pages, start with { After = after }, exception);
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.PageFaulted, pages, start with { After = after }, exception);
            }

            // The scope is released and the page is whole; a cancellation of the caller reported while it was released is raised before the page is taken or anything is answered.
            cancellationToken.ThrowIfCancellationRequested();
            pages.Add(page);
            candidates += page.Entries.Count;
            if (page.StoppedByOutage)
            {
                // A prefix: the pass is not over, whatever the length of the page was; the cursor is the last candidate handled. The hard deadline, when it has passed, is the answer, and the breaker stays open for the caller.
                after = page.Next;
                return new PaymentReconciliationScanCycleResult(HardPassed() ? PaymentReconciliationScanCycleEnd.DeadlineReached : PaymentReconciliationScanCycleEnd.OutageBreakerOpened, pages, start with { After = after });
            }

            if (page.Next is not { } next)
            {
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.PassFinished, pages, null);
            }

            after = next;
            if (HardPassed())
            {
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.DeadlineReached, pages, start with { After = after }); // the page is whole and taken; no next one
            }

            if (pages.Count >= _options.MaxPageReads || candidates >= _options.MaxCandidates)
            {
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.CountBudgetUsed, pages, start with { After = after });
            }

            // the soft budget is read at the top of the loop, before the next page
        }
    }
}
