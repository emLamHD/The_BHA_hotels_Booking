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
/// <param name="CommandObserver">Called with the text of every statement the held session is about to send (never with a value): the seam that lets a test count the commands of one connection.</param>
public sealed record PaymentReconciliationSchedulerSettings(TimeSpan ProbeInterval, TimeSpan ProbeTimeout, Func<TimeSpan, CancellationToken, Task>? Wait = null, Action<string>? CommandObserver = null)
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

    /// <summary>
    /// One command at a time, and only while the connection is known to carry none. <c>_one</c> is held from the moment a command is sent until its task has ended: a wait that was given up on (timeout, cancellation) does NOT end the command, so the session is then TERMINAL: it is lost,
    /// it sends no statement of any kind again (no probe, no unlock), a check that was queued behind it looks at that after it gets the gate, and the only thing left is closing the physical connection. A late answer of such a command changes nothing. That a close returned, or ran out of time,
    /// does not show that PostgreSQL has let go of the lock: the backend does when it sees the socket closed or broken.
    /// </summary>
    private sealed class Session : IPaymentReconciliationSchedulerSession
    {
        private const string Probe =
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND granted AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) = @key)";

        private readonly NpgsqlConnection _connection;
        private readonly PaymentReconciliationSchedulerSettings _settings;
        private readonly long _key = BookingAdvisoryLockKeys.ForPaymentReconciliationScheduler();
        private readonly SemaphoreSlim _one = new(1, 1);
        private readonly CancellationTokenSource _lost = new();
        private readonly CancellationToken _lostToken;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationToken _stopToken;
        private readonly Task _monitor;
        private int _disposed;
        private int _terminal;

        public Session(NpgsqlConnection connection, PaymentReconciliationSchedulerSettings settings)
        {
            _connection = connection;
            _settings = settings;
            _lostToken = _lost.Token;
            _stopToken = _stop.Token;
            _monitor = Task.Run(MonitorAsync);
        }

        public CancellationToken Lost => _lostToken; // read once: the source is disposed with the session

        public bool IsLost => _lost.IsCancellationRequested;

        private bool Usable => !IsLost && Volatile.Read(ref _terminal) == 0 && Volatile.Read(ref _disposed) == 0;

        public async Task<bool> VerifyAsync(CancellationToken cancellationToken)
        {
            if (!Usable)
            {
                return false;
            }

            try
            {
                if (!await _one.WaitAsync(_settings.ProbeTimeout, cancellationToken))
                {
                    throw new TimeoutException();
                }

                if (!Usable)
                {
                    _one.Release(); // what happened to the session while this check waited: nothing is sent
                    return false;
                }

                if (await RunAsync(Probe, cancellationToken)) // releases the gate itself, when the command has ended
                {
                    return true;
                }
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw; // before anything was sent the session is still usable; during a probe RunAsync has already made it terminal
            }
            catch (Exception)
            {
                // a probe that failed, timed out or found no lock: the right is gone, whatever the reason
            }

            Terminal();
            return false;
        }

        /// <summary>The caller holds <c>_one</c>; this method gives it back, but only when the command it sent has ended. A command that is still running when the wait ends keeps the gate and makes the session terminal.</summary>
        private async Task<bool> RunAsync(string text, CancellationToken cancellationToken)
        {
            Task<bool> ask;
            try
            {
                cancellationToken.ThrowIfCancellationRequested(); // nothing has been sent: the session stays usable
                ask = Ask(text, cancellationToken);
            }
            catch
            {
                _one.Release();
                throw;
            }

            var running = false;
            try
            {
                return await ask.WaitAsync(_settings.ProbeTimeout, cancellationToken); // the bound holds even for a driver that ignores the token
            }
            catch (Exception) when (!ask.IsCompleted)
            {
                running = true;
                Terminal();
                _ = ask.ContinueWith(
                    finished =>
                    {
                        _ = finished.Exception; // its fault, if any, is seen here and nowhere else
                        _one.Release();
                    },
                    TaskScheduler.Default);
                throw;
            }
            finally
            {
                if (!running)
                {
                    _ = ask.Exception; // a command that ended with a fault is observed
                    _one.Release();
                }
            }
        }

        private async Task<bool> Ask(string text, CancellationToken cancellationToken)
        {
            _settings.CommandObserver?.Invoke(text);
            await using var command = new NpgsqlCommand(text, _connection);
            command.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Bigint) { Value = _key });
            return await command.ExecuteScalarAsync(cancellationToken) is true;
        }

        /// <summary>The connection will not carry another statement and the right is lost. Idempotent.</summary>
        private void Terminal()
        {
            Interlocked.Exchange(ref _terminal, 1);
            Lose();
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
                while (!_stopToken.IsCancellationRequested)
                {
                    await wait(_settings.ProbeInterval, _stopToken);
                    if (!await VerifyAsync(_stopToken))
                    {
                        return;
                    }
                }
            }
            catch (Exception) when (_stopToken.IsCancellationRequested)
            {
                // disposed
            }
            catch (Exception)
            {
                Lose(); // a wait seam that failed: the monitor cannot vouch for the session any more
            }
        }

        /// <summary>
        /// Closing twice, or at the same time, is closing once: the second caller returns at once. A usable session is unlocked on its own connection, but only by whoever holds <c>_one</c> after the monitor has ended, so no probe is running and no check can send anything new (they find
        /// the session disposed); a terminal one, or one whose gate cannot be had in time, is not unlocked at all and its physical connection is closed, which is what lets PostgreSQL release the lock.
        /// </summary>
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
                // a monitor that does not end is abandoned: it sends nothing once the session is disposed
            }

            if (!IsLost && Volatile.Read(ref _terminal) == 0)
            {
                try
                {
                    if (await _one.WaitAsync(_settings.ProbeTimeout))
                    {
                        if (!IsLost && Volatile.Read(ref _terminal) == 0)
                        {
                            await RunAsync("SELECT pg_advisory_unlock(@key)", CancellationToken.None); // releases the gate when it has ended
                        }
                        else
                        {
                            _one.Release();
                        }
                    }
                }
                catch (Exception)
                {
                    // closing the session lets go of the lock anyway
                }
            }

            Terminal();
            await CloseAsync(_connection, _settings.ProbeTimeout);
            _stop.Dispose();
            _lost.Dispose();
        }
    }
}
