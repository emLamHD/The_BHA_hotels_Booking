using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TheBha.Application.Bookings;
using TheBha.Application.Customers;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>Shared setup of the payment-attempt core tests (BHA-CHECKOUT-001-PR15B2): the core is driven directly (no HTTP), one DbContext per call like one request, on the same clock the HTTP rivals use.</summary>
public abstract class PaymentAttemptCoreSupport(PostgreSqlWebApplicationFactory factory) : DirectReservationTestSupport(factory)
{
    protected const string FakeProvider = "fake-test";
    protected const string ContactEmail = "attempt@example.com";

    protected sealed record Customer(Guid? CustomerAccountId, bool IsAuthenticated) : ICurrentCustomer
    {
        public string? Email => null;
    }

    protected static readonly Customer Guest = new(null, false);

    protected static Customer Account(Guid id) => new(id, true);

    protected static OnlinePaymentPolicy Open(bool accepting = true, bool allowed = true, string? provider = FakeProvider) =>
        new(accepting, allowed ? new HashSet<Guid> { PropertyId } : new HashSet<Guid>(), provider);

    protected static string NewKey() => Guid.NewGuid().ToString("D");

    protected static PaymentAttemptRequest Req(
        int offset = 3, PaymentOption option = PaymentOption.Full, Guid? roomType = null, string email = ContactEmail, int nights = 1, long? total = null, long? payable = null)
    {
        var expectedTotal = total ?? (roomType == FamilyId ? 2_200_000L : 1_500_000L) * nights;
        return new PaymentAttemptRequest(
            PropertyId, roomType ?? DeluxeId, RatePlanId, LocalToday.AddDays(offset), LocalToday.AddDays(offset + nights), 1, 0, 1, "Guest Name", email, "+84 123 4567",
            option, expectedTotal, payable ?? PaymentAmountRules.Quote(option, expectedTotal).PayableAmount);
    }

