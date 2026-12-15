using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR16M: the limits of the inbox recovery worker. <see cref="LookupTimeout"/> is not read by the worker itself: whoever composes <see cref="PaymentInboxRecovery"/> for a scope passes it as that class's per-lookup limit.
/// The API host binds it from Booking:OnlinePayment:InboxWorker (see PaymentInboxRecoveryWorkerRegistration) only when Enabled is true; the default host never creates it.
/// </summary>
public sealed record PaymentInboxRecoveryWorkerOptions
{
    /// <summary>Rows read, looked up and processed per pass: 1 to <see cref="PaymentInboxRecovery.MaxBatchSize"/>.</summary>
    public int BatchSize { get; init; } = 10;

    /// <summary>The wait before EVERY pass, the first and a full batch in the middle of a sweep included.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The limit of one lookup (null: none). The lookups of a batch cost at most <see cref="BatchSize"/> times this; it is a budget for the lookups, not a ceiling on the delay from a provider's answer to Capture.</summary>
    public TimeSpan? LookupTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Processing failures in a row that stop the pass.</summary>
    public int MaxConsecutiveRowFaults { get; init; } = 3;

    public PaymentInboxRecoveryWorkerOptions Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(BatchSize, PaymentInboxRecovery.MaxBatchSize);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Pause, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConsecutiveRowFaults, 1);
        // The same bound Recovery's constructor enforces: refused here, when the worker is made, before any pass or any service is resolved.
        if (LookupTimeout is { } timeout && (timeout <= TimeSpan.Zero || timeout > PaymentInboxRecovery.MaxLookupTimeout))
        {
            throw new ArgumentOutOfRangeException(nameof(LookupTimeout), timeout, "A lookup timeout is positive and at most PaymentInboxRecovery.MaxLookupTimeout, or null for none.");
        }

        return this;
    }
}

public enum PaymentInboxPassEnd
{
    /// <summary>The batch was done and the sweep goes on from <see cref="PaymentInboxRecoveryWorker.Cursor"/>.</summary>
    Continued,

    /// <summary>The range the sweep fixed at its start was read: the next pass starts a new sweep. It does not say the inbox is processed.</summary>
    Finished,

    /// <summary>The batch could not be read or looked up (not a shutdown): nothing was processed and the cursor is as it was.</summary>
    Faulted,

    /// <summary>Too many processing failures in a row, or a scope that could not be made or released: the rest of the batch was not processed and the cursor is as it was.</summary>
    Stopped
}

/// <summary>What one pass did, as counts only.</summary>
public sealed record PaymentInboxPass(PaymentInboxPassEnd End, int Rows, int Processed, int RowFaults, int RetryLaterEntries);

