using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8C: a QueryDR lookup of an attempt that the real checkout route bound to a merchant (A8B) asks VNPAY with THAT merchant: its code in the request, its key for the signature and for the check of the answer, the attempt's own stored reference, transaction date and amount. Everything
/// is made by the checkout and read back from a new scope: this file holds no UPDATE and no SQL that sets a reference, a merchant, a date or an amount. The "merchant source" of the host stands for the server's configuration and is moved after the first attempt; the selector given to the lookup is the
/// QueryDR side of the same configuration. Answers are signed and requests are checked by <see cref="VnpayQueryDrBoundSupport"/>, which takes nothing from the code under test. Nothing registers the lookup or the transport in any host. Every code, key, host and address is made up.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string BoundQueryIp = "192.0.2.10";

    /// <summary>What one checkout committed for one attempt, and what its PAY URL carried.</summary>
    private sealed record BoundChain(Guid Id, string Reference, string TxnRef, string TmnCode, string PayDate, string PayAmount, DateTimeOffset IssuedAt);

    private async Task<BoundChain> BoundChainAsync(BoundHosted bound, DateTimeOffset issuedAt, int offset)
    {
        bound.Gateway.IssueAt = _ => issuedAt; // the instant of signing: it becomes the date stored with the link
        using var client = bound.Host.CreateClient();
        var (created, json) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: offset));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = json.GetProperty("attemptId").GetGuid();
        var query = PayQuery(Url(json));
        var row = (await ScalarAsync<string>($"""SELECT "ProviderReference" || '|' || coalesce("ProviderMerchant", '-') || '|' || coalesce("CheckoutTransactionDate", '-') AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{id}' """)).Split('|');
        Assert.Equal(("bha_", "bha" + row[0]["bha_".Length..], query["vnp_TmnCode"], query["vnp_CreateDate"]), (row[0][..4], query["vnp_TxnRef"], row[1], row[2])); // the merchant, reference and date the PAY URL carried are the committed ones
        Assert.Equal(issuedAt.ToOffset(TimeSpan.FromHours(7)).ToString("yyyyMMddHHmmss"), row[2]);
        return new BoundChain(id, row[0], query["vnp_TxnRef"], row[1], row[2], query["vnp_Amount"], issuedAt);
    }

    private static VnpayQueryDrBoundSupport.RecordingHandler BoundAnswering(BoundChain chain, string key, string? tmnCode = null) =>
        new(_ => VnpayQueryDrBoundSupport.SignedAnswer(key, tmnCode ?? chain.TmnCode, chain.TxnRef, chain.PayAmount));

    /// <summary>The lookup, from a new database context, asking about the reference of <paramref name="chain"/> (or <paramref name="reference"/>), with a fresh keyless transport on a client that only knows <paramref name="handler"/>.</summary>
    private async Task<VnpayQueryDrLookupResult> BoundQueryAsync(BoundChain chain, VnpayMerchantConfigSelector selector, HttpMessageHandler handler, string? reference = null)
    {
        await using var context = NewContext();
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var transport = VnpayQueryDrHttpTransport.CreateKeyless(client, new VnpayQueryDrEndpointOptions(ChainEndpoint, TimeSpan.FromSeconds(30)), TimeProvider.System);
        var lookup = new VnpayQueryDrBoundMerchantLookup(new PaymentAttemptQuerySessionReader(context), transport, selector, new VnpayQueryDrBoundLookupOptions("vnpay", BoundQueryIp));
        return await lookup.QueryAsync(reference ?? chain.Reference, ChainRequestId, chain.IssuedAt.AddDays(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
    }

    private static void AssertAskedAs(BoundChain chain, VnpayQueryDrBoundSupport.RecordingHandler handler, string rightKey, string wrongKey)
    {
        using var document = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var root = document.RootElement;
        Assert.Equal((chain.TmnCode, chain.TxnRef, chain.PayDate), (root.GetProperty("vnp_TmnCode").GetString(), root.GetProperty("vnp_TxnRef").GetString(), root.GetProperty("vnp_TransactionDate").GetString()));
        Assert.NotEqual(chain.PayDate, root.GetProperty("vnp_CreateDate").GetString()); // the instant of the query is not the stored date
        Assert.True(VnpayQueryDrBoundSupport.RequestIsSignedWith(rightKey, root));
        Assert.False(VnpayQueryDrBoundSupport.RequestIsSignedWith(wrongKey, root));
    }

    private async Task<(string Snapshot, string Written)> BoundFootprintAsync() => (await ChainSnapshotAsync(), await WrittenAsync());

    private async Task AssertBoundUnchangedAsync((string Snapshot, string Written) before)
    {
        Assert.Equal(before, await BoundFootprintAsync()); // every row of every table a payment, booking or outbox could touch, with its version
        foreach (var table in new[] { "PaymentTransactions", "PaymentChargeEvidence", "PaymentProviderEvents", "Reservations", "FolioEntries", "EmailOutboxEvents" })
        {
            Assert.Equal(0, await CountAsync(table));
        }
    }

    [Fact]
    public async Task Each_attempt_is_asked_about_with_its_own_merchant_key_reference_date_and_amount_from_a_new_scope_after_the_property_moved_and_the_first_merchant_lost_the_right_to_issue()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        var first = await BoundChainAsync(bound, FixedUtc.AddMinutes(10).AddSeconds(7), offset: 3);
        property.Current = MerchantB; // the property moves to B; the next attempt is B's
        var second = await BoundChainAsync(bound, FixedUtc.AddMinutes(11).AddSeconds(9), offset: 6);
        Assert.Equal((MerchantA, MerchantB), (first.TmnCode, second.TmnCode));
        Assert.NotEqual(first.PayDate, second.PayDate);
        Assert.NotEqual(first.TxnRef, second.TxnRef);
        var before = await BoundFootprintAsync();
        var selector = BoundMerchants(aIssues: false); // A may no longer issue PAY links, and still signs QueryDR

        var firstHandler = BoundAnswering(first, KeyA);
        var asFirst = await BoundQueryAsync(first, selector, firstHandler);
        var secondHandler = BoundAnswering(second, KeyB);
        var asSecond = await BoundQueryAsync(second, selector, secondHandler);

        Assert.Equal((VnpayQueryDrLookupOutcome.Called, VnpayQueryDrCallOutcome.Verified), (asFirst.Outcome, asFirst.Call!.Outcome));
        Assert.Equal((VnpayQueryDrLookupOutcome.Called, VnpayQueryDrCallOutcome.Verified), (asSecond.Outcome, asSecond.Call!.Outcome));
        AssertAskedAs(first, firstHandler, KeyA, KeyB);
        AssertAskedAs(second, secondHandler, KeyB, KeyA);
        Assert.Equal((first.Reference, MerchantA, 1_500_000L), (asFirst.Call.Transaction!.ProviderReference, asFirst.Call.Transaction.TmnCode, asFirst.Call.Transaction.AmountVnd));
        Assert.Equal((second.Reference, MerchantB, long.Parse(second.PayAmount) / 100), (asSecond.Call.Transaction!.ProviderReference, asSecond.Call.Transaction.TmnCode, asSecond.Call.Transaction.AmountVnd));
        Assert.False(selector.TrySelect(MerchantA, VnpayMerchantUse.IssuePay, out _) == VnpayMerchantSelectionOutcome.Selected); // the premise: A cannot issue, and was still asked as A
        await AssertBoundUnchangedAsync(before);
    }

    [Fact]
    public async Task An_answer_signed_with_the_key_of_another_merchant_or_naming_another_merchant_is_refused_for_an_attempt_of_the_first_and_no_transaction_is_returned()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(10).AddSeconds(7), offset: 3);
        var before = await BoundFootprintAsync();
        var variants = new (string Name, VnpayQueryDrBoundSupport.RecordingHandler Handler, VnpayQueryDrRejection Why)[]
        {
            ("signed with B, naming A", BoundAnswering(chain, KeyB, MerchantA), VnpayQueryDrRejection.SignatureMismatch),
            ("signed with A, naming B", BoundAnswering(chain, KeyA, MerchantB), VnpayQueryDrRejection.MerchantMismatch),
            ("signed with B, naming B", BoundAnswering(chain, KeyB, MerchantB), VnpayQueryDrRejection.SignatureMismatch),
        };

        foreach (var (name, handler, why) in variants)
        {
            var result = await BoundQueryAsync(chain, BoundMerchants(), handler);

            Assert.True((VnpayQueryDrLookupOutcome.Called, VnpayQueryDrCallOutcome.ResponseRejected, why) == (result.Outcome, result.Call!.Outcome, result.Call.Rejection), name);
            Assert.Null(result.Call.Transaction);
            AssertAskedAs(chain, handler, KeyA, KeyB); // the request itself was A's in every case
        }

        var honest = BoundAnswering(chain, KeyA);
        Assert.Equal(VnpayQueryDrCallOutcome.Verified, (await BoundQueryAsync(chain, BoundMerchants(), honest)).Call!.Outcome); // the same attempt, answered by A, is verified
        await AssertBoundUnchangedAsync(before);
    }

    [Fact]
    public async Task An_attempt_with_no_merchant_or_no_configuration_or_no_QueryDR_use_or_no_stored_date_or_no_row_never_reaches_the_handler_and_nothing_is_written()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using (var legacy = VnpayHost()) // one merchant and no merchant source: the attempt it makes carries no merchant (a legal way to a NULL, not an edit of A)
        {
            legacy.Gateway.IssueAt = _ => FixedUtc.AddMinutes(10);
            using var client = legacy.Host.CreateClient();
            var (made, _) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 3));
            Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        }

        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        bound.Gateway.BeforeCreate = _ => throw new PaymentGatewayUnavailableException(); // Tx A commits, no session is ever stored
        using (var client = bound.Host.CreateClient())
        {
            var (pending, _) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 6));
            await AssertProblemAsync(pending, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        }

        bound.Gateway.BeforeCreate = null;
        var stored = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var legacyRef = await ScalarAsync<string>("""SELECT "ProviderReference" AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL""");
        var pendingRef = await ScalarAsync<string>("""SELECT "ProviderReference" AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" = 'TESTMRC1' AND "CheckoutTransactionDate" IS NULL""");
        Assert.Equal(3, await CountAsync("PaymentAttempts"));
        Assert.Equal(3, new[] { legacyRef, pendingRef, stored.Reference }.Distinct().Count());
        var before = await BoundFootprintAsync();
        var onlyB = new VnpayMerchantConfigSelector([new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.SignQueryDr)]);
        var aWithoutQueryDr = new VnpayMerchantConfigSelector(
        [
            new VnpayMerchantConfig(MerchantA, KeyA, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn),
            new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr)
        ]);
        var cases = new (string Name, string Reference, VnpayMerchantConfigSelector Selector, VnpayQueryDrLookupOutcome Expected)[]
        {
            ("no row", "bha_ffffffffffffffffffffffffffffffff", BoundMerchants(), VnpayQueryDrLookupOutcome.NoAttempt),
            ("no merchant bound", legacyRef, BoundMerchants(), VnpayQueryDrLookupOutcome.MerchantNotBound), // A and B are configured; neither is taken for the legacy attempt
            ("no stored date", pendingRef, BoundMerchants(), VnpayQueryDrLookupOutcome.NoTransactionDate),
            ("A has no configuration", stored.Reference, onlyB, VnpayQueryDrLookupOutcome.NoMerchantConfiguration), // B may sign and is not used instead
            ("A cannot sign QueryDR", stored.Reference, aWithoutQueryDr, VnpayQueryDrLookupOutcome.MerchantNotPermitted),
        };

        foreach (var (name, reference, selector, expected) in cases)
        {
            var handler = BoundAnswering(stored, KeyA);

            var result = await BoundQueryAsync(stored, selector, handler, reference);

            Assert.True((expected, 0, null) == (result.Outcome, handler.Calls, result.Call), name);
        }

        await AssertBoundUnchangedAsync(before);
    }

    [Fact]
    public async Task No_transaction_and_no_lock_is_open_while_the_bound_lookup_waits_for_the_handler_and_nothing_changes_after_it()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(10).AddSeconds(7), offset: 3);
        var before = await BoundFootprintAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = BoundAnswering(chain, KeyA);
        handler.Wait = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };

        var pending = BoundQueryAsync(chain, BoundMerchants(aIssues: false), handler);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the row was read and the handler holds the call: the lookup's own context is still alive
        Assert.False(pending.IsCompleted);
        var openTransactions = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND (xact_start IS NOT NULL OR state LIKE 'idle in transaction%')""");
        var advisory = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");
        var rowLocks = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE l.pid <> pg_backend_pid() AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND c.relname = 'PaymentAttempts'""");
        release.SetResult();
        var result = await pending;

        Assert.Equal((0L, 0L, 0L), (openTransactions, advisory, rowLocks));
        Assert.Equal(VnpayQueryDrCallOutcome.Verified, result.Call!.Outcome);
        await AssertBoundUnchangedAsync(before);
    }

    [Fact]
    public void No_host_resolves_the_QueryDR_path_not_the_default_one_and_not_the_one_that_binds_merchants_at_checkout()
    {
        using var plain = PayHost();
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));

        foreach (var host in new[] { plain, bound.Host })
        {
            Assert.Null(host.Services.GetService<VnpayQueryDrBoundMerchantLookup>());
            Assert.Null(host.Services.GetService<VnpayQueryDrSessionLookup>());
            Assert.Null(host.Services.GetService<VnpayQueryDrHttpTransport>());
            Assert.Null(host.Services.GetService<VnpayMerchantConfigSelector>());
            Assert.Null(host.Services.GetService<IPaymentAttemptQuerySessionReader>());
        }
    }
}
