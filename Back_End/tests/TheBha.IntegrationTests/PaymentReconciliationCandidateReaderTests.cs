using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation candidate reader, on PostgreSQL: the attempts whose stored status is Expired, Cancelled or Failed and whose stored expiry is inside <c>ExpiresAtUtc &lt;= asOf &lt; ExpiresAtUtc + 168 h</c>, a page at a time, with no webhook or inbox
/// row needed. The boundaries to the microsecond, the statuses left out (Confirmed and NeedsReview among them), keyset paging over rows that share one expiry, and a read that writes nothing and is reachable from no host.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentReconciliationCandidateReaderTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(168);
    private static readonly TimeSpan Microsecond = TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond / 1000);
    private static readonly DateTimeOffset AsOf = DateTimeOffset.Parse("2026-08-30T10:00:00Z");

    // ---------- fixtures ----------

    /// <summary>A seeded database and <paramref name="count"/> (at most 20) Initiated attempts, each for its own room type, night and e-mail (the stock and the quota are per night and per e-mail).</summary>
    private async Task<List<PaymentAttemptView>> AttemptsAsync(int count)
    {
        await SeedAsync();
        var attempts = new List<PaymentAttemptView>();
        for (var i = 0; i < count; i++)
        {
            // The seed prices 14 days from today: two room types and ten nights hold twenty attempts.
            attempts.Add(Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 3 + i / 2, roomType: i % 2 == 0 ? DeluxeId : FamilyId, email: $"recon{i}@example.com"), NewKey(), NewToken())).Attempt));
        }

        return attempts;
    }

    /// <summary>Puts the attempt in <paramref name="status"/> with the expiry the table's own rule asks for (created 15 minutes before it). The fixture writes the states no code path writes yet.</summary>
    private Task PlaceAsync(Guid attemptId, string status, DateTimeOffset expires) =>
        ExecuteAsync(
            $"""
             UPDATE "PaymentAttempts" SET "Status" = '{status}', "ProviderSessionRef" = {(status == "AwaitingPayment" ? "'fsess_1'" : "\"ProviderSessionRef\"")},
               "CreatedAtUtc" = '{Sql(expires.AddMinutes(-15))}', "ExpiresAtUtc" = '{Sql(expires)}', "UpdatedAtUtc" = '{Sql(expires.AddMinutes(-15))}', "Version" = "Version" + 1 WHERE "Id" = '{attemptId}'
             """);

    private static string Sql(DateTimeOffset at) => at.ToString("O");

    private async Task<IReadOnlyList<PaymentReconciliationCandidate>> ReadAsync(DateTimeOffset asOf, PaymentReconciliationCandidateKey? after = null, int limit = IPaymentReconciliationCandidateReader.MaxPageSize)
    {
        await using var context = NewContext();
        return await new PaymentReconciliationCandidateReader(context).ReadAsync(asOf, after, limit, CancellationToken.None);
    }

    /// <summary>All the pages of one pass with one asOf.</summary>
    private async Task<List<IReadOnlyList<PaymentReconciliationCandidate>>> PassAsync(DateTimeOffset asOf, int limit)
    {
        var pages = new List<IReadOnlyList<PaymentReconciliationCandidate>>();
        PaymentReconciliationCandidateKey? after = null;
        while (true)
        {
            var page = await ReadAsync(asOf, after, limit);
            pages.Add(page);
            if (page.Count < limit)
            {
                return pages;
            }

            after = page[^1].Key;
        }
    }

    private static HashSet<Guid> Ids(IEnumerable<PaymentReconciliationCandidate> candidates) => candidates.Select(candidate => candidate.AttemptId).ToHashSet();

    private async Task<Guid> ReservationAsync()
    {
        using var direct = Host();
        using var client = direct.CreateClient();
        var booked = await PostAsync(client, "confirmed-fixture", Body(startOffset: 12), NewToken());
        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);
        return (await JsonAsync(booked)).GetProperty("reservationId").GetGuid();
    }

    private async Task ReceiveAsync(string eventId, string reference)
    {
        var intake = new FakeNotificationGateway();
        var (body, headers) = intake.Signed(eventId, reference);
        await using var context = NewContext();
        Assert.Equal(PaymentNotificationIntakeStatus.Accepted, await new PaymentNotificationIntake(intake, new PaymentProviderEventStore(context), Factory.Clock).ReceiveAsync(body, headers, CancellationToken.None));
    }

    /// <summary>The xmin and a hash of every row of every table a reader could touch.</summary>
    private async Task<string> SnapshotAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[]
                 {
                     "PaymentAttempts", "PaymentTransactions", "PaymentChargeEvidence", "PaymentProviderEvents", "InventoryHolds", "Reservations", "ReservationUnits", "FolioEntries", "EmailOutboxEvents", "AdminActivities"
                 })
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

    // ---------- A1: which attempts ----------

    [Fact]
    public async Task Only_the_stored_statuses_Initiated_AwaitingPayment_Expired_Cancelled_and_Failed_are_candidates_and_Confirmed_and_NeedsReview_are_not()
    {
        var statuses = new[] { "Initiated", "AwaitingPayment", "Confirmed", "Expired", "Cancelled", "Failed", "NeedsReview" };
        var attempts = await AttemptsAsync(statuses.Length);
        var expires = AsOf.AddHours(-1); // every one of them is past its expiry and inside the window
        var byStatus = new Dictionary<string, PaymentAttemptView>();
        for (var i = 0; i < statuses.Length; i++)
        {
            byStatus[statuses[i]] = attempts[i];
            await PlaceAsync(attempts[i].AttemptId, statuses[i] == "Confirmed" ? "Initiated" : statuses[i], expires.AddMinutes(i));
        }

        var reservationId = await ReservationAsync();
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = 'Confirmed', "ReservationId" = '{reservationId}' WHERE "Id" = '{byStatus["Confirmed"].AttemptId}' """);

        var candidates = await ReadAsync(AsOf);

        Assert.Equal(new[] { "Initiated", "AwaitingPayment", "Expired", "Cancelled", "Failed" }, candidates.Select(candidate => candidate.Status.ToString()).ToArray()); // oldest expiry first; an Initiated or AwaitingPayment attempt past its expiry is stored as it is, not yet Expired
        foreach (var candidate in candidates)
        {
            var attempt = byStatus[candidate.Status.ToString()];
            Assert.Equal(new PaymentReconciliationCandidate(attempt.AttemptId, "fake-test", attempt.ProviderReference, candidate.Status, candidate.ExpiresAtUtc), candidate); // the stored provider and reference, and nothing else
            Assert.Equal(expires.AddMinutes(Array.IndexOf(statuses, candidate.Status.ToString())), candidate.ExpiresAtUtc);
        }
    }

    [Theory]
    [InlineData("Initiated")]
    [InlineData("AwaitingPayment")]
    [InlineData("Expired")]
    [InlineData("Cancelled")]
    [InlineData("Failed")]
    public async Task An_attempt_before_its_expiry_is_not_a_candidate_until_the_expiry_itself_and_the_status_is_never_recomputed(string status)
    {
        var attempt = Assert.Single(await AttemptsAsync(1));
        await PlaceAsync(attempt.AttemptId, status, AsOf.AddTicks(Microsecond.Ticks)); // expires one microsecond after asOf: not yet

        Assert.Empty(await ReadAsync(AsOf));

        Assert.Equal(attempt.AttemptId, Assert.Single(await ReadAsync(AsOf.AddTicks(Microsecond.Ticks))).AttemptId); // asOf = the expiry itself: in
        Assert.Equal(status, await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.AttemptId}' """));
    }

    [Fact]
    public async Task A_Cancelled_attempt_is_a_candidate_from_its_stored_expiry_on_until_168_hours_after_it_and_not_before_or_after()
    {
        var attempt = Assert.Single(await AttemptsAsync(1));
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = 'Cancelled', "Version" = "Version" + 1 WHERE "Id" = '{attempt.AttemptId}' """); // Tx C2 is not under test: the fixture ends the attempt

        Assert.Empty(await ReadAsync(attempt.ExpiresAtUtc.AddTicks(-Microsecond.Ticks)));
        Assert.Equal(attempt.AttemptId, Assert.Single(await ReadAsync(attempt.ExpiresAtUtc)).AttemptId);
        Assert.Equal(attempt.AttemptId, Assert.Single(await ReadAsync(attempt.ExpiresAtUtc + Window - Microsecond)).AttemptId);
        Assert.Empty(await ReadAsync(attempt.ExpiresAtUtc + Window));
    }

    // ---------- A2: the edges, to the microsecond ----------

    [Theory]
    [InlineData("Initiated")]
    [InlineData("AwaitingPayment")]
    [InlineData("Expired")]
    [InlineData("Cancelled")]
    [InlineData("Failed")]
    public async Task The_window_includes_the_expiry_itself_and_one_microsecond_before_its_end_and_excludes_one_microsecond_before_the_expiry_the_end_and_after(string status)
    {
        var attempts = await AttemptsAsync(5);
        var expiries = new[]
        {
            AsOf + Microsecond, // not yet expired: out
            AsOf, // exactly expired: in
            AsOf - Window + Microsecond, // one microsecond before the end of the window: in
            AsOf - Window, // exactly the end: out
            AsOf - Window - Microsecond // after the end: out
        };
        for (var i = 0; i < attempts.Count; i++)
        {
            await PlaceAsync(attempts[i].AttemptId, status, expiries[i]);
        }

        var candidates = await ReadAsync(AsOf);

        Assert.Equal(
            new[] { attempts[2].AttemptId, attempts[1].AttemptId },
            candidates.Select(candidate => candidate.AttemptId).ToArray()); // oldest expiry first
    }

    [Fact]
    public async Task An_asOf_with_a_part_of_a_microsecond_is_cut_down_never_rounded_up_and_another_offset_is_the_same_instant()
    {
        var attempts = await AttemptsAsync(4);
        var asOf = AsOf.AddTicks(9); // 0.9 µs past a whole microsecond: rounding to the nearest would reach the next one
        await PlaceAsync(attempts[0].AttemptId, "Expired", AsOf + Microsecond); // not expired at asOf: out (in if asOf were rounded up)
        await PlaceAsync(attempts[1].AttemptId, "Expired", AsOf); // in
        await PlaceAsync(attempts[2].AttemptId, "Expired", AsOf - Window + Microsecond); // ends one microsecond after the cut asOf: in
        await PlaceAsync(attempts[3].AttemptId, "Expired", AsOf - Window); // ends exactly at the cut asOf: out

        var expected = new[] { attempts[2].AttemptId, attempts[1].AttemptId };

        Assert.Equal(expected, (await ReadAsync(asOf)).Select(candidate => candidate.AttemptId).ToArray());
        Assert.Equal(expected, (await ReadAsync(asOf.ToOffset(TimeSpan.FromHours(7)))).Select(candidate => candidate.AttemptId).ToArray());
    }

    // ---------- A3: no webhook, no inbox ----------

    [Fact]
    public async Task An_attempt_with_no_webhook_is_a_candidate_and_inbox_rows_for_it_add_no_second_one_nor_do_rows_of_other_attempts_or_references()
    {
        var attempts = await AttemptsAsync(3);
        await PlaceAsync(attempts[0].AttemptId, "Expired", AsOf.AddHours(-3)); // no webhook at all
        await PlaceAsync(attempts[1].AttemptId, "Failed", AsOf.AddHours(-2)); // two events for it
        await PlaceAsync(attempts[2].AttemptId, "Cancelled", AsOf - Window - Microsecond); // out of the window, with an event
        Assert.Equal(0, await CountAsync("PaymentProviderEvents"));
        Assert.Equal(new[] { attempts[0].AttemptId, attempts[1].AttemptId }, (await ReadAsync(AsOf)).Select(candidate => candidate.AttemptId).ToArray());

        await ReceiveAsync("evt_1", attempts[1].ProviderReference);
        await ReceiveAsync("evt_2", attempts[1].ProviderReference);
        await ReceiveAsync("evt_3", attempts[2].ProviderReference);
        await ReceiveAsync("evt_4", "reference-nobody-has");

        var candidates = await ReadAsync(AsOf);

        Assert.Equal(4, await CountAsync("PaymentProviderEvents"));
        Assert.Equal(new[] { attempts[0].AttemptId, attempts[1].AttemptId }, candidates.Select(candidate => candidate.AttemptId).ToArray());
        Assert.Equal(new[] { attempts[0].ProviderReference, attempts[1].ProviderReference }, candidates.Select(candidate => candidate.ProviderReference).ToArray());
        Assert.All(candidates, candidate => Assert.Equal("fake-test", candidate.Provider));
    }

    // ---------- A4: pages ----------

    [Theory]
    [InlineData(4)]
    [InlineData(17)]
    [InlineData(1)]
    [InlineData(100)]
    public async Task A_pass_over_rows_that_share_expiries_reaches_every_candidate_once_in_order_and_ends_on_a_short_or_empty_page(int limit)
    {
        var attempts = await AttemptsAsync(20);
        // 17 candidates in four groups of equal expiry (5, 6, 1, 5), three that are not (a status out, before the expiry, past the window).
        var groups = new[] { AsOf.AddHours(-100), AsOf.AddHours(-50), AsOf.AddHours(-2), AsOf };
        var sizes = new[] { 5, 6, 1, 5 };
        var inWindow = new List<Guid>();
        var at = 0;
        for (var group = 0; group < groups.Length; group++)
        {
            for (var n = 0; n < sizes[group]; n++)
            {
                await PlaceAsync(attempts[at].AttemptId, new[] { "Expired", "Cancelled", "Failed" }[at % 3], groups[group]);
                inWindow.Add(attempts[at++].AttemptId);
            }
        }

        await PlaceAsync(attempts[at++].AttemptId, "NeedsReview", groups[0]);
        await PlaceAsync(attempts[at++].AttemptId, "Failed", AsOf + Microsecond);
        await PlaceAsync(attempts[at].AttemptId, "Expired", AsOf - Window);
        var expectedOrder = (await ScalarAsync<string>(
            $"""SELECT string_agg("Id"::text, ',' ORDER BY "ExpiresAtUtc", "Id") AS "Value" FROM "PaymentAttempts" WHERE "Id" = ANY(ARRAY[{string.Join(",", inWindow.Select(id => $"'{id}'::uuid"))}])""")).Split(',').Select(Guid.Parse).ToArray();

        var pages = await PassAsync(AsOf, limit);

        var all = pages.SelectMany(page => page).ToList();
        Assert.Equal(17, all.Count);
        Assert.Equal(expectedOrder, all.Select(candidate => candidate.AttemptId).ToArray()); // no row twice, none missing, the database's order
        Assert.All(pages, page => Assert.InRange(page.Count, 0, limit));
        Assert.All(pages.SkipLast(1), page => Assert.Equal(limit, page.Count)); // only the last page is short or empty
        Assert.Equal(17 % limit, pages[^1].Count);
        Assert.Equal(all.OrderBy(candidate => candidate.ExpiresAtUtc).Select(candidate => candidate.ExpiresAtUtc), all.Select(candidate => candidate.ExpiresAtUtc));
        Assert.Empty(await ReadAsync(AsOf, all[^1].Key, limit)); // after the last one there is nothing
    }

    [Fact]
    public async Task An_empty_set_is_an_empty_first_page_and_a_cursor_past_every_candidate_is_an_empty_page()
    {
        await SeedAsync();

        Assert.Empty(await ReadAsync(AsOf));
        Assert.Empty(await ReadAsync(AsOf, new PaymentReconciliationCandidateKey(AsOf, Guid.Empty), 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task A_page_size_outside_1_to_100_is_refused_before_any_read(int limit)
    {
        await SeedAsync();
        await using var context = NewContext();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new PaymentReconciliationCandidateReader(context).ReadAsync(AsOf, null, limit, CancellationToken.None));
    }

    [Fact]
    public async Task A_page_of_one_and_a_page_of_one_hundred_are_both_allowed()
    {
        var attempts = await AttemptsAsync(1);
        await PlaceAsync(attempts[0].AttemptId, "Expired", AsOf.AddHours(-1));
        Assert.Single(await ReadAsync(AsOf, null, 1));
        Assert.Single(await ReadAsync(AsOf, null, IPaymentReconciliationCandidateReader.MaxPageSize));
    }

    // ---------- A5: read only, and reachable from nowhere ----------

    [Fact]
    public async Task Reading_pages_changes_no_row_version_or_stamp_leaves_no_lock_and_records_no_first_observation()
    {
        var attempts = await AttemptsAsync(4);
        await PlaceAsync(attempts[0].AttemptId, "Expired", AsOf.AddHours(-3));
        await PlaceAsync(attempts[1].AttemptId, "Cancelled", AsOf.AddHours(-3));
        await PlaceAsync(attempts[2].AttemptId, "Failed", AsOf.AddHours(-2));
        await ReceiveAsync("evt_1", attempts[2].ProviderReference);
        var before = await SnapshotAsync();
        var written = await WrittenAsync();

        var pages = await PassAsync(AsOf, 2);

        Assert.Equal(3, pages.Sum(page => page.Count));
        Assert.Equal(before, await SnapshotAsync()); // not one attempt, hold, inbox row, charge, booking, folio, outbox or Calendar row moved
        Assert.Equal(written, await WrittenAsync());
        Assert.Equal(0, await CountAsync("PaymentChargeEvidence")); // no FirstObservedAtUtc, no Charge
        Assert.Equal(0, await CountAsync("PaymentTransactions"));
        await AssertQuietAsync();
    }

    [Fact]
    public async Task No_host_registers_the_reader_a_gateway_or_a_worker_for_it()
    {
        await SeedAsync();
        using var host = Host(enableDirect: false);

        Assert.Null(host.Services.GetService<IPaymentReconciliationCandidateReader>());
        Assert.Null(host.Services.GetService<PaymentReconciliationCandidateReader>());
        Assert.Empty(host.Services.GetServices<IPaymentGateway>());
        Assert.Empty(host.Services.GetServices<IHostedService>().Where(service => service is PaymentInboxRecoveryWorker || service.GetType().Name.Contains("Reconcil", StringComparison.OrdinalIgnoreCase)));
    }
}
