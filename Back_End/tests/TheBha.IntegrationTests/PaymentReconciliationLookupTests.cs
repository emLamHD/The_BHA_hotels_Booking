using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation single lookup, on PostgreSQL: one candidate of the #229 reader is read again, the provider is asked once (a fake one) and the answer goes through the REAL verify, capture, triage and Tx D stores with no webhook and no
/// inbox row. A candidate that is stale or outside the window is dropped before the provider is asked; a lookup that starts inside the window and is answered at its end is classified late; a lookup that cannot say writes nothing; the same transaction through the
/// webhook path and through this one is one Charge and one posting, with its first observation untouched. Fake gateway, fake merchants, synthetic data: no provider, credential or network.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentReconciliationLookupTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory), IDisposable
{
    private const string Merchant = "merchant-synthetic";
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Window = TimeSpan.FromHours(168);
    private static readonly TimeSpan Microsecond = TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond / 1000);
    private static DateTimeOffset Base => FixedUtc;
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

    // ---------- fixtures ----------

    private static PaymentChargeProcessing Processor(TheBhaDbContext context, TimeProvider clock) =>
        new(
            new PaymentChargeCapture(new PaymentChargeVerifier(new PaymentAttemptSnapshotReader(context), new Merchants()), new NoOtherMerchant(), new PaymentChargeStore(context), clock),
            new PaymentChargeTriageStore(context, clock),
            new PaymentChargeSettlementStore(context, clock, new NewIds(), CancellationPilot.Default, new NoHint()));

    /// <summary>A seeded database and one attempt in <paramref name="status"/>: Expired the way the one real path makes it (a late session answer at the expiry), Cancelled and Failed written by the fixture (Tx C2 is not under test).</summary>
    private async Task<PaymentAttemptView> AttemptInAsync(string status)
    {
        await SeedAsync();
        // A night 12 days out (the seed prices 14): the stay still qualifies when the window ends, 7 days after the expiry.
        var attempt = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 12), NewKey(), NewToken())).Attempt);
        if (status == "Expired")
        {
            Factory.Clock.UtcNow = attempt.ExpiresAtUtc;
            await using var context = NewContext();
            Assert.Equal(PaymentAttemptStatus.Expired, (await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(attempt.AttemptId, "fsess_1", null, CancellationToken.None)).Attempt!.Status);
        }
        else
        {
            await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{status}', "Version" = "Version" + 1, "UpdatedAtUtc" = '{Sql(Base.AddSeconds(30))}' WHERE "Id" = '{attempt.AttemptId}' """);
        }

        return attempt;
    }

    private static string Sql(DateTimeOffset at) => at.ToString("O");

    private static GatewayCharge Tx(string id, long amount, GatewayChargeState state = GatewayChargeState.Paid) => new(id, state, amount, "VND", Merchant, Paid);

    private FakeReferenceLookupGateway Gateway(string reference, params GatewayCharge[] charges) =>
        new(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus> { [reference] = new(reference, charges, null) });

    private async Task<PaymentReconciliationCandidate> CandidateAsync(PaymentAttemptView attempt)
    {
        await using var context = NewContext();
        return Assert.IsType<PaymentReconciliationCandidate>(await new PaymentReconciliationCandidateReader(context).FindAsync(attempt.AttemptId, CancellationToken.None));
    }

    private async Task<PaymentReconciliationLookupResult> ReconcileAsync(
        PaymentReconciliationCandidate candidate, DateTimeOffset at, IEnumerable<IPaymentGateway> gateways, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        Factory.Clock.UtcNow = at;
        await using var context = NewContext();
        return await new PaymentReconciliationLookup(new PaymentReconciliationCandidateReader(context), gateways, Processor(context, Factory.Clock), Factory.Clock, timeout).ReconcileAsync(candidate, cancellationToken);
    }

    private Task<string> ChargeAsync(string txn) =>
        ScalarAsync<string>($"""SELECT "Disposition" || '|' || coalesce("ReviewReason", '-') || '|' || coalesce("WaitReason", '-') AS "Value" FROM "PaymentTransactions" WHERE "ProviderTransactionId" = '{txn}' """);

    private Task<string> AttemptStatusAsync(Guid attemptId) => ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attemptId}' """);

    private Task<string> FirstObservedAsync(string txn) =>
        ScalarAsync<string>($"""SELECT to_char("FirstObservedAtUtc" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') AS "Value" FROM "PaymentChargeEvidence" WHERE "ProviderTransactionId" = '{txn}' """);

    private static string Instant(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff");

    /// <summary>The xmin and a hash of every row of every table the money path or an attempt could touch (the inbox too when asked).</summary>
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

    // ---------- A1: dropped before the provider is asked ----------

    [Theory]
    [InlineData("missing")]
    [InlineData("provider")]
    [InlineData("reference")]
    [InlineData("status")]
    [InlineData("before")]
    [InlineData("end")]
    public async Task A_candidate_that_is_stale_or_outside_the_window_when_it_is_read_again_is_dropped_before_the_provider_is_asked(string kind)
    {
        var attempt = await AttemptInAsync("Expired");
        var candidate = await CandidateAsync(attempt);
        var expiry = candidate.ExpiresAtUtc;
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var at = expiry.AddHours(1);
        switch (kind)
        {
            case "missing": candidate = candidate with { AttemptId = Guid.NewGuid() }; break;
            case "provider": candidate = candidate with { Provider = "another-provider" }; break;
            case "reference": candidate = candidate with { ProviderReference = attempt.ProviderReference + "x" }; break;
            case "status": await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = 'NeedsReview', "Version" = "Version" + 1 WHERE "Id" = '{attempt.AttemptId}' """); break;
            case "before": at = expiry - Microsecond; break; // read in a page, but the clock now is a microsecond before the expiry
            default: at = expiry + Window; break; // exactly the end of the window: out
        }

        var before = await SnapshotAsync();
        var result = await ReconcileAsync(candidate, at, [gateway]);

        Assert.Equal(
            kind switch
            {
                "missing" => PaymentReconciliationLookupOutcome.AttemptMissing,
                "provider" or "reference" => PaymentReconciliationLookupOutcome.IdentityChanged,
                "status" => PaymentReconciliationLookupOutcome.StatusNotCandidate,
                "before" => PaymentReconciliationLookupOutcome.NotYetExpired,
                _ => PaymentReconciliationLookupOutcome.WindowEnded
            },
            result.Outcome);
        Assert.Null(result.Processing);
        Assert.Empty(gateway.Calls);
        Assert.True(before == await SnapshotAsync()); // the read again wrote nothing
        await AssertQuietAsync();
    }

    [Fact]
    public async Task One_microsecond_before_the_end_of_the_window_the_provider_is_still_asked()
    {
        var attempt = await AttemptInAsync("Expired");
        var candidate = await CandidateAsync(attempt);
        var gateway = Gateway(attempt.ProviderReference);

        var result = await ReconcileAsync(candidate, candidate.ExpiresAtUtc + Window - Microsecond, [gateway]);

        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, result.Outcome);
        Assert.Equal([attempt.ProviderReference], gateway.Calls);
    }

    // ---------- A2: no webhook, no inbox, one lookup, one booking ----------

    [Fact]
    public async Task An_Expired_candidate_with_no_webhook_is_asked_once_by_its_stored_reference_and_the_paid_charge_becomes_one_booking_with_the_inbox_still_empty()
    {
        var attempt = await AttemptInAsync("Expired");
        var candidate = await CandidateAsync(attempt);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        Assert.Equal(0, await CountAsync("PaymentProviderEvents"));
        var at = candidate.ExpiresAtUtc.AddHours(1);

        var result = await ReconcileAsync(candidate, at, [gateway]);

        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, result.Outcome);
        Assert.Equal([attempt.ProviderReference], gateway.Calls); // exactly one lookup, by the reference read from the attempt
        Assert.All(gateway.Probes, seen => Assert.Equal((0L, 0L), seen)); // no advisory lock and no open transaction while the provider was asked
        var entry = Assert.Single(result.Processing!.Entries);
        Assert.Equal(PaymentChargeProcessingStatus.Settlement, entry.Status);
        Assert.Equal(("Applied|-|-", "Confirmed", 1), (await ChargeAsync("txn_1"), await AttemptStatusAsync(attempt.AttemptId), await CountAsync("PaymentTransactions")));
        await AssertOneBookingAsync();
        Assert.Equal(Instant(at), await FirstObservedAsync("txn_1")); // the moment the answer was taken
        Assert.Equal(0, await CountAsync("PaymentProviderEvents")); // no row was made for it
        await AssertQuietAsync();
    }

    // ---------- A3: late by the time the answer is taken ----------

    [Theory]
    [InlineData("Expired", false, "Applied|-|-", "Confirmed")]
    [InlineData("Expired", true, "UnderReview|OutsideWindow|-", "Expired")]
    [InlineData("Cancelled", false, "UnderReview|AttemptTerminal|-", "Cancelled")]
    [InlineData("Cancelled", true, "UnderReview|AttemptTerminal|-", "Cancelled")]
    [InlineData("Failed", false, "UnderReview|AttemptTerminal|-", "Failed")]
    [InlineData("Failed", true, "UnderReview|AttemptTerminal|-", "Failed")]
    public async Task A_lookup_that_starts_inside_the_window_and_is_answered_at_its_end_is_classified_late_and_one_answered_inside_is_not(string status, bool answeredAtTheEnd, string charge, string attemptAfter)
    {
        var attempt = await AttemptInAsync(status);
        var candidate = await CandidateAsync(attempt);
        var end = candidate.ExpiresAtUtc + Window;
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var observed = answeredAtTheEnd ? end : end - Microsecond;
        gateway.BeforeAnswer = (_, _) =>
        {
            Factory.Clock.UtcNow = observed; // the answer is taken when the clock reads this
            return Task.CompletedTask;
        };

        var result = await ReconcileAsync(candidate, end - Microsecond, [gateway]); // started one microsecond inside the window

        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, result.Outcome);
        Assert.Single(gateway.Calls);
        Assert.Equal((charge, attemptAfter), (await ChargeAsync("txn_1"), await AttemptStatusAsync(attempt.AttemptId)));
        Assert.Equal(Instant(observed), await FirstObservedAsync("txn_1")); // never pulled back to the page's or the lookup's start
        if (charge.StartsWith("Applied", StringComparison.Ordinal))
        {
            await AssertOneBookingAsync();
        }
        else
        {
            await AssertNothingBookedAsync(); // no reservation, no folio Payment
        }

        await AssertQuietAsync();
    }

    // ---------- A4: a lookup that cannot say writes nothing ----------

    [Theory]
    [InlineData("none")]
    [InlineData("other-provider")]
    [InlineData("two")]
    public async Task No_single_gateway_for_the_provider_means_no_call_and_no_write(string kind)
    {
        var attempt = await AttemptInAsync("Expired");
        var candidate = await CandidateAsync(attempt);
        var first = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var second = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        IPaymentGateway[] gateways = kind switch
        {
            "none" => [],
            "other-provider" => [new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus>()) { Provider = "someone-else" }],
            _ => [first, second]
        };
        var before = await SnapshotAsync();

        var result = await ReconcileAsync(candidate, candidate.ExpiresAtUtc.AddHours(1), gateways);

        Assert.Equal(PaymentReconciliationLookupOutcome.NoGateway, result.Outcome);
        Assert.Empty(first.Calls);
        Assert.Empty(second.Calls);
        Assert.True(before == await SnapshotAsync());
    }

    [Theory]
    [InlineData("unavailable", PaymentReconciliationLookupOutcome.Unavailable)]
    [InlineData("timeout-exception", PaymentReconciliationLookupOutcome.Unavailable)]
    [InlineData("failure", PaymentReconciliationLookupOutcome.Failed)]
    public async Task A_provider_that_is_unavailable_or_fails_is_asked_once_and_nothing_is_written_nor_turned_into_money(string kind, PaymentReconciliationLookupOutcome expected)
    {
        var attempt = await AttemptInAsync("Expired");
        var candidate = await CandidateAsync(attempt);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        gateway.BeforeAnswer = (_, _) => throw (kind switch
        {
            "unavailable" => new PaymentGatewayUnavailableException(),
            "timeout-exception" => (Exception)new TimeoutException("synthetic"),
            _ => new InvalidOperationException("synthetic")
        });
        var before = await SnapshotAsync();

        var result = await ReconcileAsync(candidate, candidate.ExpiresAtUtc.AddHours(1), [gateway]);

        Assert.Equal(expected, result.Outcome);
        Assert.Single(gateway.Calls);
        Assert.True(before == await SnapshotAsync());
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_lookup_that_runs_past_its_own_limit_is_unavailable_with_nothing_written()
    {
        var attempt = await AttemptInAsync("Expired");
        var candidate = await CandidateAsync(attempt);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var seenCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.BeforeAnswer = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token); // only the limit can end this
            }
            finally
            {
                seenCancelled.TrySetResult();
            }
        };
        var before = await SnapshotAsync();

        var result = await ReconcileAsync(candidate, candidate.ExpiresAtUtc.AddHours(1), [gateway], TimeSpan.FromMilliseconds(100)).WaitAsync(FailSafe);

        Assert.Equal(PaymentReconciliationLookupOutcome.Unavailable, result.Outcome);
        await seenCancelled.Task.WaitAsync(FailSafe);
        Assert.Single(gateway.Calls);
        Assert.True(before == await SnapshotAsync());
        await AssertQuietAsync();
    }

    [Fact]
    public async Task The_callers_cancellation_while_the_provider_is_being_asked_is_raised_and_nothing_is_written()
    {
        var attempt = await AttemptInAsync("Expired");
        var candidate = await CandidateAsync(attempt);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.BeforeAnswer = async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        using var caller = new CancellationTokenSource();
        var before = await SnapshotAsync();

        var running = ReconcileAsync(candidate, candidate.ExpiresAtUtc.AddHours(1), [gateway], TimeSpan.FromMinutes(5), caller.Token);
        await started.Task.WaitAsync(FailSafe); // the provider is being asked
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(FailSafe));
        Assert.Single(gateway.Calls);
        Assert.True(before == await SnapshotAsync());
        await AssertQuietAsync();
    }

    [Theory]
    [InlineData("other-reference")]
    [InlineData("pending")]
    [InlineData("empty")]
    public async Task An_answer_about_another_reference_or_with_no_Paid_charge_is_processed_to_nothing(string kind)
    {
        var attempt = await AttemptInAsync("Expired");
        var candidate = await CandidateAsync(attempt);
        var answer = kind switch
        {
            "other-reference" => new GatewayReferenceStatus("not-the-stored-reference", [Tx("txn_1", attempt.PayableAmount)], null),
            "pending" => new GatewayReferenceStatus(attempt.ProviderReference, [Tx("txn_1", attempt.PayableAmount, GatewayChargeState.Pending)], null),
            _ => new GatewayReferenceStatus(attempt.ProviderReference, [], null)
        };
        var gateway = new FakeReferenceLookupGateway(Factory.ConnectionString, new Dictionary<string, GatewayReferenceStatus> { [attempt.ProviderReference] = answer });
        var before = await SnapshotAsync();

        var result = await ReconcileAsync(candidate, candidate.ExpiresAtUtc.AddHours(1), [gateway]);

        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, result.Outcome);
        Assert.Equal(kind == "other-reference" ? PaymentChargeVerificationOutcome.ReferenceMismatch : PaymentChargeVerificationOutcome.Compared, result.Processing!.Verification);
        Assert.Empty(result.Processing.Entries);
        Assert.Single(gateway.Calls);
        Assert.True(before == await SnapshotAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_limit_that_is_not_positive_is_refused_at_construction(int milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentReconciliationLookup(null!, [], null!, TimeProvider.System, TimeSpan.FromMilliseconds(milliseconds)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentReconciliationLookup(null!, [], null!, TimeProvider.System, PaymentInboxRecovery.MaxLookupTimeout + TimeSpan.FromTicks(1)));
    }

    // ---------- A5: the same transaction on both paths ----------

    [Theory]
    [InlineData("Cancelled", true)]
    [InlineData("Cancelled", false)]
    [InlineData("Expired", true)] // Expired and answered at the end of the window: it stays Expired, so the webhook path can meet the same transaction after it
    public async Task The_same_transaction_through_the_webhook_path_and_the_active_lookup_is_one_charge_one_first_observation_and_never_a_booking(string status, bool activeFirst)
    {
        var attempt = await AttemptInAsync(status);
        var candidate = await CandidateAsync(attempt);
        var end = candidate.ExpiresAtUtc + Window;
        var first = status == "Expired" ? end : candidate.ExpiresAtUtc.AddHours(1); // the moment the money is first observed
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));

        async Task ActiveAsync(DateTimeOffset observed)
        {
            // An Expired attempt is only a candidate until the end of the window: it starts a microsecond inside it and is answered at the end.
            var start = status == "Expired" ? end - Microsecond : observed;
            gateway.BeforeAnswer = (_, _) =>
            {
                Factory.Clock.UtcNow = observed;
                return Task.CompletedTask;
            };
            Assert.Equal(PaymentReconciliationLookupOutcome.Processed, (await ReconcileAsync(candidate, start, [gateway])).Outcome);
        }

        async Task WebhookAsync(DateTimeOffset at)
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

        if (activeFirst)
        {
            await ActiveAsync(first);
        }
        else
        {
            await WebhookAsync(first);
        }

        var charge = await ChargeAsync("txn_1");
        var settled = await SnapshotAsync(withInbox: false);

        if (activeFirst)
        {
            await WebhookAsync(first.AddMinutes(10));
        }
        else
        {
            await ActiveAsync(first.AddMinutes(10));
        }

        if (status != "Expired")
        {
            await ActiveAsync(first.AddMinutes(20)); // an Expired attempt is past its window by now and is no longer asked about
        }

        Assert.Equal(charge, await ChargeAsync("txn_1"));
        Assert.Equal(status == "Expired" ? "UnderReview|OutsideWindow|-" : "UnderReview|AttemptTerminal|-", charge);
        Assert.Equal(1, await CountAsync("PaymentTransactions"));
        Assert.Equal(1, await CountAsync("PaymentChargeEvidence"));
        Assert.Equal(Instant(first), await FirstObservedAsync("txn_1")); // the first observation never moved
        Assert.Equal(settled, await SnapshotAsync(withInbox: false)); // not one row, version or stamp of money or booking changed again
        Assert.Equal(status, await AttemptStatusAsync(attempt.AttemptId));
        await AssertNothingBookedAsync();
        await AssertQuietAsync();
    }

    [Fact]
    public async Task A_settled_attempt_is_not_asked_again_by_the_active_lookup_and_the_webhook_replay_changes_nothing()
    {
        var attempt = await AttemptInAsync("Expired");
        var candidate = await CandidateAsync(attempt);
        var gateway = Gateway(attempt.ProviderReference, Tx("txn_1", attempt.PayableAmount));
        Assert.Equal(PaymentReconciliationLookupOutcome.Processed, (await ReconcileAsync(candidate, candidate.ExpiresAtUtc.AddHours(1), [gateway])).Outcome);
        var settled = await SnapshotAsync();
        var asked = gateway.Calls.Length;

        var again = await ReconcileAsync(candidate, candidate.ExpiresAtUtc.AddHours(2), [gateway]); // the attempt is Confirmed now

        Assert.Equal(PaymentReconciliationLookupOutcome.StatusNotCandidate, again.Outcome);
        Assert.Equal(asked, gateway.Calls.Length);
        Assert.True(settled == await SnapshotAsync());
        await AssertOneBookingAsync();
    }
}
