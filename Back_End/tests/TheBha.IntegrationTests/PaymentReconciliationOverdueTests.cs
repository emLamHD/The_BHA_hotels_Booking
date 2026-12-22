using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;
using Xunit.Abstractions;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation of an attempt that is past its expiry but still STORED as Initiated or AwaitingPayment (nothing has marked it Expired), on PostgreSQL: the real reader finds it inside <c>ExpiresAtUtc &lt;= t &lt; ExpiresAtUtc + 168 h</c>,
/// the real single lookup reads it again and asks a fake provider once, and the answer goes through the REAL verify, capture, triage and Tx D stores: with no webhook and no inbox row, one Paid charge on an expired Hold is one booking; one first observed at the end
/// of the window is only evidence for review and books nothing; a lookup that cannot say, or hears no money, changes neither the attempt nor the Hold; and the same transaction through the webhook path and through this one is one Charge and one posting with its
/// first observation untouched. Fake gateway, fake merchants, synthetic data: no provider, credential or network.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentReconciliationOverdueTests(PostgreSqlWebApplicationFactory factory, ITestOutputHelper output) : PaymentAttemptCoreSupport(factory), IDisposable
{
    private const string Merchant = "merchant-synthetic";
    private static readonly TimeSpan Window = TimeSpan.FromHours(168);
    private static readonly TimeSpan Microsecond = TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond / 1000);
    private static DateTimeOffset Base => FixedUtc;
    private static DateTimeOffset At => Base.AddHours(2); // inside the window of every attempt below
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

    private sealed class NoHint : IAdminActivityHint
    {
        public Task PublishAsync(string menuKey, Guid? propertyId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>The real reader, watched: what each read was asked, and a place to act right after it (the page is read, then time passes).</summary>
    private sealed class SpyReader : IPaymentReconciliationCandidateReader
    {
        public IPaymentReconciliationCandidateReader? Inner { get; set; }

        public Func<Task>? AfterRead { get; set; }

        public async Task<IReadOnlyList<PaymentReconciliationCandidate>> ReadAsync(DateTimeOffset asOfUtc, PaymentReconciliationCandidateKey? after, int limit, CancellationToken cancellationToken)
        {
            var page = await Inner!.ReadAsync(asOfUtc, after, limit, cancellationToken);
            if (AfterRead is { } act)
            {
                await act();
            }

            return page;
        }

        public Task<PaymentReconciliationCandidate?> FindAsync(Guid attemptId, CancellationToken cancellationToken) => Inner!.FindAsync(attemptId, cancellationToken);
    }

    /// <summary>The backend PID of the connection one path opened last. Pooling is off here, so every open is a new backend: read it at the moment of the question.</summary>
    private sealed class Backend : DbConnectionInterceptor
    {
        private volatile int _pid;

        public int Pid => _pid;

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            _pid = ((NpgsqlConnection)connection).ProcessID;
            return Task.CompletedTask;
        }
    }

    // ---------- fixtures ----------

    /// <summary>
    /// A seeded database and one attempt per entry of <paramref name="statuses"/>, each for its own room type, night (from <paramref name="offset"/>) and e-mail, created <paramref name="minutes"/> minutes after Base (equal minutes, equal expiries). Initiated is the
    /// state an attempt is created in; AwaitingPayment is made by the real session answer before the expiry; Expired by the late session answer at the expiry; Cancelled, Failed and NeedsReview are written by the fixture. Whatever the status, the Hold stays what
    /// creation made it. The clock ends at <see cref="At"/>.
    /// </summary>
    private async Task<List<PaymentAttemptView>> AttemptsAsync(string[] statuses, int[]? minutes = null, int offset = 3)
    {
        await SeedAsync();
        var attempts = new List<PaymentAttemptView>();
        for (var i = 0; i < statuses.Length; i++)
        {
            Factory.Clock.UtcNow = Base.AddMinutes(minutes?[i] ?? i);
            attempts.Add(Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: offset + i / 2, roomType: i % 2 == 0 ? DeluxeId : FamilyId, email: $"overdue{i}@example.com"), NewKey(), NewToken())).Attempt));
        }

        for (var i = 0; i < statuses.Length; i++)
        {
            switch (statuses[i])
            {
                case "Initiated":
                    break;
                case "AwaitingPayment":
                    Factory.Clock.UtcNow = Base.AddMinutes(minutes?[i] ?? i).AddMinutes(1);
                    await using (var context = NewContext())
                    {
                        Assert.Equal(PaymentAttemptStatus.AwaitingPayment, (await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(attempts[i].AttemptId, "fsess_1", null, CancellationToken.None)).Attempt!.Status);
                    }

                    break;
                case "Expired":
                    Factory.Clock.UtcNow = attempts[i].ExpiresAtUtc;
                    await using (var context = NewContext())
                    {
                        Assert.Equal(PaymentAttemptStatus.Expired, (await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(attempts[i].AttemptId, "fsess_1", null, CancellationToken.None)).Attempt!.Status);
                    }

                    break;
                default:
                    await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{statuses[i]}', "Version" = "Version" + 1 WHERE "Id" = '{attempts[i].AttemptId}' """);
                    break;
            }
        }

        Factory.Clock.UtcNow = At;
        return attempts;
    }

    private static string Txn(int index) => $"txn_{index + 1}";

    /// <summary>A fake provider that knows every attempt's reference: a Paid charge (<c>txn_n</c>, the attempt's own amount) for the indexes in <paramref name="paid"/>, no charge at all for the others.</summary>
    private FakeReferenceLookupGateway Gateway(List<PaymentAttemptView> attempts, params int[] paid) =>
        new(
            Factory.ConnectionString,
            attempts.Select((attempt, index) => (attempt, index)).ToDictionary(
                pair => pair.attempt.ProviderReference,
                pair => new GatewayReferenceStatus(pair.attempt.ProviderReference, paid.Contains(pair.index) ? [new GatewayCharge(Txn(pair.index), GatewayChargeState.Paid, pair.attempt.PayableAmount, "VND", Merchant, Paid)] : [], null)));

    private static PaymentChargeProcessing Processor(TheBhaDbContext context, TimeProvider clock, CancellationPilot? pilot = null) =>
        new(
            new PaymentChargeCapture(new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new Merchants()), new NoOtherMerchant(), new PaymentChargeStore(context), clock),
            new PaymentChargeTriageStore(context, clock),
            new PaymentChargeSettlementStore(context, clock, new NewIds(), pilot ?? CancellationPilot.Default, new NoHint()));

    /// <summary>One call of the page runner (real reader behind <paramref name="spy"/>, real single lookup, real stores) with the clock at <paramref name="at"/>, which is also the page's asOf.</summary>
    private async Task<PaymentReconciliationPage> RunAsync(
        IEnumerable<IPaymentGateway> gateways, DateTimeOffset at, int limit = 100, PaymentReconciliationCandidateKey? after = null, SpyReader? spy = null,
        CancellationPilot? pilot = null, IInterceptor? watch = null, CancellationToken cancellationToken = default)
    {
        Factory.Clock.UtcNow = at;
        await using var context = NewContext(watch is null ? [] : [watch]);
        spy ??= new SpyReader();
        spy.Inner = new PaymentReconciliationCandidateReader(context);
        var lookup = new PaymentReconciliationLookup(spy, gateways, Processor(context, Factory.Clock, pilot), Factory.Clock);
        return await new PaymentReconciliationPageRunner(spy, lookup).RunAsync(at, after, limit, cancellationToken);
    }

    private Task<string> ChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("WaitReason", '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> AttemptStatusAsync(PaymentAttemptView attempt) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);

    private Task<string> FirstObservedAsync(string txn) =>
        ScalarAsync<string>($"""SELECT to_char("FirstObservedAtUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{txn}' """);

    private static string Instant(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff");

    /// <summary>The xmin and a hash of every row of every table the money path, an attempt or its Hold could touch (the inbox too when asked).</summary>
    private async Task<string> SnapshotAsync(bool withInbox = true)
    {
        var parts = new List<string>();
        foreach (var table in new[] { "PaymentAttempts", "PaymentTransactions", "PaymentChargeEvidence", "InventoryHolds", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents", "AdminActivities" }.Concat(withInbox ? ["PaymentProviderEvents"] : []))
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts);
    }

    private async Task AssertQuietAsync()
    {
        var locks = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");
        var open = await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");
        Assert.Equal((0L, 0L), (locks, open));
    }

    private async Task AssertNothingBookedAsync()
    {
        Assert.Equal(0, await CountAsync("Reservations"));
        Assert.Equal(0, await CountAsync("FolioEntries"));
        Assert.Equal(0, await CountAsync("EmailOutboxEvents"));
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
    }

    private async Task AssertOneBookingAsync()
    {
        Assert.Equal(1, await CountAsync("Reservations"));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'Payment' """));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'RoomCharge' """));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = 'ReservationConfirmed' """));
        Assert.Equal(await CountAsync("ReservationUnits"), await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
    }

    // ---------- A1: the window, in the reader and in the recheck ----------

    [Theory]
    [InlineData("Initiated", "before", 0)]
    [InlineData("Initiated", "at", 1)]
    [InlineData("Initiated", "last", 1)]
    [InlineData("Initiated", "end", 0)]
    [InlineData("AwaitingPayment", "before", 0)]
    [InlineData("AwaitingPayment", "at", 1)]
    [InlineData("AwaitingPayment", "last", 1)]
    [InlineData("AwaitingPayment", "end", 0)]
    public async Task An_overdue_attempt_is_chosen_from_its_expiry_to_one_microsecond_before_168_hours_after_it_and_asked_once_when_chosen(string status, string when, int asked)
    {
        var attempts = await AttemptsAsync([status]);
        var expiry = attempts[0].ExpiresAtUtc;
        var at = when switch
        {
            "before" => expiry - Microsecond,
            "at" => expiry,
            "last" => expiry + Window - Microsecond,
            _ => expiry + Window
        };
        var gateway = Gateway(attempts);
        var before = await SnapshotAsync();

        var page = await RunAsync([gateway], at);

        Assert.Equal(asked, page.Entries.Count);
        Assert.Equal(asked, gateway.Calls.Length);
        if (asked == 1)
        {
            Assert.Equal(PaymentReconciliationLookupOutcome.Processed, page.Entries[0].Result.Outcome);
            Assert.Equal(attempts[0].ProviderReference, gateway.Calls[0]);
        }

        Assert.True(before == await SnapshotAsync()); // no money was heard: nothing moved, the attempt and its Hold included
        Assert.Equal(status, await AttemptStatusAsync(attempts[0]));
    }

    [Theory]
    [InlineData("Initiated", "end", PaymentReconciliationLookupOutcome.WindowEnded, 0)]
    [InlineData("Initiated", "last", PaymentReconciliationLookupOutcome.Processed, 1)]
    [InlineData("AwaitingPayment", "end", PaymentReconciliationLookupOutcome.WindowEnded, 0)]
    [InlineData("AwaitingPayment", "last", PaymentReconciliationLookupOutcome.Processed, 1)]
    public async Task The_recheck_uses_the_clock_now_not_the_page_and_drops_an_attempt_that_is_no_longer_in_the_window_without_asking_the_provider(string status, string clockAfterTheRead, PaymentReconciliationLookupOutcome expected, int asked)
    {
        var attempts = await AttemptsAsync([status]);
        var expiry = attempts[0].ExpiresAtUtc;
        var gateway = Gateway(attempts);
        var spy = new SpyReader
        {
            AfterRead = () =>
            {
                Factory.Clock.UtcNow = clockAfterTheRead == "end" ? expiry + Window : expiry + Window - Microsecond; // the page was read inside the window; time passed
                return Task.CompletedTask;
            }
        };

        var page = await RunAsync([gateway], expiry.AddHours(1), spy: spy);

        Assert.Equal(expected, Assert.Single(page.Entries).Result.Outcome);
        Assert.Equal(asked, gateway.Calls.Length);
    }

    // ---------- A2: the two new statuses among the three old ones ----------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_page_mixing_the_five_statuses_keeps_the_order_the_limit_and_the_cursor_with_rows_that_share_an_expiry_and_picks_an_attempt_that_has_no_webhook(int limit)
    {
        // Seven attempts, three expiries shared by several rows; NeedsReview is no candidate.
        var attempts = await AttemptsAsync(["Initiated", "AwaitingPayment", "Expired", "NeedsReview", "Cancelled", "Failed", "AwaitingPayment"], [0, 0, 0, 0, 1, 1, 2]);
        var expected = (await ScalarAsync<string>(
            """SELECT string_agg("Id"::text, ',' ORDER BY "ExpiresAtUtc", "Id") AS "Value" FROM "PaymentAttempts" WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed')""")).Split(',').Select(Guid.Parse).ToList();
        Assert.Equal(6, expected.Count);
        var gateway = Gateway(attempts);
        Assert.Equal(0, await CountAsync("PaymentProviderEvents"));

        var seen = new List<Guid>();
        PaymentReconciliationCandidateKey? after = null;
        var calls = 0;
        do
        {
            var page = await RunAsync([gateway], At, limit, after);
            seen.AddRange(page.Entries.Select(entry => entry.Candidate.AttemptId));
            after = page.Next;
            calls++;
        }
        while (after is not null);

        Assert.Equal(expected, seen); // PostgreSQL's order, ties included, nobody missing and nobody twice
        Assert.Equal(6 / limit + 1, calls);
        Assert.Equal(expected.Count, gateway.Calls.Length); // each asked exactly once, the NeedsReview one never
        Assert.DoesNotContain(attempts[3].ProviderReference, gateway.Calls);
        Assert.Equal(0, await CountAsync("PaymentProviderEvents"));
    }

    // ---------- A3: no webhook, no inbox, an expired Hold, one booking ----------

    [Theory]
    [InlineData("Initiated")]
    [InlineData("AwaitingPayment")]
    public async Task A_Paid_charge_seen_inside_the_window_on_an_overdue_attempt_with_an_expired_Hold_becomes_one_booking_through_the_page_runner_with_the_inbox_empty(string status)
    {
        var attempts = await AttemptsAsync([status], offset: 12); // a stay far enough out to still qualify
        var gateway = Gateway(attempts, 0);
        var holdId = await ScalarAsync<string>($"""SELECT "HoldId"::text AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempts[0].AttemptId}' """);
        Assert.Equal("Active", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "InventoryHolds" WHERE "Id" = '{holdId}' """)); // stored as creation made it, though its expiry has passed
        var at = attempts[0].ExpiresAtUtc.AddHours(1);

        var page = await RunAsync([gateway], at, 1);

        var entry = Assert.Single(page.Entries);
        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, entry.Result.Outcome);
        Assert.Equal(PaymentChargeProcessingStatus.Settlement, Assert.Single(entry.Result.Processing!.Entries).Status);
        Assert.Equal([attempts[0].ProviderReference], gateway.Calls);
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]), await CountAsync("PaymentTransactions")));
        await AssertOneBookingAsync();
        Assert.Equal(Instant(at), await FirstObservedAsync(Txn(0)));
        Assert.Equal(0, await CountAsync("PaymentProviderEvents"));
        Assert.Equal(entry.Candidate.Key, page.Next);
        await AssertQuietAsync();
    }

    // ---------- A4: the end of the window, and a lookup that hears nothing ----------

    [Theory]
    [InlineData("Initiated", true)]
    [InlineData("Initiated", false)]
    [InlineData("AwaitingPayment", true)]
    [InlineData("AwaitingPayment", false)]
    public async Task A_lookup_that_starts_before_the_end_and_hears_the_money_at_the_end_keeps_evidence_for_review_and_books_nothing_and_one_heard_a_microsecond_before_does_book(string status, bool heardAtTheEnd)
    {
        var attempts = await AttemptsAsync([status], offset: 12);
        var end = attempts[0].ExpiresAtUtc + Window;
        var observed = heardAtTheEnd ? end : end - Microsecond;
        var gateway = Gateway(attempts, 0);
        gateway.BeforeAnswer = (_, _) =>
        {
            Factory.Clock.UtcNow = observed; // the answer is taken when the clock reads this
            return Task.CompletedTask;
        };

        var page = await RunAsync([gateway], end - Microsecond); // the page and the recheck are both one microsecond inside

        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, Assert.Single(page.Entries).Result.Outcome);
        Assert.Single(gateway.Calls);
        Assert.Equal(Instant(observed), await FirstObservedAsync(Txn(0))); // never pulled back to the start of the lookup
        if (heardAtTheEnd)
        {
            Assert.Equal(("UnderReview|OutsideWindow|-", status), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0]))); // the attempt keeps whatever it had
            await AssertNothingBookedAsync();
        }
        else
        {
            Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0])));
            await AssertOneBookingAsync();
        }

        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("Initiated", "no-money")]
    [InlineData("Initiated", "pending")]
    [InlineData("Initiated", "unavailable")]
    [InlineData("AwaitingPayment", "no-money")]
    [InlineData("AwaitingPayment", "pending")]
    [InlineData("AwaitingPayment", "unavailable")]
    public async Task A_lookup_with_no_Paid_answer_or_no_answer_changes_neither_the_attempt_nor_its_Hold(string status, string kind)
    {
        var attempts = await AttemptsAsync([status], offset: 12);
        var reference = attempts[0].ProviderReference;
        var answers = new Dictionary<string, GatewayReferenceStatus>
        {
            [reference] = kind == "pending"
                ? new GatewayReferenceStatus(reference, [new GatewayCharge("txn_1", GatewayChargeState.Pending, attempts[0].PayableAmount, "VND", Merchant, Paid)], null)
                : new GatewayReferenceStatus(reference, [], null)
        };
        var gateway = new FakeReferenceLookupGateway(Factory.ConnectionString, answers);
        if (kind == "unavailable")
        {
            gateway.BeforeAnswer = (_, _) => throw new PaymentGatewayUnavailableException();
        }

        var before = await SnapshotAsync();

        var page = await RunAsync([gateway], attempts[0].ExpiresAtUtc.AddHours(1));

        Assert.Equal(kind == "unavailable" ? PaymentReconciliationLookupOutcome.Unavailable : PaymentReconciliationLookupOutcome.Processed, Assert.Single(page.Entries).Result.Outcome);
        Assert.Single(gateway.Calls);
        Assert.True(before == await SnapshotAsync()); // the attempt, its Hold and every row stay as they were: nothing marks it Expired, nothing extends the Hold
        Assert.Equal(status, await AttemptStatusAsync(attempts[0]));
        await AssertQuietAsync();
    }

    // ---------- A5: the same transaction on both paths ----------

    /// <summary>The first half of the webhook path: the authenticated notification becomes an inbox row and recovery asks about it. No lock or transaction is left open.</summary>
    private async Task<IReadOnlyList<PaymentInboxLookup>> InboxLookupsAsync(FakeReferenceLookupGateway gateway, PaymentAttemptView attempt, DateTimeOffset at)
    {
        Factory.Clock.UtcNow = at;
        var intake = new FakeNotificationGateway();
        var (body, headers) = intake.Signed($"evt_{at.Ticks}", attempt.ProviderReference);
        await using var context = NewContext();
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock).ReceiveAsync(body, headers, CancellationToken.None));
        return (await new PaymentInboxRecovery(new PaymentProviderEventStore(context), [gateway]).RecoverAsync(null, 10, CancellationToken.None)).Lookups;
    }

    /// <summary>The webhook path as the worker runs it: the authenticated notification becomes an inbox row, the row is asked about, the answer is processed.</summary>
    private async Task WebhookAsync(FakeReferenceLookupGateway gateway, PaymentAttemptView attempt, DateTimeOffset at)
    {
        var lookups = await InboxLookupsAsync(gateway, attempt, at);
        await using var context = NewContext();
        foreach (var lookup in lookups)
        {
            await Processor(context, Factory.Clock).ProcessAsync(lookup, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("Initiated", true)]
    [InlineData("Initiated", false)]
    [InlineData("AwaitingPayment", true)]
    [InlineData("AwaitingPayment", false)]
    public async Task The_same_transaction_through_the_active_lookup_and_the_webhook_path_is_one_booking_and_one_first_observation_in_either_order(string status, bool activeFirst)
    {
        var attempts = await AttemptsAsync([status], offset: 12);
        var gateway = Gateway(attempts, 0);
        var first = attempts[0].ExpiresAtUtc.AddHours(1);

        if (activeFirst)
        {
            Assert.Equal(PaymentReconciliationLookupOutcome.Processed, Assert.Single((await RunAsync([gateway], first)).Entries).Result.Outcome);
        }
        else
        {
            await WebhookAsync(gateway, attempts[0], first);
        }

        Assert.Equal(("Applied|-|-", "Confirmed"), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempts[0])));
        var settled = await SnapshotAsync(withInbox: false);

        if (activeFirst)
        {
            await WebhookAsync(gateway, attempts[0], first.AddMinutes(10));
        }
        else
        {
            Assert.Empty((await RunAsync([gateway], first.AddMinutes(10))).Entries); // the attempt is Confirmed now: no longer a candidate
        }

        Assert.Equal(settled, await SnapshotAsync(withInbox: false)); // not one row, version or stamp of money or booking moved again
        Assert.Equal(1, await CountAsync("PaymentTransactions"));
        Assert.Equal(Instant(first), await FirstObservedAsync(Txn(0)));
        await AssertOneBookingAsync();
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("Initiated")]
    [InlineData("AwaitingPayment")]
    public async Task A_charge_heard_at_the_end_of_the_window_is_not_moved_or_booked_by_a_later_webhook_or_lookup(string status)
    {
        var attempts = await AttemptsAsync([status], offset: 12);
        var end = attempts[0].ExpiresAtUtc + Window;
        var gateway = Gateway(attempts, 0);
        gateway.BeforeAnswer = (_, _) =>
        {
            Factory.Clock.UtcNow = end;
            return Task.CompletedTask;
        };
        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, Assert.Single((await RunAsync([gateway], end - Microsecond)).Entries).Result.Outcome);
        gateway.BeforeAnswer = null;
        var charge = await ChargeAsync(Txn(0));
        var settled = await SnapshotAsync(withInbox: false);

        await WebhookAsync(gateway, attempts[0], end.AddHours(1));
        Assert.Empty((await RunAsync([gateway], end.AddHours(2))).Entries); // the window has ended: not a candidate any more

        Assert.Equal("UnderReview|OutsideWindow|-", charge);
        Assert.Equal(charge, await ChargeAsync(Txn(0)));
        Assert.Equal(settled, await SnapshotAsync(withInbox: false));
        Assert.Equal(Instant(end), await FirstObservedAsync(Txn(0)));
        Assert.Equal(status, await AttemptStatusAsync(attempts[0]));
        await AssertNothingBookedAsync();
    }

    // ---------- A6: the two paths at the same time ----------

    private static string Lock(int pid, long key, bool granted) =>
        $"EXISTS (SELECT 1 FROM pg_locks WHERE pid = {pid} AND locktype = 'advisory' AND objsubid = 1 AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND {(granted ? "granted" : "NOT granted")})";

    /// <summary>Asks PostgreSQL until <paramref name="sql"/> returns a row, and returns it. A path that ends first never waited: its own error is raised, or the test fails. The delay only paces the question; the row is the evidence.</summary>
    private static async Task<string> WaitChainAsync(NpgsqlConnection observer, Func<string> sql, IReadOnlyList<Task> paths, CancellationToken deadline)
    {
        while (true)
        {
            await using var command = new NpgsqlCommand(sql(), observer);
            if (await command.ExecuteScalarAsync(deadline) is string seen)
            {
                return seen;
            }

            if (paths.FirstOrDefault(path => path.IsCompleted) is { } ended)
            {
                await ended;
                Assert.Fail("A path ended while the test still held the lock.");
            }

            await Task.Delay(20, deadline);
        }
    }

    /// <summary>Closing ends the holder's session, so its lock goes whatever happened; then the paths are cancelled and drained, bounded. No cleanup error replaces the first one.</summary>
    private static async Task ReleaseAsync(NpgsqlConnection holder, CancellationTokenSource abort, IReadOnlyList<Task> paths)
    {
        await holder.CloseAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        abort.Cancel();
        await Task.WhenAll(paths).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    [Fact]
    public async Task A_reconciliation_lookup_that_overlaps_the_webhook_path_in_Tx_D_waits_for_it_and_the_charge_is_booked_once()
    {
        var attempts = await AttemptsAsync(["AwaitingPayment"], offset: 12);
        var attempt = attempts[0];
        var gateway = Gateway(attempts, 0);
        var pilot = new CancellationPilot(new HashSet<Guid> { PropertyId });
        var at = attempt.ExpiresAtUtc.AddHours(1);
        var lookup = Assert.Single(await InboxLookupsAsync(gateway, attempt, at));
        var reconciliationAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.BeforeAnswer = (_, _) =>
        {
            reconciliationAsked.TrySetResult(); // set after the webhook path's own question: only reconciliation can get here
            return Task.CompletedTask;
        };
        var holdId = Guid.Parse(await ScalarAsync<string>($"""SELECT "HoldId"::text AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
        var attemptKey = BookingAdvisoryLockKeys.ForPaymentAttempt(attempt.AttemptId);
        var chargeKey = BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, Txn(0));
        var holdKey = BookingAdvisoryLockKeys.ForHoldTransition(holdId);

        // The test takes the lock that only Tx D asks for (Capture and Triage do not).
        await using var holder = new NpgsqlConnection(Factory.ConnectionString);
        await using var observer = new NpgsqlConnection(Factory.ConnectionString);
        await holder.OpenAsync();
        await observer.OpenAsync();
        var held = await holder.BeginTransactionAsync();
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({holdKey})", holder, held))
        {
            await take.ExecuteNonQueryAsync();
        }

        var (webhook, active) = (new Backend(), new Backend());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20)); // below Npgsql's 30 s command timeout, which the parked webhook path runs under
        using var abort = new CancellationTokenSource();
        var paths = new List<Task>();
        Task<PaymentChargeProcessingResult> callback;
        Task<PaymentReconciliationPage> reconciliation;

        async Task<PaymentChargeProcessingResult> CallbackAsync()
        {
            await using var context = NewContext(webhook);
            return await Processor(context, new PostgreSqlWebApplicationFactory.MutableTimeProvider(at), pilot).ProcessAsync(lookup, abort.Token);
        }

        string CallbackWaitsOnTheTest() =>
            $"{Lock(webhook.Pid, attemptKey, true)} AND {Lock(webhook.Pid, chargeKey, true)} AND {Lock(webhook.Pid, holdKey, false)} AND pg_blocking_pids({webhook.Pid}) = ARRAY[{holder.ProcessID}]";

        try
        {
            paths.Add(callback = CallbackAsync());
            await WaitChainAsync(observer, () => $"SELECT 'in Tx D' WHERE {CallbackWaitsOnTheTest()}", paths, deadline.Token);
            await AssertNothingBookedAsync();

            paths.Add(reconciliation = RunAsync([gateway], at.AddMinutes(10), pilot: pilot, watch: active, cancellationToken: abort.Token));
            await reconciliationAsked.Task.WaitAsync(deadline.Token);
            output.WriteLine(await WaitChainAsync(
                observer,
                () => $"""
                    SELECT format('before release: test=%s webhook=%s blocked_by=%s reconciliation=%s blocked_by=%s', {holder.ProcessID}, {webhook.Pid}, pg_blocking_pids({webhook.Pid}), {active.Pid}, pg_blocking_pids({active.Pid}))
                    WHERE {CallbackWaitsOnTheTest()} AND {Lock(active.Pid, attemptKey, false)} AND pg_blocking_pids({active.Pid}) = ARRAY[{webhook.Pid}]
                    """,
                paths,
                deadline.Token));

            await held.CommitAsync();
            await Task.WhenAll(paths).WaitAsync(deadline.Token);
        }
        finally
        {
            await ReleaseAsync(holder, abort, paths);
        }

        var first = Assert.Single((await callback).Entries);
        var page = Assert.Single((await reconciliation).Entries);
        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, page.Result.Outcome);
        var second = Assert.Single(page.Result.Processing!.Entries);
        Assert.Equal(
            (PaymentChargeCaptureOutcome.ChargeRecorded, PaymentChargeProcessingStatus.Settlement, PaymentChargeTriageStatus.AwaitingApply, PaymentChargeSettlementStatus.Settled),
            (first.Capture, first.Status, first.Triage!.Status, first.Settlement!.Status));
        Assert.Equal(
            (PaymentChargeCaptureOutcome.Replayed, PaymentChargeProcessingStatus.Settlement, PaymentChargeTriageStatus.AlreadyDecided, PaymentChargeSettlementStatus.AlreadySettled),
            (second.Capture, second.Status, second.Triage!.Status, second.Settlement!.Status));
        Assert.Equal((first.Settlement.ReservationId, first.Settlement.FolioEntryId), (second.Settlement.ReservationId, second.Settlement.FolioEntryId));
        Assert.Equal([attempt.ProviderReference, attempt.ProviderReference], gateway.Calls);

        // Check-in is LocalToday + 12 = 2026-08-04; 14:00 at UTC+7 (no DST) is 07:00 UTC. Written out here, not taken from the rule under test.
        var durable = await ScalarAsync<string>(
            $"""
            SELECT concat_ws('|', r."Id", r."CheckIn", p."TimeZone", to_char(r."CancellationCutoffUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS.US'),
                (SELECT count(*) FROM "FolioEntries" f WHERE f."ReservationId" = r."Id" AND f."Kind" = 'Payment' AND f."PostingKey" = '{PaymentSettlementRules.PostingKey(FakeProvider, Txn(0))}'),
                (SELECT count(*) FROM "EmailOutboxEvents" e WHERE e."EventType" = 'ReservationConfirmed' AND e."Payload" ->> 'reservationId' = r."Id"::text)) AS "Value"
            FROM "PaymentAttempts" a JOIN "Reservations" r ON r."Id" = a."ReservationId" JOIN "Properties" p ON p."Id" = r."PropertyId"
            WHERE a."Id" = '{attempt.AttemptId}'
            """);
        output.WriteLine($"after commit: reservation|checkIn|timeZone|cutoffUtc|payments|confirmations = {durable}");
        Assert.Equal($"{first.Settlement.ReservationId}|2026-08-04|Asia/Ho_Chi_Minh|2026-08-04 07:00:00.000000|1|1", durable);
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync(Txn(0)), await AttemptStatusAsync(attempt), await CountAsync("PaymentTransactions")));
        Assert.Equal(Instant(at), await FirstObservedAsync(Txn(0))); // the second answer, ten minutes later, moved nothing
        await AssertOneBookingAsync();
        await AssertQuietAsync();
    }
}
