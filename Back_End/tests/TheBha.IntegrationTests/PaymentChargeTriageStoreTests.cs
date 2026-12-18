using System.Data.Common;
using System.Net;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16E on PostgreSQL: a Charge the capture recorded is classified from the rows read again under the attempt's lock (when it has one) and then the Charge's lock. Every branch of the table (terminal, second charge, mismatch, window, unknown reference, link review,
/// wait for Tx D), replay that changes no row and no time, a conflict mark that is always reported, evidence-only and inconsistent rows left alone, the lock order and the link-change retry, two callers racing, one atomic write of Charge and attempt with a forced failure, and Tx C1 run
/// for real after a Mismatch on an Initiated attempt. Nothing but the Charge (and the attempt, for a Mismatch) is ever written.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentChargeTriageStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Merchant = "merchant-synthetic";
    // The seed fixes the clock at FixedUtc and dates the stays from it: an attempt is created at Base and expires at Base + 15 minutes.
    private static DateTimeOffset Base => FixedUtc;
    private static DateTimeOffset Observed => Base.AddMinutes(5);
    private static DateTimeOffset TriageAt => Base.AddHours(1);

    // ---------- fixtures ----------

    private async Task<PaymentAttemptView> NewAttemptAsync()
    {
        await SeedAsync();
        return Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(), NewKey(), NewToken())).Attempt);
    }

    private async Task<PaymentSessionRecordResult> SessionAsync(Guid attemptId, DateTimeOffset at, string reference = "fsess_1")
    {
        Factory.Clock.UtcNow = at;
        await using var context = NewContext();
        return await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(attemptId, reference, null, CancellationToken.None);
    }

    private async Task<PaymentAttemptView> AttemptInAsync(string status)
    {
        var attempt = await NewAttemptAsync();
        switch (status)
        {
            case "AwaitingPayment": Assert.Equal(PaymentAttemptStatus.AwaitingPayment, (await SessionAsync(attempt.AttemptId, Base.AddMinutes(1))).Attempt!.Status); break;
            case "Expired": Assert.Equal(PaymentAttemptStatus.Expired, (await SessionAsync(attempt.AttemptId, attempt.ExpiresAtUtc)).Attempt!.Status); break; // the real late Tx C1
            case "Initiated": break;
            default: await SetStatusAsync(attempt.AttemptId, status); break; // Tx C2 does not exist yet: the terminal states are written by the fixture
        }

        return attempt;
    }

    private Task SetStatusAsync(Guid attemptId, string status, string extra = "") =>
        ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{status}', "Version" = "Version" + 1, "UpdatedAtUtc" = '{Base.AddSeconds(30):O}' {extra} WHERE "Id" = '{attemptId}' """);

    private async Task<PaymentChargeRecordStatus> RecordAsync(string reference, string id, long amount, Guid? attemptId, DateTimeOffset at, PaymentChargeReview review = PaymentChargeReview.None, bool conflicting = false, bool grounded = true)
    {
        await using var context = NewContext();
        return await new PaymentChargeStore(context).RecordAsync(
            new PaymentChargeObservation(FakeProvider, reference, id, amount, "VND", Merchant, attemptId, grounded, review, conflicting, at), CancellationToken.None);
    }

    private async Task<PaymentChargeTriageResult> TriageAsync(string id, DateTimeOffset? at = null, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        return await new PaymentChargeTriageStore(context, new PostgreSqlWebApplicationFactory.MutableTimeProvider(at ?? TriageAt)).TriageAsync(FakeProvider, id, CancellationToken.None);
    }

    private Task<string> ChargeAsync(string id) =>
        ScalarAsync<string>($"""SELECT coalesce(to_jsonb(t)::text, '') AS "Value" FROM "PaymentTransactions" t WHERE "ProviderTransactionId" = '{id}' """);

    private Task<string> AttemptRowAsync(Guid attemptId) =>
        ScalarAsync<string>($"""SELECT coalesce(to_jsonb(a)::text, '') AS "Value" FROM "PaymentAttempts" a WHERE "Id" = '{attemptId}' """);

    private Task<string> EvidenceRowAsync(string id) =>
        ScalarAsync<string>($"""SELECT coalesce(to_jsonb(e)::text, '') AS "Value" FROM "PaymentChargeEvidence" e WHERE "ProviderTransactionId" = '{id}' """);

    private Task<string> ColumnsAsync(string id) =>
        ScalarAsync<string>($"""SELECT concat_ws('|', "Disposition", coalesce("ReviewReason", '-'), "Version", "UpdatedAtUtc"::text, coalesce("VerifiedAtUtc"::text, '-'), coalesce("AttemptId"::text, '-')) AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{id}' """);

    /// <summary>Everything an attempt or a Charge could touch, with the attempts' own versions left out (a Mismatch moves one of those).</summary>
    private async Task<string> WrittenExceptAttemptsAsync() => (await WrittenAsync())[..(await WrittenAsync()).IndexOf(", Versions=", StringComparison.Ordinal)];

    private Task<string> InboxAsync() =>
        ScalarAsync<string>("""SELECT coalesce(string_agg(to_jsonb(e)::text, '|' ORDER BY "Id"), '') AS "Value" FROM "PaymentProviderEvents" e""");

    private Task<long> HeldLocksAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");

    private Task<long> OpenTransactionsAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");

    private async Task AssertQuietAsync() => Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));

    private static string Sql(DateTimeOffset at) => at.ToString("O");

    /// <summary>How PostgreSQL prints a whole-second timestamptz in a UTC session.</summary>
    private static string Pg(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss") + "+00";

    /// <summary>The advisory-lock keys a call asked for, in order, with the end of each transaction between them.</summary>
    private sealed class LockLog : DbCommandInterceptor
    {
        public List<string> Events { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal)) Events.Add("lock:" + command.Parameters[0].Value);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class EndLog(LockLog log) : DbTransactionInterceptor
    {
        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            log.Events.Add("rollback");
            return base.TransactionRolledBackAsync(transaction, eventData, cancellationToken);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            log.Events.Add("commit");
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    /// <summary>Throws once on the first command whose text contains the needle.</summary>
    private sealed class FailOn(string needle) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        private void Check(DbCommand command)
        {
            if (!Fired && command.CommandText.Contains(needle, StringComparison.Ordinal))
            {
                Fired = true;
                throw new InvalidOperationException("Injected failure while the Charge and the attempt are written.");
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

    /// <summary>Runs the given SQL, once, right after the first read of PaymentTransactions: the moment between the unlocked read of a Charge's attempt and the locks.</summary>
    private sealed class AfterFirstRead(string connectionString, string sql) : DbCommandInterceptor
    {
        private int _done;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"PaymentTransactions\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _done, 1) == 0)
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                await using var run = new NpgsqlCommand(sql, connection);
                await run.ExecuteNonQueryAsync(cancellationToken);
            }

            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> HoldAsync(long key)
    {
        var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync();
        await using var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", connection, transaction);
        await hold.ExecuteNonQueryAsync();
        return (connection, transaction);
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

    private Task<long> GrantedAsync(long key) =>
        ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND objsubid = 1 AND granted""");

    // ---------- capture -> triage ----------

    private sealed class FixtureMerchants(Dictionary<(string Provider, Guid PropertyId), string> byProperty) : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) =>
            Task.FromResult(byProperty.TryGetValue((provider, propertyId), out var merchant) ? merchant : null);
    }

    private sealed class FixtureKnown(params string[] merchants) : IPaymentKnownMerchants
    {
        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken) => Task.FromResult(merchants.Contains(merchantId));
    }

    private async Task ReceiveAsync(string eventId, string reference)
    {
        var intake = new FakeNotificationGateway();
        var (body, headers) = intake.Signed(eventId, reference);
        await using var context = NewContext();
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock).ReceiveAsync(body, headers, CancellationToken.None));
    }

    /// <summary>The real chain up to the Charge: recovery of the inbox row, the lookup (a fake built from a fixture), the verification and the durable capture.</summary>
    private async Task<PaymentChargeCaptureResult> CaptureAsync(string reference, string id, long amount, Dictionary<(string, Guid), string> merchants, DateTimeOffset at, params string[] known)
    {
        var lookup = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus> { [reference] = new GatewayReferenceStatus(reference, [new GatewayCharge(id, GatewayChargeState.Paid, amount, "VND", Merchant)], null) });
        await using var recoveryContext = NewContext();
        var batch = await new PaymentInboxRecovery(new PaymentProviderEventStore(recoveryContext), [lookup]).RecoverAsync(null, 10, CancellationToken.None);
        await using var context = NewContext();
        var capture = new PaymentChargeCapture(
            new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new FixtureMerchants(merchants)), new FixtureKnown(known), new PaymentChargeStore(context), new PostgreSqlWebApplicationFactory.MutableTimeProvider(at));
        return await capture.CaptureAsync(Assert.Single(batch.Lookups), CancellationToken.None);
    }

    private async Task<Guid> PropertyOfAsync(PaymentAttemptView attempt) => await ScalarAsync<Guid>($"""SELECT "PropertyId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);

    [Fact]
    public async Task Capture_then_triage_keeps_a_matching_Initiated_charge_Pending_for_Tx_D_and_writes_nothing()
    {
        var attempt = await NewAttemptAsync();
        await ReceiveAsync("evt_wait", attempt.ProviderReference);
        var captured = await CaptureAsync(attempt.ProviderReference, "txn_wait", attempt.PayableAmount, new() { [(FakeProvider, await PropertyOfAsync(attempt))] = Merchant }, Observed);
        Assert.Equal(PaymentChargeCaptureOutcome.ChargeRecorded, Assert.Single(captured.Entries).Outcome);
        var (charge, attemptRow, evidence, inbox, written) = (await ChargeAsync("txn_wait"), await AttemptRowAsync(attempt.AttemptId), await EvidenceRowAsync("txn_wait"), await InboxAsync(), await WrittenAsync());

        foreach (var at in new[] { TriageAt, TriageAt.AddDays(30) })
        {
            Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingApply), await TriageAsync("txn_wait", at));
        }

        Assert.Equal((charge, attemptRow, evidence, inbox, written), (await ChargeAsync("txn_wait"), await AttemptRowAsync(attempt.AttemptId), await EvidenceRowAsync("txn_wait"), await InboxAsync(), await WrittenAsync()));
        Assert.Contains("\"Disposition\": \"Pending\"", charge);
        await AssertQuietAsync();
    }

    // ---------- the branches ----------

    [Theory]
    [InlineData("Cancelled", 0, false)]
    [InlineData("Cancelled", 1, false)]
    [InlineData("Failed", 0, false)]
    [InlineData("Failed", -1, true)]
    public async Task A_charge_on_a_terminal_attempt_is_AttemptTerminal_whatever_the_amount_even_long_after_the_window_and_the_attempt_is_not_touched(string status, long delta, bool longAfterWindow)
    {
        var attempt = await AttemptInAsync(status);
        var observed = longAfterWindow ? attempt.ExpiresAtUtc + TimeSpan.FromDays(30) : Observed;
        Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, await RecordAsync(attempt.ProviderReference, "txn_t", attempt.PayableAmount + delta, attempt.AttemptId, observed));
        var (attemptRow, others) = (await AttemptRowAsync(attempt.AttemptId), await WrittenAsync());

        var result = await TriageAsync("txn_t", observed.AddHours(1));

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.AttemptTerminal), result);
        Assert.Equal(($"UnderReview|AttemptTerminal|1|{Pg(observed.AddHours(1))}|{Pg(observed.AddHours(1))}|{attempt.AttemptId}"), await ColumnsAsync("txn_t"));
        Assert.Equal((attemptRow, others), (await AttemptRowAsync(attempt.AttemptId), await WrittenAsync()));
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("Initiated")]
    [InlineData("AwaitingPayment")]
    [InlineData("Expired")]
    public async Task A_wrong_amount_is_a_Mismatch_and_the_charge_and_the_attempt_change_together_in_one_transaction(string status)
    {
        var attempt = await AttemptInAsync(status);
        Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, await RecordAsync(attempt.ProviderReference, "txn_m", attempt.PayableAmount - 1, attempt.AttemptId, Observed));
        var (before, otherTables, inbox) = (await AttemptRowAsync(attempt.AttemptId), await WrittenExceptAttemptsAsync(), await InboxAsync());
        var version = await ScalarAsync<int>($"""SELECT "Version" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);

        var result = await TriageAsync("txn_m");

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.Mismatch, AttemptMovedToReview: true), result);
        Assert.Equal(($"UnderReview|Mismatch|1|{Pg(TriageAt)}|{Pg(TriageAt)}|{attempt.AttemptId}"), await ColumnsAsync("txn_m"));
        Assert.Equal(("NeedsReview", version + 1, TriageAt), (
            await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """),
            await ScalarAsync<int>($"""SELECT "Version" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """),
            await ScalarAsync<DateTimeOffset>($"""SELECT "UpdatedAtUtc" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """)));
        Assert.NotEqual(before, await AttemptRowAsync(attempt.AttemptId));
        Assert.Equal((otherTables, inbox), (await WrittenExceptAttemptsAsync(), await InboxAsync())); // no booking, hold, folio, outbox or inbox change
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_wrong_amount_on_an_attempt_already_in_review_is_a_Mismatch_and_leaves_the_attempt_exactly_as_it_was()
    {
        var attempt = await AttemptInAsync("AwaitingPayment");
        await SetStatusAsync(attempt.AttemptId, "NeedsReview");
        Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, await RecordAsync(attempt.ProviderReference, "txn_r", attempt.PayableAmount + 5, attempt.AttemptId, Observed));
        var attemptRow = await AttemptRowAsync(attempt.AttemptId);

        var result = await TriageAsync("txn_r");

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.Mismatch), result);
        Assert.Equal(attemptRow, await AttemptRowAsync(attempt.AttemptId));
        Assert.Contains("UnderReview|Mismatch|1|", await ColumnsAsync("txn_r"));
    }

    [Fact]
    public async Task A_matching_charge_on_an_attempt_already_in_review_waits_for_review_and_stays_Pending()
    {
        var attempt = await AttemptInAsync("AwaitingPayment");
        await SetStatusAsync(attempt.AttemptId, "NeedsReview");
        await RecordAsync(attempt.ProviderReference, "txn_w", attempt.PayableAmount, attempt.AttemptId, Observed);
        var (charge, attemptRow) = (await ChargeAsync("txn_w"), await AttemptRowAsync(attempt.AttemptId));

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingReview), await TriageAsync("txn_w"));
        Assert.Equal((charge, attemptRow), (await ChargeAsync("txn_w"), await AttemptRowAsync(attempt.AttemptId)));
    }

    [Fact]
    public async Task Money_of_the_wrong_amount_before_the_session_is_stored_holds_the_attempt_and_the_real_Tx_C1_afterwards_stores_the_reference_and_keeps_NeedsReview()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(attempt.ProviderReference, "txn_c1", attempt.PayableAmount + 1, attempt.AttemptId, Observed);
        Assert.True((await TriageAsync("txn_c1")).AttemptMovedToReview);
        var charge = await ColumnsAsync("txn_c1");
        Assert.Equal(("NeedsReview", ""), (await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """), await ScalarAsync<string>($"""SELECT coalesce("ProviderSessionRef", '') AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """)));

        var session = await SessionAsync(attempt.AttemptId, TriageAt.AddMinutes(2), "fsess_late"); // the slow gateway answers after the money was triaged (a Tx C1 clock is read after its lock, so never before the row's last update)

        Assert.Equal((PaymentSessionRecordStatus.Recorded, PaymentAttemptStatus.NeedsReview, "fsess_late"), (session.Status, session.Attempt!.Status, session.Attempt.ProviderSessionRef));
        Assert.Equal(("NeedsReview", "fsess_late"), (await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """), await ScalarAsync<string>($"""SELECT "ProviderSessionRef" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """)));
        Assert.Equal(charge, await ColumnsAsync("txn_c1"));
        Assert.Equal(PaymentChargeTriageStatus.AlreadyClassified, (await TriageAsync("txn_c1", TriageAt.AddDays(1))).Status);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task The_168_hour_window_is_decided_by_the_stored_first_observed_time_at_both_sides_of_the_edge_and_a_later_retry_or_replay_never_moves_a_charge()
    {
        var attempt = await AttemptInAsync("Expired");
        var edge = attempt.ExpiresAtUtc + TimeSpan.FromHours(168);
        var micro = TimeSpan.FromTicks(10); // PostgreSQL keeps microseconds
        var late = edge + TimeSpan.FromDays(1);
        foreach (var (id, at) in new[] { ("txn_before", edge - micro), ("txn_edge", edge), ("txn_after", edge + micro) })
        {
            Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, await RecordAsync(attempt.ProviderReference, id, attempt.PayableAmount, attempt.AttemptId, at));
        }

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingApply), await TriageAsync("txn_before", late));
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.OutsideWindow), await TriageAsync("txn_edge", late));
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.OutsideWindow), await TriageAsync("txn_after", late));

        // A retry long after the cutoff, and a replayed observation with a later clock, neither reclassify nor move anything.
        var before = await ColumnsAsync("txn_before");
        Assert.Equal(PaymentChargeRecordStatus.Replayed, await RecordAsync(attempt.ProviderReference, "txn_before", attempt.PayableAmount, attempt.AttemptId, late.AddDays(5)));
        Assert.Equal(PaymentChargeTriageStatus.AwaitingApply, (await TriageAsync("txn_before", late.AddDays(9))).Status);
        Assert.Equal(before, await ColumnsAsync("txn_before"));
        var edgeRow = await ColumnsAsync("txn_edge");
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AlreadyClassified, PaymentReviewReason.OutsideWindow), await TriageAsync("txn_edge", late.AddDays(9)));
        Assert.Equal(edgeRow, await ColumnsAsync("txn_edge"));
        Assert.Equal("Expired", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """)); // the attempt is never changed by the window
        await AssertQuietAsync();
    }

    [Fact]
    public async Task An_attempt_that_is_past_its_expiry_but_not_marked_Expired_is_left_to_Tx_D_whatever_the_clock_says()
    {
        var attempt = await AttemptInAsync("AwaitingPayment");
        var late = attempt.ExpiresAtUtc + TimeSpan.FromDays(30);
        await RecordAsync(attempt.ProviderReference, "txn_stale", attempt.PayableAmount, attempt.AttemptId, late);

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingApply), await TriageAsync("txn_stale", late.AddHours(1)));
        Assert.Equal("AwaitingPayment", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
    }

    /// <summary>A reservation and a folio entry made by the real Direct route, and the attempt marked Confirmed against them (the Tx D that would do it does not exist yet).</summary>
    private async Task<Guid> ConfirmAttemptAsync(PaymentAttemptView attempt)
    {
        using var host = Host();
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "direct-fixture", Body(), NewToken())).StatusCode);
        var reservation = await ScalarAsync<Guid>("""SELECT "Id" AS "Value" FROM "Reservations" LIMIT 1""");
        await SetStatusAsync(attempt.AttemptId, "Confirmed", $""", "ReservationId" = '{reservation}' """);
        return await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "FolioEntries" WHERE "ReservationId" = '{reservation}' LIMIT 1""");
    }

    [Fact]
    public async Task A_charge_on_a_Confirmed_attempt_is_a_second_charge_only_when_another_charge_of_it_is_Applied()
    {
        var attempt = await NewAttemptAsync();
        var folioEntry = await ConfirmAttemptAsync(attempt);
        await RecordAsync(attempt.ProviderReference, "txn_b", attempt.PayableAmount, attempt.AttemptId, Observed);
        var (charge, attemptRow, written) = (await ChargeAsync("txn_b"), await AttemptRowAsync(attempt.AttemptId), await WrittenAsync());

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.ReviewRequired, Hold: PaymentChargeTriageHold.SecondChargeUnproven), await TriageAsync("txn_b"));
        Assert.Equal((charge, attemptRow, written), (await ChargeAsync("txn_b"), await AttemptRowAsync(attempt.AttemptId), await WrittenAsync())); // nothing guessed, nothing written

        await RecordAsync(attempt.ProviderReference, "txn_a", attempt.PayableAmount, attempt.AttemptId, Observed);
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "Disposition" = 'Applied', "FolioEntryId" = '{folioEntry}', "VerifiedAtUtc" = '{Sql(Observed)}', "Version" = "Version" + 1 WHERE "ProviderTransactionId" = 'txn_a' """);
        var applied = await ChargeAsync("txn_a");
        attemptRow = await AttemptRowAsync(attempt.AttemptId);

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.SecondCharge), await TriageAsync("txn_b"));
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AlreadyDecided), await TriageAsync("txn_a"));
        Assert.Equal((applied, attemptRow), (await ChargeAsync("txn_a"), await AttemptRowAsync(attempt.AttemptId))); // the Applied charge and the Confirmed attempt are not touched
        await AssertQuietAsync();
    }

    // ---------- a charge with no attempt ----------

    [Fact]
    public async Task A_charge_with_no_attempt_whose_reference_nobody_owns_is_an_UnknownReference_and_takes_no_attempt_lock()
    {
        var attempt = await NewAttemptAsync();
        Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, await RecordAsync("ref_nobody", "txn_u", 1_000_000, null, Observed));
        var (attemptRow, written) = (await AttemptRowAsync(attempt.AttemptId), await WrittenExceptAttemptsAsync());
        var log = new LockLog();

        var result = await TriageAsync("txn_u", null, log, new EndLog(log));

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.UnknownReference), result);
        Assert.Equal([$"lock:{BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_u")}", "commit"], log.Events); // only the Charge's lock
        Assert.Equal(($"UnderReview|UnknownReference|1|{Pg(TriageAt)}|{Pg(TriageAt)}|-"), await ColumnsAsync("txn_u"));
        Assert.Equal((attemptRow, written), (await AttemptRowAsync(attempt.AttemptId), await WrittenExceptAttemptsAsync()));
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AlreadyClassified, PaymentReviewReason.UnknownReference), await TriageAsync("txn_u", TriageAt.AddDays(2)));
        Assert.Equal(($"UnderReview|UnknownReference|1|{Pg(TriageAt)}|{Pg(TriageAt)}|-"), await ColumnsAsync("txn_u"));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task Capture_before_the_attempt_exists_then_the_attempt_is_created_and_committed_then_triage_waits_for_a_link_review_and_changes_nothing()
    {
        var attempt = await NewAttemptAsync();
        var reference = attempt.ProviderReference;
        // References are server-made, so "the attempt is created later" is staged: the committed attempt gives its reference away for the capture and takes it back afterwards.
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "ProviderReference" = 'bha_staged_away' WHERE "Id" = '{attempt.AttemptId}' """);
        await ReceiveAsync("evt_early", reference);
        var captured = await CaptureAsync(reference, "txn_early", attempt.PayableAmount, [], Observed, Merchant);
        Assert.Equal(PaymentChargeCaptureOutcome.ChargeRecorded, Assert.Single(captured.Entries).Outcome);
        Assert.Equal("-", (await ColumnsAsync("txn_early")).Split('|')[^1]); // recorded with no attempt
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "ProviderReference" = '{reference}' WHERE "Id" = '{attempt.AttemptId}' """);
        var (charge, evidence, attemptRow, inbox, written) = (await ChargeAsync("txn_early"), await EvidenceRowAsync("txn_early"), await AttemptRowAsync(attempt.AttemptId), await InboxAsync(), await WrittenAsync());
        var log = new LockLog();

        var result = await TriageAsync("txn_early", null, log, new EndLog(log));

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingLinkReview), result);
        Assert.Equal([$"lock:{BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_early")}", "commit"], log.Events); // no attempt lock while the Charge's lock is held, and none at all
        Assert.Equal((charge, evidence, attemptRow, inbox, written), (await ChargeAsync("txn_early"), await EvidenceRowAsync("txn_early"), await AttemptRowAsync(attempt.AttemptId), await InboxAsync(), await WrittenAsync()));
        Assert.Contains("\"Disposition\": \"Pending\"", charge);
        Assert.Contains("\"AttemptId\": null", charge);
        Assert.DoesNotContain("UnknownReference", charge);
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingLinkReview), await TriageAsync("txn_early", TriageAt.AddDays(3))); // still waiting, still nothing written
        Assert.Equal(charge, await ChargeAsync("txn_early"));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task The_owner_of_a_reference_is_matched_exactly_so_a_reference_that_differs_only_in_case_is_still_unknown()
    {
        var attempt = await NewAttemptAsync();
        var upper = attempt.ProviderReference.ToUpperInvariant();
        Assert.NotEqual(attempt.ProviderReference, upper);
        Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, await RecordAsync(upper, "txn_case", 1_000_000, null, Observed));

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.UnknownReference), await TriageAsync("txn_case"));
    }

    // ---------- rows that cannot be classified ----------

    [Fact]
    public async Task An_unknown_transaction_an_unstorable_identity_and_an_evidence_only_row_make_nothing()
    {
        var attempt = await NewAttemptAsync();
        var written = await WrittenAsync();
        var log = new LockLog();
        Assert.Equal(PaymentChargeTriageStatus.NotFound, (await TriageAsync("txn_none")).Status);
        Assert.Equal(PaymentChargeTriageStatus.NotFound, (await TriageAsync("txn\0x", null, log)).Status);
        Assert.Equal(PaymentChargeTriageStatus.NotFound, (await TriageAsync("  ", null, log)).Status);
        Assert.Empty(log.Events);

        Assert.Equal(PaymentChargeRecordStatus.EvidenceRecorded, await RecordAsync(attempt.ProviderReference, "txn_only", attempt.PayableAmount, attempt.AttemptId, Observed, PaymentChargeReview.MerchantMismatch, grounded: false));
        var evidence = await EvidenceRowAsync("txn_only");
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.EvidenceOnly), await TriageAsync("txn_only"));
        Assert.Equal((evidence, written), (await EvidenceRowAsync("txn_only"), await WrittenAsync()));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_Pending_charge_with_a_conflict_missing_evidence_or_evidence_that_differs_is_never_classified_and_nothing_is_written()
    {
        var attempt = await AttemptInAsync("Cancelled"); // would be AttemptTerminal if the row were consistent
        foreach (var id in new[] { "txn_conflict", "txn_noevidence", "txn_different" })
        {
            await RecordAsync(attempt.ProviderReference, id, attempt.PayableAmount, attempt.AttemptId, Observed);
        }

        Assert.Equal(PaymentChargeRecordStatus.ConflictMarked, await RecordAsync(attempt.ProviderReference, "txn_conflict", attempt.PayableAmount + 1, attempt.AttemptId, Observed.AddMinutes(1)));
        await ExecuteAsync("""DELETE FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = 'txn_noevidence' """);
        await ExecuteAsync("""UPDATE "PaymentChargeEvidence" SET "ReportedAmount" = "ReportedAmount" + 1 WHERE "ProviderTransactionId" = 'txn_different' """);
        var before = (await ChargeAsync("txn_conflict"), await ChargeAsync("txn_noevidence"), await ChargeAsync("txn_different"), await AttemptRowAsync(attempt.AttemptId), await WrittenAsync());

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.ReviewRequired, Hold: PaymentChargeTriageHold.ConflictMarked, ConflictMarked: true), await TriageAsync("txn_conflict"));
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.ReviewRequired, Hold: PaymentChargeTriageHold.EvidenceMissing), await TriageAsync("txn_noevidence"));
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.ReviewRequired, Hold: PaymentChargeTriageHold.DataMismatch), await TriageAsync("txn_different"));

        Assert.Equal(before, (await ChargeAsync("txn_conflict"), await ChargeAsync("txn_noevidence"), await ChargeAsync("txn_different"), await AttemptRowAsync(attempt.AttemptId), await WrittenAsync()));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_conflict_that_arrives_after_the_classification_is_reported_on_every_replay_and_no_row_or_time_changes()
    {
        var attempt = await AttemptInAsync("Failed");
        await RecordAsync(attempt.ProviderReference, "txn_after", attempt.PayableAmount, attempt.AttemptId, Observed);
        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.AttemptTerminal), await TriageAsync("txn_after"));
        Assert.Equal(PaymentChargeRecordStatus.ConflictMarked, await RecordAsync(attempt.ProviderReference, "txn_after", attempt.PayableAmount + 3, attempt.AttemptId, Observed.AddHours(2)));
        var (charge, attemptRow) = (await ChargeAsync("txn_after"), await AttemptRowAsync(attempt.AttemptId));

        var replay = await TriageAsync("txn_after", TriageAt.AddDays(1));

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AlreadyClassified, PaymentReviewReason.AttemptTerminal, ConflictMarked: true), replay);
        Assert.Equal((charge, attemptRow), (await ChargeAsync("txn_after"), await AttemptRowAsync(attempt.AttemptId)));
    }

    // ---------- locks, retry, concurrency, atomicity ----------

    [Fact]
    public async Task A_charge_with_an_attempt_waits_on_the_attempt_key_before_it_has_asked_for_the_charge_key_and_the_order_is_attempt_then_charge()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(attempt.ProviderReference, "txn_order", attempt.PayableAmount, attempt.AttemptId, Observed);
        var (attemptKey, chargeKey) = (BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId), BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_order"));
        var log = new LockLog();
        var (connection, transaction) = await HoldAsync(attemptKey);
        await using var _ = connection;

        var call = TriageAsync("txn_order", null, log, new EndLog(log));
        await WaitForWaitersAsync(attemptKey, 1);

        Assert.Equal(0, await GrantedAsync(chargeKey)); // parked on the attempt, holding nothing of the charge
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(chargeKey >> 32)} AND objid::bigint = {(uint)chargeKey} AND NOT granted"""));
        await transaction.CommitAsync();
        Assert.Equal(PaymentChargeTriageStatus.AwaitingApply, (await call).Status);
        Assert.Equal([$"lock:{attemptKey}", $"lock:{chargeKey}", "commit"], log.Events);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_charge_linked_to_an_attempt_between_the_unlocked_read_and_the_locks_ends_its_transaction_and_retries_in_the_right_order()
    {
        var attempt = await NewAttemptAsync();
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "ProviderReference" = 'bha_staged_away' WHERE "Id" = '{attempt.AttemptId}' """);
        await RecordAsync(attempt.ProviderReference, "txn_link", attempt.PayableAmount, null, Observed);
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "ProviderReference" = '{attempt.ProviderReference}' WHERE "Id" = '{attempt.AttemptId}' """);
        var (attemptKey, chargeKey) = (BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId), BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_link"));
        var log = new LockLog();
        // Staff's link (S2 step G) lands exactly between the unlocked read of the Charge's attempt and the locks.
        var link = new AfterFirstRead(Factory.ConnectionString, $"""UPDATE "PaymentTransactions" SET "AttemptId" = '{attempt.AttemptId}', "Version" = "Version" + 1, "UpdatedAtUtc" = '{Sql(Observed.AddMinutes(1))}' WHERE "ProviderTransactionId" = 'txn_link' """);

        var result = await TriageAsync("txn_link", null, link, log, new EndLog(log));

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.AwaitingApply), result);
        Assert.Equal([$"lock:{chargeKey}", "rollback", $"lock:{attemptKey}", $"lock:{chargeKey}", "commit"], log.Events); // the attempt key is never asked for while the charge key is held
        Assert.Contains("Pending|-|1|", await ColumnsAsync("txn_link"));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task Two_callers_for_one_charge_classify_it_once_and_the_other_replays_and_the_attempt_version_rises_once()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(attempt.ProviderReference, "txn_race", attempt.PayableAmount + 1, attempt.AttemptId, Observed);
        var attemptKey = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        var version = await ScalarAsync<int>($"""SELECT "Version" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);
        var (connection, transaction) = await HoldAsync(attemptKey);
        await using var _ = connection;

        var first = TriageAsync("txn_race", TriageAt);
        var second = TriageAsync("txn_race", TriageAt.AddMinutes(9));
        await WaitForWaitersAsync(attemptKey, 2); // both parked on the first key of the path: real contention
        await transaction.CommitAsync();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(
            new[] { PaymentChargeTriageStatus.AlreadyClassified, PaymentChargeTriageStatus.Classified }.Order(),
            results.Select(result => result.Status).Order());
        var winner = results[0].Status == PaymentChargeTriageStatus.Classified ? TriageAt : TriageAt.AddMinutes(9);
        Assert.All(results, result => Assert.Equal(PaymentReviewReason.Mismatch, result.Reason));
        Assert.Equal((version + 1, "NeedsReview", winner), (
            await ScalarAsync<int>($"""SELECT "Version" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """),
            await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """),
            await ScalarAsync<DateTimeOffset>("""SELECT "VerifiedAtUtc" AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = 'txn_race' """)));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_forced_failure_while_the_attempt_is_written_rolls_the_charge_back_too_and_a_retry_then_succeeds()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(attempt.ProviderReference, "txn_atomic", attempt.PayableAmount + 1, attempt.AttemptId, Observed);
        var (charge, attemptRow, written) = (await ChargeAsync("txn_atomic"), await AttemptRowAsync(attempt.AttemptId), await WrittenAsync());
        var failure = new FailOn("UPDATE \"PaymentAttempts\"");

        var thrown = await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => TriageAsync("txn_atomic", null, failure));

        Assert.Contains("Injected failure", thrown.InnerException?.Message);
        Assert.True(failure.Fired);
        Assert.Equal((charge, attemptRow, written), (await ChargeAsync("txn_atomic"), await AttemptRowAsync(attempt.AttemptId), await WrittenAsync())); // the Charge is still Pending too
        await AssertQuietAsync();

        var retry = await TriageAsync("txn_atomic");

        Assert.Equal(new PaymentChargeTriageResult(PaymentChargeTriageStatus.Classified, PaymentReviewReason.Mismatch, AttemptMovedToReview: true), retry);
        Assert.Contains("UnderReview|Mismatch|1|", await ColumnsAsync("txn_atomic"));
        Assert.Equal("NeedsReview", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
        await AssertQuietAsync();
    }
}
