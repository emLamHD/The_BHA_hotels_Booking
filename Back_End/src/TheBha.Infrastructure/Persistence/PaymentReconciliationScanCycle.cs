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

    /// <summary>Checked at the boundary between two pages only: once this much monotonic time has passed, no further page is started.</summary>
    public TimeSpan SoftBudget { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>Counted from the start of the cycle: the page running then is asked to stop (cooperatively) through its token.</summary>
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

    /// <summary>The soft time budget had passed at a page boundary. The pass goes on from the continuation.</summary>
    SoftBudgetPassed,

    /// <summary>The deadline stopped the page that was running (its candidates committed earlier stay). The pass goes on from the continuation.</summary>
    DeadlineReached,

    /// <summary>The page failed with something that is neither a cancellation of the caller nor the deadline. <see cref="PaymentReconciliationScanCycleResult.Failure"/> is that exception.</summary>
    PageFaulted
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
/// Time is measured on the monotonic <see cref="TimeProvider.GetTimestamp"/>. The deadline is a cooperative cancellation of the running page through a token linked to the caller's: the cycle waits for the page to leave before it releases the scope and answers,
/// so a page that ignores its token is waited for. A cancellation of the CALLER is raised (and wins when both happen, and when it is reported only while the scope of a finished page is released: no result, no continuation, no next page); nothing else is thrown for a page. A page that failed or was stopped contributes no cursor, no retry and no skipped candidate:
/// what its earlier candidates committed stays, and the caller resumes at the input cursor of that page with the same <c>AsOfUtc</c>, which the idempotent money path makes safe. Nothing here is a host, a timer, a stored cursor or a retry phase, and nothing calls it but tests.
/// </para>
/// </summary>
public sealed class PaymentReconciliationScanCycle(IServiceScopeFactory scopes, TimeProvider clock, PaymentReconciliationScanCycleOptions? options = null)
{
    private readonly PaymentReconciliationScanCycleOptions _options = (options ?? new PaymentReconciliationScanCycleOptions()).Validate();

    public async Task<PaymentReconciliationScanCycleResult> RunAsync(PaymentReconciliationScanContinuation start, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        cancellationToken.ThrowIfCancellationRequested();
        var begun = clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(_options.Deadline, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        var pages = new List<PaymentReconciliationPage>();
        var after = start.After;
        var candidates = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PaymentReconciliationPage page;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                page = await scope.ServiceProvider.GetRequiredService<PaymentReconciliationPageRunner>()
                    .RunAsync(start.AsOfUtc, after, Math.Min(_options.PageSize, _options.MaxCandidates - candidates), linked.Token);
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
            if (page.Next is not { } next)
            {
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.PassFinished, pages, null);
            }

            after = next;
            if (pages.Count >= _options.MaxPageReads || candidates >= _options.MaxCandidates)
            {
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.CountBudgetUsed, pages, start with { After = after });
            }

            if (clock.GetElapsedTime(begun) >= _options.SoftBudget)
            {
                return new PaymentReconciliationScanCycleResult(PaymentReconciliationScanCycleEnd.SoftBudgetPassed, pages, start with { After = after });
            }
        }
    }
}
