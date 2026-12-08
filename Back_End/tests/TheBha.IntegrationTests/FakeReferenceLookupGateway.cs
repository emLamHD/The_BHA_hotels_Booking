using System.Collections.Concurrent;
using Npgsql;
using TheBha.Application.Payments;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16B: a test-only gateway that only answers lookups, built from a fixture (reference to what the provider "says") and sharing nothing with the fake that authenticated the notification: after a restart it knows only its fixture.
/// At every lookup it also looks at the database from a SECOND connection and records what is open: advisory locks held by any backend and transactions left open. Nothing registers it at runtime.
/// </summary>
public sealed class FakeReferenceLookupGateway(string connectionString, IReadOnlyDictionary<string, GatewayReferenceStatus> fixture) : IPaymentGateway
{
    private readonly ConcurrentQueue<string> _calls = new();
    private readonly ConcurrentQueue<(long AdvisoryLocks, long OpenTransactions)> _probes = new();

    public string Provider { get; init; } = "fake-test";

    public string[] Calls => [.. _calls];

    public (long AdvisoryLocks, long OpenTransactions)[] Probes => [.. _probes];

    /// <summary>Awaited at every lookup after the probe and before the answer: a failure, a timeout, a cancellation.</summary>
    public Func<string, CancellationToken, Task>? BeforeAnswer { get; set; }

    public static GatewayReferenceStatus Paid(string reference, string transactionId, long amount = 1_000_000) =>
        new(reference, [new GatewayCharge(transactionId, GatewayChargeState.Paid, amount, "VND", "merchant-synthetic")], null);

    public async Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken)
    {
        _calls.Enqueue(providerReference);
        _probes.Enqueue(await ProbeAsync(cancellationToken));
        if (BeforeAnswer is { } before)
        {
            await before(providerReference, cancellationToken);
        }

        return fixture.TryGetValue(providerReference, out var status) ? status : new GatewayReferenceStatus(providerReference, [], null);
    }

    public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException("Recovery opens no session.");

    public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope) => throw new NotSupportedException("Recovery authenticates nothing: a notification is not needed.");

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
