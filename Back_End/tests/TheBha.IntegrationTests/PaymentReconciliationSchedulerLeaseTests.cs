using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-RECON-SCHEDULER-EXCLUSIVITY, on PostgreSQL 18: the session lock itself, <see cref="PaymentReconciliationSchedulerLease"/>. K is the key and its namespace, A the ask (held, contended, failed, cancelled), S the session it leaves (one dedicated non-pooled connection, no transaction, one command
/// at a time, closed on every way out) and P the probe: a terminated backend is found by the monitor on its own interval and by a check; a connection that stops answering while PostgreSQL still shows the lock is a lost right too, and its close is bounded.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentReconciliationSchedulerLeaseTests(PostgreSqlWebApplicationFactory factory)
{
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);
    private static readonly PaymentReconciliationSchedulerSettings Quick = new(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5));

    private PaymentReconciliationSchedulerLease Lease(PaymentReconciliationSchedulerSettings? settings = null, string? connectionString = null) =>
        new(() => connectionString ?? factory.ConnectionString, settings ?? Quick);

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>The scheduler sessions, read until the count is the <paramref name="expected"/> one or three seconds have passed: PostgreSQL removes a closed backend a moment after the socket closes.</summary>
    private async Task<long> SessionsAsync(long expected)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var count = await ScalarAsync<long>($"SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND application_name = '{PaymentReconciliationSchedulerLease.ApplicationName}'");
            if (count == expected || clock.Elapsed > TimeSpan.FromSeconds(3))
            {
                return count;
            }

            await Task.Delay(25);
        }
    }

    private Task<long> SchedulerLocksAsync() =>
        ScalarAsync<long>($"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND granted AND ((classid::bigint << 32) | objid::bigint) = {BookingAdvisoryLockKeys.ForPaymentReconciliationScheduler()}");

    private Task<long> AnyAdvisoryLocksAsync() =>
        ScalarAsync<long>("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");

    private Task<long> OpenTransactionsAsync() =>
        ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'");

    private Task<bool> TerminateSchedulerBackendAsync() =>
        ScalarAsync<bool>($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND application_name = '{PaymentReconciliationSchedulerLease.ApplicationName}'");

    /// <summary>
    /// A TCP relay in front of PostgreSQL. <see cref="Blackhole"/> swallows every byte of both directions (the connection stays open and PostgreSQL keeps the lock, but nothing answers); <see cref="Hold"/> keeps what PostgreSQL says to the client until <see cref="ReleaseHeld"/>
    /// (an answer that arrives late); <see cref="Sent"/> is everything the clients wrote, in order, so a test can count the statements that really reached the wire. A side that closes closes the other, as a real network path does.
    /// </summary>
    private sealed class Relay : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = [];
        private readonly StringBuilder _sent = new();
        private readonly List<(TcpClient To, byte[] Bytes)> _held = [];

        public Relay(string host, int port)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var upstream = new TcpClient();
                    await upstream.ConnectAsync(host, port, _stop.Token);
                    lock (_clients)
                    {
                        _clients.Add(client);
                        _clients.Add(upstream);
                    }

                    _ = Pump(client, upstream, toServer: true);
                    _ = Pump(upstream, client, toServer: false);
                }
            });
        }

        public bool Blackhole { get; set; }

        public bool Hold { get; set; }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string Sent
        {
            get
            {
                lock (_sent)
                {
                    return _sent.ToString();
                }
            }
        }

        public async Task ReleaseHeld()
        {
            Hold = false;
            (TcpClient To, byte[] Bytes)[] held;
            lock (_held)
            {
                held = [.. _held];
                _held.Clear();
            }

            foreach (var (to, bytes) in held)
            {
                try
                {
                    await to.GetStream().WriteAsync(bytes);
                }
                catch (Exception)
                {
                    // the client went away meanwhile
                }
            }
        }

        private async Task Pump(TcpClient from, TcpClient to, bool toServer)
        {
            var buffer = new byte[8192];
            try
            {
                while (true)
                {
                    var read = await from.GetStream().ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    if (toServer)
                    {
                        lock (_sent)
                        {
                            _sent.Append(Encoding.Latin1.GetString(buffer, 0, read));
                        }
                    }

                    if (Blackhole)
                    {
                        continue;
                    }

                    if (!toServer && Hold)
                    {
                        lock (_held)
                        {
                            _held.Add((to, buffer.AsSpan(0, read).ToArray()));
                        }

                        continue;
                    }

                    await to.GetStream().WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                }
            }
            catch (Exception)
            {
                // a closed relay or a closed socket ends the pump
            }
            finally
            {
                from.Dispose();
                to.Dispose();
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_clients)
            {
                foreach (var client in _clients)
                {
                    client.Dispose();
                }
            }
        }
    }

    private string ThroughRelay(Relay relay) => new NpgsqlConnectionStringBuilder(factory.ConnectionString) { Host = "127.0.0.1", Port = relay.Port }.ConnectionString;

    private (string Host, int Port) Upstream()
    {
        var builder = new NpgsqlConnectionStringBuilder(factory.ConnectionString);
        return (builder.Host!, builder.Port);
    }

    // ---------- K: the key ----------

    [Fact]
    public void The_key_is_the_hash_of_its_own_namespace_and_no_money_path_key_shares_it()
    {
        var expected = BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes("thebha:payment:reconciliation-scheduler:v1")));
        var key = BookingAdvisoryLockKeys.ForPaymentReconciliationScheduler();

        Assert.Equal(expected, key);
        Assert.DoesNotContain(
            key,
            new[]
            {
                BookingAdvisoryLockKeys.ForWebsiteSettings(),
                BookingAdvisoryLockKeys.ForPaymentAttempt(Guid.Empty),
                BookingAdvisoryLockKeys.ForPaymentTransaction("fake-test", "txn_1"),
                BookingAdvisoryLockKeys.ForHoldTransition(Guid.Empty),
                BookingAdvisoryLockKeys.ForReservationTransition(Guid.Empty),
                BookingAdvisoryLockKeys.ForReservationFolio(Guid.Empty),
                BookingAdvisoryLockKeys.ForNoShowReminderDigest(Guid.Empty),
                BookingAdvisoryLockKeys.ForIdempotency("hash")
            });
    }

    // ---------- A and S: the ask and the session ----------

    [Fact]
    public async Task A_held_right_is_one_dedicated_session_with_the_scheduler_lock_and_no_other_lock_or_transaction_and_closing_it_lets_go_of_everything()
    {
        Assert.Equal((0L, 0L), (await SessionsAsync(0), await SchedulerLocksAsync()));
        await using var session = (await Lease().TryAcquireAsync(CancellationToken.None))!;

        Assert.NotNull(session);
        Assert.Equal((1L, 1L, 1L, 0L), (await SessionsAsync(1), await SchedulerLocksAsync(), await AnyAdvisoryLocksAsync(), await OpenTransactionsAsync()));
        Assert.True(await session.VerifyAsync(CancellationToken.None));

        await session.DisposeAsync();
        await session.DisposeAsync(); // closing twice is closing once

        Assert.Equal((0L, 0L, 0L), (await SessionsAsync(0), await SchedulerLocksAsync(), await AnyAdvisoryLocksAsync())); // not pooled: the backend is gone, not parked
        Assert.True(session.IsLost);
    }

    [Fact]
    public async Task A_second_ask_is_refused_while_the_right_is_held_closes_its_connection_and_succeeds_after_the_holder_is_closed()
    {
        await using var holder = (await Lease().TryAcquireAsync(CancellationToken.None))!;

        Assert.Null(await Lease().TryAcquireAsync(CancellationToken.None));
        Assert.Equal((1L, 1L), (await SessionsAsync(1), await SchedulerLocksAsync())); // the refused ask left no connection behind

        await holder.DisposeAsync();
        await using var next = await Lease().TryAcquireAsync(CancellationToken.None);

        Assert.NotNull(next);
        Assert.Equal((1L, 1L), (await SessionsAsync(1), await SchedulerLocksAsync()));
    }

    [Fact]
    public async Task An_ask_that_fails_throws_and_leaves_no_connection_and_an_ask_cancelled_while_it_waits_for_an_answer_returns_promptly_and_leaves_none()
    {
        var wrong = new NpgsqlConnectionStringBuilder(factory.ConnectionString) { Database = "no_such_database_for_the_scheduler" }.ConnectionString;
        await Assert.ThrowsAnyAsync<Exception>(() => Lease(connectionString: wrong).TryAcquireAsync(CancellationToken.None));
        Assert.Equal(0L, await SessionsAsync(0));

        var (host, port) = Upstream();
        using var relay = new Relay(host, port) { Blackhole = true }; // the connection opens, nothing ever answers
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Lease(connectionString: ThroughRelay(relay)).TryAcquireAsync(cancellation.Token).WaitAsync(FailSafe));
        Assert.Equal((0L, 0L), (await SessionsAsync(0), await SchedulerLocksAsync()));
    }

    [Fact]
    public async Task Checks_made_at_once_are_answered_one_command_at_a_time_without_a_second_command_on_the_session()
    {
        await using var session = (await Lease().TryAcquireAsync(CancellationToken.None))!;

        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => session.VerifyAsync(CancellationToken.None)));

        Assert.All(answers, Assert.True);
        Assert.False(session.IsLost);
    }

    // ---------- P: the probe ----------

    [Fact]
    public async Task A_terminated_backend_is_a_lost_right_found_by_a_check_with_the_token_cancelled_and_the_close_still_clean()
    {
        var session = (await Lease(new(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5))).TryAcquireAsync(CancellationToken.None))!; // the monitor cannot be the one that finds it
        Assert.True(await TerminateSchedulerBackendAsync());

        Assert.False(await session.VerifyAsync(CancellationToken.None));

        Assert.True(session.IsLost);
        Assert.True(session.Lost.IsCancellationRequested);
        Assert.False(await session.VerifyAsync(CancellationToken.None)); // and it stays lost: nothing reconnects
        await session.DisposeAsync();
        Assert.Equal((0L, 0L), (await SessionsAsync(0), await SchedulerLocksAsync()));
    }

    [Fact]
    public async Task The_monitor_finds_a_terminated_backend_on_its_own_without_anyone_asking_and_only_when_its_wait_ends()
    {
        var tick = new SemaphoreSlim(0);
        var waits = 0;
        var settings = new PaymentReconciliationSchedulerSettings(
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5),
            async (_, token) =>
            {
                Interlocked.Increment(ref waits);
                await tick.WaitAsync(token);
            });
        await using var session = (await Lease(settings).TryAcquireAsync(CancellationToken.None))!;
        Assert.True(await TerminateSchedulerBackendAsync());
        using var found = new CancellationTokenSource();
        session.Lost.Register(() => found.Cancel());

        await Task.Delay(300);
        Assert.False(session.IsLost); // the wait has not ended: no probe has run, so nothing is known yet

        tick.Release();
        await Task.Delay(Timeout.Infinite, found.Token).ContinueWith(_ => { }).WaitAsync(FailSafe); // returns when the loss is reported

        Assert.True(session.IsLost);
        Assert.Equal(1, Volatile.Read(ref waits));
    }

    [Fact]
    public async Task A_connection_that_stops_answering_is_a_lost_right_within_the_probe_timeout_while_PostgreSQL_still_shows_the_lock_and_closing_it_is_bounded()
    {
        var (host, port) = Upstream();
        using var relay = new Relay(host, port);
        var session = (await Lease(new(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(1)), ThroughRelay(relay)).TryAcquireAsync(CancellationToken.None))!;
        Assert.True(await session.VerifyAsync(CancellationToken.None));
        Assert.Equal(1L, await SchedulerLocksAsync());

        relay.Blackhole = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(await session.VerifyAsync(CancellationToken.None).WaitAsync(FailSafe));

        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(10));
        Assert.True(session.IsLost);
        Assert.Equal(1L, await SchedulerLocksAsync()); // PostgreSQL has not let go, and the holder no longer counts on it
        clock.Restart();
        await session.DisposeAsync().AsTask().WaitAsync(FailSafe);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        relay.Dispose();
        Assert.Equal((0L, 0L), (await SessionsAsync(0), await SchedulerLocksAsync())); // the lock goes with the socket
    }

    [Fact]
    public async Task A_check_cancelled_by_the_caller_is_that_cancellation_and_not_a_lost_right()
    {
        await using var session = (await Lease().TryAcquireAsync(CancellationToken.None))!;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.VerifyAsync(cancelled.Token));

        Assert.False(session.IsLost);
        Assert.True(await session.VerifyAsync(CancellationToken.None));
    }

    // ---------- C1: one command at a time, and none after a probe was given up on ----------

    private static int Occurrences(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private (PaymentReconciliationSchedulerSettings Settings, ConcurrentQueue<string> Commands) Observed(TimeSpan timeout)
    {
        var commands = new ConcurrentQueue<string>();
        return (new PaymentReconciliationSchedulerSettings(TimeSpan.FromMinutes(5), timeout, null, commands.Enqueue), commands);
    }

    private async Task AssertClosedForRealAsync()
    {
        Assert.Equal((0L, 0L), (await SessionsAsync(0), await SchedulerLocksAsync())); // seen from a connection of the test: no backend, no lock
        await using var contender = await Lease().TryAcquireAsync(CancellationToken.None);
        Assert.NotNull(contender); // and another session can have the right
    }

    [Fact]
    public async Task A_probe_the_wait_gave_up_on_is_followed_by_no_command_from_a_queued_check_a_dispose_or_a_second_dispose_and_the_connection_is_really_closed()
    {
        var (settings, commands) = Observed(TimeSpan.FromSeconds(1));
        var (host, port) = Upstream();
        using var relay = new Relay(host, port);
        var session = (await Lease(settings, ThroughRelay(relay)).TryAcquireAsync(CancellationToken.None))!;
        Assert.Equal(1L, await SchedulerLocksAsync());
        var wire = relay.Sent.Length;
        relay.Blackhole = true;

        var first = session.VerifyAsync(CancellationToken.None); // the probe goes out and is never answered
        await Task.Delay(300);
        var queued = session.VerifyAsync(CancellationToken.None); // waits behind it
        await Task.Delay(300);
        var disposing = session.DisposeAsync().AsTask(); // cleanup at the same time
        var disposingAgain = session.DisposeAsync().AsTask();

        Assert.False(await first.WaitAsync(FailSafe));
        Assert.False(await queued.WaitAsync(FailSafe));
        await disposing.WaitAsync(FailSafe);
        await disposingAgain.WaitAsync(FailSafe);

        Assert.True(session.IsLost);
        Assert.Equal(1, commands.Count(command => command.Contains("pg_locks"))); // the one that is still unanswered, and no second probe
        Assert.DoesNotContain(commands, command => command.Contains("pg_advisory_unlock"));
        var sent = relay.Sent[wire..];
        Assert.Equal((1, 0), (Occurrences(sent, "pg_locks"), Occurrences(sent, "pg_advisory_unlock"))); // nor did one reach the wire
        await AssertClosedForRealAsync();
    }

    [Fact]
    public async Task A_probe_that_is_answered_late_does_not_give_the_right_back_and_nothing_is_sent_after_it()
    {
        var (settings, commands) = Observed(TimeSpan.FromSeconds(1));
        var (host, port) = Upstream();
        using var relay = new Relay(host, port);
        var session = (await Lease(settings, ThroughRelay(relay)).TryAcquireAsync(CancellationToken.None))!;
        relay.Hold = true; // PostgreSQL will answer, but not yet

        Assert.False(await session.VerifyAsync(CancellationToken.None).WaitAsync(FailSafe));
        await relay.ReleaseHeld(); // the answer ("held") arrives after the wait was given up
        await Task.Delay(300);

        Assert.True(session.IsLost);
        Assert.True(session.Lost.IsCancellationRequested);
        Assert.False(await session.VerifyAsync(CancellationToken.None));
        await session.DisposeAsync().AsTask().WaitAsync(FailSafe);
        Assert.Equal(1, commands.Count(command => command.Contains("pg_locks")));
        Assert.DoesNotContain(commands, command => command.Contains("pg_advisory_unlock"));
        Assert.DoesNotContain("pg_advisory_unlock", relay.Sent);
        await AssertClosedForRealAsync();
    }

    [Fact]
    public async Task A_check_cancelled_before_it_sends_anything_sends_nothing_and_leaves_the_session_usable()
    {
        var (settings, commands) = Observed(TimeSpan.FromSeconds(5));
        await using var session = (await Lease(settings).TryAcquireAsync(CancellationToken.None))!;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.VerifyAsync(cancelled.Token));

        Assert.Empty(commands);
        Assert.False(session.IsLost);
        Assert.True(await session.VerifyAsync(CancellationToken.None));
        Assert.Single(commands);
    }

    [Fact]
    public async Task A_check_cancelled_while_its_probe_is_running_throws_the_callers_cancellation_but_the_session_is_lost_and_sends_nothing_more()
    {
        var (settings, commands) = Observed(TimeSpan.FromSeconds(5));
        var (host, port) = Upstream();
        using var relay = new Relay(host, port);
        var session = (await Lease(settings, ThroughRelay(relay)).TryAcquireAsync(CancellationToken.None))!;
        relay.Blackhole = true;
        using var cancellation = new CancellationTokenSource();

        var running = session.VerifyAsync(cancellation.Token);
        await Task.Delay(300);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(FailSafe));

        Assert.True(session.IsLost); // the probe was not shown to have ended: the connection is not used again
        Assert.False(await session.VerifyAsync(CancellationToken.None));
        await session.DisposeAsync().AsTask().WaitAsync(FailSafe);
        Assert.Equal(1, commands.Count);
        Assert.DoesNotContain("pg_advisory_unlock", relay.Sent);
        await AssertClosedForRealAsync();
    }

    [Fact]
    public async Task A_healthy_shutdown_unlocks_once_even_when_it_is_asked_for_twice_at_once_and_sends_nothing_afterwards()
    {
        var commands = new ConcurrentQueue<string>();
        var session = (await Lease(new PaymentReconciliationSchedulerSettings(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5), null, commands.Enqueue)).TryAcquireAsync(CancellationToken.None))!;
        await Task.Delay(300); // the monitor has probed a few times

        await Task.WhenAll(session.DisposeAsync().AsTask(), session.DisposeAsync().AsTask()).WaitAsync(FailSafe);
        var seen = commands.Count;
        await Task.Delay(300);

        Assert.Equal(1, commands.Count(command => command.Contains("pg_advisory_unlock")));
        Assert.Equal(seen, commands.Count);
        await AssertClosedForRealAsync();
    }
}