    protected TheBhaDbContext NewContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(interceptors).Options);

    protected async Task<PaymentAttemptCreationResult> CreateAsync(
        PaymentAttemptRequest request, string? key, string? token, Customer? customer = null, OnlinePaymentPolicy? policy = null, params IInterceptor[] interceptors)
    {
        await using var context = NewContext(interceptors);
        var store = new PaymentAttemptStore(context, Factory.Clock, policy ?? Open());
        return await new PaymentAttemptCreation(customer ?? Guest, store).CreateAsync(key, token, request, CancellationToken.None);
    }

    protected async Task<PaymentAttemptReadResult> ReadAsync(Guid attemptId, string? token, Customer? customer = null)
    {
        await using var context = NewContext();
        return await new PaymentAttemptRead(customer ?? Guest, new PaymentAttemptStore(context, Factory.Clock, Open())).GetAsync(attemptId, token, CancellationToken.None);
    }

    protected async Task<Guid> AccountAsync(string email)
    {
        using var host = Host(enableDirect: false);
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<CustomerAccount>>();
        var account = new CustomerAccount { Id = Guid.NewGuid(), Email = email, UserName = email };
        Assert.True((await users.CreateAsync(account, StrongPassword)).Succeeded);
        return account.Id;
    }

    /// <summary>Every table an attempt may or must not touch, plus the attempts' own versions, for an exact before/after.</summary>
    protected async Task<string> WrittenAsync()
    {
        var parts = new List<string>();
        foreach (var table in new[]
                 {
                     "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "BookingPromotionApplications", "PaymentAttempts", "PaymentTransactions", "Reservations", "FolioEntries",
                     "EmailOutboxEvents"
                 })
        {
            parts.Add($"{table}={await CountAsync(table)}");
        }

        parts.Add("CalendarEvents=" + await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "AdminActivities" WHERE "MenuKey" = 'calendar' """));
        parts.Add("Versions=" + await ScalarAsync<string>("""SELECT coalesce(string_agg("Version"::text || "UpdatedAtUtc"::text, ',' ORDER BY "Id"), '') AS "Value" FROM "PaymentAttempts" """));
        return string.Join(", ", parts);
    }

    protected static (string ScopeHash, string KeyHash) GuestIds(string token, string key)
    {
        Assert.True(PaymentAttemptSecurity.TryHashToken(token, out var tokenHash));
        return (PaymentAttemptSecurity.ScopeHash(PropertyId, $"guest:{tokenHash}"), PaymentAttemptSecurity.KeyHash(key));
    }

    protected async Task WaitForLockWaitAsync(long key)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var sql = $"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND objsubid = 1 AND NOT granted""";
        while (await ScalarAsync<long>(sql) == 0)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    protected WebApplicationFactory<Program> BarrierHost(HoldAfterLocks barrier) =>
        Host(configure: builder => builder.ConfigureServices(services =>
            services.AddScoped(_ => new TheBhaDbContext(new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(barrier).Options))));

    /// <summary>Pauses the first transaction at its first pricing read: by then it holds every lock it needs, so a rival can only wait on them.</summary>
    protected sealed class HoldAfterLocks : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _tripped;

        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(60));

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"DailyRoomRates\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _tripped, 1) == 0)
            {
                _reached.TrySetResult();
                await _released.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR15B2: the internal payment-attempt core and its Tx A on PostgreSQL. Owner isolation, the canonical token and key, the idempotency tuple, the replay-first order, the gate, quota, price and rounding, the hold's fixed
/// 15 minutes, the independence of the hold's secrets, rollback of both rows and the guards of PR15A/B1 on a hold Tx A created. Synthetic data only; no provider is called and nothing here is reachable over HTTP.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentAttemptCoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    [Fact]
    public async Task Tx_A_writes_one_active_hold_and_one_initiated_attempt_with_the_hold_lifetime_and_nothing_else()
    {
        await SeedAsync();
        var token = NewToken();

        var created = await CreateAsync(Req(), NewKey(), token);

        Assert.Equal(PaymentAttemptCreationStatus.Created, created.Status);
        var view = created.Attempt!;
        Assert.Equal((PaymentAttemptStatus.Initiated, "VND", 1_500_000L, 1_500_000L, FakeProvider), (view.Status, view.CurrencyCode, view.TotalAmount, view.PayableAmount, view.Provider));
        Assert.StartsWith("bha_", view.ProviderReference);
        Assert.Null(view.ProviderSessionRef);
        Assert.Equal(FixedUtc, view.CreatedAtUtc);
        Assert.Equal(FixedUtc.AddMinutes(15), view.ExpiresAtUtc);
        Assert.Equal(
            "InventoryHolds=1, InventoryHoldItems=1, InventoryHoldItemNights=1, BookingPromotionApplications=0, PaymentAttempts=1, PaymentTransactions=0, Reservations=0, FolioEntries=0, EmailOutboxEvents=0, CalendarEvents=0",
            (await WrittenAsync()).Split(", Versions=")[0]);
        Assert.Equal(
            1L,
            await ScalarAsync<long>(
                """
                SELECT count(*) AS "Value" FROM "PaymentAttempts" a JOIN "InventoryHolds" h ON h."Id" = a."HoldId"
                WHERE h."Status" = 'Active' AND h."CustomerAccountId" IS NULL AND h."CreatedAtUtc" = '2026-07-22T18:30:00Z' AND h."ExpiresAtUtc" = h."CreatedAtUtc" + INTERVAL '15 minutes'
                  AND a."CreatedAtUtc" = h."CreatedAtUtc" AND a."ExpiresAtUtc" = h."ExpiresAtUtc" AND a."Status" = 'Initiated' AND a."ReservationId" IS NULL
                """));
        Assert.Equal(PaymentAmountRules.CurrentVersion, await ScalarAsync<int>("""SELECT "RulesVersion" AS "Value" FROM "PaymentAttempts" """));
    }

    [Fact]
    public async Task The_snapshot_keeps_the_promotion_on_the_hold_and_the_amounts_on_the_attempt_and_the_deposit_rounds_up()
    {
        await SeedAsync(ActivePromotion("attempt-promo", 10));

        var promoted = await CreateAsync(Req(total: 1_350_000, option: PaymentOption.Deposit30), NewKey(), NewToken());

        Assert.Equal(PaymentAttemptCreationStatus.Created, promoted.Status);
        Assert.Equal((1_350_000L, 405_000L), (promoted.Attempt!.TotalAmount, promoted.Attempt.PayableAmount));
        Assert.Equal(1, await CountAsync("BookingPromotionApplications"));
        Assert.Equal(1_350_000L, await ScalarAsync<long>("""SELECT "TotalAmount"::bigint AS "Value" FROM "InventoryHolds" """));

        await SeedAsync();
        await ExecuteAsync($"""UPDATE "DailyRoomRates" SET "Amount" = 1000003 WHERE "RoomTypeId" = '{DeluxeId}' AND "StayDate" = '{LocalToday.AddDays(3):yyyy-MM-dd}'""");
        var odd = await CreateAsync(Req(total: 1_000_003, option: PaymentOption.Deposit30), NewKey(), NewToken());
        Assert.Equal(PaymentAttemptCreationStatus.Created, odd.Status);
        Assert.Equal((1_000_003L, 300_001L), (odd.Attempt!.TotalAmount, odd.Attempt.PayableAmount)); // ceil(30%), never above the total
    }

    [Fact]
    public async Task The_same_scope_key_and_request_replays_the_attempt_without_writing_and_another_request_under_the_key_conflicts()
    {
        await SeedAsync();
        var token = NewToken();
        var key = NewKey();
        var first = await CreateAsync(Req(), key, token);
        var before = await WrittenAsync();

        var replay = await CreateAsync(Req(), key, token);

        Assert.Equal(PaymentAttemptCreationStatus.Replayed, replay.Status);
        Assert.Equal(first.Attempt, replay.Attempt);
        Assert.Equal(before, await WrittenAsync());
        foreach (var different in new[]
                 {
                     Req(offset: 6), Req(email: "other@example.com"), Req(option: PaymentOption.Deposit30), Req(total: 1_400_000), Req(payable: 1_400_000), Req(nights: 2),
                     Req() with { FullName = "Another Name" }
                 })
        {
            var conflict = await CreateAsync(different, key, token);
            Assert.Equal(PaymentAttemptCreationStatus.IdempotencyConflict, conflict.Status);
            Assert.Null(conflict.Attempt);
        }

        Assert.Equal(before, await WrittenAsync());
    }

    [Fact]
    public async Task Another_scope_never_replays_or_reads_an_attempt_and_every_wrong_owner_or_id_is_not_found()
    {
        await SeedAsync();
        var token = NewToken();
        var other = NewToken();
        var accountId = await AccountAsync("owner-a@example.com");
        var key = NewKey();
        var guestAttempt = (await CreateAsync(Req(), key, token)).Attempt!;

        var sameKeyOtherGuest = await CreateAsync(Req(offset: 6), key, other);
        var sameKeyAccount = await CreateAsync(Req(offset: 9), key, null, Account(accountId));
        Assert.Equal(PaymentAttemptCreationStatus.Created, sameKeyOtherGuest.Status);
        Assert.Equal(PaymentAttemptCreationStatus.Created, sameKeyAccount.Status);
        Assert.Equal(3, new[] { guestAttempt.AttemptId, sameKeyOtherGuest.Attempt!.AttemptId, sameKeyAccount.Attempt!.AttemptId }.Distinct().Count());

        var before = await WrittenAsync();
        Assert.Equal(PaymentAttemptReadStatus.Found, (await ReadAsync(guestAttempt.AttemptId, token)).Status);
        Assert.Equal(PaymentAttemptReadStatus.Found, (await ReadAsync(sameKeyAccount.Attempt.AttemptId, null, Account(accountId))).Status);
        var notFound = new[]
        {
            await ReadAsync(guestAttempt.AttemptId, other), // another guest
            await ReadAsync(guestAttempt.AttemptId, null), // no credential
            await ReadAsync(guestAttempt.AttemptId, "not-a-token"),
            await ReadAsync(guestAttempt.AttemptId, null, Account(accountId)), // an account never reads a guest's attempt
            await ReadAsync(guestAttempt.AttemptId, token, Account(accountId)), // a session never merges with a token
            await ReadAsync(guestAttempt.AttemptId, null, Account(Guid.NewGuid())),
            await ReadAsync(guestAttempt.AttemptId, null, new Customer(null, true)), // authenticated without an id
            await ReadAsync(sameKeyAccount.Attempt.AttemptId, token), // a guest never reads an account's attempt
            await ReadAsync(sameKeyAccount.Attempt.AttemptId, null, Account(Guid.NewGuid())),
            await ReadAsync(Guid.NewGuid(), token),
            await ReadAsync(Guid.Empty, token)
        };
        Assert.All(notFound, result => Assert.Equal(PaymentAttemptReadResult.NotFound, result));
        Assert.Equal(before, await WrittenAsync()); // reads write nothing
    }

    [Fact]
    public async Task Credentials_and_keys_are_checked_at_the_boundary_and_a_non_canonical_token_is_refused()
    {
        await SeedAsync();
        var good = NewToken();
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var loose = good[..^1] + chars[chars.IndexOf(good[^1]) | 1]; // same 32 bytes, non-zero unused bits in the last character

        Assert.True(BookingAccessTokenValidator.TryHash(loose, out _)); // the shared validator accepts it: that is why the core re-encodes
        Assert.False(PaymentAttemptSecurity.TryHashToken(loose, out _));
        Assert.True(PaymentAttemptSecurity.TryHashToken(good, out var hash));
        Assert.Equal(BookingHoldRequestSecurity.Sha256Hex(good), hash);

        foreach (var token in new[] { null, "", "short", loose, good + "A", good[..42], good + "=", good.Replace(good[0], '+'), good.Replace(good[0], ' ') })
        {
            var refused = await CreateAsync(Req(), NewKey(), token);
            Assert.Equal(PaymentAttemptCreationStatus.CredentialInvalid, refused.Status);
        }

        var uppercase = Guid.NewGuid().ToString("D").ToUpperInvariant();
        foreach (var key in new[] { null, "", uppercase, Guid.Empty.ToString("D"), "not-a-key", Guid.NewGuid().ToString("N"), $"{{{Guid.NewGuid():D}}}", " " + NewKey() })
        {
            Assert.Equal(PaymentAttemptCreationStatus.Invalid, (await CreateAsync(Req(), key, good)).Status);
        }

        var accountId = await AccountAsync("owner-b@example.com");
        Assert.Equal(PaymentAttemptCreationStatus.Invalid, (await CreateAsync(Req(), NewKey(), good, Account(accountId))).Status); // session + token
        Assert.Equal(PaymentAttemptCreationStatus.Unauthorized, (await CreateAsync(Req(), NewKey(), null, new Customer(null, true))).Status);
        Assert.Equal(PaymentAttemptCreationStatus.Unauthorized, (await CreateAsync(Req(), NewKey(), null, Account(Guid.NewGuid()))).Status); // no such account
        Assert.Equal(PaymentAttemptCreationStatus.Invalid, (await CreateAsync(Req(total: 0, payable: 0), NewKey(), good)).Status);
        Assert.Equal(0, await CountAsync("PaymentAttempts"));
        Assert.Equal(0, await CountAsync("InventoryHolds"));
    }

    [Fact]
    public async Task An_account_attempt_has_no_token_its_hold_has_no_account_and_the_account_replays_and_reads_after_the_guest_window()
    {
        await SeedAsync();
        var accountId = await AccountAsync("owner-c@example.com");
        var key = NewKey();

        var created = await CreateAsync(Req(), key, null, Account(accountId));

        Assert.Equal(PaymentAttemptCreationStatus.Created, created.Status);
        Assert.Equal(
            1L,
            await ScalarAsync<long>(
                $"""SELECT count(*) AS "Value" FROM "PaymentAttempts" a JOIN "InventoryHolds" h ON h."Id" = a."HoldId" WHERE a."CustomerAccountId" = '{accountId}' AND a."GuestAccessTokenHash" IS NULL AND h."CustomerAccountId" IS NULL"""));
        Factory.Clock.UtcNow = FixedUtc.AddHours(30);
        Assert.Equal(PaymentAttemptCreationStatus.Replayed, (await CreateAsync(Req(), key, null, Account(accountId))).Status);
        Assert.Equal(PaymentAttemptReadStatus.Found, (await ReadAsync(created.Attempt!.AttemptId, null, Account(accountId))).Status);
    }

    [Fact]
    public async Task A_guest_reads_and_replays_for_24_hours_from_creation_and_never_gets_a_new_attempt_for_the_tuple_afterwards()
    {
        await SeedAsync();
        var token = NewToken();
        var key = NewKey();
        var created = (await CreateAsync(Req(), key, token)).Attempt!;

        Factory.Clock.UtcNow = FixedUtc.AddHours(24).AddSeconds(-1);
        Assert.Equal(PaymentAttemptReadStatus.Found, (await ReadAsync(created.AttemptId, token)).Status);
        Assert.Equal(PaymentAttemptCreationStatus.Replayed, (await CreateAsync(Req(), key, token)).Status);

        Factory.Clock.UtcNow = FixedUtc.AddHours(24);
        var before = await WrittenAsync();
        Assert.Equal(PaymentAttemptReadResult.NotFound, await ReadAsync(created.AttemptId, token));
        Assert.Equal(PaymentAttemptCreationStatus.AttemptNotFound, (await CreateAsync(Req(), key, token)).Status);
        Assert.Equal(PaymentAttemptCreationStatus.AttemptNotFound, (await CreateAsync(Req(offset: 9), key, token)).Status); // whatever body they send
        Assert.Equal(before, await WrittenAsync()); // no new attempt for the identified tuple
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("property")]
    [InlineData("provider")]
    [InlineData("default")]
    public async Task The_gate_answers_each_closed_state_differently_writes_nothing_and_never_blocks_a_replay(string closed)
    {
        await SeedAsync();
        var token = NewToken();
        var key = NewKey();
        var created = (await CreateAsync(Req(), key, token)).Attempt!;
        var before = await WrittenAsync();
        var (policy, expected) = closed switch
        {
            "stop" => (Open(accepting: false), PaymentAttemptCreationStatus.NotAccepting),
            "property" => (Open(allowed: false), PaymentAttemptCreationStatus.PropertyNotAllowed),
            "provider" => (Open(provider: null), PaymentAttemptCreationStatus.ProviderUnavailable),
            _ => (OnlinePaymentPolicy.Denied, PaymentAttemptCreationStatus.PropertyNotAllowed)
        };

        var refused = await CreateAsync(Req(offset: 6), NewKey(), token, policy: policy);
        var replayed = await CreateAsync(Req(), key, token, policy: policy);

        Assert.Equal(expected, refused.Status);
        Assert.Equal(before, await WrittenAsync());
        Assert.Equal(PaymentAttemptCreationStatus.Replayed, replayed.Status);
        Assert.Equal(created, replayed.Attempt);

        await using var context = NewContext();
        var withoutPolicy = new PaymentAttemptStore(context, Factory.Clock); // a core built with no policy refuses to create
        Assert.Equal(
            PaymentAttemptCreationStatus.PropertyNotAllowed,
            (await new PaymentAttemptCreation(Guest, withoutPolicy).CreateAsync(NewKey(), token, Req(offset: 9), CancellationToken.None)).Status);
    }

    [Fact]
    public async Task A_replay_is_answered_after_the_price_changed_the_stock_is_gone_and_the_quota_is_full_and_a_new_request_then_is_refused()
    {
        await SeedAsync();
        var token = NewToken();
        var key = NewKey();
        var created = (await CreateAsync(Req(), key, token)).Attempt!;
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 6), NewKey(), token)).Status);
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 9), NewKey(), token)).Status); // the third and last slot of the e-mail
        await ExecuteAsync($"""UPDATE "DailyRoomRates" SET "Amount" = 1700000 WHERE "RoomTypeId" = '{DeluxeId}'""");
        await StopSellAsync(DeluxeId, LocalToday.AddDays(3));

        var replay = await CreateAsync(Req(), key, token);
        var before = await WrittenAsync();
        var changed = await CreateAsync(Req(offset: 12), NewKey(), token);

        Assert.Equal((PaymentAttemptCreationStatus.Replayed, created.AttemptId), (replay.Status, replay.Attempt!.AttemptId));
        Assert.Equal(PaymentAttemptCreationStatus.QuotaExceeded, changed.Status); // the slot check comes before the price
        Assert.Equal(before, await WrittenAsync());
    }

    [Fact]
    public async Task The_price_must_equal_the_confirmed_total_and_payable_amount_and_a_missing_room_is_a_conflict_without_writes()
    {
        await SeedAsync();
        var token = NewToken();
        var before = await WrittenAsync();

        var total = await CreateAsync(Req(total: 1_400_000), NewKey(), token);
        var payable = await CreateAsync(Req(option: PaymentOption.Deposit30, payable: 1_500_000), NewKey(), token);
        await StopSellAsync(DeluxeId, LocalToday.AddDays(3));
        var soldOut = await CreateAsync(Req(), NewKey(), token);

        Assert.Equal(PaymentAttemptCreationStatus.PriceChanged, total.Status);
        Assert.Equal(1_500_000m, total.Quote!.TotalAmount);
        Assert.Equal((1_500_000L, 1_500_000L), (total.Amounts!.Value.TotalAmount, total.Amounts.Value.PayableAmount));
        Assert.Equal(PaymentAttemptCreationStatus.PriceChanged, payable.Status);
        Assert.Equal(450_000L, payable.Amounts!.Value.PayableAmount);
        Assert.Equal(PaymentAttemptCreationStatus.Conflict, soldOut.Status);
        Assert.Equal(before, await WrittenAsync());
    }

    [Fact]
    public async Task At_most_three_attempts_hold_stock_per_property_and_normalized_email_for_guests_and_accounts_until_the_hold_expires()
    {
        await SeedAsync();
        var accountId = await AccountAsync("quota-owner@example.com");
        var token = NewToken();
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 3), NewKey(), token)).Status);
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 6, email: "ATTEMPT@Example.COM"), NewKey(), NewToken())).Status); // case does not matter
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 9), NewKey(), null, Account(accountId))).Status); // an account shares the bucket
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 5, email: "someone-else@example.com"), NewKey(), token)).Status);
        var before = await WrittenAsync();

        Assert.Equal(PaymentAttemptCreationStatus.QuotaExceeded, (await CreateAsync(Req(offset: 12), NewKey(), token)).Status);
        Assert.Equal(PaymentAttemptCreationStatus.QuotaExceeded, (await CreateAsync(Req(offset: 12), NewKey(), null, Account(accountId))).Status);
        Assert.Equal(before, await WrittenAsync()); // a refusal writes nothing

        Factory.Clock.UtcNow = FixedUtc.AddMinutes(15).AddSeconds(-1);
        Assert.Equal(PaymentAttemptCreationStatus.QuotaExceeded, (await CreateAsync(Req(offset: 12), NewKey(), token)).Status); // the holds still count one second before they expire
        Factory.Clock.UtcNow = FixedUtc.AddMinutes(15);
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 12), NewKey(), token)).Status); // and no longer at their expiry
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_quota_count_uses_a_clock_reading_taken_after_the_quota_lock_so_a_hold_that_expires_during_the_wait_frees_its_slot(bool aHoldExpiresDuringTheWait)
    {
        await SeedAsync();
        var token = NewToken();
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 3), NewKey(), token)).Status); // expires at T + 15 min
        Factory.Clock.UtcNow = FixedUtc.AddMinutes(1);
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 6), NewKey(), token)).Status); // expire at T + 16 min
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 9), NewKey(), token)).Status);
        var before = await WrittenAsync();
        var quotaKey = BookingAdvisoryLockKeys.ForPaymentEmailQuota(PropertyId, ContactEmail);

        // Another connection holds the quota lock. The request enters one second before the first hold expires (all three count), waits on that lock, and only then, maybe, the clock passes the first expiry.
        await using var holder = new NpgsqlConnection(Factory.ConnectionString);
        await holder.OpenAsync();
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder))
        {
            take.Parameters.AddWithValue("key", quotaKey);
            await take.ExecuteNonQueryAsync();
        }

        Factory.Clock.UtcNow = FixedUtc.AddMinutes(15).AddSeconds(-1);
        PaymentAttemptCreationResult result;
        try
        {
            var request = CreateAsync(Req(offset: 12), NewKey(), token);
            await WaitForLockWaitAsync(quotaKey);
            if (aHoldExpiresDuringTheWait)
            {
                Factory.Clock.UtcNow = FixedUtc.AddMinutes(15);
            }

            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", holder);
            release.Parameters.AddWithValue("key", quotaKey);
            await release.ExecuteNonQueryAsync();
            result = await request.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            await using var unlockAll = new NpgsqlCommand("SELECT pg_advisory_unlock_all()", holder);
            await unlockAll.ExecuteNonQueryAsync();
        }

        if (aHoldExpiresDuringTheWait)
        {
            Assert.Equal(PaymentAttemptCreationStatus.Created, result.Status);
            Assert.Equal((4, 4), ((int)await CountAsync("PaymentAttempts"), (int)await CountAsync("InventoryHolds"))); // exactly one new pair
            Assert.Equal(FixedUtc.AddMinutes(15), result.Attempt!.CreatedAtUtc); // the hold is dated by the clock after the stock locks, not by the quota reading
        }
        else
        {
            Assert.Equal(PaymentAttemptCreationStatus.QuotaExceeded, result.Status); // waiting alone never opens a slot
            Assert.Equal(before, await WrittenAsync());
        }
    }

    [Fact]
    public async Task The_quota_bucket_is_the_lock_key_so_non_ascii_e_mails_in_other_case_share_one_bucket()
    {
        await SeedAsync();
        var token = NewToken();
        foreach (var (offset, email) in new[] { (3, "ÜNÏ.Guest@Example.com"), (6, "ünï.guest@example.com"), (9, "Ünï.GUEST@EXAMPLE.COM") })
        {
            Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: offset, email: email), NewKey(), token)).Status);
        }

        var before = await WrittenAsync();
        Assert.Equal(PaymentAttemptCreationStatus.QuotaExceeded, (await CreateAsync(Req(offset: 12, email: "ÜNÏ.guest@example.COM"), NewKey(), token)).Status);
        Assert.Equal(before, await WrittenAsync());
    }

    [Fact]
    public async Task A_rollback_before_commit_removes_the_hold_its_snapshot_and_the_attempt_and_the_retry_creates_exactly_one_pair()
    {
        await SeedAsync(ActivePromotion("rollback-promo", 10));
        var token = NewToken();
        var key = NewKey();
        var request = Req(total: 1_350_000);

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAsync(request, key, token, interceptors: new FailFirstCommit()));

        foreach (var table in new[] { "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "BookingPromotionApplications", "PaymentAttempts" })
        {
            Assert.Equal(0, await CountAsync(table));
        }

        var retry = await CreateAsync(request, key, token);
        Assert.Equal(PaymentAttemptCreationStatus.Created, retry.Status);
        Assert.Equal((1, 1, 1), ((int)await CountAsync("InventoryHolds"), (int)await CountAsync("PaymentAttempts"), (int)await CountAsync("BookingPromotionApplications")));
        Assert.Equal(PaymentAttemptCreationStatus.Replayed, (await CreateAsync(request, key, token)).Status);
        Assert.Equal(1, await CountAsync("PaymentAttempts"));
    }

    [Fact]
    public async Task The_hold_secrets_are_independent_random_values_the_raw_token_is_never_stored_and_the_view_exposes_no_hold_or_secret()
    {
        await SeedAsync();
        var token = NewToken();
        var key = NewKey();
        var first = (await CreateAsync(Req(), key, token)).Attempt!;
        var second = (await CreateAsync(Req(offset: 6), NewKey(), token)).Attempt!;
        Assert.NotEqual(first.ProviderReference, second.ProviderReference);

        var sources = new HashSet<string>
        {
            BookingHoldRequestSecurity.Sha256Hex(key), BookingHoldRequestSecurity.Sha256Hex(token), PaymentAttemptSecurity.KeyHash(key), GuestIds(token, key).ScopeHash,
            BookingHoldRequestSecurity.Sha256Hex(first.AttemptId.ToString("D")), BookingHoldRequestSecurity.Sha256Hex(first.AttemptId.ToString("N")),
            BookingHoldRequestSecurity.Sha256Hex(second.AttemptId.ToString("D")), BookingHoldRequestSecurity.Sha256Hex(first.ProviderReference)
        };
        sources.UnionWith(await ColumnAsync("PaymentAttempts", "RequestFingerprint"));
        sources.UnionWith(await ColumnAsync("PaymentAttempts", "GuestAccessTokenHash"));
        sources.UnionWith(await ColumnAsync("PaymentAttempts", "KeyHash"));
        var holdSecrets = new List<string>();
        foreach (var column in new[] { "IdempotencyKeyHash", "RequestFingerprint", "GuestAccessTokenHash" })
        {
            holdSecrets.AddRange(await ColumnAsync("InventoryHolds", column));
        }

        Assert.Equal(6, holdSecrets.Distinct().Count()); // two holds, three secrets each, all different
        Assert.Empty(holdSecrets.Intersect(sources));
        Assert.All(holdSecrets, secret => Assert.Matches("^[0-9a-f]{64}$", secret));
        foreach (var table in new[] { "PaymentAttempts", "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights" })
        {
            Assert.Equal(0L, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "{table}" t WHERE row_to_json(t)::text LIKE '%{token}%' OR row_to_json(t)::text LIKE '%{key}%'"""));
        }

        var names = typeof(PaymentAttemptView).GetProperties().Select(property => property.Name).ToArray();
        Assert.DoesNotContain(names, name => name.Contains("Hold", StringComparison.OrdinalIgnoreCase) || name.Contains("Hash", StringComparison.OrdinalIgnoreCase) || name.Contains("Token", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_hold_of_an_attempt_created_by_Tx_A_stays_behind_the_PR15A_guards_and_the_public_create_replay_guard()
    {
        await SeedAsync();
        using var host = Host(enableDirect: false);
        using var client = host.CreateClient();
        var created = await CreateAsync(Req(email: "guest@example.com"), NewKey(), NewToken());
        Assert.Equal(PaymentAttemptCreationStatus.Created, created.Status);
        var holdId = await ScalarAsync<Guid>("""SELECT "HoldId" AS "Value" FROM "PaymentAttempts" """);
        var holdToken = NewToken();
        var publicKey = NewKey();
        Assert.Null(BookingHoldRequestSecurity.TryNormalizeRequest(
            new CreateBookingHoldRequest(PropertyId, DeluxeId, RatePlanId, LocalToday.AddDays(3), LocalToday.AddDays(4), 1, 0, 1, "Guest Name", "guest@example.com", "+84 123 4567"), out var normalized));
        await ExecuteAsync(
            $"""
            UPDATE "InventoryHolds" SET "GuestAccessTokenHash" = '{BookingHoldRequestSecurity.Sha256Hex(holdToken)}', "IdempotencyKeyHash" = '{BookingHoldRequestSecurity.Sha256Hex(publicKey)}',
                "RequestFingerprint" = '{BookingHoldRequestSecurity.CreateFingerprint(normalized, null)}' WHERE "Id" = '{holdId}'
            """);
        var before = await WrittenAsync();

        // Even to someone who holds the hold's own credential: read, confirm and cancel are not found; the same key and body on the create route is the ordinary key conflict.
        var read = await HoldCallAsync(client, "read", holdId, holdToken);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await HoldCallAsync(client, "confirm", holdId, holdToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await HoldCallAsync(client, "cancel", holdId, holdToken)).StatusCode);
        var create = await PostHoldAsync(client, publicKey, HoldBody(startOffset: 3));
        Assert.Equal(HttpStatusCode.Conflict, create.StatusCode);
        Assert.DoesNotContain(holdId.ToString(), await create.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await WrittenAsync());

        // The control: the very same hold and credential work once the attempt is gone, so the refusals above came from the guard.
        await ExecuteAsync("""DELETE FROM "PaymentAttempts" """);
        Assert.Equal(HttpStatusCode.OK, (await HoldCallAsync(client, "read", holdId, holdToken)).StatusCode);
    }

    private async Task<List<string>> ColumnAsync(string table, string column)
    {
        await using var context = NewContext();
        return await context.Database.SqlQueryRaw<string>($"""SELECT "{column}" AS "Value" FROM "{table}" WHERE "{column}" IS NOT NULL""").ToListAsync();
    }

    private static async Task<HttpResponseMessage> HoldCallAsync(HttpClient client, string route, Guid holdId, string token)
    {
        var read = route == "read";
        using var request = new HttpRequestMessage(read ? HttpMethod.Get : HttpMethod.Post, read ? $"/api/v1/booking-holds/{holdId}" : $"/api/v1/booking-holds/{holdId}/{route}");
        request.Headers.Add("X-Booking-Access-Token", token);
        if (!read)
        {
            var csrf = (await (await client.GetAsync("/api/v1/auth/csrf")).Content.ReadFromJsonAsync<Csrf>())!;
            request.Headers.Add(csrf.HeaderName, csrf.Token);
        }

        return await client.SendAsync(request);
    }

    /// <summary>Fails the first commit, after every statement ran, so a rollback has something to undo (the hold and the attempt may be one batch: a failure before the INSERT would prove nothing).</summary>
    private sealed class FailFirstCommit : DbTransactionInterceptor
    {
        private int _armed = 1;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            Interlocked.Exchange(ref _armed, 0) == 1 ? throw new InvalidOperationException("commit failed") : ValueTask.FromResult(result);
    }
}
