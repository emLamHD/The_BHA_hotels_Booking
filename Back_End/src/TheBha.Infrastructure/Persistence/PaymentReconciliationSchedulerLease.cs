using Npgsql;
using NpgsqlTypes;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-RECON-SCHEDULER-EXCLUSIVITY: the right to run reconciliation cycles, as one PostgreSQL SESSION lock. <see cref="TryAcquireAsync"/> asks once (<c>pg_try_advisory_lock</c>); the answer is a held session, null (another session
/// holds it) or an exception (the connection is closed first). A held right lives as long as the session does, across cycles and the waits between them: nothing asks again on the same session.
/// </summary>
public interface IPaymentReconciliationSchedulerLease
{
    Task<IPaymentReconciliationSchedulerSession?> TryAcquireAsync(CancellationToken cancellationToken);
}

/// <summary>A held right. It is lost the moment a probe of ITS OWN session fails, whether or not PostgreSQL has let go of the lock yet; a lost right is never renewed or reconnected, the holder drops it and asks again as a new holder.</summary>
public interface IPaymentReconciliationSchedulerSession : IAsyncDisposable
{
    /// <summary>Cancelled when the right is lost.</summary>
    CancellationToken Lost { get; }

    bool IsLost { get; }

    /// <summary>Probes the session now: true when it still holds the lock, false (and <see cref="Lost"/> cancelled) when the probe failed or timed out. The caller's own cancellation is thrown, not taken for a loss.</summary>
    Task<bool> VerifyAsync(CancellationToken cancellationToken);
}

/// <param name="ProbeInterval">How often the session probes itself while a worker waits or runs a cycle.</param>
/// <param name="ProbeTimeout">A probe, an unlock and a close each end within this, whatever the driver does.</param>
/// <param name="Wait">The wait between two probes (<see cref="Task.Delay(TimeSpan, CancellationToken)"/> when null): the seam that lets a test decide when a probe runs.</param>
public sealed record PaymentReconciliationSchedulerSettings(TimeSpan ProbeInterval, TimeSpan ProbeTimeout, Func<TimeSpan, CancellationToken, Task>? Wait = null)
{
    public static readonly PaymentReconciliationSchedulerSettings Default = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
}

/// <summary>
/// The PostgreSQL lease. One dedicated, NON-pooled connection per held right, outside every DbContext and every money-path connection; it runs only the lock, the probe and the unlock, one command at a time, and never a transaction. The probe asks pg_locks whether THIS backend still holds
/// the key, so it fails on a dead socket, a terminated backend and a lock that is gone; it does not rely on the driver's state change or on keepalive. It is a guarantee that no second session can GET the lock while this one holds it, not that no lookup of a lost holder is still running:
/// the window between the loss and its detection is not closed by this class.
/// </summary>
public sealed class PaymentReconciliationSchedulerLease(Func<string> connectionString, PaymentReconciliationSchedulerSettings settings) : IPaymentReconciliationSchedulerLease
{
    public const string ApplicationName = "thebha-recon-scheduler";

    public async Task<IPaymentReconciliationSchedulerSession?> TryAcquireAsync(CancellationToken cancellationToken)
    {
        var ask = AskAsync(cancellationToken);
        try
        {
            return await ask.WaitAsync(cancellationToken); // a stop is answered at once, whatever the driver is doing
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = ask.ContinueWith(
                async finished =>
                {
                    if (finished.Status == TaskStatus.RanToCompletion && finished.Result is { } abandoned)
                    {
                        await abandoned.DisposeAsync(); // an ask nobody waits for any more must not leave a holder behind
                    }
                },
                TaskScheduler.Default);
            throw;
        }
    }

    private async Task<IPaymentReconciliationSchedulerSession?> AskAsync(CancellationToken cancellationToken)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(settings.ProbeTimeout.TotalSeconds));
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString())
        {
            Pooling = false,
            Multiplexing = false,
            Enlist = false,
            ApplicationName = ApplicationName,
            Timeout = seconds,
            CommandTimeout = seconds
        }.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
            command.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Bigint) { Value = BookingAdvisoryLockKeys.ForPaymentReconciliationScheduler() });
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
            {
                return new Session(connection, settings);
            }
        }
        catch
        {
            await CloseAsync(connection, settings.ProbeTimeout);
            throw;
        }

        await CloseAsync(connection, settings.ProbeTimeout);
        return null;
    }

    private static async Task CloseAsync(NpgsqlConnection connection, TimeSpan limit)
    {
        try
        {
            await connection.DisposeAsync().AsTask().WaitAsync(limit); // a connection that does not answer is abandoned, never waited for
        }
        catch (Exception)
        {
            // nothing is left to do with a connection that cannot be closed
        }
    }

    private sealed class Session : IPaymentReconciliationSchedulerSession
    {
        private const string Probe =
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND granted AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) = @key)";

        private readonly NpgsqlConnection _connection;
        private readonly PaymentReconciliationSchedulerSettings _settings;
        private readonly long _key = BookingAdvisoryLockKeys.ForPaymentReconciliationScheduler();
        private readonly SemaphoreSlim _one = new(1, 1); // one command at a time on the session
        private readonly CancellationTokenSource _lost = new();
        private readonly CancellationToken _lostToken;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _monitor;
        private int _disposed;

        public Session(NpgsqlConnection connection, PaymentReconciliationSchedulerSettings settings)
        {
            _connection = connection;
            _settings = settings;
            _lostToken = _lost.Token;
            _monitor = Task.Run(MonitorAsync);
        }

        public CancellationToken Lost => _lostToken; // read once: the source is disposed with the session

        public bool IsLost => _lost.IsCancellationRequested;

        public async Task<bool> VerifyAsync(CancellationToken cancellationToken)
        {
            if (IsLost)
            {
                return false;
            }

            try
            {
                if (!await _one.WaitAsync(_settings.ProbeTimeout, cancellationToken))
                {
                    throw new TimeoutException();
                }

                try
                {
                    if (await RunAsync(Probe, cancellationToken))
                    {
                        return true;
                    }
                }
                finally
                {
                    _one.Release();
                }
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // a probe that failed, timed out or found no lock: the right is gone, whatever the reason
            }

            Lose();
            return false;
        }

        private async Task<bool> RunAsync(string text, CancellationToken cancellationToken)
        {
            async Task<bool> Ask()
            {
                await using var command = new NpgsqlCommand(text, _connection);
                command.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Bigint) { Value = _key });
                return await command.ExecuteScalarAsync(cancellationToken) is true;
            }

            return await Ask().WaitAsync(_settings.ProbeTimeout, cancellationToken); // the bound holds even for a driver that ignores the token
        }

        private void Lose()
        {
            try
            {
                _lost.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // disposed meanwhile: nothing waits for the loss any more
            }
        }

        private async Task MonitorAsync()
        {
            var wait = _settings.Wait ?? ((delay, token) => Task.Delay(delay, token));
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await wait(_settings.ProbeInterval, _stop.Token);
                    if (!await VerifyAsync(_stop.Token))
                    {
                        return;
                    }
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                // disposed
            }
            catch (Exception)
            {
                Lose(); // a wait seam that failed: the monitor cannot vouch for the session any more
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await _stop.CancelAsync();
                await _monitor.WaitAsync(_settings.ProbeTimeout);
            }
            catch (Exception)
            {
                // a monitor that does not end is abandoned: it only reads the session this method closes
            }

            if (!IsLost)
            {
                try
                {
                    if (await _one.WaitAsync(_settings.ProbeTimeout))
                    {
                        await RunAsync("SELECT pg_advisory_unlock(@key)", CancellationToken.None);
                    }
                }
                catch (Exception)
                {
                    // closing the session lets go of the lock anyway
                }
            }

            await CloseAsync(_connection, _settings.ProbeTimeout);
            _stop.Dispose();
            Lose();
            _lost.Dispose();
        }
    }
}
