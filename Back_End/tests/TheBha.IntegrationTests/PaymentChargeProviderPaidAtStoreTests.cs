using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16G on PostgreSQL: the moment the PROVIDER says it collected the money (<c>ProviderPaidAtUtc</c>) is stored on the evidence row, apart from the server's own first-observed time that alone decides the D5 window. A Paid lookup that gives one
/// stores it (UTC, to the microsecond PostgreSQL keeps, so the value read back is the value written and another offset or sub-microsecond noise is never a conflict); one that gives none still records the money as PR16D does, and a later lookup that proves it reports the
/// very same row (no conflict mark, every compared value stored and equal) may fill the missing one exactly once, under the same locks, without touching the first-observed time, the Charge, the attempt or the inbox, and without making a Charge for evidence-only rows.
/// Two different known marks are a conflict that keeps the first; the PR16D rules for every other field are unchanged; two writers racing for one row leave exactly one winner; and nothing is ever taken from a webhook, a lookup or a retry time.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentChargeProviderPaidAtStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Merchant = "merchant-synthetic";
    private static readonly DateTimeOffset T1 = DateTimeOffset.Parse("2026-12-09T03:00:00Z");
    private static readonly DateTimeOffset T2 = DateTimeOffset.Parse("2026-12-09T03:07:00Z");
    private static readonly DateTimeOffset T3 = DateTimeOffset.Parse("2026-12-09T03:20:00Z");
    private static readonly DateTimeOffset Paid = DateTimeOffset.Parse("2026-12-09T02:57:13.123456Z");

    private sealed class FixtureMerchants(Dictionary<(string Provider, Guid PropertyId), string> byProperty) : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) =>
            Task.FromResult(byProperty.TryGetValue((provider, propertyId), out var merchant) ? merchant : null);
    }

    private sealed class NoKnownMerchants : IPaymentKnownMerchants
    {
        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    /// <summary>The advisory-lock keys a call asked for, in order.</summary>
    private sealed class LockLog : DbCommandInterceptor
    {
        public List<string> Events { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal)) Events.Add("lock:" + command.Parameters[0].Value);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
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

    // ---------- fixtures ----------

    private async Task<PaymentAttemptView> NewAttemptAsync()
    {
        await SeedAsync();
        return Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(), NewKey(), NewToken())).Attempt);
    }

    private static PaymentChargeObservation Obs(
        PaymentAttemptView attempt, string txn, DateTimeOffset observedAt, DateTimeOffset? paidAt = null, long? amount = null, string? currency = "VND", string? merchant = Merchant,
        PaymentChargeReview review = PaymentChargeReview.None, bool grounded = true, bool conflicting = false) =>
        new(FakeProvider, attempt.ProviderReference, txn, amount ?? attempt.PayableAmount, currency, merchant, attempt.AttemptId, grounded, review, conflicting, observedAt, paidAt);

    private async Task<PaymentChargeRecordStatus> RecordAsync(PaymentChargeObservation observation, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        return await new PaymentChargeStore(context).RecordAsync(observation, CancellationToken.None);
    }

    /// <summary>The instant as PostgreSQL keeps it: UTC, to the microsecond, cut and never rounded.</summary>
    private static string Us(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

    private Task<string> PaidAtAsync(string txn) =>
        ScalarAsync<string>($"""SELECT coalesce(to_char("ProviderPaidAtUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US'), 'NULL') AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> FirstObservedAsync(string txn) =>
        ScalarAsync<string>($"""SELECT to_char("FirstObservedAtUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<bool> ConflictMarkedAsync(string txn) =>
        ScalarAsync<bool>($"""SELECT "ConflictObservedAtUtc" IS NOT NULL AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{txn}' """);

    /// <summary>The evidence row without its paid-at: what must not change when only the mark is filled.</summary>
    private Task<string> EvidenceCoreAsync(string txn) =>
        ScalarAsync<string>($"""SELECT coalesce((to_jsonb(e) - 'ProviderPaidAtUtc')::text, '') AS "Value" FROM "PaymentChargeEvidence" e WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> ChargeRowAsync(string txn) =>
        ScalarAsync<string>($"""SELECT coalesce(t.xmin::text || ':' || to_jsonb(t)::text, '') AS "Value" FROM "PaymentTransactions" t WHERE "ProviderTransactionId" = '{txn}' """);

    private async Task<(long Evidence, long Charges)> CountsAsync(string txn) =>
        (await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{txn}' """),
         await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """));

    /// <summary>Everything a charge observation must never touch: attempts, the inbox, holds, bookings, folio, outbox.</summary>
    private async Task<string> OthersAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[] { "PaymentAttempts", "PaymentProviderEvents", "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "Reservations", "FolioEntries", "EmailOutboxEvents" })
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts) + ";" + await WrittenAsync();
    }

    private Task<long> HeldLocksAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");

    private Task<long> OpenTransactionsAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");

    private async Task AssertQuietAsync() => Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));

    // ---------- the first write ----------

    [Fact]
    public async Task A_Paid_charge_with_a_mark_stores_it_apart_from_the_first_observed_time_and_a_read_back_is_exactly_what_was_written()
    {
        var attempt = await NewAttemptAsync();
        var plus7 = new DateTimeOffset(Paid.UtcTicks + 7, TimeSpan.Zero).ToOffset(TimeSpan.FromHours(7)); // another offset and 0.7 microsecond of noise

        var status = await RecordAsync(Obs(attempt, "txn_1", T1, DateTimeOffset.Parse("2026-12-09T09:57:13.1234567+07:00")));

        Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, status);
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));
        Assert.Equal(Us(T1), await FirstObservedAsync("txn_1"));
        Assert.Equal((1L, 1L), await CountsAsync("txn_1"));
        Assert.False(await ConflictMarkedAsync("txn_1"));
        Assert.Equal(Us(plus7), await PaidAtAsync("txn_1")); // the same instant whichever offset or sub-microsecond tail it came in
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_Paid_charge_with_no_mark_is_still_recorded_with_its_Charge_and_the_mark_stays_NULL()
    {
        var attempt = await NewAttemptAsync();

        var status = await RecordAsync(Obs(attempt, "txn_1", T1));

        Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, status);
        Assert.Equal("NULL", await PaidAtAsync("txn_1"));
        Assert.Equal((1L, 1L), await CountsAsync("txn_1"));
        Assert.Equal(Us(T1), await FirstObservedAsync("txn_1"));
    }

    // ---------- filling a missing mark, once ----------

    [Fact]
    public async Task A_row_with_no_mark_gets_it_once_when_a_later_lookup_proves_it_reports_the_same_row_and_nothing_else_changes()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(Obs(attempt, "txn_1", T1));
        var charge = await ChargeRowAsync("txn_1");
        var core = await EvidenceCoreAsync("txn_1");
        var others = await OthersAsync();

        var filled = await RecordAsync(Obs(attempt, "txn_1", T3, Paid));

        Assert.Equal(PaymentChargeRecordStatus.ProviderPaidAtRecorded, filled);
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));
        Assert.Equal(Us(T1), await FirstObservedAsync("txn_1")); // the D5 moment is the first one, not the later lookup's
        Assert.Equal(core, await EvidenceCoreAsync("txn_1"));
        Assert.Equal(charge, await ChargeRowAsync("txn_1")); // the Charge row is untouched, version and xmin included
        Assert.Equal(others, await OthersAsync());
        Assert.Equal((1L, 1L), await CountsAsync("txn_1"));
        Assert.False(await ConflictMarkedAsync("txn_1"));

        // The same mark again is a replay; a lookup with none keeps the one stored; neither writes.
        Assert.Equal(PaymentChargeRecordStatus.Replayed, await RecordAsync(Obs(attempt, "txn_1", T3.AddMinutes(1), Paid)));
        Assert.Equal(PaymentChargeRecordStatus.Replayed, await RecordAsync(Obs(attempt, "txn_1", T3.AddMinutes(2))));
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));
        Assert.Equal(core, await EvidenceCoreAsync("txn_1"));
        Assert.Equal(others, await OthersAsync());
        await AssertQuietAsync();
    }

    [Fact]
    public async Task The_same_instant_in_another_offset_or_with_sub_microsecond_noise_is_a_replay_never_a_conflict()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(Obs(attempt, "txn_1", T1, Paid));
        var before = (await EvidenceCoreAsync("txn_1"), await PaidAtAsync("txn_1"), await OthersAsync());

        var otherOffset = await RecordAsync(Obs(attempt, "txn_1", T2, Paid.ToOffset(TimeSpan.FromHours(-8))));
        var noise = await RecordAsync(Obs(attempt, "txn_1", T2, new DateTimeOffset(Paid.UtcTicks + 9, TimeSpan.Zero)));

        Assert.Equal((PaymentChargeRecordStatus.Replayed, PaymentChargeRecordStatus.Replayed), (otherOffset, noise));
        Assert.False(await ConflictMarkedAsync("txn_1"));
        Assert.Equal(before, (await EvidenceCoreAsync("txn_1"), await PaidAtAsync("txn_1"), await OthersAsync()));
    }

    [Fact]
    public async Task Two_different_known_marks_are_a_conflict_that_keeps_the_first_and_blocks_a_later_one_too()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(Obs(attempt, "txn_1", T1, Paid));
        var charge = await ChargeRowAsync("txn_1");

        var conflict = await RecordAsync(Obs(attempt, "txn_1", T2, Paid.AddMilliseconds(1)));

        Assert.Equal(PaymentChargeRecordStatus.ConflictMarked, conflict);
        Assert.True(await ConflictMarkedAsync("txn_1"));
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));
        Assert.Equal(Us(T1), await FirstObservedAsync("txn_1"));
        Assert.Equal(charge, await ChargeRowAsync("txn_1"));
        // Marked once: a further, different mark does not move the stored one or the conflict mark.
        var marked = await ScalarAsync<string>("""SELECT to_jsonb(e)::text AS "Value" FROM "PaymentChargeEvidence" e WHERE "ProviderTransactionId" = 'txn_1'""");
        Assert.Equal(PaymentChargeRecordStatus.Replayed, await RecordAsync(Obs(attempt, "txn_1", T3, Paid.AddHours(1))));
        Assert.Equal(marked, await ScalarAsync<string>("""SELECT to_jsonb(e)::text AS "Value" FROM "PaymentChargeEvidence" e WHERE "ProviderTransactionId" = 'txn_1'"""));
    }

    [Fact]
    public async Task A_row_with_a_conflict_mark_never_receives_a_missing_mark()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(Obs(attempt, "txn_1", T1));
        Assert.Equal(PaymentChargeRecordStatus.ConflictMarked, await RecordAsync(Obs(attempt, "txn_1", T2, amount: attempt.PayableAmount + 1))); // the amount contradicts the stored one
        var before = await EvidenceCoreAsync("txn_1");

        var later = await RecordAsync(Obs(attempt, "txn_1", T3, Paid));

        Assert.Equal(PaymentChargeRecordStatus.Replayed, later);
        Assert.Equal("NULL", await PaidAtAsync("txn_1"));
        Assert.Equal(before, await EvidenceCoreAsync("txn_1"));
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("merchant")]
    public async Task A_lookup_whose_other_values_differ_from_the_row_marks_a_conflict_and_does_not_fill_the_mark(string field)
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(Obs(attempt, "txn_1", T1));
        var observation = field switch
        {
            "amount" => Obs(attempt, "txn_1", T2, Paid, amount: attempt.PayableAmount + 1),
            "currency" => Obs(attempt, "txn_1", T2, Paid, currency: "USD", review: PaymentChargeReview.CurrencyNotVnd, grounded: false),
            _ => Obs(attempt, "txn_1", T2, Paid, merchant: "other-merchant")
        };

        var status = await RecordAsync(observation);

        Assert.Equal(PaymentChargeRecordStatus.ConflictMarked, status);
        Assert.Equal("NULL", await PaidAtAsync("txn_1"));
        Assert.True(await ConflictMarkedAsync("txn_1"));
        Assert.Equal((1L, 1L), await CountsAsync("txn_1"));
    }

    [Fact]
    public async Task A_row_whose_currency_or_merchant_was_dropped_proves_nothing_so_a_mark_is_never_filled_and_the_PR16D_conflict_rule_applies_unchanged()
    {
        var attempt = await NewAttemptAsync();
        var dropped = Obs(attempt, "txn_1", T1, currency: null, review: PaymentChargeReview.CurrencyUnrecordable, grounded: false);
        Assert.Equal(PaymentChargeRecordStatus.EvidenceRecorded, await RecordAsync(dropped));

        var later = await RecordAsync(dropped with { ObservedAtUtc = T2, ProviderPaidAtUtc = Paid });

        Assert.Equal(PaymentChargeRecordStatus.ConflictMarked, later); // a NULL against a NULL is not "the same" (PR16D)
        Assert.Equal("NULL", await PaidAtAsync("txn_1"));
        Assert.Equal((1L, 0L), await CountsAsync("txn_1"));
    }

    [Fact]
    public async Task An_evidence_only_row_gets_the_mark_too_and_that_never_creates_a_Charge()
    {
        var attempt = await NewAttemptAsync();
        var evidenceOnly = Obs(attempt, "txn_1", T1, currency: "usd", review: PaymentChargeReview.CurrencyNotVnd, grounded: false);
        Assert.Equal(PaymentChargeRecordStatus.EvidenceRecorded, await RecordAsync(evidenceOnly));

        var filled = await RecordAsync(evidenceOnly with { ObservedAtUtc = T2, ProviderPaidAtUtc = Paid, ChargeGrounded = true, Review = PaymentChargeReview.None });

        Assert.Equal(PaymentChargeRecordStatus.ProviderPaidAtRecorded, filled);
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));
        Assert.Equal((1L, 0L), await CountsAsync("txn_1")); // even a "grounded" later observation makes no Charge for a row that only has evidence
        Assert.Equal(Us(T1), await FirstObservedAsync("txn_1"));
    }

    // ---------- the first write, with a mark that contradicts itself ----------

    [Fact]
    public async Task An_observation_that_contradicts_itself_keeps_its_first_mark_with_the_conflict_mark_and_makes_no_Charge()
    {
        var attempt = await NewAttemptAsync();

        var status = await RecordAsync(Obs(attempt, "txn_1", T1, Paid, conflicting: true, grounded: false));

        Assert.Equal(PaymentChargeRecordStatus.EvidenceRecorded, status);
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));
        Assert.True(await ConflictMarkedAsync("txn_1"));
        Assert.Equal((1L, 0L), await CountsAsync("txn_1"));
    }

    // ---------- the old data and the missing capture of a mark ----------

    [Fact]
    public async Task Rows_written_before_the_column_existed_read_as_NULL_and_can_be_filled_exactly_once()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(Obs(attempt, "txn_old", T1));
        await ExecuteAsync("""UPDATE "PaymentChargeEvidence" SET "ProviderPaidAtUtc" = NULL WHERE "ProviderTransactionId" = 'txn_old'"""); // what every pre-PR16G row looks like

        Assert.Equal("NULL", await PaidAtAsync("txn_old"));
        Assert.Equal(PaymentChargeRecordStatus.ProviderPaidAtRecorded, await RecordAsync(Obs(attempt, "txn_old", T2, Paid)));
        Assert.Equal(PaymentChargeRecordStatus.Replayed, await RecordAsync(Obs(attempt, "txn_old", T3, Paid)));
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_old"));
        Assert.Equal(Us(T1), await FirstObservedAsync("txn_old"));
    }

    // ---------- locks, atomicity, racing writers ----------

    [Fact]
    public async Task Filling_a_mark_takes_the_attempt_lock_then_the_charge_lock_and_releases_both()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(Obs(attempt, "txn_1", T1));
        var log = new LockLog();

        Assert.Equal(PaymentChargeRecordStatus.ProviderPaidAtRecorded, await RecordAsync(Obs(attempt, "txn_1", T2, Paid), log));

        Assert.Equal([$"lock:{BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId)}", $"lock:{BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1")}"], log.Events);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_forced_failure_between_the_evidence_and_the_Charge_leaves_nothing_even_with_a_mark_and_a_retry_stores_it()
    {
        var attempt = await NewAttemptAsync();
        var failure = new FailOn("INSERT INTO \"PaymentTransactions\"");
        var others = await OthersAsync();

        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => RecordAsync(Obs(attempt, "txn_1", T1, Paid), failure));

        Assert.True(failure.Fired);
        Assert.Equal((0L, 0L), await CountsAsync("txn_1"));
        Assert.Equal(others, await OthersAsync());
        await AssertQuietAsync();
        Assert.Equal(PaymentChargeRecordStatus.ChargeRecorded, await RecordAsync(Obs(attempt, "txn_1", T2, Paid)));
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));
        Assert.Equal(Us(T2), await FirstObservedAsync("txn_1"));
    }

    [Fact]
    public async Task Two_writers_racing_with_the_same_mark_for_a_row_that_has_none_leave_one_fill_and_one_replay()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(Obs(attempt, "txn_1", T1));
        var charge = await ChargeRowAsync("txn_1");

        var results = await Task.WhenAll(RecordAsync(Obs(attempt, "txn_1", T2, Paid)), RecordAsync(Obs(attempt, "txn_1", T3, Paid.ToOffset(TimeSpan.FromHours(7)))));

        Assert.Equal(new[] { PaymentChargeRecordStatus.Replayed, PaymentChargeRecordStatus.ProviderPaidAtRecorded }.Order(), results.Order());
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));
        Assert.False(await ConflictMarkedAsync("txn_1"));
        Assert.Equal(charge, await ChargeRowAsync("txn_1"));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task Two_writers_racing_with_different_marks_leave_one_stored_and_the_other_a_conflict_never_two_marks()
    {
        var attempt = await NewAttemptAsync();
        await RecordAsync(Obs(attempt, "txn_1", T1));
        var other = Paid.AddSeconds(30);

        var results = await Task.WhenAll(RecordAsync(Obs(attempt, "txn_1", T2, Paid)), RecordAsync(Obs(attempt, "txn_1", T3, other)));

        Assert.Equal(new[] { PaymentChargeRecordStatus.ConflictMarked, PaymentChargeRecordStatus.ProviderPaidAtRecorded }.Order(), results.Order());
        Assert.Contains(await PaidAtAsync("txn_1"), new[] { Us(Paid), Us(other) });
        Assert.True(await ConflictMarkedAsync("txn_1"));
        Assert.Equal(Us(T1), await FirstObservedAsync("txn_1"));
        Assert.Equal((1L, 1L), await CountsAsync("txn_1"));
        await AssertQuietAsync();
    }

    // ---------- from a gateway lookup to the row ----------

    private async Task ReceiveAsync(string eventId, string reference)
    {
        var intake = new FakeNotificationGateway();
        var (body, headers) = intake.Signed(eventId, reference);
        await using var context = NewContext();
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock).ReceiveAsync(body, headers, CancellationToken.None));
    }

    private async Task<PaymentChargeCaptureResult[]> CaptureAsync(PaymentAttemptView attempt, Guid propertyId, DateTimeOffset at, params GatewayCharge[] charges)
    {
        var lookup = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus> { [attempt.ProviderReference] = new(attempt.ProviderReference, charges, null) });
        await using var recoveryContext = NewContext();
        var batch = await new PaymentInboxRecovery(new PaymentProviderEventStore(recoveryContext), [lookup]).RecoverAsync(null, 10, CancellationToken.None);
        await using var context = NewContext();
        var capture = new PaymentChargeCapture(
            new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new FixtureMerchants(new() { [(FakeProvider, propertyId)] = Merchant })), new NoKnownMerchants(), new PaymentChargeStore(context),
            new PostgreSqlWebApplicationFactory.MutableTimeProvider(at));
        var results = new List<PaymentChargeCaptureResult>();
        foreach (var item in batch.Lookups)
        {
            results.Add(await capture.CaptureAsync(item, CancellationToken.None));
        }

        return [.. results];
    }

    private static GatewayCharge PaidCharge(string id, long amount, DateTimeOffset? paidAt) => new(id, GatewayChargeState.Paid, amount, "VND", Merchant, paidAt);

    [Fact]
    public async Task A_lookup_carries_the_providers_mark_to_the_row_and_a_lookup_that_gives_none_does_not_erase_it_nor_fill_it_with_the_lookups_own_time()
    {
        var attempt = await NewAttemptAsync();
        var propertyId = await ScalarAsync<Guid>($"""SELECT "PropertyId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);
        await ReceiveAsync("evt_1", attempt.ProviderReference);

        var first = Assert.Single(await CaptureAsync(attempt, propertyId, T1, PaidCharge("txn_1", attempt.PayableAmount, null)));
        Assert.Equal(PaymentChargeCaptureOutcome.ChargeRecorded, Assert.Single(first.Entries).Outcome);
        Assert.Equal("NULL", await PaidAtAsync("txn_1")); // no mark from the provider: none is invented from T1 (the lookup's time) or from the webhook's

        var second = Assert.Single(await CaptureAsync(attempt, propertyId, T2, PaidCharge("txn_1", attempt.PayableAmount, DateTimeOffset.Parse("2026-12-09T09:57:13.1234567+07:00"))));
        Assert.Equal(PaymentChargeCaptureOutcome.ProviderPaidAtRecorded, Assert.Single(second.Entries).Outcome);
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));

        var third = Assert.Single(await CaptureAsync(attempt, propertyId, T3, PaidCharge("txn_1", attempt.PayableAmount, null)));
        Assert.Equal(PaymentChargeCaptureOutcome.Replayed, Assert.Single(third.Entries).Outcome);
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_1"));
        Assert.Equal(Us(T1), await FirstObservedAsync("txn_1"));
        Assert.Equal((1L, 1L), await CountsAsync("txn_1"));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task One_lookup_that_lists_a_transaction_twice_with_different_marks_is_a_conflict_that_keeps_the_first_and_makes_no_Charge_while_the_same_instant_twice_is_not()
    {
        var attempt = await NewAttemptAsync();
        var propertyId = await ScalarAsync<Guid>($"""SELECT "PropertyId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);
        await ReceiveAsync("evt_1", attempt.ProviderReference);

        var conflicting = Assert.Single(await CaptureAsync(attempt, propertyId, T1,
            PaidCharge("txn_c", attempt.PayableAmount, Paid), PaidCharge("txn_c", attempt.PayableAmount, Paid.AddSeconds(1)),
            PaidCharge("txn_s", attempt.PayableAmount, Paid), PaidCharge("txn_s", attempt.PayableAmount, Paid.ToOffset(TimeSpan.FromHours(7)))));

        Assert.Equal(
            [("txn_c", PaymentChargeCaptureOutcome.EvidenceRecorded), ("txn_s", PaymentChargeCaptureOutcome.ChargeRecorded)],
            conflicting.Entries.Select(entry => (entry.ProviderTransactionId, entry.Outcome)));
        Assert.Equal(Us(Paid), await PaidAtAsync("txn_c"));
        Assert.True(await ConflictMarkedAsync("txn_c"));
        Assert.Equal((1L, 0L), await CountsAsync("txn_c"));
        Assert.False(await ConflictMarkedAsync("txn_s"));
        Assert.Equal((1L, 1L), await CountsAsync("txn_s"));
    }
}
