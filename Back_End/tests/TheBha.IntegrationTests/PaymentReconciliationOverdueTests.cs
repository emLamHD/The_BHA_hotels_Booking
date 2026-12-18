using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation of an attempt that is past its expiry but still STORED as Initiated or AwaitingPayment (nothing has marked it Expired), on PostgreSQL: the real reader finds it inside <c>ExpiresAtUtc &lt;= t &lt; ExpiresAtUtc + 168 h</c>,
/// the real single lookup reads it again and asks a fake provider once, and the answer goes through the REAL verify, capture, triage and Tx D stores: with no webhook and no inbox row, one Paid charge on an expired Hold is one booking; one first observed at the end
/// of the window is only evidence for review and books nothing; a lookup that cannot say, or hears no money, changes neither the attempt nor the Hold; and the same transaction through the webhook path and through this one is one Charge and one posting with its
/// first observation untouched. Fake gateway, fake merchants, synthetic data: no provider, credential or network.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentReconciliationOverdueTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory), IDisposable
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

    private static PaymentChargeProcessing Processor(TheBhaDbContext context, TimeProvider clock) =>
        new(
            new PaymentChargeCapture(new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new Merchants()), new NoOtherMerchant(), new PaymentChargeStore(context), clock),
            new PaymentChargeTriageStore(context, clock),
            new PaymentChargeSettlementStore(context, clock, new NewIds(), CancellationPilot.Default, new NoHint()));

    /// <summary>One call of the page runner (real reader behind <paramref name="spy"/>, real single lookup, real stores) with the clock at <paramref name="at"/>, which is also the page's asOf.</summary>
    private async Task<PaymentReconciliationPage> RunAsync(IEnumerable<IPaymentGateway> gateways, DateTimeOffset at, int limit = 100, PaymentReconciliationCandidateKey? after = null, SpyReader? spy = null)
    {
        Factory.Clock.UtcNow = at;
        await using var context = NewContext();
        spy ??= new SpyReader();
        spy.Inner = new PaymentReconciliationCandidateReader(context);
        var lookup = new PaymentReconciliationLookup(spy, gateways, Processor(context, Factory.Clock), Factory.Clock);
        return await new PaymentReconciliationPageRunner(spy, lookup).RunAsync(at, after, limit, CancellationToken.None);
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

    /// <summary>The webhook path as the worker runs it: the authenticated notification becomes an inbox row, the row is asked about, the answer is processed.</summary>
    private async Task WebhookAsync(FakeReferenceLookupGateway gateway, PaymentAttemptView attempt, DateTimeOffset at)
    {
        Factory.Clock.UtcNow = at;
        var intake = new FakeNotificationGateway();
        var (body, headers) = intake.Signed($"evt_{at.Ticks}", attempt.ProviderReference);
        await using var context = NewContext();
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock).ReceiveAsync(body, headers, CancellationToken.None));
        var batch = await new PaymentInboxRecovery(new PaymentProviderEventStore(context), [gateway]).RecoverAsync(null, 10, CancellationToken.None);
        foreach (var lookup in batch.Lookups)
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
}
