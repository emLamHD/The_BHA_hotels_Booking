using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001 reconciliation scheduler, P1a: the loop and the pacing of ONE worker over <see cref="PaymentReconciliationCycle"/>. No runtime host runs it: only an isolated host test opts in, through <see cref="PaymentReconciliationWorkerRegistration.AddPaymentReconciliationWorker"/> (P1b); the composition root and configuration do not.
/// <para>
/// A worker starts with <see cref="PaymentReconciliationCycleState.Empty"/> (a restart loses the state: it lives in this object's memory only), waits <see cref="NormalPause"/> BEFORE every cycle, the first included, and then awaits exactly one cycle with the stopping token as it is. The wait that
/// follows is worked out after the cycle has left, from what it answered: the state it returned is the one the next cycle gets, whether or not a phase reported a failure (the cycle's own contract), and the worker never moves an <c>AsOfUtc</c>, a cursor, a retry item or an exhausted mark. A cycle runs only
/// when the stopping token is clear, and a stop is awaited: the cycle and the scope it holds finish first, so the cooperative deadline of the cycle is not made a forced one here.
/// </para>
/// <para>
/// A cycle that fails on the scan is a fault AT A POSITION, the continuation it answers with (<c>AsOfUtc</c> and cursor). The same position again counts up, a new one starts at 1, and a scan that ran and returned no failure (stopped by a budget without a failure included) clears the count. A cycle whose scan did not run (<c>Scan</c> is null: a budget was used up before it) applies its state and keeps the position and the count as they were, and its retry answers are still counted for the outage. The first
/// <see cref="FaultsBeforeLongPause"/> − 1 faults wait <see cref="NormalPause"/>; from the third on the wait is <see cref="LongPause"/> until the count is cleared or the position changes. A failure of the retry phase is logged, not counted. An exception that does not come from the host's stop is a fault at the
/// continuation the cycle was given, and that state is kept. Nothing is skipped: the same page is read again. A wait that fails while the host runs (not a stop) ends the worker with one Error naming only the type, and neither a cycle nor a second wait follows; when the host has stopped, the same failure is the normal shutdown.
/// </para>
/// <para>
/// Outage: the answers of the cycle in the order they were taken (the retry updates, then the entries of the scan's finished pages) are counted for each provider. Unavailable adds one, Processed (the provider answered) clears, everything else (Failed, an outcome that asked nobody) leaves it. When the last run of any provider is
/// <see cref="UnavailableInARow"/> or more the next wait is <see cref="LongPause"/>. The rule is the one of the cycle's own <see cref="PaymentReconciliationOutageBreaker"/> (which stops the cycle at the fifth) and the cycle's <see cref="PaymentReconciliationCycleResult.OutageOpened"/> is taken too, even when the page that opened it was lost. A scan the breaker stopped is no recovery for a fault chain while its cursor is still at the position of the chain; once a prefix has moved the cursor on, the chain is cleared. Logs hold the end reasons, counts, the wait and the TYPE of a failure, never an identifier, a cursor, a payload or a message.
/// </para>
/// </summary>
public sealed class PaymentReconciliationWorker : BackgroundService
{
    public static readonly TimeSpan NormalPause = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan LongPause = TimeSpan.FromMinutes(5);

    public const int FaultsBeforeLongPause = 3;

    public const int UnavailableInARow = PaymentReconciliationOutageBreaker.Threshold;

    private sealed record FaultChain(PaymentReconciliationScanContinuation? Position, int Count);

    private readonly Func<PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> _cycle;
    private readonly ILogger<PaymentReconciliationWorker> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _pause;
    private readonly IPaymentReconciliationSchedulerLease? _lease;

    /// <param name="lease">The right to run cycles (null: the worker runs its cycles with no exclusivity, as P1a did). With one, a cycle runs only while this worker holds it; see <see cref="ExecuteAsync"/>.</param>
    /// <param name="pause">How a wait is made (<see cref="Task.Delay(TimeSpan, CancellationToken)"/> when null): the seam that lets a test decide when a cycle starts.</param>
    public PaymentReconciliationWorker(PaymentReconciliationCycle cycle, ILogger<PaymentReconciliationWorker> logger, Func<TimeSpan, CancellationToken, Task>? pause = null, IPaymentReconciliationSchedulerLease? lease = null)
        : this(Run(cycle), logger, pause, lease)
    {
    }

    /// <summary>The same worker over any function that answers like <see cref="PaymentReconciliationCycle.RunAsync"/>: the one seam a test needs to script what a cycle answers and to see what state it is given.</summary>
    public PaymentReconciliationWorker(
        Func<PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> cycle, ILogger<PaymentReconciliationWorker> logger, Func<TimeSpan, CancellationToken, Task>? pause = null, IPaymentReconciliationSchedulerLease? lease = null)
    {
        _lease = lease;
        _cycle = cycle ?? throw new ArgumentNullException(nameof(cycle));
        _logger = logger;
        _pause = pause ?? ((delay, token) => Task.Delay(delay, token));
    }

