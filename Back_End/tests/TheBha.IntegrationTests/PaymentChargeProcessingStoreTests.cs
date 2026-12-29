using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16K on PostgreSQL: the processor joins the REAL stores of PR16A-J. An inbox row is committed by the real intake, recovery asks a fake gateway in a new scope (the fake looks at the database from a second connection and must
/// see no advisory lock and no open transaction), and the processor then runs Capture, Triage and Tx D on that lookup. Full and Deposit payments become exactly one reservation, one folio Payment and RoomCharge, one confirmation e-mail and one
/// Calendar event per unit, with the provider's paid-at on the Payment. A repeat, two scopes at once and a run interrupted after Capture or after Triage add nothing; two Charges of one lookup make at most one booking in Capture's order, in either order.
/// A mismatch, evidence-only branches, a conflict, a Paid entry without an id, a wait met again at its deadline and a stored review decision are carried through the processor and book nothing. Three link changes in a row cannot be reproduced through
/// any writer that exists at this baseline (the Staff link is not built), so that outcome is covered with doubles in the unit tests only. Synthetic data; no provider is called and nothing here is reachable over HTTP.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentChargeProcessingStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Merchant = "merchant-synthetic";
    private static DateTimeOffset Base => FixedUtc;
    private static DateTimeOffset Observed => Base.AddMinutes(5);
    private static DateTimeOffset Paid => Base.AddMinutes(4).AddTicks(1_234_567);
    private static DateTimeOffset Deadline => Observed.AddMinutes(30);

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

    // ---------- fixtures ----------

    private async Task<PaymentAttemptView> AttemptAsync(PaymentOption option = PaymentOption.Full)
    {
        await SeedAsync();
        return Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(option: option), NewKey(), NewToken())).Attempt);
    }

    private async Task ReceiveAsync(string eventId, string reference)
    {
        var intake = new FakeNotificationGateway();
        var (body, headers) = intake.Signed(eventId, reference);
        await using var context = NewContext();
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock).ReceiveAsync(body, headers, CancellationToken.None));
    }

    private static GatewayCharge Tx(string id, long amount, bool noPaidAt = false, string currency = "VND", string merchant = Merchant) =>
        new(id, GatewayChargeState.Paid, amount, currency, merchant, noPaidAt ? null : Paid);

    private FakeReferenceLookupGateway Gateway(string reference, params GatewayCharge[] charges) =>
        new(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus> { [reference] = new(reference, charges, null) });

    private PaymentChargeProcessing Processor(TheBhaDbContext context, TimeProvider clock, CancellationPilot? pilot = null) =>
        new(
            new PaymentChargeCapture(new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new Merchants()), new NoOtherMerchant(), new PaymentChargeStore(context), clock),
            new PaymentChargeTriageStore(context, clock),
            new PaymentChargeSettlementStore(context, clock, new NewIds(), pilot ?? CancellationPilot.Default, new NoHint()));

    /// <summary>Recovery in a new scope (the "restart"): the lookups the processor is given.</summary>
    private async Task<IReadOnlyList<PaymentInboxLookup>> LookupsAsync(FakeReferenceLookupGateway gateway)
    {
        await using var context = NewContext();
        return (await new PaymentInboxRecovery(new PaymentProviderEventStore(context), [gateway]).RecoverAsync(null, 10, CancellationToken.None)).Lookups;
    }

    /// <summary>One run: recovery in one scope, then the processor on every lookup in another, with every store on the same context (as one DI scope would give them). The provider is asked with no lock and no open transaction anywhere.</summary>
    private async Task<PaymentChargeProcessingResult> ProcessAsync(FakeReferenceLookupGateway gateway, DateTimeOffset at, bool probe = true, CancellationPilot? pilot = null)
    {
        var lookup = Assert.Single(await LookupsAsync(gateway));
        await using var context = NewContext();
        var result = await Processor(context, new PostgreSqlWebApplicationFactory.MutableTimeProvider(at), pilot).ProcessAsync(lookup, CancellationToken.None);
        if (probe)
        {
            Assert.NotEmpty(gateway.Calls);
            Assert.All(gateway.Probes, seen => Assert.Equal((0L, 0L), seen));
        }

        return result;
    }

    private Task<long> HeldLocksAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())""");

    private Task<long> OpenTransactionsAsync() =>
        ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'""");

    private async Task AssertQuietAsync() => Assert.Equal((0L, 0L), (await HeldLocksAsync(), await OpenTransactionsAsync()));

    private async Task<string> RowsAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[]
                 {
                     "PaymentTransactions", "PaymentChargeEvidence", "PaymentAttempts", "PaymentProviderEvents", "InventoryHolds", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents", "AdminActivities"
                 })
        {
            parts.Add($"{table}=" + await ScalarAsync<string>($"""SELECT coalesce(string_agg(t.xmin::text || ':' || md5(to_jsonb(t)::text), ',' ORDER BY md5(to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""));
        }

        return string.Join(";", parts);
    }

    private Task<string> ChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("WaitReason", '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> AttemptStatusAsync(Guid attemptId) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptId}' """);

    private Task<string> FirstObservedAsync(string txn) =>
        ScalarAsync<string>($"""SELECT to_char("FirstObservedAtUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS.US') AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{txn}' """);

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

    // ---------- the way to Tx D ----------

    [Theory]
    [InlineData(PaymentOption.Full)]
    [InlineData(PaymentOption.Deposit30)]
    public async Task A_committed_inbox_row_a_lookup_in_a_new_scope_and_a_matching_Charge_become_one_booking_with_the_provider_paid_at(PaymentOption option)
    {
        var attempt = await AttemptAsync(option);
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));

        var result = await ProcessAsync(gateway, Observed);

        var entry = Assert.Single(result.Entries);
        Assert.Equal((PaymentChargeCaptureOutcome.ChargeRecorded, PaymentChargeProcessingStatus.Settlement, PaymentChargeSettlementStatus.Settled), (entry.Capture, entry.Status, entry.Settlement!.Status));
        Assert.Equal((PaymentChargeTriageStatus.AwaitingApply, null), (entry.Triage!.Status, entry.RetryStep));
        await AssertOneBookingAsync();
        Assert.Equal(1, await ScalarAsync<long>(
            $"""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'Payment' AND "Amount" = {attempt.PayableAmount} AND "OccurredAtUtc" = '{PaymentChargeEvidence.NormalizeInstant(Paid):O}'::timestamptz AND "PostingKey" = '{PaymentSettlementRules.PostingKey(FakeProvider, "txn_1")}' """));
        Assert.Equal($"Confirmed|Applied", await ScalarAsync<string>($"""SELECT a."Status" || '|' || t."Disposition" AS "Value" FROM "PaymentAttempts" a, "PaymentTransactions" t WHERE a."Id" = '{attempt.AttemptId}' """));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentProviderEvents" WHERE "ProcessingStatus" = 'Received' """)); // the inbox row is left as it was
        await AssertQuietAsync();
    }

    [Fact]
    public async Task The_same_lookup_again_changes_nothing_and_is_answered_from_the_stored_settlement()
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        await ProcessAsync(gateway, Observed);
        var before = await RowsAsync();

        var again = Assert.Single((await ProcessAsync(gateway, Observed.AddMinutes(2))).Entries);

        Assert.Equal((PaymentChargeCaptureOutcome.Replayed, PaymentChargeProcessingStatus.Settlement, PaymentChargeSettlementStatus.AlreadySettled), (again.Capture, again.Status, again.Settlement!.Status));
        Assert.Equal(PaymentChargeTriageStatus.AlreadyDecided, again.Triage!.Status);
        Assert.Equal(before, await RowsAsync());
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_replay_from_another_scope_keeps_one_booking_and_the_cancellation_cutoff_snapshot_when_the_pilot_allows_it()
    {
        var pilot = new CancellationPilot(new HashSet<Guid> { PropertyId });
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        Assert.Equal("Asia/Ho_Chi_Minh", await ScalarAsync<string>($"""SELECT "TimeZone" AS "Value" FROM "Properties" WHERE "Id" = '{PropertyId}' """));
        // Check-in is LocalToday + 3 = 2026-07-26; 14:00 at UTC+7 (no DST) is 07:00 UTC. Written out here, not taken from the rule under test.
        const string Cutoff = "2026-07-26 07:00:00.000000";

        async Task<string> DurableAsync()
        {
            var id = await ScalarAsync<string>("""SELECT coalesce(string_agg("Id"::text, ','), '-') AS "Value" FROM "Reservations" """);
            var payments = await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "FolioEntries" WHERE "Kind" = 'Payment' AND "PostingKey" = '{PaymentSettlementRules.PostingKey(FakeProvider, "txn_1")}' """);
            var mails = await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = 'ReservationConfirmed' AND "Payload" ->> 'reservationId' = '{id}' """);
            var cutoff = await ScalarAsync<string>("""SELECT coalesce(string_agg(to_char("CancellationCutoffUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS.US'), ','), '-') AS "Value" FROM "Reservations" """);
            return $"{id}|{payments}|{mails}|{cutoff}";
        }

        var settled = Assert.Single((await ProcessAsync(gateway, Observed, pilot: pilot)).Entries).Settlement!;
        Assert.Equal(PaymentChargeSettlementStatus.Settled, settled.Status);
        var booked = await DurableAsync();
        Assert.Equal(1, await CountAsync("Reservations"));
        Assert.EndsWith($"|1|1|{Cutoff}", booked);
        var before = await RowsAsync();

        var again = Assert.Single((await ProcessAsync(gateway, Observed.AddMinutes(2), pilot: pilot)).Entries);

        Assert.Equal((PaymentChargeCaptureOutcome.Replayed, PaymentChargeSettlementStatus.AlreadySettled), (again.Capture, again.Settlement!.Status));
        Assert.Equal(booked, await DurableAsync()); // the same reservation, one Payment, one confirmation e-mail, and the cutoff as first written
        Assert.Equal(before, await RowsAsync());
        await AssertOneBookingAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task Two_independent_scopes_on_the_same_lookup_at_once_make_one_booking()
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);

        var runs = await Task.WhenAll(
            ProcessAsync(Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount)), Observed, probe: false),
            ProcessAsync(Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount)), Observed, probe: false));

        var statuses = runs.Select(run => Assert.Single(run.Entries).Settlement!.Status).ToArray();
        Assert.Equal(2, statuses.Length);
        Assert.Equal(1, statuses.Count(status => status == PaymentChargeSettlementStatus.Settled));
        Assert.Equal(1, statuses.Count(status => status == PaymentChargeSettlementStatus.AlreadySettled));
        await AssertOneBookingAsync();
        Assert.Equal("Applied|-|-", await ChargeAsync("txn_1"));
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_cut_short_after_Capture_or_after_Triage_goes_on_from_what_was_committed_and_books_once(bool triagedToo)
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var lookup = Assert.Single(await LookupsAsync(gateway));
        var clock = new PostgreSqlWebApplicationFactory.MutableTimeProvider(Observed);
        await using (var context = NewContext())
        {
            var capture = new PaymentChargeCapture(new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new Merchants()), new NoOtherMerchant(), new PaymentChargeStore(context), clock);
            Assert.Equal(PaymentChargeCaptureOutcome.ChargeRecorded, Assert.Single((await capture.CaptureAsync(lookup, CancellationToken.None)).Entries).Outcome);
            if (triagedToo)
            {
                Assert.Equal(PaymentChargeTriageStatus.AwaitingApply, (await new PaymentChargeTriageStore(context, clock).TriageAsync(FakeProvider, "txn_1", CancellationToken.None)).Status);
            }
        }

        await AssertNothingBookedAsync();
        Assert.Equal("Pending|-|-", await ChargeAsync("txn_1"));

        var entry = Assert.Single((await ProcessAsync(gateway, Observed.AddMinutes(1))).Entries);

        Assert.Equal((PaymentChargeCaptureOutcome.Replayed, PaymentChargeSettlementStatus.Settled), (entry.Capture, entry.Settlement!.Status));
        await AssertOneBookingAsync();
        Assert.Equal(Observed.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff"), await FirstObservedAsync("txn_1")); // the first observation is the one from the interrupted run
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_Charges_of_one_lookup_make_one_booking_in_Capture_order_and_the_other_is_a_second_charge(bool reversed)
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var charges = new[] { Tx("txn_a", attempt.PayableAmount), Tx("txn_b", attempt.PayableAmount) };
        var gateway = Gateway(attempt.ProviderReference, reversed ? [.. charges.Reverse()] : charges);
        var (first, second) = reversed ? ("txn_b", "txn_a") : ("txn_a", "txn_b");

        var entries = (await ProcessAsync(gateway, Observed)).Entries;

        Assert.Equal([first, second], entries.Select(entry => entry.ProviderTransactionId));
        Assert.Equal((PaymentChargeProcessingStatus.Settlement, PaymentChargeSettlementStatus.Settled), (entries[0].Status, entries[0].Settlement!.Status));
        Assert.Equal((PaymentChargeProcessingStatus.StoppedAtTriage, PaymentChargeTriageStatus.Classified, PaymentReviewReason.SecondCharge), (entries[1].Status, entries[1].Triage!.Status, entries[1].Triage!.Reason));
        Assert.Null(entries[1].Settlement);
        await AssertOneBookingAsync();
        Assert.Equal(("Applied|-|-", "UnderReview|SecondCharge|-"), (await ChargeAsync(first), await ChargeAsync(second)));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task Late_money_with_stock_left_goes_through_the_processor_to_one_booking_and_a_replay_adds_nothing()
    {
        var attempt = await AttemptAsync();
        var holdId = await ScalarAsync<Guid>($"""SELECT "HoldId" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """);
        // No control on the night (the seeder's are on other days), so the room the expired Hold no longer keeps is sellable. The NoStockLate case below differs by setting the limit to 0.
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "DailyInventoryControls" WHERE "RoomTypeId" = '{DeluxeId}' AND "StayDate" = '{CheckIn:yyyy-MM-dd}' """));
        await ReceiveAsync("evt_1", attempt.ProviderReference);

        var latePaid = attempt.ExpiresAtUtc.AddMinutes(1);
        var processAt = attempt.ExpiresAtUtc.AddMinutes(5);
        var holdExpires = DateTimeOffset.Parse(await ScalarAsync<string>($"""SELECT to_json("ExpiresAtUtc") #>> ARRAY[]::text[] AS "Value" FROM "InventoryHolds" WHERE "Id" = '{holdId}' """));
        Assert.True(holdExpires < latePaid && latePaid < processAt && processAt < attempt.ExpiresAtUtc + PaymentChargeTriageRules.Window);
        var gateway = Gateway(attempt.ProviderReference, new GatewayCharge("txn_1", GatewayChargeState.Paid, attempt.PayableAmount, "VND", Merchant, latePaid));

        Task<string> HoldStatusAsync() => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "InventoryHolds" WHERE "Id" = '{holdId}' """);

        Assert.Equal(("Active", 0L, "Initiated"), (await HoldStatusAsync(), await CountAsync("PaymentTransactions"), await AttemptStatusAsync(attempt.AttemptId)));

        var entry = Assert.Single((await ProcessAsync(gateway, processAt)).Entries);

        Assert.Equal((PaymentChargeCaptureOutcome.ChargeRecorded, PaymentChargeProcessingStatus.Settlement, PaymentChargeSettlementStatus.Settled), (entry.Capture, entry.Status, entry.Settlement!.Status));
        Assert.Equal((PaymentChargeTriageStatus.AwaitingApply, null), (entry.Triage!.Status, entry.Settlement.Wait));
        var reservationId = entry.Settlement.ReservationId;
        Assert.Equal("Applied|-|-", await ChargeAsync("txn_1"));
        Assert.Equal("Cancelled", await HoldStatusAsync());

        // Every durable effect of this booking, tied to this attempt: its link, the Payment with the provider's late paid-at, the confirmation e-mail and the Calendar event of each unit.
        async Task<string> BookingAsync() => await ScalarAsync<string>(
            $"""
            SELECT concat_ws('|', a."Status", a."ReservationId",
                (SELECT count(*) FROM "Reservations" r WHERE r."Id" = a."ReservationId"),
                (SELECT count(*) FROM "FolioEntries" f WHERE f."ReservationId" = a."ReservationId" AND f."Kind" = 'Payment' AND f."Amount" = {attempt.PayableAmount}
                    AND f."OccurredAtUtc" = '{PaymentChargeEvidence.NormalizeInstant(latePaid):O}'::timestamptz AND f."PostingKey" = '{PaymentSettlementRules.PostingKey(FakeProvider, "txn_1")}'),
                (SELECT count(*) FROM "EmailOutboxEvents" e WHERE e."EventType" = 'ReservationConfirmed' AND e."Payload" ->> 'reservationId' = a."ReservationId"::text),
                (SELECT count(*) FROM "ReservationUnits" u JOIN "AdminActivities" c ON c."MenuKey" = 'calendar' AND lower(c."EntityKey") = u."Id"::text WHERE u."ReservationId" = a."ReservationId")) AS "Value"
            FROM "PaymentAttempts" a WHERE a."Id" = '{attempt.AttemptId}'
            """);

        var booked = await BookingAsync();
        Assert.Equal($"Confirmed|{reservationId}|1|1|1|1", booked);
        await AssertOneBookingAsync();
        await AssertQuietAsync();
        var before = await RowsAsync();

        var again = Assert.Single((await ProcessAsync(gateway, processAt.AddMinutes(2))).Entries);

        Assert.Equal((PaymentChargeCaptureOutcome.Replayed, PaymentChargeProcessingStatus.Settlement, PaymentChargeSettlementStatus.AlreadySettled), (again.Capture, again.Status, again.Settlement!.Status));
        Assert.Equal((PaymentChargeTriageStatus.AlreadyDecided, reservationId), (again.Triage!.Status, again.Settlement.ReservationId));
        Assert.Equal(booked, await BookingAsync());
        Assert.Equal(before, await RowsAsync());
        await AssertOneBookingAsync();
        await AssertQuietAsync();
    }

    // ---------- what is not settled ----------

    [Fact]
    public async Task A_different_amount_is_recorded_then_classified_as_a_mismatch_by_Triage_and_books_nothing()
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);

        var entry = Assert.Single((await ProcessAsync(Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount + 1)), Observed)).Entries);

        Assert.Equal((PaymentChargeCaptureOutcome.ChargeRecorded, PaymentChargeProcessingStatus.StoppedAtTriage, PaymentChargeTriageStatus.Classified, PaymentReviewReason.Mismatch), (entry.Capture, entry.Status, entry.Triage!.Status, entry.Triage.Reason));
        Assert.Null(entry.Settlement);
        Assert.Equal(("UnderReview|Mismatch|-", "NeedsReview"), (await ChargeAsync("txn_1"), await AttemptStatusAsync(attempt.AttemptId)));
        await AssertNothingBookedAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task Late_money_with_no_stock_left_goes_through_the_processor_to_NoStockLate_and_NeedsReview_and_books_nothing()
    {
        var attempt = await AttemptAsync();
        await ExecuteAsync(
            $"""
            INSERT INTO "DailyInventoryControls" ("Id", "PropertyId", "RoomTypeId", "StayDate", "SellableLimit", "IsStopSell", "CreatedAt", "UpdatedAt")
            VALUES ('{Guid.NewGuid()}', '{PropertyId}', '{DeluxeId}', '{CheckIn:yyyy-MM-dd}', 0, false, '{Base:O}', '{Base:O}')
            """);
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        // Paid after the Hold ran out, then observed and settled later still: late money, well inside the lookup window.
        var charge = new GatewayCharge("txn_1", GatewayChargeState.Paid, attempt.PayableAmount, "VND", Merchant, attempt.ExpiresAtUtc.AddMinutes(1));
        Assert.Equal((0L, "Initiated"), (await CountAsync("PaymentTransactions"), await AttemptStatusAsync(attempt.AttemptId)));

        var entry = Assert.Single((await ProcessAsync(Gateway(attempt.ProviderReference, charge), attempt.ExpiresAtUtc.AddMinutes(5))).Entries);

        Assert.Equal((PaymentChargeCaptureOutcome.ChargeRecorded, PaymentChargeProcessingStatus.Settlement, PaymentChargeSettlementStatus.NoStockLate), (entry.Capture, entry.Status, entry.Settlement!.Status));
        Assert.Equal(("UnderReview|NoStockLate|-", "NeedsReview"), (await ChargeAsync("txn_1"), await AttemptStatusAsync(attempt.AttemptId)));
        await AssertNothingBookedAsync();
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("currency")]
    [InlineData("merchant")]
    [InlineData("contradiction")]
    public async Task Evidence_only_branches_stop_at_Capture_with_no_Charge_and_book_nothing(string kind)
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var charges = kind switch
        {
            "currency" => new[] { Tx("txn_1", attempt.PayableAmount, currency: "USD") },
            "merchant" => [Tx("txn_1", attempt.PayableAmount, merchant: "someone-else")],
            _ => [Tx("txn_1", attempt.PayableAmount), Tx("txn_1", attempt.PayableAmount + 5)]
        };

        var entry = Assert.Single((await ProcessAsync(Gateway(attempt.ProviderReference, charges), Observed)).Entries);

        Assert.Equal(PaymentChargeProcessingStatus.StoppedAtCapture, entry.Status);
        Assert.Contains(entry.Capture, new[] { PaymentChargeCaptureOutcome.EvidenceRecorded, PaymentChargeCaptureOutcome.ConflictMarked });
        Assert.Null(entry.Triage);
        Assert.Equal(0, await CountAsync("PaymentTransactions"));
        Assert.Equal(1, await CountAsync("PaymentChargeEvidence"));
        Assert.Equal("Initiated", await AttemptStatusAsync(attempt.AttemptId));
        await AssertNothingBookedAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_Paid_entry_without_a_usable_id_is_counted_and_writes_nothing()
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var before = await RowsAsync();

        var result = await ProcessAsync(Gateway(attempt.ProviderReference, Tx(" ", attempt.PayableAmount)), Observed);

        Assert.Empty(result.Entries);
        Assert.Equal(1, result.UnidentifiedPaidCharges);
        Assert.Equal(before, await RowsAsync());
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_conflict_found_on_a_stored_Charge_is_marked_and_the_Charge_never_reaches_Tx_D_even_when_the_matching_answer_comes_back()
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var lookup = Assert.Single(await LookupsAsync(Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount))));
        await using (var context = NewContext())
        {
            var capture = new PaymentChargeCapture(new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new Merchants()), new NoOtherMerchant(), new PaymentChargeStore(context), new PostgreSqlWebApplicationFactory.MutableTimeProvider(Observed));
            await capture.CaptureAsync(lookup, CancellationToken.None);
        }

        var contradicting = Assert.Single((await ProcessAsync(Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount + 7)), Observed.AddMinutes(1))).Entries);
        var matchingAgain = Assert.Single((await ProcessAsync(Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount)), Observed.AddMinutes(2))).Entries);

        Assert.Equal((PaymentChargeCaptureOutcome.ConflictMarked, PaymentChargeProcessingStatus.StoppedAtCapture), (contradicting.Capture, contradicting.Status));
        Assert.Equal((PaymentChargeProcessingStatus.StoppedAtTriage, true), (matchingAgain.Status, matchingAgain.Triage!.ConflictMarked));
        Assert.Null(matchingAgain.Settlement);
        Assert.Equal("Pending|-|-", await ChargeAsync("txn_1"));
        await AssertNothingBookedAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_wait_met_again_at_its_deadline_keeps_its_cause_and_the_first_observation_and_is_then_recorded_as_expired()
    {
        var attempt = await AttemptAsync();
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount, noPaidAt: true));

        var first = Assert.Single((await ProcessAsync(gateway, Observed)).Entries);
        var firstObserved = await FirstObservedAsync("txn_1");
        var beforeDeadline = Assert.Single((await ProcessAsync(gateway, Deadline.AddTicks(-10))).Entries);
        var at = Assert.Single((await ProcessAsync(gateway, Deadline)).Entries);

        Assert.Equal((PaymentChargeProcessingStatus.Settlement, PaymentChargeSettlementStatus.Waiting, PaymentWaitReason.GatewayTimeMissing, (DateTimeOffset?)Deadline), (first.Status, first.Settlement!.Status, first.Settlement.Wait, first.Settlement.WaitDeadlineUtc));
        Assert.Equal((PaymentChargeSettlementStatus.Waiting, (DateTimeOffset?)Deadline), (beforeDeadline.Settlement!.Status, beforeDeadline.Settlement.WaitDeadlineUtc)); // a replay never moves the deadline
        Assert.Equal((PaymentChargeProcessingStatus.Settlement, PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.WaitExpired), (at.Status, at.Settlement!.Status, at.Settlement.Review));
        Assert.Equal("UnderReview|WaitExpired|GatewayTimeMissing", await ChargeAsync("txn_1"));
        Assert.Equal(firstObserved, await FirstObservedAsync("txn_1"));
        Assert.Equal("NeedsReview", await AttemptStatusAsync(attempt.AttemptId));
        await AssertNothingBookedAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_review_decision_of_Tx_D_is_stored_through_the_processor_and_a_later_run_stops_at_Triage_with_it_untouched()
    {
        var attempt = await AttemptAsync();
        await ExecuteAsync(
            $"""
            INSERT INTO "DailyInventoryControls" ("Id", "PropertyId", "RoomTypeId", "StayDate", "SellableLimit", "IsStopSell", "CreatedAt", "UpdatedAt")
            VALUES ('{Guid.NewGuid()}', '{PropertyId}', '{DeluxeId}', '{CheckIn:yyyy-MM-dd}', NULL, true, '{Base:O}', '{Base:O}')
            """);
        await ReceiveAsync("evt_1", attempt.ProviderReference);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));

        var recorded = Assert.Single((await ProcessAsync(gateway, Observed)).Entries);
        var before = await RowsAsync();
        var later = Assert.Single((await ProcessAsync(gateway, Observed.AddMinutes(1))).Entries);

        Assert.Equal((PaymentChargeProcessingStatus.Settlement, PaymentChargeSettlementStatus.ReviewRecorded, PaymentSettlementReview.StopSell), (recorded.Status, recorded.Settlement!.Status, recorded.Settlement.Review));
        Assert.Equal("UnderReview|StopSell|-", await ChargeAsync("txn_1"));
        Assert.Equal((PaymentChargeProcessingStatus.StoppedAtTriage, PaymentChargeTriageStatus.AlreadyClassified, (PaymentReviewReason?)PaymentReviewReason.StopSell), (later.Status, later.Triage!.Status, later.Triage.Reason));
        Assert.Equal(before, await RowsAsync());
        await AssertNothingBookedAsync();
        await AssertQuietAsync();
    }
}
