using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation page runner, on PostgreSQL: ONE call reads ONE page with the real #229 reader and hands its candidates, in order, to the real #230 single lookup (a fake provider behind it), through the REAL verify, capture, triage and
/// Tx D stores, with no webhook and no inbox row. The cursor is the last key READ; an ordinary outcome of one candidate does not stop the page; a cancellation or a failure stops it at once, with what earlier candidates committed kept, and the same call run again
/// from the same cursor writes nothing twice. Fake gateway, fake merchants, synthetic data: no provider, credential or network.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed partial class PaymentReconciliationPageRunnerTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory), IDisposable
{
    private const string Merchant = "merchant-synthetic";
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);
    private static DateTimeOffset Base => FixedUtc;
    private static DateTimeOffset At => Base.AddHours(2); // inside the window of every attempt below (they expire 15 minutes after their creation, within a few minutes of Base)
    private static DateTimeOffset Paid => Base.AddMinutes(4).AddTicks(1_234_567);
    private readonly DateTimeOffset _clockWas = factory.Clock.UtcNow;

    /// <summary>The collection shares one clock: leave it as this test found it.</summary>
    public void Dispose() => Factory.Clock.UtcNow = _clockWas;

    private sealed class Merchants : IPaymentExpectedMerchants
    {
        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken) => Task.FromResult<string?>(Merchant);
    }

    private sealed class NoOtherMerchant : IPaymentKnownMerchants
    {
        public Task<bool> IsKnownAsync(string provider, string merchantId, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class NewIds : IReservationIdGenerator
    {
        public Guid Generate() => Guid.NewGuid();
    }

    /// <summary>Called after a Tx D commit; the test may do something at that exact moment (cancel the caller).</summary>
    private sealed class Hint : IAdminActivityHint
    {
        public Action? OnPublish { get; set; }

        public Task PublishAsync(string menuKey, Guid? propertyId, CancellationToken cancellationToken)
        {
            OnPublish?.Invoke();
            return Task.CompletedTask;
        }
    }

    /// <summary>Throws on the n-th command whose text contains the needle: a failure injected right at one write step.</summary>
    private sealed class FailOnNth(string needle, int nth) : DbCommandInterceptor
    {
        private int _seen;

        public bool Fired { get; private set; }

        private void Check(DbCommand command)
        {
            if (command.CommandText.Contains(needle, StringComparison.Ordinal) && Interlocked.Increment(ref _seen) == nth)
            {
                Fired = true;
                throw new InvalidOperationException("Injected failure at one write step.");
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

    /// <summary>The real reader, watched: what each read was asked, and a place to act right after it or to fail it.</summary>
    private sealed class SpyReader : IPaymentReconciliationCandidateReader
    {
        public IPaymentReconciliationCandidateReader? Inner { get; set; }

        public List<(DateTimeOffset AsOf, PaymentReconciliationCandidateKey? After, int Limit)> Reads { get; } = [];

        public Func<Task>? AfterRead { get; set; }

        public bool FailRead { get; set; }

        public int Finds { get; private set; }

        public int FailFindNumber { get; set; }

        /// <summary>The read again does not look at the caller's token, so only the runner's own check can stop the next candidate.</summary>
        public bool IgnoreToken { get; set; }

        public async Task<IReadOnlyList<PaymentReconciliationCandidate>> ReadAsync(DateTimeOffset asOfUtc, PaymentReconciliationCandidateKey? after, int limit, CancellationToken cancellationToken)
        {
            Reads.Add((asOfUtc, after, limit));
            if (FailRead)
            {
                throw new InvalidOperationException("Injected failure of the page read.");
            }

            var page = await Inner!.ReadAsync(asOfUtc, after, limit, cancellationToken);
            if (AfterRead is { } act)
            {
                await act();
            }

            return page;
        }

        public Task<PaymentReconciliationCandidate?> FindAsync(Guid attemptId, CancellationToken cancellationToken) =>
            ++Finds == FailFindNumber ? throw new InvalidOperationException("Injected failure of a read again.") : Inner!.FindAsync(attemptId, IgnoreToken ? CancellationToken.None : cancellationToken);
    }

    // ---------- fixtures ----------

    /// <summary>
    /// A seeded database and one attempt per entry of <paramref name="statuses"/>, each for its own room type, night and e-mail (the stock and the quota are per night and per e-mail), created <paramref name="minutes"/> minutes after Base, so their expiry
    /// is 15 minutes after that and equal minutes give equal expiries. Expired is made the way the one real path makes it (a late session answer at the expiry); Cancelled, Failed and NeedsReview are written by the fixture. The clock ends at <see cref="At"/>.
    /// </summary>
    private async Task<List<PaymentAttemptView>> AttemptsAsync(string[] statuses, int[]? minutes = null)
    {
        await SeedAsync();
        var attempts = new List<PaymentAttemptView>();
        for (var i = 0; i < statuses.Length; i++)
        {
            Factory.Clock.UtcNow = Base.AddMinutes(minutes?[i] ?? i);
            attempts.Add(Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 3 + i / 2, roomType: i % 2 == 0 ? DeluxeId : FamilyId, email: $"page{i}@example.com"), NewKey(), NewToken())).Attempt));
        }

        for (var i = 0; i < statuses.Length; i++)
        {
            if (statuses[i] == "Expired")
            {
                Factory.Clock.UtcNow = attempts[i].ExpiresAtUtc;
                await using var context = NewContext();
                Assert.Equal(PaymentAttemptStatus.Expired, (await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(attempts[i].AttemptId, "fsess_1", null, CancellationToken.None)).Attempt!.Status);
            }
            else
            {
                await SetStatusAsync(attempts[i], statuses[i]);
            }
        }

        Factory.Clock.UtcNow = At;
        return attempts;
    }

    private Task SetStatusAsync(PaymentAttemptView attempt, string status) =>
        ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{status}', "Version" = "Version" + 1 WHERE "Id" = '{attempt.AttemptId}' """);

    private static string Txn(int index) => $"txn_{index + 1}";

    /// <summary>A fake provider that knows every attempt's reference: a Paid charge (<c>txn_n</c>, the attempt's own amount) for the indexes in <paramref name="paid"/>, no charge at all for the others.</summary>
    private FakeReferenceLookupGateway Gateway(List<PaymentAttemptView> attempts, params int[] paid) =>
        new(
            Factory.ConnectionString,
            attempts.Select((attempt, index) => (attempt, index)).ToDictionary(
                pair => pair.attempt.ProviderReference,
                pair => new GatewayReferenceStatus(pair.attempt.ProviderReference, paid.Contains(pair.index) ? [new GatewayCharge(Txn(pair.index), GatewayChargeState.Paid, pair.attempt.PayableAmount, "VND", Merchant, Paid)] : [], null)));

    private static PaymentChargeProcessing Processor(TheBhaDbContext context, TimeProvider clock, IAdminActivityHint hint) =>
        new(
            new PaymentChargeCapture(new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new Merchants()), new NoOtherMerchant(), new PaymentChargeStore(context), clock),
            new PaymentChargeTriageStore(context, clock),
            new PaymentChargeSettlementStore(context, clock, new NewIds(), CancellationPilot.Default, hint));

    /// <summary>One call of the runner, on one context (as one scoped call would have), with the real reader behind <paramref name="spy"/>.</summary>
    private async Task<PaymentReconciliationPage> RunAsync(
        IEnumerable<IPaymentGateway> gateways, int limit, PaymentReconciliationCandidateKey? after = null, SpyReader? spy = null, CancellationToken cancellationToken = default, Hint? hint = null, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        spy ??= new SpyReader();
        spy.Inner = new PaymentReconciliationCandidateReader(context);
        var lookup = new PaymentReconciliationLookup(spy, gateways, Processor(context, Factory.Clock, hint ?? new Hint()), Factory.Clock);
        return await new PaymentReconciliationPageRunner(spy, lookup).RunAsync(At, after, limit, cancellationToken);
    }

    private Task<string> ChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("WaitReason", '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> AttemptStatusAsync(PaymentAttemptView attempt) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);

    private Task<string> FirstObservedAsync(string txn) =>
        ScalarAsync<string>($"""SELECT to_char("FirstObservedAtUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{txn}' """);

    /// <summary>The xmin and a hash of every row of these transactions' Charge and evidence and of these attempts: whatever moves a version, a stamp or a value shows.</summary>
    private Task<string> RowsAsync(IEnumerable<string> txns, IEnumerable<PaymentAttemptView> attempts)
    {
        var list = string.Join(",", txns.Select(txn => $"'{txn}'"));
        var ids = string.Join(",", attempts.Select(attempt => $"'{attempt.AttemptId}'"));
        return ScalarAsync<string>(
            $"""
             SELECT coalesce((SELECT string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)) FROM "PaymentTransactions" t WHERE "ProviderTransactionId" IN ({list})), '') || ';' ||
                    coalesce((SELECT string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)) FROM "PaymentChargeEvidence" t WHERE "ProviderTransactionId" IN ({list})), '') || ';' ||
                    coalesce((SELECT string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)) FROM "PaymentAttempts" t WHERE "Id" IN ({ids})), '') AS "Value"
             """);
    }

    private async Task AssertQuietAsync()
    {
        var locks = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");
        var open = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");
        Assert.Equal((0L, 0L), (locks, open));
    }

    /// <summary>Exactly <paramref name="bookings"/> bookings: that many reservations, folio Payments, room charges and confirmation e-mails, and one Calendar event per unit.</summary>
    private async Task AssertBookingsAsync(int bookings)
    {
        Assert.Equal(bookings, await CountAsync("Reservations"));
        Assert.Equal(bookings, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'Payment' """));
        Assert.Equal(bookings, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'RoomCharge' """));
        Assert.Equal(bookings, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = 'ReservationConfirmed' """));
        Assert.Equal(await CountAsync("ReservationUnits"), await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
    }

    // ---------- A1: one read, the pages of a stable set ----------

    [Fact]
    public async Task An_empty_database_gives_an_empty_page_and_no_cursor_after_one_read_with_the_given_arguments()
    {
        await SeedAsync();
        var gateway = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>());
        var spy = new SpyReader();

        var page = await RunAsync([gateway], 5, spy: spy);

        Assert.Empty(page.Entries);
        Assert.Null(page.Next);
        Assert.Equal([(At, (PaymentReconciliationCandidateKey?)null, 5)], spy.Reads);
        Assert.Empty(gateway.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task A_page_size_the_reader_refuses_is_raised_with_nothing_asked(int limit)
    {
        var attempts = await AttemptsAsync(["Cancelled"]);
        var gateway = Gateway(attempts);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RunAsync([gateway], limit));

        Assert.Empty(gateway.Calls);
    }

    [Fact]
    public async Task A_short_page_has_no_cursor_a_full_page_has_the_key_of_its_last_candidate_and_the_next_call_reads_from_it()
    {
        var attempts = await AttemptsAsync(["Cancelled", "Failed", "Cancelled"]);

        var shortGateway = Gateway(attempts);
        var shortPage = await RunAsync([shortGateway], 5);
        Assert.Equal(3, shortPage.Entries.Count);
        Assert.Null(shortPage.Next);

        var fullGateway = Gateway(attempts);
        var fullSpy = new SpyReader();
        var full = await RunAsync([fullGateway], 3, spy: fullSpy);
        Assert.Equal(3, full.Entries.Count);
        Assert.Equal(full.Entries[^1].Candidate.Key, full.Next);
        Assert.Equal([(At, (PaymentReconciliationCandidateKey?)null, 3)], fullSpy.Reads);

        var lastSpy = new SpyReader();
        var last = await RunAsync([Gateway(attempts)], 3, full.Next, lastSpy);
        Assert.Empty(last.Entries);
        Assert.Null(last.Next);
        Assert.Equal([(At, full.Next, 3)], lastSpy.Reads);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task Two_or_more_pages_over_a_stable_set_with_equal_expiries_miss_nobody_repeat_nobody_and_ask_each_candidate_once(int limit)
    {
        var attempts = await AttemptsAsync(["Cancelled", "Failed", "Cancelled", "Failed", "Cancelled"], [0, 0, 0, 1, 1]); // three share one expiry, two share the next
        var expected = (await ScalarAsync<string>("""SELECT string_agg("Id"::text, ',' ORDER BY "ExpiresAtUtc", "Id") AS "Value" FROM "PaymentAttempts" """)).Split(',').Select(Guid.Parse).ToList();
        var gateway = Gateway(attempts);

        var seen = new List<Guid>();
        PaymentReconciliationCandidateKey? after = null;
        var calls = 0;
        do
        {
            var page = await RunAsync([gateway], limit, after);
            seen.AddRange(page.Entries.Select(entry => entry.Candidate.AttemptId));
            after = page.Next;
            calls++;
        }
        while (after is not null);

        Assert.Equal(expected, seen); // the order is PostgreSQL's own, ties included
        Assert.Equal(5 / limit + 1, calls); // a last page that is exactly full needs one more call to find the end
        Assert.Equal(attempts.Select(attempt => attempt.ProviderReference).Order(), gateway.Calls.Order()); // each asked exactly once
    }

    // ---------- A2: the outcomes of one page, in order ----------

    [Fact]
    public async Task A_page_keeps_going_after_a_skip_and_an_unavailable_provider_and_reports_each_candidate_in_order_with_its_reason()
    {
        var attempts = await AttemptsAsync(["Cancelled", "Cancelled", "Expired", "Cancelled"]);
        var gateway = Gateway(attempts, 2, 3);
        gateway.BeforeAnswer = (reference, _) => reference == attempts[1].ProviderReference ? throw new PaymentGatewayUnavailableException() : Task.CompletedTask;
        var spy = new SpyReader { AfterRead = () => SetStatusAsync(attempts[0], "NeedsReview") }; // stale by the time its turn comes

        var page = await RunAsync([gateway], 4, spy: spy);

        Assert.Equal(attempts.Select(attempt => attempt.AttemptId), page.Entries.Select(entry => entry.Candidate.AttemptId));
        Assert.Equal(
            [
                PaymentReconciliationLookupOutcome.StatusNotCandidate, PaymentReconciliationLookupOutcome.Unavailable, PaymentReconciliationLookupOutcome.Processed, PaymentReconciliationLookupOutcome.Processed
            ],
            page.Entries.Select(entry => entry.Result.Outcome));
        Assert.Equal([attempts[1].ProviderReference, attempts[2].ProviderReference, attempts[3].ProviderReference], gateway.Calls); // the stale one was never asked, the rest once each, in order
        Assert.Equal(PaymentChargeProcessingStatus.Settlement, Assert.Single(page.Entries[2].Result.Processing!.Entries).Status);
        Assert.Equal(PaymentChargeProcessingStatus.StoppedAtTriage, Assert.Single(page.Entries[3].Result.Processing!.Entries).Status); // a Paid charge on a Cancelled attempt is classified by Triage and never reaches Tx D
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(2)), await AttemptStatusAsync(attempts[2])));
        Assert.Equal(("UnderReview|AttemptTerminal|-", "Cancelled"), (await ChargeAsync(Txn(3)), await AttemptStatusAsync(attempts[3])));
        Assert.Equal("NeedsReview", await AttemptStatusAsync(attempts[0]));
        Assert.Equal(2, await CountAsync("PaymentTransactions")); // the skipped and the unavailable candidates wrote nothing
        await AssertBookingsAsync(1);
        Assert.Equal(page.Entries[3].Candidate.Key, page.Next);
        await AssertQuietAsync();
    }

    // ---------- A3: no webhook, no inbox, to Tx D; the cursor is the last key read ----------

    [Fact]
    public async Task A_candidate_with_no_webhook_reaches_Tx_D_through_the_page_and_the_inbox_stays_empty()
    {
        var attempts = await AttemptsAsync(["Expired"]);
        var gateway = Gateway(attempts, 0);
        Assert.Equal(0, await CountAsync("PaymentProviderEvents"));

        var page = await RunAsync([gateway], 1);

        var entry = Assert.Single(page.Entries);
        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, entry.Result.Outcome);
        Assert.Equal(PaymentChargeProcessingStatus.Settlement, Assert.Single(entry.Result.Processing!.Entries).Status);
        Assert.Equal([attempts[0].ProviderReference], gateway.Calls);
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await CountAsync("PaymentTransactions")));
        await AssertBookingsAsync(1);
        Assert.Equal(0, await CountAsync("PaymentProviderEvents"));
        Assert.Equal(entry.Candidate.Key, page.Next); // a full page: the key read last
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("skipped")]
    [InlineData("unavailable")]
    public async Task The_cursor_is_the_key_of_the_last_candidate_read_even_when_that_one_was_skipped_or_its_provider_unavailable(string last)
    {
        var attempts = await AttemptsAsync(["Cancelled", "Cancelled"]);
        var gateway = Gateway(attempts, 0);
        var spy = new SpyReader();
        if (last == "skipped")
        {
            spy.AfterRead = () => SetStatusAsync(attempts[1], "NeedsReview");
        }
        else
        {
            gateway.BeforeAnswer = (reference, _) => reference == attempts[1].ProviderReference ? throw new PaymentGatewayUnavailableException() : Task.CompletedTask;
        }

        var page = await RunAsync([gateway], 2, spy: spy);

        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, page.Entries[0].Result.Outcome);
        Assert.Equal(last == "skipped" ? PaymentReconciliationLookupOutcome.StatusNotCandidate : PaymentReconciliationLookupOutcome.Unavailable, page.Entries[1].Result.Outcome);
        Assert.Equal(page.Entries[1].Candidate.Key, page.Next);
        Assert.Equal(1, await CountAsync("PaymentTransactions")); // the last one wrote nothing
    }

    // ---------- A4: the caller's cancellation ----------

    [Fact]
    public async Task A_cancellation_while_the_provider_is_being_asked_is_raised_starts_no_later_candidate_returns_no_page_and_keeps_what_was_committed()
    {
        var attempts = await AttemptsAsync(["Expired", "Cancelled", "Cancelled"]);
        var gateway = Gateway(attempts, 0, 1, 2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.BeforeAnswer = async (reference, token) =>
        {
            if (reference == attempts[1].ProviderReference)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token); // only the caller's cancellation can end this
            }
        };
        using var caller = new CancellationTokenSource();

        var running = RunAsync([gateway], 3, cancellationToken: caller.Token);
        await started.Task.WaitAsync(FailSafe); // the second candidate's provider is being asked
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(FailSafe));
        Assert.Equal([attempts[0].ProviderReference, attempts[1].ProviderReference], gateway.Calls); // the third was never started
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await CountAsync("PaymentTransactions"))); // the first one's commit stands
        await AssertBookingsAsync(1);
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_cancellation_seen_between_two_candidates_stops_before_the_next_one_is_started()
    {
        var attempts = await AttemptsAsync(["Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);
        using var caller = new CancellationTokenSource();
        var hint = new Hint { OnPublish = () => caller.Cancel() }; // right after the first candidate's Tx D commit

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync([gateway], 2, spy: new SpyReader { IgnoreToken = true }, cancellationToken: caller.Token, hint: hint));

        Assert.Equal([attempts[0].ProviderReference], gateway.Calls);
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await CountAsync("PaymentTransactions")));
        Assert.Equal("Expired", await AttemptStatusAsync(attempts[1]));
        await AssertBookingsAsync(1);
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_cancellation_seen_while_the_last_candidate_is_handled_is_raised_and_returns_no_page_and_no_cursor_with_the_commit_kept(int limit)
    {
        // limit 1: the only candidate is the last one of a FULL page; limit 2: it is the last one of a SHORT page. Either way nothing may come back.
        var attempts = await AttemptsAsync(["Expired"]);
        var gateway = Gateway(attempts, 0);
        using var caller = new CancellationTokenSource();
        var hint = new Hint { OnPublish = () => caller.Cancel() }; // right after the last candidate's Tx D commit; everything below the runner then returns normally

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync([gateway], limit, cancellationToken: caller.Token, hint: hint));

        Assert.Equal([attempts[0].ProviderReference], gateway.Calls);
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await CountAsync("PaymentTransactions"))); // the commit stands
        await AssertBookingsAsync(1); // one reservation, one folio Payment
        await AssertQuietAsync();
    }

    // ---------- A5: a failure after a commit, then the same call again ----------

    [Fact]
    public async Task A_failure_of_the_processor_after_earlier_candidates_committed_is_raised_and_the_same_call_again_writes_nothing_twice()
    {
        var attempts = await AttemptsAsync(["Cancelled", "Expired", "Expired"]);
        var gateway = Gateway(attempts, 0, 1, 2);
        var fail = new FailOnNth("INSERT INTO \"Reservations\"", 2); // the first booking (candidate two) goes through, the second (candidate three) fails

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync([gateway], 3, interceptors: fail));

        Assert.True(fail.Fired);
        Assert.Equal([.. attempts.Select(attempt => attempt.ProviderReference)], gateway.Calls);
        Assert.Equal("UnderReview|AttemptTerminal|-", await ChargeAsync(Txn(0))); // the first candidate's commit
        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(1)), await AttemptStatusAsync(attempts[1]))); // the second candidate's commit
        Assert.Equal("Expired", await AttemptStatusAsync(attempts[2])); // the third one's Tx D rolled back
        await AssertBookingsAsync(1);
        var kept = await RowsAsync([Txn(0), Txn(1)], attempts.Take(2));
        var observed = (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)), await FirstObservedAsync(Txn(2))); // the third one's Capture had committed already

        Factory.Clock.UtcNow = At.AddHours(1);
        var again = await RunAsync([gateway], 3); // failure removed, the same input cursor

        Assert.Equal(
            [PaymentReconciliationLookupOutcome.Processed, PaymentReconciliationLookupOutcome.Processed],
            again.Entries.Select(entry => entry.Result.Outcome)); // the settled second candidate is not a candidate any more
        Assert.Equal([attempts[0].AttemptId, attempts[2].AttemptId], again.Entries.Select(entry => entry.Candidate.AttemptId));
        Assert.Equal(attempts[0].ProviderReference, gateway.Calls[3]);
        Assert.Equal(5, gateway.Calls.Length);
        Assert.Equal(("UnderReview|AttemptTerminal|-", "Applied|-|-"), (await ChargeAsync(Txn(0)), await ChargeAsync(Txn(2))));
        Assert.Equal("Confirmed", await AttemptStatusAsync(attempts[2]));
        Assert.Equal(3, await CountAsync("PaymentTransactions"));
        Assert.Equal(3, await CountAsync("PaymentChargeEvidence"));
        await AssertBookingsAsync(2); // one for each Expired attempt, none for the transaction handled twice
        Assert.Equal(kept, await RowsAsync([Txn(0), Txn(1)], attempts.Take(2))); // not one row, version or stamp of the already handled ones moved
        Assert.Equal(observed, (await FirstObservedAsync(Txn(0)), await FirstObservedAsync(Txn(1)), await FirstObservedAsync(Txn(2)))); // no first observation moved
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_failure_of_a_read_again_after_an_earlier_candidate_committed_is_raised_and_the_same_call_again_writes_nothing_twice()
    {
        var attempts = await AttemptsAsync(["Cancelled", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync([gateway], 2, spy: new SpyReader { FailFindNumber = 2 }));

        Assert.Equal([attempts[0].ProviderReference], gateway.Calls); // the second candidate was never asked
        Assert.Equal(1, await CountAsync("PaymentTransactions"));
        var kept = await RowsAsync([Txn(0)], attempts.Take(1));
        var observed = await FirstObservedAsync(Txn(0));

        Factory.Clock.UtcNow = At.AddHours(1);
        var again = await RunAsync([gateway], 2);

        Assert.Equal([attempts[0].AttemptId, attempts[1].AttemptId], again.Entries.Select(entry => entry.Candidate.AttemptId));
        Assert.Equal([attempts[0].ProviderReference, attempts[0].ProviderReference, attempts[1].ProviderReference], gateway.Calls);
        Assert.Equal(2, await CountAsync("PaymentTransactions"));
        Assert.Equal(("UnderReview|AttemptTerminal|-", "Applied|-|-"), (await ChargeAsync(Txn(0)), await ChargeAsync(Txn(1))));
        await AssertBookingsAsync(1);
        Assert.Equal(kept, await RowsAsync([Txn(0)], attempts.Take(1)));
        Assert.Equal(observed, await FirstObservedAsync(Txn(0)));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_failure_of_the_page_read_is_raised_with_nothing_asked_and_nothing_written()
    {
        var attempts = await AttemptsAsync(["Cancelled", "Expired"]);
        var gateway = Gateway(attempts, 0, 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync([gateway], 2, spy: new SpyReader { FailRead = true }));

        Assert.Empty(gateway.Calls);
        Assert.Equal(0, await CountAsync("PaymentTransactions"));
        await AssertBookingsAsync(0);
    }
}
