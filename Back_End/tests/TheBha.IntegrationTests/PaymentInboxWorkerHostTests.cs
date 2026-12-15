using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 payment inbox worker host wiring, on PostgreSQL: the API host composes the inbox worker only when <c>Booking:OnlinePayment:InboxWorker:Enabled</c> is true. These tests use the REAL composition (nothing of the worker path is
/// registered by the test except the seams that have no runtime implementation: a fake gateway, two fake merchant seams and the worker's wait): a webhook is POSTed over HTTP, the hosted worker (its pass released by the test, no sleep) reads the committed inbox
/// row, asks the fake provider by the stored reference and takes the real processor and stores to Tx D. The default host has no worker; a bad switch or a missing seam stops the host before any lookup or write.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentInboxWorkerHostTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory), IDisposable
{
    private const string Route = "/api/v1/payments/webhooks/fake-test";
    private const string Section = "Booking:OnlinePayment:InboxWorker";
    private const string Merchant = "merchant-synthetic";
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);
    private static DateTimeOffset Base => FixedUtc;
    private static DateTimeOffset Observed => Base.AddMinutes(5);
    private static DateTimeOffset Paid => Base.AddMinutes(4).AddTicks(1_234_567);
    private readonly DateTimeOffset _clockWas = factory.Clock.UtcNow;

    /// <summary>The collection shares one clock: leave it as this test found it.</summary>
    public void Dispose() => Factory.Clock.UtcNow = _clockWas;

    /// <summary>One provider name for both halves of a provider: the webhook authenticates with the notification fake, the worker asks with the lookup fake (two gateways of one name would be ambiguous and a 404).</summary>
    private sealed class Gateway(FakeNotificationGateway notify, FakeReferenceLookupGateway lookup) : IPaymentGateway
    {
        public FakeNotificationGateway Notify { get; } = notify;

        public FakeReferenceLookupGateway Lookup { get; } = lookup;

        public string Provider => Notify.Provider;

        public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope) => Notify.VerifyNotification(envelope);

        public Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken) => Lookup.QueryByReferenceAsync(providerReference, cancellationToken);

        public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Merchants : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) => Task.FromResult<string?>(Merchant);
    }

    private sealed class NoOtherMerchant : IPaymentKnownMerchants
    {
        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    // ---------- fixtures ----------

    private async Task<PaymentAttemptView> AttemptAsync()
    {
        await SeedAsync();
        return Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(), NewKey(), NewToken())).Attempt);
    }

    private static GatewayCharge Tx(string id, long amount, string currency = "VND", string merchant = Merchant, GatewayChargeState state = GatewayChargeState.Paid) =>
        new(id, state, amount, currency, merchant, Paid);

    private Gateway NewGateway(string reference, params GatewayCharge[] charges) =>
        new(new FakeNotificationGateway(), new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus> { [reference] = new(reference, charges, null) }));

    /// <summary>A host from the real composition. Only the seams with no runtime implementation are registered here, each only when asked.</summary>
    private WebApplicationFactory<Program> WorkerHost(
        Gateway? gateway, WorkerTicks? ticks = null, string? enabled = "true", bool merchants = true, bool knownMerchants = true, params (string Key, string Value)[] settings) =>
        Host(
            enableDirect: false,
            configure: builder =>
            {
                if (enabled is not null)
                {
                    builder.UseSetting($"{Section}:Enabled", enabled);
                }

                foreach (var (key, value) in settings)
                {
                    builder.UseSetting($"{Section}:{key}", value);
                }

                builder.ConfigureServices(services =>
                {
                    if (gateway is not null)
                    {
                        services.AddSingleton<IPaymentGateway>(gateway);
                    }

                    if (merchants)
                    {
                        services.AddSingleton<IPaymentExpectedMerchants, Merchants>();
                    }

                    if (knownMerchants)
                    {
                        services.AddSingleton<IPaymentKnownMerchants, NoOtherMerchant>();
                    }

                    if (ticks is not null)
                    {
                        services.AddSingleton(new PaymentInboxRecoveryWorkerPause(ticks.Pause));
                    }
                });
            });

    private async Task<HttpStatusCode> PostWebhookAsync(WebApplicationFactory<Program> host, Gateway gateway, string eventId, string reference, DateTimeOffset at)
    {
        Factory.Clock.UtcNow = at;
        var (body, headers) = gateway.Notify.Signed(eventId, reference);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = new ByteArrayContent(body) };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return (await client.SendAsync(request)).StatusCode;
    }

    private async Task<string> SnapshotAsync(bool withInbox)
    {
        var parts = new List<string>();
        foreach (var table in new[] { "PaymentTransactions", "PaymentChargeEvidence", "PaymentAttempts", "InventoryHolds", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents", "AdminActivities" }.Concat(withInbox ? ["PaymentProviderEvents"] : []))
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts);
    }

    private Task<long> InboxAsync(string status = "Received") => ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "PaymentProviderEvents" WHERE "ProcessingStatus" = '{status}' """);

    private Task<string> ChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("WaitReason", '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> AttemptStatusAsync(Guid attemptId) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptId}' """);

    private Task<long> HeldLocksAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");

    private Task<long> OpenTransactionsAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");

    private async Task AssertQuietAsync() => Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));

    private async Task AssertNothingBookedAsync()
    {
        Assert.Equal(0, await CountAsync("Reservations"));
        Assert.Equal(0, await CountAsync("FolioEntries"));
        Assert.Equal(0, await CountAsync("EmailOutboxEvents"));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
    }

    /// <summary>Exactly one booking: one reservation, one folio Payment and one RoomCharge, one confirmation e-mail and one Calendar event per unit.</summary>
    private async Task AssertOneBookingAsync()
    {
        Assert.Equal(1, await CountAsync("Reservations"));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'Payment' """));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'RoomCharge' """));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = 'ReservationConfirmed' """));
        Assert.Equal(await CountAsync("ReservationUnits"), await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
    }

    private static string FlattenedMessages(Exception exception)
    {
        var parts = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            parts.Add(current.Message);
        }

        return string.Join(" | ", parts);
    }

    // ---------- A1: off by default ----------

    [Fact]
    public async Task The_default_host_has_no_inbox_worker_and_a_webhook_for_a_provider_nobody_registered_is_404_with_no_row_and_no_lookup()
    {
        var attempt = await AttemptAsync();
        var gateway = NewGateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        using var host = Host(enableDirect: false);

        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<PaymentInboxRecoveryWorker>());
        Assert.Null(host.Services.GetService<PaymentInboxRecoveryWorker>());
        Assert.Null(host.Services.GetService<PaymentInboxRecoveryWorkerOptions>());
        Assert.Null(host.Services.GetService<PaymentChargeProcessing>());
        Assert.Null(host.Services.GetService<IPaymentInboxReader>());
        Assert.Empty(host.Services.GetServices<IPaymentGateway>());
        Assert.Equal(HttpStatusCode.NotFound, await PostWebhookAsync(host, gateway, "evt_1", attempt.ProviderReference, Base.AddMinutes(1)));

        Assert.Equal((0L, 0), (await InboxAsync(), gateway.Lookup.Calls.Length));
        await AssertNothingBookedAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task A_host_with_a_gateway_but_without_the_switch_takes_the_webhook_and_nothing_more_no_worker_no_merchant_seam_no_lookup(string? enabled)
    {
        var attempt = await AttemptAsync();
        var gateway = NewGateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        using var host = WorkerHost(gateway, enabled: enabled, merchants: false, knownMerchants: false); // no merchant seam: nothing asks for one while the switch is off

        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<PaymentInboxRecoveryWorker>());
        Assert.Null(host.Services.GetService<PaymentInboxRecovery>());
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(host, gateway, "evt_1", attempt.ProviderReference, Base.AddMinutes(1)));

        // The row is committed and stays Received: no worker is there to look at it.
        Assert.Equal((1L, 0, "Initiated"), (await InboxAsync(), gateway.Lookup.Calls.Length, await AttemptStatusAsync(attempt.AttemptId)));
        await AssertNothingBookedAsync();
    }

    // ---------- A2: on, and the checks at start ----------

    [Fact]
    public async Task A_host_with_the_switch_on_has_exactly_one_worker_whose_options_are_the_sections_values_checked_before_the_host_listens()
    {
        var attempt = await AttemptAsync();
        var gateway = NewGateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));

        using (var host = WorkerHost(gateway, new WorkerTicks()))
        {
            Assert.Single(host.Services.GetServices<IHostedService>().OfType<PaymentInboxRecoveryWorker>());
            Assert.Equal(new PaymentInboxRecoveryWorkerOptions(), host.Services.GetRequiredService<PaymentInboxRecoveryWorkerOptions>()); // defaults when the section holds only the switch
        }

        using (var host = WorkerHost(gateway, new WorkerTicks(), settings: [("BatchSize", "3"), ("Pause", "00:00:02"), ("LookupTimeout", "00:00:05"), ("MaxConsecutiveRowFaults", "2")]))
        {
            Assert.Equal(
                new PaymentInboxRecoveryWorkerOptions { BatchSize = 3, Pause = TimeSpan.FromSeconds(2), LookupTimeout = TimeSpan.FromSeconds(5), MaxConsecutiveRowFaults = 2 },
                host.Services.GetRequiredService<PaymentInboxRecoveryWorkerOptions>());
        }

        Assert.Empty(gateway.Lookup.Calls);
    }

    [Theory]
    [InlineData("no-gateway", "IPaymentGateway")]
    [InlineData("no-expected-merchants", "IPaymentExpectedMerchants")]
    [InlineData("no-known-merchants", "IPaymentKnownMerchants")]
    [InlineData("bad-switch", "InboxWorker:Enabled")]
    [InlineData("lookup-timeout-zero", "InboxWorker:LookupTimeout")]
    [InlineData("lookup-timeout-negative", "InboxWorker:LookupTimeout")]
    [InlineData("lookup-timeout-over-the-limit", "InboxWorker:LookupTimeout")]
    [InlineData("batch-zero", "InboxWorker:BatchSize")]
    [InlineData("batch-over-the-limit", "InboxWorker:BatchSize")]
    [InlineData("pause-zero", "InboxWorker:Pause")]
    [InlineData("faults-zero", "InboxWorker:MaxConsecutiveRowFaults")]
    public async Task A_host_with_a_bad_switch_or_a_missing_seam_does_not_start_and_asks_the_provider_and_writes_nothing(string kind, string named)
    {
        var attempt = await AttemptAsync();
        var gateway = NewGateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        Assert.Equal(HttpStatusCode.OK, (await WithPostAsync(gateway, attempt)).Status); // a committed Received row that a started worker would pick up
        var before = await SnapshotAsync(withInbox: true);

        var started = false;
        var failure = Record.Exception(() =>
        {
            using var host = kind switch
            {
                "no-gateway" => WorkerHost(null, new WorkerTicks()),
                "no-expected-merchants" => WorkerHost(gateway, new WorkerTicks(), merchants: false),
                "no-known-merchants" => WorkerHost(gateway, new WorkerTicks(), knownMerchants: false),
                "bad-switch" => WorkerHost(gateway, new WorkerTicks(), enabled: "maybe"),
                "lookup-timeout-zero" => WorkerHost(gateway, new WorkerTicks(), settings: ("LookupTimeout", "00:00:00")),
                "lookup-timeout-negative" => WorkerHost(gateway, new WorkerTicks(), settings: ("LookupTimeout", "-00:00:01")),
                "lookup-timeout-over-the-limit" => WorkerHost(gateway, new WorkerTicks(), settings: ("LookupTimeout", "60.00:00:00")),
                "batch-zero" => WorkerHost(gateway, new WorkerTicks(), settings: ("BatchSize", "0")),
                "batch-over-the-limit" => WorkerHost(gateway, new WorkerTicks(), settings: ("BatchSize", "101")),
                "pause-zero" => WorkerHost(gateway, new WorkerTicks(), settings: ("Pause", "00:00:00")),
                _ => WorkerHost(gateway, new WorkerTicks(), settings: ("MaxConsecutiveRowFaults", "0"))
            };
            _ = host.Services;
            started = true;
        });

        Assert.False(started);
        Assert.NotNull(failure);
        Assert.Contains(named, FlattenedMessages(failure));
        Assert.Empty(gateway.Lookup.Calls);
        Assert.Equal(before, await SnapshotAsync(withInbox: true));
        await AssertQuietAsync();
    }

    private async Task<(HttpStatusCode Status, string Reference)> WithPostAsync(Gateway gateway, PaymentAttemptView attempt)
    {
        using var plain = WorkerHost(gateway, enabled: null, merchants: false, knownMerchants: false); // the intake only, no worker
        return (await PostWebhookAsync(plain, gateway, "evt_pre", attempt.ProviderReference, Base.AddMinutes(1)), attempt.ProviderReference);
    }

    // ---------- A3: webhook over HTTP, hosted worker, Tx D ----------

    [Fact]
    public async Task A_webhook_over_HTTP_is_taken_in_and_the_hosted_worker_settles_it_from_the_providers_own_answer_into_one_booking()
    {
        var attempt = await AttemptAsync();
        var gateway = NewGateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var ticks = new WorkerTicks();
        using var host = WorkerHost(gateway, ticks);
        _ = host.Services; // a factory host starts on first use: the hosted worker is started here
        await ticks.ArriveAsync(); // the hosted worker is up and waiting for its first pass

        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(host, gateway, "evt_1", attempt.ProviderReference, Base.AddMinutes(1)));

        // The webhook alone changed nothing but the inbox: it is a prompt to look, not a payment.
        Assert.Equal((1L, 0, "Initiated"), (await InboxAsync(), gateway.Lookup.Calls.Length, await AttemptStatusAsync(attempt.AttemptId)));
        await AssertNothingBookedAsync();
        Assert.Equal(0, await CountAsync("PaymentTransactions"));

        Factory.Clock.UtcNow = Observed;
        await ticks.PassAsync();

        Assert.Equal([attempt.ProviderReference], gateway.Lookup.Calls); // the provider was asked by the reference stored on the committed row
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync("txn_1"), await AttemptStatusAsync(attempt.AttemptId)));
        Assert.Equal(1, await CountAsync("PaymentTransactions"));
        Assert.Equal(1L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentAttempts" WHERE "Status" = 'Confirmed' AND "ReservationId" IS NOT NULL """));
        var postingKey = PaymentSettlementRules.PostingKey("fake-test", "txn_1"); // the one key that a gateway Payment of this provider transaction can have
        Assert.Equal(1L, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'Payment' AND "PostingKey" = '{postingKey}' """));
        await AssertOneBookingAsync();
        Assert.Equal(1L, await InboxAsync()); // the row stays Received after a settlement (PR16M)
        Assert.All(gateway.Lookup.Probes, seen => Assert.Equal((0L, 0L), seen)); // no advisory lock and no open transaction while the provider was asked
        await AssertQuietAsync();
    }

    // ---------- A4: the provider's answer decides, not the webhook ----------

    [Theory]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("merchant")]
    [InlineData("unpaid")]
    public async Task A_webhook_for_money_the_provider_does_not_confirm_is_200_and_books_nothing(string kind)
    {
        var attempt = await AttemptAsync();
        var gateway = NewGateway(
            attempt.ProviderReference,
            kind switch
            {
                "amount" => Tx("txn_1", attempt.PayableAmount + 1),
                "currency" => Tx("txn_1", attempt.PayableAmount, currency: "USD"),
                "merchant" => Tx("txn_1", attempt.PayableAmount, merchant: "someone-else"),
                _ => Tx("txn_1", attempt.PayableAmount, state: GatewayChargeState.Pending)
            });
        var ticks = new WorkerTicks();
        using var host = WorkerHost(gateway, ticks);
        _ = host.Services; // a factory host starts on first use: the hosted worker is started here
        await ticks.ArriveAsync();

        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(host, gateway, "evt_1", attempt.ProviderReference, Base.AddMinutes(1))); // the webhook says nothing about money
        Factory.Clock.UtcNow = Observed;
        await ticks.PassAsync();

        Assert.Single(gateway.Lookup.Calls);
        await AssertNothingBookedAsync();
        switch (kind)
        {
            case "amount": // recorded, then classified as a mismatch (ADR 0012: UnderReview, refund only); the attempt waits for a person
                Assert.Equal(("UnderReview|Mismatch|-", "NeedsReview", 1), (await ChargeAsync("txn_1"), await AttemptStatusAsync(attempt.AttemptId), await CountAsync("PaymentTransactions")));
                break;
            case "currency" or "merchant": // evidence only: no Charge, the attempt is untouched
                Assert.Equal((0, 1, "Initiated"), (await CountAsync("PaymentTransactions"), await CountAsync("PaymentChargeEvidence"), await AttemptStatusAsync(attempt.AttemptId)));
                break;
            default:
                Assert.NotEqual("Confirmed", await AttemptStatusAsync(attempt.AttemptId));
                break;
        }

        Assert.Equal(1L, await InboxAsync());
        await AssertQuietAsync();
    }

    // ---------- A5: replays ----------

    [Fact]
    public async Task The_same_event_again_and_another_event_for_the_same_transaction_add_no_charge_booking_payment_outbox_or_calendar_event()
    {
        var attempt = await AttemptAsync();
        var gateway = NewGateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var ticks = new WorkerTicks();
        using var host = WorkerHost(gateway, ticks);
        _ = host.Services; // a factory host starts on first use: the hosted worker is started here
        await ticks.ArriveAsync();
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(host, gateway, "evt_1", attempt.ProviderReference, Base.AddMinutes(1)));
        Factory.Clock.UtcNow = Observed;
        await ticks.PassAsync();
        await AssertOneBookingAsync();
        var settled = await SnapshotAsync(withInbox: false);
        var asked = gateway.Lookup.Calls.Length;

        // The same event again: the intake answers 200 and keeps one row; another event for the same provider transaction: a second row.
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(host, gateway, "evt_1", attempt.ProviderReference, Observed.AddMinutes(1)));
        Assert.Equal(1L, await InboxAsync());
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(host, gateway, "evt_2", attempt.ProviderReference, Observed.AddMinutes(2)));
        Assert.Equal(2L, await InboxAsync());

        Factory.Clock.UtcNow = Observed.AddMinutes(3);
        await ticks.PassAsync();
        await ticks.PassAsync();

        Assert.True(gateway.Lookup.Calls.Length >= asked + 2, "The worker met the same transaction again."); // both rows are still Received, so the sweep asks again
        Assert.Equal(settled, await SnapshotAsync(withInbox: false)); // not one row, version or stamp of the money, booking, folio, outbox or Calendar moved
        Assert.Equal(1, await CountAsync("PaymentTransactions"));
        Assert.Equal("Applied|-|-", await ChargeAsync("txn_1"));
        await AssertOneBookingAsync();
        await AssertQuietAsync();
    }

    // ---------- A6: the host's stop ----------

    [Fact]
    public async Task Stopping_the_host_cancels_a_lookup_that_is_waiting_ends_the_worker_cleanly_and_changes_nothing()
    {
        var attempt = await AttemptAsync();
        var gateway = NewGateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Lookup.BeforeAnswer = async (_, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult(); // the lookup saw the host's stopping token
                throw;
            }
        };
        var ticks = new WorkerTicks();
        var host = WorkerHost(gateway, ticks);
        var worker = host.Services.GetRequiredService<PaymentInboxRecoveryWorker>();
        await ticks.ArriveAsync();
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(host, gateway, "evt_1", attempt.ProviderReference, Base.AddMinutes(1)));
        Factory.Clock.UtcNow = Observed;
        var before = await SnapshotAsync(withInbox: true);
        ticks.Release();
        await started.Task.WaitAsync(FailSafe); // the lookup is under way

        await host.DisposeAsync().AsTask().WaitAsync(FailSafe); // the host stops: its stopping token is the only thing that ends the lookup

        await cancelled.Task.WaitAsync(FailSafe);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Single(gateway.Lookup.Calls);
        Assert.Equal(before, await SnapshotAsync(withInbox: true));
        await AssertNothingBookedAsync();
        Assert.Equal(1L, await InboxAsync());
        await AssertQuietAsync();
    }
}
