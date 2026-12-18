using System.Collections.Concurrent;
using Npgsql;
using TheBha.Application.Payments;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR15C2: the only payment capability that exists, and it lives in the test assembly: nothing in the product registers it, so a host without a test registration has no provider at all. It keeps its promise as the real
/// contract states it: the session of one <see cref="CreatePaymentSession.ProviderReference"/> is made once and every later or concurrent call returns that one (the session text is a function of the reference, so two calls cannot differ).
/// Every call is counted, the sessions it logically made are counted apart, and each call looks at PostgreSQL from a second connection (any advisory lock, any transaction left open), so a test can state "the gateway ran outside every
/// transaction and lock" from what the database itself reported. The hooks let a test stop a call at a chosen point, fail it before or after the session exists, change the answer or advance the clock inside it.
/// </summary>
public sealed class FakeCheckoutGateway(string connectionString) : IPaymentCheckoutGateway
{
    private readonly ConcurrentQueue<CreatePaymentSession> _calls = new();
    private readonly ConcurrentDictionary<string, CreatePaymentSession> _sessions = new();
    private readonly ConcurrentQueue<(long AdvisoryLocks, long OpenTransactions)> _probes = new();
    private int _failBefore;
    private int _failAfter;

    public string Provider { get; init; } = "fake-test";

    public string CheckoutOrigin { get; init; } = "https://pay.fake.test";

    /// <summary>PR17A4 opt-in: the fake issues a signed link that cannot be rebuilt from its reference and says so through the port. Off by default, so every earlier test keeps the rebuilt-link contract.</summary>
    public bool StoresCheckoutUrl { get; init; }

    /// <summary>The date text the stored-link mode signs with: a fixed fixture, apart from the test clock, the attempt's creation time and its expiry.</summary>
    public string TransactionDate { get; init; } = "20250102030405";

    /// <summary>Awaited at the start of every call, before the session exists (a barrier, a clock change).</summary>
    public Func<CreatePaymentSession, Task>? BeforeCreate { get; set; }

    /// <summary>Awaited once the session exists and before the answer is given (a lost answer, a change of state in between).</summary>
    public Func<CreatePaymentSession, Task>? AfterCreate { get; set; }

    /// <summary>Replaces the answer (a link on another origin, a padded reference, a different session): called with the call's ordinal, from 1.</summary>
    public Func<int, PaymentSessionCreated, PaymentSessionCreated>? Answer { get; set; }

    public int Calls => _calls.Count;

    public IReadOnlyCollection<CreatePaymentSession> Requests => [.. _calls];

    /// <summary>How many distinct sessions were really made: the idempotency the contract promises.</summary>
    public int LogicalSessions => _sessions.Count;

    public (long AdvisoryLocks, long OpenTransactions)[] Probes => [.. _probes];

    /// <summary>The next call fails before it makes a session (a timeout, a temporary error).</summary>
    public void FailNextBeforeSession() => Interlocked.Exchange(ref _failBefore, 1);

    /// <summary>The next call makes its session and then fails: the answer is lost and the session exists.</summary>
    public void FailNextAfterSession() => Interlocked.Exchange(ref _failAfter, 1);

    /// <summary>Derived from the reference (so every call for it gives the same session) without containing it: the provider reference never appears in a link.</summary>
    public static string SessionRefOf(string providerReference) =>
        "fsess_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(providerReference)))[..24].ToLowerInvariant();

    /// <summary>
    /// A stored-link session as a VNPAY-shaped adapter would answer: the reference, amount and date go into the link's query and into a hash standing for the signature, so a test can see that the stored link and the stored date belong together.
    /// Pure and keyed by every argument, so two different sessions never share a link or a date.
    /// </summary>
    public string StoredUrl(CreatePaymentSession request, string sessionRef, string date)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{sessionRef}|{request.AmountVnd}|{date}"))).ToLowerInvariant();
        return $"{CheckoutOrigin}/pay?txn={Uri.EscapeDataString(sessionRef)}&amount={request.AmountVnd * 100}&created={date}&hash={hash}";
    }

    public PaymentSessionCreated StoredSession(CreatePaymentSession request, string sessionRef, string date) => new(sessionRef, StoredUrl(request, sessionRef, date), date);

    public string BuildCheckoutUrl(string providerSessionRef) =>
        StoresCheckoutUrl ? throw new InvalidOperationException("A stored-link gateway's link cannot be rebuilt.") : $"{CheckoutOrigin}/checkout/{Uri.EscapeDataString(providerSessionRef)}";

    public async Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken)
    {
        _calls.Enqueue(request);
        var ordinal = _calls.Count;
        _probes.Enqueue(await ProbeAsync(cancellationToken));
        if (BeforeCreate is { } before)
        {
            await before(request).WaitAsync(cancellationToken);
        }

        if (Interlocked.Exchange(ref _failBefore, 0) == 1)
        {
            throw new PaymentGatewayUnavailableException();
        }

        var made = _sessions.GetOrAdd(request.ProviderReference, request);
        if (made != request)
        {
            throw new InvalidOperationException("The same reference was asked again with other parameters.");
        }

        if (AfterCreate is { } after)
        {
            await after(request);
        }

        if (Interlocked.Exchange(ref _failAfter, 0) == 1)
        {
            throw new PaymentGatewayUnavailableException();
        }

        var answer = StoresCheckoutUrl
            ? StoredSession(request, SessionRefOf(request.ProviderReference), TransactionDate)
            : new PaymentSessionCreated(SessionRefOf(request.ProviderReference), BuildCheckoutUrl(SessionRefOf(request.ProviderReference)));
        return Answer is { } change ? change(ordinal, answer) : answer;
    }

    public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope) => throw new NotSupportedException("C2 has no notification.");

    public Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken) => throw new NotSupportedException("C2 has no lookup.");

    /// <summary>Advisory locks held by any backend and transactions left open (not this probe), seen from a second connection at the moment of the call.</summary>
    private async Task<(long, long)> ProbeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT (SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND pid <> pg_backend_pid()),
                   (SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%')
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }
}
