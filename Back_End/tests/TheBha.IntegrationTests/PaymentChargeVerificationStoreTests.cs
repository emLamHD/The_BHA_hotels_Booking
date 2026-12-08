using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16C on PostgreSQL: a notification committed to the inbox by one scope is looked up by recovery in a NEW scope with a fake built only from a fixture, and the answer is compared with the REAL attempt (read by the exact provider and
/// reference) and with a merchant the test supplies from the server side. A right answer matches; a wrong reference, amount or merchant, a reference that differs only by case, the same reference under another provider and a merchant that is only right for
/// another Property do not. Whatever the outcome, no inbox row, attempt, charge, booking, folio or outbox row changes and the provider is not asked again.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentChargeVerificationStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Merchant = "merchant-synthetic";
    private static readonly DateTimeOffset ReceivedAt = DateTimeOffset.Parse("2026-12-09T03:00:00Z");

    /// <summary>The test's own server-side merchant data: a merchant per (provider, Property), nothing else.</summary>
    private sealed class FixtureMerchants(Dictionary<(string Provider, Guid PropertyId), string> byProperty) : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) =>
            Task.FromResult(byProperty.TryGetValue((provider, propertyId), out var merchant) ? merchant : null);
    }

    private async Task<PaymentAttemptView> NewAttemptAsync()
    {
        await SeedAsync();
        var created = await CreateAsync(Req(), NewKey(), NewToken());
        return Assert.IsType<PaymentAttemptView>(created.Attempt);
    }

    private async Task ReceiveAsync(FakeNotificationGateway intake, string eventId, string reference)
    {
        var (body, headers) = intake.Signed(eventId, reference);
        await using var context = NewContext();
        var inbox = new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock);
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await inbox.ReceiveAsync(body, headers, CancellationToken.None));
    }

    private Task<string> WholeStateAsync() =>
        ScalarAsync<string>(
            """
            SELECT (SELECT coalesce(string_agg(to_jsonb(e)::text, '|' ORDER BY "Id"), '') FROM "PaymentProviderEvents" e) || '#' ||
                   (SELECT coalesce(string_agg(to_jsonb(a)::text, '|' ORDER BY "Id"), '') FROM "PaymentAttempts" a) AS "Value"
            """);

    private async Task<(PaymentChargeVerification[] Results, FakeReferenceLookupGateway Lookup)> VerifyAfterRestartAsync(
        Dictionary<string, GatewayReferenceStatus> fixture, Dictionary<(string, Guid), string> merchants, params string[] providers)
    {
        // The "restart": a new scope; the fake knows only its fixture, the readers only the database.
        var lookup = new FakeReferenceLookupGateway(Factory.ConnectionString, fixture);
        var gateways = (providers.Length == 0 ? [FakeProvider] : providers).Select(name => name == FakeProvider ? lookup : new FakeReferenceLookupGateway(Factory.ConnectionString, fixture) { Provider = name }).ToArray();
        await using var recoveryContext = NewContext();
        var batch = await new PaymentInboxRecovery(new PaymentProviderEventStore(recoveryContext), gateways).RecoverAsync(null, 10, CancellationToken.None);
        await using var readContext = NewContext();
        var verifier = new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(readContext), new FixtureMerchants(merchants));
        var results = new List<PaymentChargeVerification>();
        foreach (var item in batch.Lookups)
        {
            results.Add(await verifier.VerifyAsync(item, CancellationToken.None));
        }

        return ([.. results], lookup);
    }

    [Fact]
    public async Task A_committed_notification_is_looked_up_after_a_restart_and_the_right_charge_matches_the_real_attempt_without_changing_anything()
    {
        var attempt = await NewAttemptAsync();
        var propertyId = await ScalarAsync<Guid>($"""SELECT "PropertyId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);
        var intake = new FakeNotificationGateway();
        await ReceiveAsync(intake, "evt_ok", attempt.ProviderReference);
        var state = await WholeStateAsync();
        var written = await WrittenAsync();
        var queries = intake.Queries;

        var (results, lookup) = await VerifyAfterRestartAsync(
            new() { [attempt.ProviderReference] = new(attempt.ProviderReference, [new GatewayCharge("txn_1", GatewayChargeState.Paid, attempt.PayableAmount, "VND", Merchant)], null) },
            new() { [(FakeProvider, propertyId)] = Merchant });

        var result = Assert.Single(results);
        Assert.Equal(PaymentChargeVerificationOutcome.Compared, result.Outcome);
        Assert.Equal((attempt.AttemptId, propertyId), (result.AttemptId, result.PropertyId));
        Assert.Equal(new PaymentChargeVerdict("txn_1", PaymentChargeVerdictKind.Matched, PaymentChargeDivergence.None), Assert.Single(result.Verdicts));
        Assert.Equal([attempt.ProviderReference], lookup.Calls);
        Assert.Equal(queries, intake.Queries);
        Assert.All(lookup.Probes, probe => Assert.Equal((0L, 0L), probe)); // no advisory lock and no open transaction while the provider is asked
        Assert.Equal(state, await WholeStateAsync()); // inbox rows and attempts byte for byte: still Received, attempt untouched
        Assert.Equal(written, await WrittenAsync()); // no charge, booking, folio or outbox row
        Assert.Equal(0L, await CountAsync("PaymentTransactions"));
    }

    [Fact]
    public async Task A_wrong_amount_or_merchant_diverges_and_a_merchant_that_is_only_right_for_another_Property_is_not_accepted()
    {
        var attempt = await NewAttemptAsync();
        var propertyId = await ScalarAsync<Guid>($"""SELECT "PropertyId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);
        var intake = new FakeNotificationGateway();
        await ReceiveAsync(intake, "evt_wrong", attempt.ProviderReference);
        var state = await WholeStateAsync();
        var merchants = new Dictionary<(string, Guid), string> { [(FakeProvider, propertyId)] = Merchant, [(FakeProvider, Guid.NewGuid())] = "merchant-of-another-property" };

        var (results, _) = await VerifyAfterRestartAsync(
            new()
            {
                [attempt.ProviderReference] = new(
                    attempt.ProviderReference,
                    [
                        new GatewayCharge("txn_amount", GatewayChargeState.Paid, attempt.PayableAmount - 1, "VND", Merchant),
                        new GatewayCharge("txn_other_property_merchant", GatewayChargeState.Paid, attempt.PayableAmount, "VND", "merchant-of-another-property")
                    ],
                    null)
            },
            merchants);

        Assert.Equal(
            [
                new PaymentChargeVerdict("txn_amount", PaymentChargeVerdictKind.Diverged, PaymentChargeDivergence.Amount),
                new PaymentChargeVerdict("txn_other_property_merchant", PaymentChargeVerdictKind.Diverged, PaymentChargeDivergence.Merchant)
            ],
            Assert.Single(results).Verdicts);
        Assert.Equal(state, await WholeStateAsync());
    }

    [Fact]
    public async Task A_reference_that_differs_only_by_case_and_the_same_reference_under_another_provider_find_no_attempt()
    {
        var attempt = await NewAttemptAsync();
        var upper = attempt.ProviderReference.ToUpperInvariant();
        Assert.NotEqual(upper, attempt.ProviderReference);
        var intake = new FakeNotificationGateway();
        await ReceiveAsync(intake, "evt_case", upper);
        await InsertEventAsync("evt_other_provider", attempt.ProviderReference, "another-provider");
        var paid = new GatewayCharge("txn_1", GatewayChargeState.Paid, attempt.PayableAmount, "VND", Merchant);
        var state = await WholeStateAsync();

        var (results, _) = await VerifyAfterRestartAsync(
            new() { [upper] = new(upper, [paid], null), [attempt.ProviderReference] = new(attempt.ProviderReference, [paid], null) }, new(), FakeProvider, "another-provider");

        Assert.Equal(2, results.Length);
        Assert.All(results, result => Assert.Equal(PaymentChargeVerificationOutcome.NoAttempt, result.Outcome));
        Assert.All(results, result => Assert.Empty(result.Verdicts));
        Assert.Equal(state, await WholeStateAsync());
    }

    [Fact]
    public async Task An_answer_about_another_reference_and_a_Property_without_an_expected_merchant_give_no_match()
    {
        var attempt = await NewAttemptAsync();
        var intake = new FakeNotificationGateway();
        await ReceiveAsync(intake, "evt_basis", attempt.ProviderReference);
        var paid = new GatewayCharge("txn_1", GatewayChargeState.Paid, attempt.PayableAmount, "VND", Merchant);

        var (noBasis, _) = await VerifyAfterRestartAsync(new() { [attempt.ProviderReference] = new(attempt.ProviderReference, [paid], null) }, new());
        var (wrongReference, _) = await VerifyAfterRestartAsync(new() { [attempt.ProviderReference] = new("some_other_reference", [paid], null) }, new());

        var basis = Assert.Single(noBasis);
        Assert.Equal((PaymentChargeVerificationOutcome.NoExpectedMerchant, attempt.AttemptId), (basis.Outcome, basis.AttemptId));
        Assert.Empty(basis.Verdicts);
        var mismatch = Assert.Single(wrongReference);
        Assert.Equal(PaymentChargeVerificationOutcome.ReferenceMismatch, mismatch.Outcome);
        Assert.Null(mismatch.AttemptId);
    }

    private async Task InsertEventAsync(string eventId, string reference, string provider)
    {
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO "PaymentProviderEvents" ("Id", "Provider", "ProviderEventId", "ReceivedAtUtc", "SignatureValid", "PayloadHash", "ProcessingStatus", "ProviderReference")
            VALUES (gen_random_uuid(), @provider, @event, @at, true, repeat('a', 64), 'Received', @reference)
            """, connection);
        command.Parameters.AddWithValue("provider", provider);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("at", ReceivedAt);
        command.Parameters.AddWithValue("reference", reference);
        await command.ExecuteNonQueryAsync();
    }
}
