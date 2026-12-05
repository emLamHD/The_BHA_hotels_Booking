using System.Net;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR15B2: races of Tx A, driven by observable signals instead of sleeps. The first transaction is held at its first pricing read (every lock it needs is taken by then); the rival starts only after that, and the test waits
/// until PostgreSQL reports the rival WAITING on one exact advisory lock (its classid/objid computed from the real key) before releasing the first. So each result says which lock serialized the pair, and exactly one side wins the contested slot or room.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentAttemptCoreRaceTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    [Fact]
    public async Task Two_requests_with_the_same_key_wait_on_the_attempt_idempotency_lock_and_create_one_pair_and_one_replay()
    {
        await SeedAsync();
        var barrier = new HoldAfterLocks();
        var token = NewToken();
        var key = NewKey();
        var (scope, keyHash) = GuestIds(token, key);

        var first = CreateAsync(Req(), key, token, interceptors: barrier);
        await barrier.Reached;
        var second = CreateAsync(Req(), key, token);
        await WaitForLockWaitAsync(BookingAdvisoryLockKeys.ForPaymentIdempotency(scope, keyHash));
        barrier.Release();
        var results = await Task.WhenAll(first, second);

        Assert.Equal([PaymentAttemptCreationStatus.Created, PaymentAttemptCreationStatus.Replayed], results.Select(result => result.Status).Order().ToArray());
        Assert.Equal(results[0].Attempt!.AttemptId, results[1].Attempt!.AttemptId);
        Assert.Equal((1, 1), ((int)await CountAsync("PaymentAttempts"), (int)await CountAsync("InventoryHolds")));
    }

    [Fact]
    public async Task Two_keys_racing_for_the_last_quota_slot_wait_on_the_email_quota_lock_and_exactly_one_takes_it()
    {
        await SeedAsync();
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 3), NewKey(), NewToken())).Status);
        Assert.Equal(PaymentAttemptCreationStatus.Created, (await CreateAsync(Req(offset: 6), NewKey(), NewToken())).Status);
        var barrier = new HoldAfterLocks();

        var first = CreateAsync(Req(offset: 9), NewKey(), NewToken(), interceptors: barrier);
        await barrier.Reached;
        var second = CreateAsync(Req(offset: 12), NewKey(), NewToken());
        await WaitForLockWaitAsync(BookingAdvisoryLockKeys.ForPaymentEmailQuota(PropertyId, ContactEmail));
        barrier.Release();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(
            [PaymentAttemptCreationStatus.Created, PaymentAttemptCreationStatus.QuotaExceeded], results.Select(result => result.Status).Order().ToArray());
        Assert.Equal(PaymentAttemptCreationStatus.Created, results[0].Status); // the one that held the quota lock first takes the slot
        Assert.Equal((3, 3), ((int)await CountAsync("PaymentAttempts"), (int)await CountAsync("InventoryHolds")));
    }

    [Fact]
    public async Task Two_attempts_for_the_last_room_wait_on_the_night_inventory_lock_and_exactly_one_gets_the_room()
    {
        await SeedAsync();
        var barrier = new HoldAfterLocks();

        var first = CreateAsync(Req(roomType: FamilyId), NewKey(), NewToken(), interceptors: barrier);
        await barrier.Reached;
        var second = CreateAsync(Req(roomType: FamilyId, email: "rival@example.com"), NewKey(), NewToken());
        await WaitForLockWaitAsync(BookingAdvisoryLockKeys.ForRoomTypeInventoryScope(PropertyId, FamilyId));
        barrier.Release();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(PaymentAttemptCreationStatus.Created, results[0].Status);
        Assert.Equal(PaymentAttemptCreationStatus.Conflict, results[1].Status);
        Assert.Equal((1, 1), ((int)await CountAsync("PaymentAttempts"), (int)await CountAsync("InventoryHolds")));
        using var host = Host(enableDirect: false);
        using var client = host.CreateClient();
        Assert.Equal(0, await AvailableRoomsAsync(client, "FAMILY"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_attempt_and_a_Direct_booking_for_the_last_room_exactly_one_wins_whichever_gets_the_locks_first(bool attemptFirst)
    {
        await SeedAsync();
        var barrier = new HoldAfterLocks();
        using var host = BarrierHost(barrier);
        using var direct = host.CreateClient();
        var directBody = Body(roomTypeId: FamilyId, total: 2_200_000m);
        Task<HttpResponseMessage> StartDirect() => PostAsync(direct, "attempt-vs-direct", directBody, NewToken());
        Task<PaymentAttemptCreationResult> StartAttempt(bool held) => CreateAsync(Req(roomType: FamilyId), NewKey(), NewToken(), interceptors: held ? [barrier] : []);

        Task<HttpResponseMessage>? directRun = null;
        Task<PaymentAttemptCreationResult>? attemptRun = null;
        if (attemptFirst)
        {
            attemptRun = StartAttempt(held: true);
            await barrier.Reached;
            directRun = StartDirect();
        }
        else
        {
            directRun = StartDirect();
            await barrier.Reached;
            attemptRun = StartAttempt(held: false);
        }

        await WaitForLockWaitAsync(BookingAdvisoryLockKeys.ForRoomTypeInventoryScope(PropertyId, FamilyId));
        barrier.Release();
        var attempt = await attemptRun;
        var response = await directRun;

        Assert.Equal(attemptFirst ? PaymentAttemptCreationStatus.Created : PaymentAttemptCreationStatus.Conflict, attempt.Status);
        Assert.Equal(attemptFirst ? HttpStatusCode.Conflict : HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, await CountAsync("PaymentAttempts") + await CountAsync("Reservations")); // never both
        Assert.Equal(attemptFirst ? 1 : 0, await CountAsync("InventoryHolds"));
        Assert.Equal(0, await AvailableRoomsAsync(direct, "FAMILY"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_attempt_and_a_public_Hold_for_the_last_room_exactly_one_wins_whichever_gets_the_locks_first(bool attemptFirst)
    {
        await SeedAsync();
        var barrier = new HoldAfterLocks();
        using var host = BarrierHost(barrier);
        using var client = host.CreateClient();
        Task<HttpResponseMessage> StartHold() => PostHoldAsync(client, "attempt-vs-hold", HoldBody(roomTypeId: FamilyId));
        Task<PaymentAttemptCreationResult> StartAttempt(bool held) => CreateAsync(Req(roomType: FamilyId), NewKey(), NewToken(), interceptors: held ? [barrier] : []);

        Task<HttpResponseMessage> holdRun;
        Task<PaymentAttemptCreationResult> attemptRun;
        if (attemptFirst)
        {
            attemptRun = StartAttempt(held: true);
            await barrier.Reached;
            holdRun = StartHold();
        }
        else
        {
            holdRun = StartHold();
            await barrier.Reached;
            attemptRun = StartAttempt(held: false);
        }

        await WaitForLockWaitAsync(BookingAdvisoryLockKeys.ForRoomTypeInventoryScope(PropertyId, FamilyId));
        barrier.Release();
        var attempt = await attemptRun;
        var response = await holdRun;

        Assert.Equal(attemptFirst ? PaymentAttemptCreationStatus.Created : PaymentAttemptCreationStatus.Conflict, attempt.Status);
        Assert.Equal(attemptFirst ? HttpStatusCode.Conflict : HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, await CountAsync("InventoryHolds")); // the attempt's hold or the public one, never both
        Assert.Equal(attemptFirst ? 1 : 0, await CountAsync("PaymentAttempts"));
        Assert.Equal(0, await AvailableRoomsAsync(client, "FAMILY"));
    }
}