    private static Func<PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> Run(PaymentReconciliationCycle cycle)
    {
        ArgumentNullException.ThrowIfNull(cycle);
        return cycle.RunAsync;
    }

    /// <summary>
    /// With a lease (BHA-CHECKOUT-001-RECON-SCHEDULER-EXCLUSIVITY) the worker first asks for the right and holds it across the waits and the cycles; a worker that does not get it (another holds it, or the ask failed) waits <see cref="NormalPause"/> and asks again, and in that time it runs no cycle,
    /// changes no state, and counts neither a scan fault nor an outage. Each new holding starts from <see cref="PaymentReconciliationCycleState.Empty"/>. The right is checked before every cycle and by the session itself while the worker waits or runs; a lost right cancels the cycle through its token, the cycle and its scopes are
    /// awaited, a result that comes back after the loss is dropped, and only then does the worker ask again, as a new holder, after a <see cref="NormalPause"/>. A stop cancels the cycle, awaits it and only then lets go of the session.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var state = PaymentReconciliationCycleState.Empty;
        var delay = NormalPause;
        FaultChain? chain = null;
        IPaymentReconciliationSchedulerSession? session = null;
        var asked = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (_lease is not null && session is null)
                {
                    if (asked && !await WaitAsync(NormalPause, stoppingToken))
                    {
                        return;
                    }

                    asked = true;
                    session = await AcquireAsync(_lease, stoppingToken);
                    if (session is null)
                    {
                        continue; // contended, failed or stopped: nothing ran and nothing changed
                    }

                    (state, delay, chain) = (PaymentReconciliationCycleState.Empty, NormalPause, null);
                }

