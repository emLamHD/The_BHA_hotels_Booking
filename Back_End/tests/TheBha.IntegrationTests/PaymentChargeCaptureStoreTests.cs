using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16D on PostgreSQL: a notification committed to the inbox by one scope is looked up by recovery in a NEW scope (a fake built only from a fixture), the lookup is verified and captured, and the durable write is checked row by row: the evidence and at most one Pending
/// Charge together, the server's first-observed time kept through replays, two writers racing for one transaction, a conflict kept for review, every evidence-only branch, and a forced failure between the two writes that must leave nothing. Whatever happens, the inbox row, the attempt, the
/// booking, the folio and the outbox are not written, no transaction is open while the provider is asked and every advisory lock is gone afterwards.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentChargeCaptureStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Merchant = "merchant-synthetic";
    private static readonly DateTimeOffset T1 = DateTimeOffset.Parse("2026-12-09T03:00:00Z");
    private static readonly DateTimeOffset T2 = DateTimeOffset.Parse("2026-12-09T03:07:00Z");
    private static readonly DateTimeOffset T3 = DateTimeOffset.Parse("2026-12-09T03:20:00Z");

    private sealed class FixtureMerchants(Dictionary<(string Provider, Guid PropertyId), string> byProperty) : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) =>
            Task.FromResult(byProperty.TryGetValue((provider, propertyId), out var merchant) ? merchant : null);
    }

    private sealed class FixtureKnown(params string[] merchants) : IPaymentKnownMerchants
    {
        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken) => Task.FromResult(merchants.Contains(merchantId));
    }

    /// <summary>Throws once on the first command whose text contains the needle.</summary>
    private sealed class FailOn(string needle) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        /// <summary>Every command text seen before the failure: proof the two writes were separate commands.</summary>
        public List<string> Seen { get; } = [];

        private void Check(DbCommand command)
        {
            if (!Fired) Seen.Add(command.CommandText);
            if (!Fired && command.CommandText.Contains(needle, StringComparison.Ordinal))
            {
                Fired = true;
                throw new InvalidOperationException("Injected failure between the two durable writes.");
            }
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private async Task<(PaymentAttemptView Attempt, Guid PropertyId)> NewAttemptAsync()
    {
        await SeedAsync();
        var created = await CreateAsync(Req(), NewKey(), NewToken());
        var attempt = Assert.IsType<PaymentAttemptView>(created.Attempt);
        return (attempt, await ScalarAsync<Guid>($"""SELECT "PropertyId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
    }

    private async Task ReceiveAsync(string eventId, string reference)
    {
        var intake = new FakeNotificationGateway();
        var (body, headers) = intake.Signed(eventId, reference);
        await using var context = NewContext();
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock).ReceiveAsync(body, headers, CancellationToken.None));
    }

    private Task<string> InboxAndAttemptsAsync() =>
        ScalarAsync<string>(
            """
            SELECT (SELECT coalesce(string_agg(to_jsonb(e)::text, '|' ORDER BY "Id"), '') FROM "PaymentProviderEvents" e) || '#' ||
                   (SELECT coalesce(string_agg(to_jsonb(a)::text, '|' ORDER BY "Id"), '') FROM "PaymentAttempts" a) AS "Value"
            """);

    private Task<long> HeldLocksAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");

    private Task<long> OpenTransactionsAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");

    /// <summary>Recovery in a new scope (the "restart"), then the capture of each finished lookup in another new scope, with the clock the caller gives.</summary>
    private async Task<(PaymentChargeCaptureResult[] Results, FakeReferenceLookupGateway Lookup)> CaptureAsync(
        Dictionary<string, GatewayReferenceStatus> fixture, Dictionary<(string, Guid), string> merchants, DateTimeOffset at, string[]? known = null, IInterceptor[]? interceptors = null)
    {
        var lookup = new FakeReferenceLookupGateway(Factory.ConnectionString, fixture);
        await using var recoveryContext = NewContext();
        var batch = await new PaymentInboxRecovery(new PaymentProviderEventStore(recoveryContext), [lookup]).RecoverAsync(null, 10, CancellationToken.None);
        await using var context = NewContext(interceptors ?? []);
        var capture = new PaymentChargeCapture(
            new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new FixtureMerchants(merchants)), new FixtureKnown(known ?? []), new PaymentChargeStore(context), new PostgreSqlWebApplicationFactory.MutableTimeProvider(at));
        var results = new List<PaymentChargeCaptureResult>();
        foreach (var item in batch.Lookups)
        {
            results.Add(await capture.CaptureAsync(item, CancellationToken.None));
        }

        return ([.. results], lookup);
    }

    private static Dictionary<string, GatewayReferenceStatus> Fixture(string reference, params GatewayCharge[] charges) => new() { [reference] = new GatewayReferenceStatus(reference, charges, null) };

    private static GatewayCharge Paid(string id, long amount, string currency = "VND", string merchant = Merchant) => new(id, GatewayChargeState.Paid, amount, currency, merchant);

    private Task<string> EvidenceAsync(string id) =>
        ScalarAsync<string>($"""SELECT coalesce(to_jsonb(e)::text, '') AS "Value" FROM "PaymentChargeEvidence" e WHERE "ProviderTransactionId" = '{id}' """);

    private async Task<(long Evidence, long Charges)> CountsAsync(string id) =>
        (await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{id}' """),
         await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{id}' """));

    [Fact]
    public async Task A_committed_notification_after_a_restart_gives_one_evidence_row_and_one_Pending_Charge_with_the_first_observed_time_and_writes_nothing_else()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_ok", attempt.ProviderReference);
        var state = await InboxAndAttemptsAsync();
        var written = await WrittenAsync();

        var (results, lookup) = await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_1", attempt.PayableAmount)), new() { [(FakeProvider, propertyId)] = Merchant }, T1);

        var result = Assert.Single(results);
        Assert.Equal(PaymentChargeVerificationOutcome.Compared, result.Verification);
        Assert.Equal(new PaymentChargeCaptureEntry("txn_1", PaymentChargeCaptureOutcome.ChargeRecorded), Assert.Single(result.Entries));
        Assert.Equal([attempt.ProviderReference], lookup.Calls);
        Assert.All(lookup.Probes, probe => Assert.Equal((0L, 0L), probe)); // no lock and no open transaction while the provider is asked
        Assert.Equal(
            (FakeProvider, attempt.ProviderReference, attempt.PayableAmount, "VND", Merchant, 0, T1, (DateTimeOffset?)null),
            (await ScalarAsync<string>("""SELECT "Provider" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<string>("""SELECT "ProviderReference" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<long>("""SELECT "ReportedAmount" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<string>("""SELECT "ReportedCurrency" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<string>("""SELECT "ReportedMerchant" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<int>("""SELECT "ReviewReasons" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_1'"""),
             (DateTimeOffset?)null));
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentChargeEvidence" WHERE "ConflictObservedAtUtc" IS NOT NULL"""));
        Assert.Equal(
            (attempt.AttemptId, "Charge", "Pending", attempt.PayableAmount, "VND"),
            (await ScalarAsync<Guid>("""SELECT "AttemptId" AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<string>("""SELECT "Kind" AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<string>("""SELECT "Disposition" AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<long>("""SELECT "Amount" AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_1'"""),
             await ScalarAsync<string>("""SELECT "CurrencyCode" AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_1'""")));
        Assert.Equal(T1, await ScalarAsync<DateTimeOffset>("""SELECT "CreatedAtUtc" AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_1'"""));
        Assert.Equal(state, await InboxAndAttemptsAsync()); // inbox row still Received, attempt untouched
        Assert.Equal(written.Replace("PaymentTransactions=0", "PaymentTransactions=1"), await WrittenAsync()); // the charge only: no booking, folio, outbox or admin-activity row, no attempt version
        Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));
    }

    [Fact]
    public async Task A_sequential_replay_with_a_later_clock_keeps_the_stored_time_and_adds_no_row()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_replay", attempt.ProviderReference);
        var fixture = Fixture(attempt.ProviderReference, Paid("txn_r", attempt.PayableAmount));
        var merchants = new Dictionary<(string, Guid), string> { [(FakeProvider, propertyId)] = Merchant };
        await CaptureAsync(fixture, merchants, T1);
        var evidence = await EvidenceAsync("txn_r");
        var written = await WrittenAsync();

        var (results, _) = await CaptureAsync(fixture, merchants, T2);

        Assert.Equal(PaymentChargeCaptureOutcome.Replayed, Assert.Single(Assert.Single(results).Entries).Outcome);
        Assert.Equal(evidence, await EvidenceAsync("txn_r")); // row byte for byte, time included
        Assert.Equal(written, await WrittenAsync());
        Assert.Equal((1L, 1L), await CountsAsync("txn_r"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_writers_for_one_transaction_leave_one_evidence_row_at_most_one_Charge_and_the_winners_time(bool withAttempt)
    {
        var (attempt, _) = await NewAttemptAsync();
        var reference = withAttempt ? attempt.ProviderReference : "ref_without_attempt";
        var blocker = withAttempt ? BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId) : BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_race");
        Observation Make(DateTimeOffset at) => new(FakeProvider, reference, "txn_race", 1_000_000, "VND", Merchant, withAttempt ? attempt.AttemptId : null, true, PaymentChargeReview.None, false, at);

        await using var holder = new NpgsqlConnection(Factory.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({blocker})", holder, transaction)) await hold.ExecuteNonQueryAsync();

        async Task<PaymentChargeRecordStatus> Run(DateTimeOffset at)
        {
            await using var context = NewContext();
            return await new PaymentChargeStore(context).RecordAsync(Make(at), CancellationToken.None);
        }

        var first = Run(T1);
        var second = Run(T2);
        await WaitForWaitersAsync(blocker, 2); // both are parked on exactly the key the first lock of that path takes: real contention, not a serial run
        await transaction.CommitAsync();
        var statuses = await Task.WhenAll(first, second);

        Assert.Equal(new[] { PaymentChargeRecordStatus.ChargeRecorded, PaymentChargeRecordStatus.Replayed }.Order(), statuses.Order());
        var winner = statuses[0] == PaymentChargeRecordStatus.ChargeRecorded ? T1 : T2;
        Assert.Equal((1L, 1L), await CountsAsync("txn_race"));
        Assert.Equal(winner, await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_race'"""));
        Assert.Equal(winner, await ScalarAsync<DateTimeOffset>("""SELECT "CreatedAtUtc" AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_race'"""));
        Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));
    }

    private async Task WaitForWaitersAsync(long key, long waiters)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var sql = $"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND objsubid = 1 AND NOT granted""";
        while (await ScalarAsync<long>(sql) < waiters)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed record Observation(string Provider, string Reference, string Id, long Amount, string Currency, string Merchant, Guid? AttemptId, bool Grounded, PaymentChargeReview Review, bool Conflicting, DateTimeOffset At)
    {
        public static implicit operator PaymentChargeObservation(Observation o) =>
            new(o.Provider, o.Reference, o.Id, o.Amount, o.Currency, o.Merchant, o.AttemptId, o.Grounded, o.Review, o.Conflicting, o.At);
    }

    [Fact]
    public async Task Other_data_for_the_same_id_marks_a_conflict_once_and_changes_nothing_else()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_conflict", attempt.ProviderReference);
        var merchants = new Dictionary<(string, Guid), string> { [(FakeProvider, propertyId)] = Merchant };
        await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_c", attempt.PayableAmount)), merchants, T1);
        var charge = await ScalarAsync<string>("""SELECT to_jsonb(t)::text AS "Value" FROM "PaymentTransactions" t WHERE "ProviderTransactionId" = 'txn_c'""");

        var (second, _) = await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_c", attempt.PayableAmount + 500)), merchants, T2);
        var (third, _) = await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_c", attempt.PayableAmount + 900, merchant: "other")), merchants, T3);
        var (same, _) = await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_c", attempt.PayableAmount)), merchants, T3);

        Assert.Equal(PaymentChargeCaptureOutcome.ConflictMarked, Assert.Single(Assert.Single(second).Entries).Outcome);
        Assert.Equal(PaymentChargeCaptureOutcome.Replayed, Assert.Single(Assert.Single(third).Entries).Outcome); // the first mark stays
        Assert.Equal(PaymentChargeCaptureOutcome.Replayed, Assert.Single(Assert.Single(same).Entries).Outcome);
        Assert.Equal((attempt.PayableAmount, T1, T2), (
            await ScalarAsync<long>("""SELECT "ReportedAmount" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_c'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_c'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "ConflictObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_c'""")));
        Assert.Equal(charge, await ScalarAsync<string>("""SELECT to_jsonb(t)::text AS "Value" FROM "PaymentTransactions" t WHERE "ProviderTransactionId" = 'txn_c'"""));
        Assert.Equal((1L, 1L), await CountsAsync("txn_c"));
    }

    [Fact]
    public async Task A_contradiction_carrying_an_earlier_clock_than_the_stored_row_is_still_kept_with_the_first_observed_time()
    {
        var (attempt, _) = await NewAttemptAsync();
        PaymentChargeObservation Make(long amount, DateTimeOffset at) => new(FakeProvider, attempt.ProviderReference, "txn_early", amount, "VND", Merchant, attempt.AttemptId, true, PaymentChargeReview.None, false, at);
        await using var context = NewContext();
        var store = new PaymentChargeStore(context);
        Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, await store.RecordAsync(Make(1_000_000, T2), CancellationToken.None));

        Assert.Equal(PaymentChargeRecordStatus.ConflictMarked, await store.RecordAsync(Make(1_000_001, T1), CancellationToken.None)); // read its clock before the lock, was served after

        Assert.Equal((T2, T2), (
            await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_early'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "ConflictObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_early'""")));
        Assert.Equal((1L, 1L), await CountsAsync("txn_early"));
    }

    [Fact]
    public async Task One_id_reported_twice_with_different_data_in_one_answer_keeps_the_first_copy_marked_and_makes_no_Charge()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_inner", attempt.ProviderReference);

        await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_i", attempt.PayableAmount), Paid("txn_i", attempt.PayableAmount + 1)), new() { [(FakeProvider, propertyId)] = Merchant }, T1);

        Assert.Equal((1L, 0L), await CountsAsync("txn_i"));
        Assert.Equal((attempt.PayableAmount, T1), (
            await ScalarAsync<long>("""SELECT "ReportedAmount" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_i'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "ConflictObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_i'""")));
    }

    [Theory]
    [InlineData("USD", "Merchant", 1, 1_000_000L)]
    [InlineData("vnd", "Merchant", 1, 1_000_000L)]
    [InlineData(" VND", "Merchant", 1, 1_000_000L)]
    [InlineData("VND", "wrong", 4, 1_000_000L)]
    [InlineData("VND", "Merchant", 2, 0L)]
    [InlineData("VND", "Merchant", 2, -7L)]
    public async Task A_missing_ground_keeps_the_reported_number_and_currency_as_evidence_and_makes_no_Charge(string currency, string merchantKind, int review, long amount)
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_evidence", attempt.ProviderReference);
        var merchant = merchantKind == "Merchant" ? Merchant : merchantKind;

        var (results, _) = await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_e", amount, currency, merchant)), new() { [(FakeProvider, propertyId)] = Merchant }, T1);

        Assert.Equal(PaymentChargeCaptureOutcome.EvidenceRecorded, Assert.Single(Assert.Single(results).Entries).Outcome);
        Assert.Equal((1L, 0L), await CountsAsync("txn_e"));
        Assert.Equal((amount, currency, merchant, review, T1), (
            await ScalarAsync<long>("""SELECT "ReportedAmount" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_e'"""),
            await ScalarAsync<string>("""SELECT "ReportedCurrency" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_e'"""),
            await ScalarAsync<string>("""SELECT "ReportedMerchant" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_e'"""),
            await ScalarAsync<int>("""SELECT "ReviewReasons" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_e'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_e'""")));
    }

    [Fact]
    public async Task An_attempt_whose_Property_has_no_expected_merchant_is_evidence_only_and_an_evidence_only_row_is_not_upgraded_by_an_identical_replay()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_nomerchant", attempt.ProviderReference);
        var fixture = Fixture(attempt.ProviderReference, Paid("txn_n", attempt.PayableAmount));

        await CaptureAsync(fixture, new(), T1); // the server has no merchant for the Property
        var (replay, _) = await CaptureAsync(fixture, new() { [(FakeProvider, propertyId)] = Merchant }, T2); // now it has one: the identical data still adds nothing

        Assert.Equal(PaymentChargeCaptureOutcome.Replayed, Assert.Single(Assert.Single(replay).Entries).Outcome);
        Assert.Equal((1L, 0L), await CountsAsync("txn_n"));
        Assert.Equal((8, T1), (await ScalarAsync<int>("""SELECT "ReviewReasons" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_n'"""), await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_n'""")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_no_attempt_a_Charge_needs_a_merchant_the_server_recognises_and_carries_no_attempt(bool knownMerchant)
    {
        await SeedAsync();
        await ReceiveAsync("evt_noattempt", "ref_no_attempt");

        var (results, _) = await CaptureAsync(Fixture("ref_no_attempt", Paid("txn_x", 750_000)), new(), T1, known: knownMerchant ? [Merchant] : []);

        Assert.Equal(PaymentChargeVerificationOutcome.NoAttempt, Assert.Single(results).Verification);
        Assert.Equal(knownMerchant ? (1L, 1L) : (1L, 0L), await CountsAsync("txn_x"));
        if (knownMerchant)
        {
            Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_x' AND "AttemptId" IS NOT NULL"""));
        }
        else
        {
            Assert.Equal(8, await ScalarAsync<int>("""SELECT "ReviewReasons" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_x'"""));
        }
    }

    [Fact]
    public async Task A_total_only_answer_a_missing_id_and_a_Pending_charge_write_nothing()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_total", attempt.ProviderReference);
        var written = await WrittenAsync();
        var fixture = new Dictionary<string, GatewayReferenceStatus>
        {
            [attempt.ProviderReference] = new(attempt.ProviderReference, [Paid(" ", attempt.PayableAmount), new GatewayCharge("txn_p", GatewayChargeState.Pending, attempt.PayableAmount, "VND", Merchant)], attempt.PayableAmount)
        };

        var (results, _) = await CaptureAsync(fixture, new() { [(FakeProvider, propertyId)] = Merchant }, T1);

        var result = Assert.Single(results);
        Assert.Empty(result.Entries);
        Assert.Equal(1, result.UnidentifiedPaidCharges);
        Assert.Equal(0L, await CountAsync("PaymentChargeEvidence"));
        Assert.Equal(written, await WrittenAsync());
    }

    [Fact]
    public async Task A_forced_failure_between_the_two_writes_rolls_the_evidence_back_releases_the_locks_and_a_retry_then_succeeds()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_rollback", attempt.ProviderReference);
        var fixture = Fixture(attempt.ProviderReference, Paid("txn_f", attempt.PayableAmount));
        var merchants = new Dictionary<(string, Guid), string> { [(FakeProvider, propertyId)] = Merchant };
        var failure = new FailOn("INSERT INTO \"PaymentTransactions\"");
        var state = await InboxAndAttemptsAsync();

        var thrown = await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => CaptureAsync(fixture, merchants, T1, interceptors: [failure]));
        Assert.Contains("Injected failure", thrown.InnerException?.Message);

        Assert.True(failure.Fired);
        var evidenceAt = failure.Seen.FindIndex(text => text.Contains("INSERT INTO \"PaymentChargeEvidence\"", StringComparison.Ordinal));
        Assert.True(evidenceAt >= 0 && evidenceAt < failure.Seen.Count - 1); // the evidence insert ran as an earlier, separate command; only the charge insert was refused
        Assert.Equal((0L, 0L), await CountsAsync("txn_f"));
        Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));
        Assert.Equal(state, await InboxAndAttemptsAsync());

        var (retry, _) = await CaptureAsync(fixture, merchants, T2);

        Assert.Equal(PaymentChargeCaptureOutcome.ChargeRecorded, Assert.Single(Assert.Single(retry).Entries).Outcome);
        Assert.Equal((1L, 1L), await CountsAsync("txn_f"));
        Assert.Equal(T2, await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_f'"""));
    }

    [Fact]
    public async Task A_store_call_whose_attempt_no_longer_matches_what_is_stored_writes_nothing_and_releases_its_locks()
    {
        var (attempt, _) = await NewAttemptAsync();
        PaymentChargeObservation Make(string reference, Guid? attemptId) => new(FakeProvider, reference, "txn_changed", 1_000_000, "VND", Merchant, attemptId, true, PaymentChargeReview.None, false, T1);

        await using var context = NewContext();
        var store = new PaymentChargeStore(context);

        Assert.Equal(PaymentChargeRecordStatus.AttemptChanged, await store.RecordAsync(Make(attempt.ProviderReference, null), CancellationToken.None)); // an attempt exists that the observation did not know
        Assert.Equal(PaymentChargeRecordStatus.AttemptChanged, await store.RecordAsync(Make("ref_unknown", attempt.AttemptId), CancellationToken.None)); // the attempt it assumed does not own this reference
        Assert.Equal(PaymentChargeRecordStatus.AttemptChanged, await store.RecordAsync(Make(attempt.ProviderReference, Guid.NewGuid()), CancellationToken.None));

        Assert.Equal((0L, 0L), await CountsAsync("txn_changed"));
        Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));
    }
}