/// <summary>
/// BHA-CHECKOUT-001-PR16M: drives <see cref="PaymentInboxRecovery"/> and <see cref="PaymentChargeProcessing"/> over the authenticated inbox rows that are still Received, one batch per pass, in this one instance. Only a host that sets Booking:OnlinePayment:InboxWorker:Enabled gets it (a test host, as no runtime
/// gateway or merchant seam exists); the default host does not create it and registers no payment service for it.
/// <para>
/// A pass waits first (every pass, so an empty inbox, a finished sweep, a fault and a full batch in the middle of a sweep are all paced), then reads and looks up ONE batch in one scope that is released before anything is processed, then hands each finished lookup, outcomes
/// that carry no money included, to the processor exactly once, each in a scope of its own. The worker opens no transaction, takes no lock and holds nothing while a provider is asked. The cursor lives in memory only: it follows <see cref="PaymentInboxRecoveryBatch.Next"/>,
/// and a finished sweep or a restart starts the next sweep from the beginning. Nothing marks a row Processed or Ignored, so a row stays Received after it was settled and the next sweep looks it up and replays it through the stores' idempotent paths; Finished only means the
/// range of that sweep was read. A Charge that must be asked again (RetryLater) is met again by a later sweep the same way.
/// </para>
/// <para>
/// Failures other than the host's shutdown: one in reading or looking up is a failure of the pass (nothing is processed, the cursor stays before the batch); one in processing a row skips that row (it stays Received) and the next row gets a new scope, and any normal answer, RetryLater included,
/// resets the count; <see cref="PaymentInboxRecoveryWorkerOptions.MaxConsecutiveRowFaults"/> in a row, or a scope that cannot be made or released, stops the pass with the cursor kept before the batch, so the next pass repeats the start of it. A failure that keeps coming can therefore
/// delay the rows after the stopping point indefinitely. The host's stopping token decides what is a shutdown: it ends the worker and nothing new is started once it is seen. Logs hold the failure's type, outcomes and counts, never an identifier, a payload or a message.
/// </para>
/// A pass is not reentrant: the loop runs them one after the other, and a caller of <see cref="RunPassAsync"/> must not start the loop as well.
/// </summary>
public sealed class PaymentInboxRecoveryWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly PaymentInboxRecoveryWorkerOptions _options;
    private readonly ILogger<PaymentInboxRecoveryWorker> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _pause;
    private PaymentInboxCursor? _cursor;

    /// <param name="pause">How a wait is made (<see cref="Task.Delay(TimeSpan, CancellationToken)"/> when null): the seam that lets a test decide when a pass starts.</param>
    public PaymentInboxRecoveryWorker(
        IServiceScopeFactory scopes, PaymentInboxRecoveryWorkerOptions options, ILogger<PaymentInboxRecoveryWorker> logger, Func<TimeSpan, CancellationToken, Task>? pause = null)
    {
        _scopes = scopes;
        _options = options.Validate();
        _logger = logger;
        _pause = pause ?? ((delay, token) => Task.Delay(delay, token));
    }

    /// <summary>Where the sweep in progress has got to (null: the next pass starts a new sweep).</summary>
    public PaymentInboxCursor? Cursor => _cursor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _pause(_options.Pause, stoppingToken);
                stoppingToken.ThrowIfCancellationRequested();
                await RunPassAsync(stoppingToken);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                return; // a shutdown, whatever the exception was wrapped in
            }
            catch (Exception exception)
            {
                // Not expected (a pass classifies its own failures), but an exception that escaped here would stop the host.
                _logger.LogWarning("{Reason} in the payment inbox worker; the next pass tries again.", exception.GetType().Name);
            }
        }
    }

    /// <summary>One batch: read and look up, then process. Throws only for the host's shutdown.</summary>
    public async Task<PaymentInboxPass> RunPassAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PaymentInboxRecoveryBatch batch;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            batch = await scope.ServiceProvider.GetRequiredService<PaymentInboxRecovery>().RecoverAsync(_cursor, _options.BatchSize, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("{Reason} while reading the payment inbox: nothing is processed and the cursor is kept.", exception.GetType().Name);
            return new PaymentInboxPass(PaymentInboxPassEnd.Faulted, 0, 0, 0, 0);
        }

        int processed = 0, rowFaults = 0, consecutive = 0, retryLater = 0;
        var stopped = false;
        foreach (var lookup in batch.Lookups)
        {
            cancellationToken.ThrowIfCancellationRequested(); // nothing new starts once a shutdown is seen
            PaymentChargeProcessingResult? result = null;
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                try
                {
                    result = await scope.ServiceProvider.GetRequiredService<PaymentChargeProcessing>().ProcessAsync(lookup, cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    rowFaults++;
                    consecutive++;
                    _logger.LogWarning("{Reason} while processing one inbox row: it is skipped and stays Received.", exception.GetType().Name);
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("{Reason} with a processing scope: the pass is stopped and the cursor is kept.", exception.GetType().Name);
                stopped = true;
                break;
            }

            if (result is not null)
            {
                processed++;
                consecutive = 0;
                retryLater += result.Entries.Count(entry => entry.Status == PaymentChargeProcessingStatus.RetryLater);
            }
            else if (consecutive >= _options.MaxConsecutiveRowFaults)
            {
                _logger.LogWarning("{RowFaults} processing failures in a row: the pass is stopped and the cursor is kept.", consecutive);
                stopped = true;
                break;
            }
        }

        var end = stopped ? PaymentInboxPassEnd.Stopped : batch.Finished ? PaymentInboxPassEnd.Finished : PaymentInboxPassEnd.Continued;
        if (!stopped)
        {
            _cursor = batch.Next;
        }

        if (batch.Lookups.Count > 0 || rowFaults > 0)
        {
            _logger.LogInformation(
                "Payment inbox pass {End}: {Rows} rows, {Processed} processed, {RowFaults} skipped after a failure, {RetryLater} entries to ask again.", end, batch.Lookups.Count, processed, rowFaults, retryLater);
        }

        return new PaymentInboxPass(end, batch.Lookups.Count, processed, rowFaults, retryLater);
    }
}
