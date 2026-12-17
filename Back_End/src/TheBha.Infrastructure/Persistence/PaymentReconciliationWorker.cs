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
/// <see cref="UnavailableInARow"/> or more the next wait is <see cref="LongPause"/>. That is the pace of the whole worker, not a breaker of one provider, and it only acts after the cycle: a page that never finishes is no answer. Logs hold the end reasons, counts, the wait and the TYPE of a failure, never an identifier, a cursor, a payload or a message.
/// </para>
/// </summary>
public sealed class PaymentReconciliationWorker : BackgroundService
{
    public static readonly TimeSpan NormalPause = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan LongPause = TimeSpan.FromMinutes(5);

    public const int FaultsBeforeLongPause = 3;

    public const int UnavailableInARow = 5;

    private sealed record FaultChain(PaymentReconciliationScanContinuation? Position, int Count);

    private readonly Func<PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> _cycle;
    private readonly ILogger<PaymentReconciliationWorker> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _pause;

    /// <param name="pause">How a wait is made (<see cref="Task.Delay(TimeSpan, CancellationToken)"/> when null): the seam that lets a test decide when a cycle starts.</param>
    public PaymentReconciliationWorker(PaymentReconciliationCycle cycle, ILogger<PaymentReconciliationWorker> logger, Func<TimeSpan, CancellationToken, Task>? pause = null)
        : this(Run(cycle), logger, pause)
    {
    }

    /// <summary>The same worker over any function that answers like <see cref="PaymentReconciliationCycle.RunAsync"/>: the one seam a test needs to script what a cycle answers and to see what state it is given.</summary>
    public PaymentReconciliationWorker(
        Func<PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> cycle, ILogger<PaymentReconciliationWorker> logger, Func<TimeSpan, CancellationToken, Task>? pause = null)
    {
        _cycle = cycle ?? throw new ArgumentNullException(nameof(cycle));
        _logger = logger;
        _pause = pause ?? ((delay, token) => Task.Delay(delay, token));
    }

    private static Func<PaymentReconciliationCycleState, CancellationToken, Task<PaymentReconciliationCycleResult>> Run(PaymentReconciliationCycle cycle)
    {
        ArgumentNullException.ThrowIfNull(cycle);
        return cycle.RunAsync;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var state = PaymentReconciliationCycleState.Empty;
        var delay = NormalPause;
        FaultChain? chain = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _pause(delay, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // A wait that fails while the host runs is not a stop and cannot be told to try again without a loop that spins: the worker ends here, with no cycle and no second wait.
                _logger.LogError("{Reason} while the payment reconciliation worker waited: the worker ends and no cycle is started.", exception.GetType().Name);
                return;
            }
            catch (Exception)
            {
                return; // a stop, whatever the wait was wrapped in
            }

            try
            {
                stoppingToken.ThrowIfCancellationRequested();
                (state, delay, chain) = await RunCycleAsync(state, chain, stoppingToken);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                return; // a stop, whatever the exception was wrapped in: the state of the cycle that was running is the one it was given
            }
            catch (Exception exception)
            {
                _logger.LogWarning("{Reason} in the payment reconciliation worker; the next cycle tries again.", exception.GetType().Name); // not expected: a cycle classifies its own failures
            }
        }
    }

    private async Task<(PaymentReconciliationCycleState State, TimeSpan Delay, FaultChain? Chain)> RunCycleAsync(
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
            return (state, delay, faulted);
        }

        var scanFault = result.Scan?.Failure is not null;
        var next = result.Scan is null ? chain : scanFault ? Count(chain, result.Scan.Continuation) : null; // a scan that did not run proves nothing about its position: the count stays
        var faultsLong = next is { Count: >= FaultsBeforeLongPause };
        var gatewayDown = GatewayIsDown(result);
        var wait = faultsLong || gatewayDown ? LongPause : NormalPause;
        Log(result, next?.Count ?? 0, wait, faultsLong, gatewayDown);
        return (result.State, wait, next);
    }

    private static FaultChain Count(FaultChain? chain, PaymentReconciliationScanContinuation? position) =>
        chain is not null && chain.Position == position ? chain with { Count = chain.Count + 1 } : new FaultChain(position, 1);

    private static bool GatewayIsDown(PaymentReconciliationCycleResult result)
    {
        var runs = new Dictionary<string, int>(StringComparer.Ordinal);
        void Take(PaymentReconciliationCandidate candidate, PaymentReconciliationLookupResult answer)
        {
            switch (answer.Outcome)
            {
                case PaymentReconciliationLookupOutcome.Unavailable:
                    runs[candidate.Provider] = runs.GetValueOrDefault(candidate.Provider) + 1;
                    break;
                case PaymentReconciliationLookupOutcome.Processed:
                    runs[candidate.Provider] = 0;
                    break;
            }
        }

        foreach (var update in result.Retry.Updates)
        {
            Take(update.Item.Candidate, update.Result);
        }

        foreach (var entry in (result.Scan?.Pages ?? []).SelectMany(page => page.Entries))
        {
            Take(entry.Candidate, entry.Result);
        }

        return runs.Values.Any(run => run >= UnavailableInARow);
    }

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
            "Payment reconciliation cycle: scan {Scan} ({ScanFailure}), retry {Retry} ({RetryFailure}), {Pages} pages, {Candidates} candidates, {Retried} retried, {Slots} slots, {Rejected} turned away, {Faults} faults in a row, next wait {WaitSeconds} s ({Why}).",
            result.Scan is { } scan ? scan.End.ToString() : $"Skipped{result.ScanSkipped}",
            result.Scan?.Failure?.GetType().Name ?? "none",
            result.Retry.End,
            result.Retry.Failure?.GetType().Name ?? "none",
            result.Scan?.Pages.Count ?? 0,
            candidates,
            retried,
            result.State.Slots,
            result.RetryRejected,
            faults,
            wait.TotalSeconds,
            faultsLong && gatewayDown ? "faults+gateway" : faultsLong ? "faults" : gatewayDown ? "gateway" : "none");
    }
}
