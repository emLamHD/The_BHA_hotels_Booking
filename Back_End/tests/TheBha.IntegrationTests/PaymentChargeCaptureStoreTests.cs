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
        public int Asked { get; private set; }

        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(merchants.Contains(merchantId));
        }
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
        Dictionary<string, GatewayReferenceStatus> fixture, Dictionary<(string, Guid), string> merchants, DateTimeOffset at, string[]? known = null, IInterceptor[]? interceptors = null, FixtureKnown? knownSource = null)
    {
        var lookup = new FakeReferenceLookupGateway(Factory.ConnectionString, fixture);
        await using var recoveryContext = NewContext();
        var batch = await new PaymentInboxRecovery(new PaymentProviderEventStore(recoveryContext), [lookup]).RecoverAsync(null, 10, CancellationToken.None);
        await using var context = NewContext(interceptors ?? []);
        var capture = new PaymentChargeCapture(
            new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new FixtureMerchants(merchants)), knownSource ?? new FixtureKnown(known ?? []), new PaymentChargeStore(context), new PostgreSqlWebApplicationFactory.MutableTimeProvider(at));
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

    private sealed record Observation(string Provider, string Reference, string Id, long Amount, string? Currency, string? Merchant, Guid? AttemptId, bool Grounded, PaymentChargeReview Review, bool Conflicting, DateTimeOffset At)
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

    private const string Mark = "DROPPED-MARK";

    /// <summary>Unstorable values are built here, never passed as test data; each carries a marker so the tests can prove it is nowhere in the database.</summary>
    private static string Bad(string kind) => kind switch
    {
        "empty" => "",
        "spaces" => "   ",
        "long" => Mark + new string('X', 200),
        "control" => Mark + "\u0007",
        "nul" => Mark + "\0",
        "surrogate" => Mark + (char)0xD800,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static TheoryData<string, string> BadFields
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var field in new[] { "currency", "merchant", "both" })
            {
                foreach (var kind in new[] { "empty", "spaces", "long", "control", "nul", "surrogate" })
                {
                    data.Add(field, kind);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(BadFields))]
    public async Task A_currency_or_merchant_that_cannot_be_stored_is_kept_as_NULL_with_its_flag_the_amount_and_the_first_observed_time_and_makes_no_Charge(string field, string kind)
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_bad", attempt.ProviderReference);
        var state = await InboxAndAttemptsAsync();
        var written = await WrittenAsync();
        var currency = field is "currency" or "both" ? Bad(kind) : "VND";
        var merchant = field is "merchant" or "both" ? Bad(kind) : Merchant;
        var expectedFlags = (field is "currency" or "both" ? 16 : 0) | (field is "merchant" or "both" ? 32 : 0);

        var (results, lookup) = await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_b", attempt.PayableAmount, currency, merchant)), new() { [(FakeProvider, propertyId)] = Merchant }, T1);

        Assert.Equal(PaymentChargeCaptureOutcome.EvidenceRecorded, Assert.Single(Assert.Single(results).Entries).Outcome);
        Assert.Equal((1L, 0L), await CountsAsync("txn_b"));
        Assert.Equal(
            (field is "currency" or "both" ? null : "VND", field is "merchant" or "both" ? null : Merchant, expectedFlags, attempt.PayableAmount, T1, attempt.ProviderReference),
            (await ScalarAsync<string?>("""SELECT "ReportedCurrency" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_b'"""),
             await ScalarAsync<string?>("""SELECT "ReportedMerchant" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_b'"""),
             await ScalarAsync<int>("""SELECT "ReviewReasons" & 48 AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_b'"""),
             await ScalarAsync<long>("""SELECT "ReportedAmount" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_b'"""),
             await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_b'"""),
             await ScalarAsync<string>("""SELECT "ProviderReference" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_b'""")));
        Assert.Equal(0L, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "PaymentChargeEvidence" e WHERE to_jsonb(e)::text LIKE '%{Mark}%'""")); // the dropped value is nowhere
        Assert.Equal(state, await InboxAndAttemptsAsync());
        Assert.Equal(written, await WrittenAsync());
        Assert.All(lookup.Probes, probe => Assert.Equal((0L, 0L), probe));
        Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));
    }

    [Theory]
    [InlineData(" VND", 1, " VND")]
    [InlineData("VND ", 1, "VND ")]
    [InlineData("   ", 16, null)]
    public async Task Padding_around_text_is_stored_as_reported_and_flagged_while_white_space_only_is_dropped(string currency, int flags, string? stored)
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_pad", attempt.ProviderReference);

        await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_pad", attempt.PayableAmount, currency)), new() { [(FakeProvider, propertyId)] = Merchant }, T1);

        Assert.Equal((stored, flags), (await ScalarAsync<string?>("""SELECT "ReportedCurrency" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_pad'"""), await ScalarAsync<int>("""SELECT "ReviewReasons" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_pad'""")));
        Assert.Equal((1L, 0L), await CountsAsync("txn_pad"));
    }

    [Fact]
    public async Task With_no_attempt_a_merchant_that_cannot_be_stored_is_never_looked_up_and_makes_no_Charge()
    {
        await SeedAsync();
        await ReceiveAsync("evt_nolookup", "ref_no_attempt");
        var known = new FixtureKnown(Merchant, Bad("control"));

        await CaptureAsync(Fixture("ref_no_attempt", Paid("txn_nl", 750_000, merchant: Bad("control"))), new(), T1, knownSource: known);

        Assert.Equal(0, known.Asked);
        Assert.Equal((1L, 0L), await CountsAsync("txn_nl"));
        Assert.Equal(32 | 8, await ScalarAsync<int>("""SELECT "ReviewReasons" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_nl'"""));
    }

    [Fact]
    public async Task A_replay_of_a_row_with_a_dropped_field_is_never_taken_as_the_same_and_marks_it_once()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_dropped_replay", attempt.ProviderReference);
        var fixture = Fixture(attempt.ProviderReference, Paid("txn_dr", attempt.PayableAmount, merchant: Bad("control")));
        var merchants = new Dictionary<(string, Guid), string> { [(FakeProvider, propertyId)] = Merchant };
        await CaptureAsync(fixture, merchants, T1);

        var (second, _) = await CaptureAsync(fixture, merchants, T2); // NULL against NULL proves nothing
        var (third, _) = await CaptureAsync(fixture, merchants, T3);

        Assert.Equal(PaymentChargeCaptureOutcome.ConflictMarked, Assert.Single(Assert.Single(second).Entries).Outcome);
        Assert.Equal(PaymentChargeCaptureOutcome.Replayed, Assert.Single(Assert.Single(third).Entries).Outcome); // already marked: nothing more changes
        Assert.Equal((1L, 0L), await CountsAsync("txn_dr"));
        Assert.Equal((T1, T2), (
            await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_dr'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "ConflictObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_dr'""")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_writers_of_one_dropped_observation_leave_one_row_the_winners_time_and_one_review_mark(bool withAttempt)
    {
        var (attempt, _) = await NewAttemptAsync();
        var reference = withAttempt ? attempt.ProviderReference : "ref_without_attempt";
        var blocker = withAttempt ? BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId) : BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_dropped_race");
        Observation Make(DateTimeOffset at) => new(FakeProvider, reference, "txn_dropped_race", 1_000_000, "VND", null, withAttempt ? attempt.AttemptId : null, false, PaymentChargeReview.MerchantUnrecordable | PaymentChargeReview.NoMerchantBasis, false, at);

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
        await WaitForWaitersAsync(blocker, 2);
        await transaction.CommitAsync();
        var statuses = await Task.WhenAll(first, second);

        Assert.Equal(new[] { PaymentChargeRecordStatus.EvidenceRecorded, PaymentChargeRecordStatus.ConflictMarked }.Order(), statuses.Order());
        var (winner, loser) = statuses[0] == PaymentChargeRecordStatus.EvidenceRecorded ? (T1, T2) : (T2, T1);
        Assert.Equal((1L, 0L), await CountsAsync("txn_dropped_race"));
        Assert.Equal((winner, winner > loser ? winner : loser), (
            await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_dropped_race'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "ConflictObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_dropped_race'""")));
        Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));
    }

    [Fact]
    public async Task A_valid_value_arriving_for_a_field_that_was_dropped_keeps_the_first_evidence_marks_it_and_makes_no_Charge()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_dropped_then_valid", attempt.ProviderReference);
        var merchants = new Dictionary<(string, Guid), string> { [(FakeProvider, propertyId)] = Merchant };
        await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_dv", attempt.PayableAmount, Bad("control"))), merchants, T1);
        var evidence = await EvidenceAsync("txn_dv");

        var (later, _) = await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_dv", attempt.PayableAmount)), merchants, T2); // the very answer that would have earned a Charge

        Assert.Equal(PaymentChargeCaptureOutcome.ConflictMarked, Assert.Single(Assert.Single(later).Entries).Outcome);
        Assert.Equal((1L, 0L), await CountsAsync("txn_dv"));
        Assert.Null(await ScalarAsync<string?>("""SELECT "ReportedCurrency" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_dv'"""));
        Assert.Equal((T1, T2), (
            await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_dv'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "ConflictObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_dv'""")));
        Assert.NotEqual(evidence, await EvidenceAsync("txn_dv")); // only the mark was added
        Assert.Equal(evidence.Replace("\"ConflictObservedAtUtc\": null", "X"), (await EvidenceAsync("txn_dv")).Replace($"\"ConflictObservedAtUtc\": \"{T2:yyyy-MM-ddTHH:mm:ss}+00:00\"", "X"));
    }

    [Fact]
    public async Task A_dropped_field_arriving_after_a_Charge_exists_keeps_the_Charge_and_the_original_evidence_and_blocks_automatic_application()
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_charge_then_dropped", attempt.ProviderReference);
        var merchants = new Dictionary<(string, Guid), string> { [(FakeProvider, propertyId)] = Merchant };
        await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_cd", attempt.PayableAmount)), merchants, T1);
        var charge = await ScalarAsync<string>("""SELECT to_jsonb(t)::text AS "Value" FROM "PaymentTransactions" t WHERE "ProviderTransactionId" = 'txn_cd'""");

        var (later, _) = await CaptureAsync(Fixture(attempt.ProviderReference, Paid("txn_cd", attempt.PayableAmount, merchant: Bad("control"))), merchants, T2);

        Assert.Equal(PaymentChargeCaptureOutcome.ConflictMarked, Assert.Single(Assert.Single(later).Entries).Outcome);
        Assert.Equal((1L, 1L), await CountsAsync("txn_cd"));
        Assert.Equal(charge, await ScalarAsync<string>("""SELECT to_jsonb(t)::text AS "Value" FROM "PaymentTransactions" t WHERE "ProviderTransactionId" = 'txn_cd'"""));
        Assert.Equal((Merchant, T1, T2), (
            await ScalarAsync<string>("""SELECT "ReportedMerchant" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_cd'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "FirstObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_cd'"""),
            await ScalarAsync<DateTimeOffset>("""SELECT "ConflictObservedAtUtc" AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_cd'""")));
    }

    [Theory]
    [InlineData("control")]
    [InlineData("long")]
    [InlineData("padded")]
    [InlineData("spaces")]
    public async Task A_transaction_identity_that_cannot_be_stored_creates_no_row_no_lock_and_no_stand_in_identity(string kind)
    {
        var (attempt, propertyId) = await NewAttemptAsync();
        await ReceiveAsync("evt_badid", attempt.ProviderReference);
        var written = await WrittenAsync();
        var id = kind switch { "control" => "tx\u0007", "long" => new string('i', 129), "padded" => " txn_padded ", _ => "   " };

        var (results, lookup) = await CaptureAsync(Fixture(attempt.ProviderReference, Paid(id, attempt.PayableAmount)), new() { [(FakeProvider, propertyId)] = Merchant }, T1);

        var result = Assert.Single(results);
        Assert.Empty(result.Entries);
        Assert.Equal(1, result.UnidentifiedPaidCharges);
        Assert.Equal(0L, await CountAsync("PaymentChargeEvidence"));
        Assert.Equal(written, await WrittenAsync());
        Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));
        Assert.All(lookup.Probes, probe => Assert.Equal((0L, 0L), probe));
    }

    [Fact]
    public async Task A_lone_surrogate_cannot_round_trip_through_the_driver_which_is_why_it_is_dropped_before_any_write()
    {
        var original = "A" + (char)0xD800 + "B";
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT @p::text", connection);
        command.Parameters.AddWithValue("p", original);

        string? back = null;
        var threw = false;
        try
        {
            back = (string?)await command.ExecuteScalarAsync();
        }
        catch (Exception)
        {
            threw = true;
        }

        Assert.True(threw || back != original); // either refused (and the write would have rolled back) or silently changed: neither keeps "what was reported"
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