                using var holding = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, session?.Lost ?? CancellationToken.None);
                try
                {
                    await _pause(delay, holding.Token);
                }
                catch (Exception) when (stoppingToken.IsCancellationRequested)
                {
                    return; // a stop, whatever the wait was wrapped in
                }
                catch (Exception) when (session is { IsLost: true })
                {
                    // the right was lost while the worker waited
                }
                catch (Exception exception)
                {
                    // A wait that fails while the host runs is not a stop and cannot be told to try again without a loop that spins: the worker ends here, with no cycle and no second wait.
                    _logger.LogError("{Reason} while the payment reconciliation worker waited: the worker ends and no cycle is started.", exception.GetType().Name);
                    return;
                }

                try
                {
                    if (session is not null && !session.IsLost)
                    {
                        await session.VerifyAsync(stoppingToken);
                    }

                    if (session is { IsLost: false } or null)
                    {
                        stoppingToken.ThrowIfCancellationRequested();
                        var next = await RunCycleAsync(state, chain, holding.Token);
                        if (session is not { IsLost: true })
                        {
                            (state, delay, chain) = (next.State, next.Delay, next.Chain);
                            next.Log();
                            continue;
                        }
                    }
                }
                catch (Exception) when (stoppingToken.IsCancellationRequested)
                {
                    return; // a stop, whatever the exception was wrapped in: the state of the cycle that was running is the one it was given
                }
                catch (Exception) when (session is { IsLost: true })
                {
                    // cancelled by the loss of the right: nothing of it is applied
                }
                catch (Exception exception)
                {
                    _logger.LogWarning("{Reason} in the payment reconciliation worker; the next cycle tries again.", exception.GetType().Name); // not expected: a cycle classifies its own failures
                    continue;
                }

                // only a lost right gets here: the cycle (if one ran) has left with its scopes, and its result, if any, was dropped
                _logger.LogWarning("The payment reconciliation scheduler right was lost: the cycle was cancelled and its result is not applied; the worker asks again as a new holder.");
                await ReleaseAsync(session);
                session = null;
            }
        }
        finally
        {
            await ReleaseAsync(session); // after the cycle and its scopes have left, on every way out
        }
    }

    private async Task<bool> WaitAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await _pause(delay, stoppingToken);
            return true;
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            _logger.LogError("{Reason} while the payment reconciliation worker waited: the worker ends and no cycle is started.", exception.GetType().Name);
            return false;
        }
    }

    private async Task<IPaymentReconciliationSchedulerSession?> AcquireAsync(IPaymentReconciliationSchedulerLease lease, CancellationToken stoppingToken)
    {
        try
        {
            var session = await lease.TryAcquireAsync(stoppingToken);
            if (session is null)
            {
                _logger.LogDebug("Another session holds the payment reconciliation scheduler right: no cycle, the next try is in {WaitSeconds} s.", NormalPause.TotalSeconds);
            }

            return session;
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning("{Reason} while the payment reconciliation worker asked for the scheduler right: no cycle is run, the next try is in {WaitSeconds} s.", exception.GetType().Name, NormalPause.TotalSeconds);
            return null;
        }
        catch (Exception)
        {
            return null; // a stop
        }
    }

    private async Task ReleaseAsync(IPaymentReconciliationSchedulerSession? session)
    {
        if (session is null)
        {
            return;
        }

        try
        {
            await session.DisposeAsync();
        }
        catch (Exception exception)
        {
            _logger.LogWarning("{Reason} while the payment reconciliation worker let go of its scheduler session.", exception.GetType().Name);
        }
    }

    /// <summary>The state, the wait and the chain after a cycle, and the log of its answer: the caller writes it only for a result it applies (a result dropped after the loss of the right is not logged as if its wait were taken).</summary>
    private async Task<(PaymentReconciliationCycleState State, TimeSpan Delay, FaultChain? Chain, Action Log)> RunCycleAsync(
        PaymentReconciliationCycleState state, FaultChain? chain, CancellationToken stoppingToken)
    {
        PaymentReconciliationCycleResult result;
        try
        {
            result = await _cycle(state, stoppingToken);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            var faulted = Count(chain, state.Continuation);
            var delay = faulted.Count >= FaultsBeforeLongPause ? LongPause : NormalPause;
            _logger.LogWarning(
                "{Reason} out of the payment reconciliation cycle: the state is kept; {Faults} faults in a row at this position, next wait {WaitSeconds} s ({Why}).",
                exception.GetType().Name, faulted.Count, delay.TotalSeconds, delay == LongPause ? "faults" : "none");
            return (state, delay, faulted, () => { });
        }

        var next = ChainAfter(result, chain);
        var faultsLong = next is { Count: >= FaultsBeforeLongPause };
        var gatewayDown = GatewayIsDown(result);
        var wait = faultsLong || gatewayDown ? LongPause : NormalPause;
        return (result.State, wait, next, () => Log(result, next?.Count ?? 0, wait, faultsLong, gatewayDown));
    }

    /// <summary>
    /// The fault chain after a cycle. A scan that failed counts at its position; a scan that did not run proves nothing about its position, so the chain stays; a scan the outage breaker stopped before its cursor left the position of the chain is no recovery either (the chain stays),
    /// but once a prefix has moved the cursor on, the old position is behind it and the chain is cleared like that of any scan that ran with no failure.
    /// </summary>
    private static FaultChain? ChainAfter(PaymentReconciliationCycleResult result, FaultChain? chain) =>
        result.Scan switch
        {
            null => chain,
            { Failure: not null } scan => Count(chain, scan.Continuation),
            { End: PaymentReconciliationScanCycleEnd.OutageBreakerOpened } scan when chain is not null && chain.Position == scan.Continuation => chain,
            _ => null
        };

    private static FaultChain Count(FaultChain? chain, PaymentReconciliationScanContinuation? position) =>
        chain is not null && chain.Position == position ? chain with { Count = chain.Count + 1 } : new FaultChain(position, 1);

    /// <summary>The cycle's own breaker was open when it left, or the answers it returned, taken in the order they were taken, open the same breaker: one rule (<see cref="PaymentReconciliationOutageBreaker"/>), not a second copy of it.</summary>
    private static bool GatewayIsDown(PaymentReconciliationCycleResult result) =>
        result.OutageOpened || PaymentReconciliationOutageBreaker.Opens(
            result.Retry.Updates.Select(update => (update.Item.Candidate.Provider, update.Result))
                .Concat((result.Scan?.Pages ?? []).SelectMany(page => page.Entries).Select(entry => (entry.Candidate.Provider, entry.Result))));

    private static int UnavailableAnswers(PaymentReconciliationCycleResult result) =>
        result.Retry.Updates.Count(update => update.Result.Outcome == PaymentReconciliationLookupOutcome.Unavailable) +
        (result.Scan?.Pages ?? []).SelectMany(page => page.Entries).Count(entry => entry.Result.Outcome == PaymentReconciliationLookupOutcome.Unavailable);

    private void Log(PaymentReconciliationCycleResult result, int faults, TimeSpan wait, bool faultsLong, bool gatewayDown)
    {
        var candidates = result.Scan?.CandidatesRead ?? 0;
        var retried = result.Retry.Updates.Count;
        var failed = result.Scan?.Failure is not null || result.Retry.Failure is not null;
        var level = failed || wait == LongPause || result.RetryRejected > 0 ? LogLevel.Warning
            : candidates > 0 || retried > 0 || result.ScanSkipped is not null ? LogLevel.Information
            : LogLevel.Debug;
        _logger.Log(
            level,
            "Payment reconciliation cycle: scan {Scan} ({ScanFailure}), retry {Retry} ({RetryFailure}), {Pages} pages, {Candidates} candidates, {Retried} retried, {Unavailable} unavailable, breaker open {BreakerOpen}, {Slots} slots, {Rejected} turned away, {Faults} faults in a row, next wait {WaitSeconds} s ({Why}).",
            result.Scan is { } scan ? scan.End.ToString() : $"Skipped{result.ScanSkipped}",
            result.Scan?.Failure?.GetType().Name ?? "none",
            result.Retry.End,
            result.Retry.Failure?.GetType().Name ?? "none",
            result.Scan?.Pages.Count ?? 0,
            candidates,
            retried,
            UnavailableAnswers(result),
            gatewayDown,
            result.State.Slots,
            result.RetryRejected,
            faults,
            wait.TotalSeconds,
            faultsLong && gatewayDown ? "faults+gateway" : faultsLong ? "faults" : gatewayDown ? "gateway" : "none");
    }
}
