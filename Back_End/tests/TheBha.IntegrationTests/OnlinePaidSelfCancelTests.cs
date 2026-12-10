using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Customers;
using TheBha.Application.Payments;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16I (ADR 0012 D12), phase P1: a reservation paid online is never self-cancelled. Online orders are made the real way (a payment attempt, a Paid Charge, then Tx D), so the stored link is the one
/// production writes; the fake gateway, an isolated PostgreSQL and synthetic data only. A partial of <see cref="ReservationCheckInTests"/> for its rig, Staff logins, lock helpers and written-state snapshot.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private const string OnlineProvider = "fake-test";
    private const string OnlineCode = "reservation.online-self-cancel-unavailable";
    private const string OnlineDetail = "This booking cannot be cancelled online. Please contact the property.";

    private sealed record OnlineCustomer(Guid? CustomerAccountId, bool IsAuthenticated) : ICurrentCustomer
    {
        public string? Email => null;
    }

    private sealed class OnlineIds : IReservationIdGenerator
    {
        public Guid Generate() => Guid.NewGuid();
    }

    private sealed class NoHint : IAdminActivityHint
    {
        public Task PublishAsync(string menuKey, Guid? propertyId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// One online-paid order, made through the same writers as production: the attempt at C, the provider's Paid charge, then Tx D at C+5 minutes (inside the Hold). The factory clock is put back where it was.
    /// <paramref name="accountId"/> null is a guest (a fresh random hash, no usable credential); otherwise the account owns it.
    /// </summary>
    private async Task<Guid> OnlineOrderAsync(Guid? accountId, PaymentOption option, int offset = 3, string txn = "txn_online")
    {
        var restore = Factory.Clock.UtcNow;
        var created = FixedUtc.AddMinutes(-10);
        try
        {
            Factory.Clock.UtcNow = created;
            var total = 1_500_000L;
            var request = new PaymentAttemptRequest(
                PropertyId, DeluxeId, RatePlanId, LocalToday.AddDays(offset), LocalToday.AddDays(offset + 1), 1, 0, 1, "Guest Name", $"{txn}@example.com", "+84 123 4567",
                option, total, PaymentAmountRules.Quote(option, total).PayableAmount);
            var customer = new OnlineCustomer(accountId, accountId is not null);
            PaymentAttemptView attempt;
            await using (var context = Factory.CreateDbContext())
            {
                var store = new PaymentAttemptStore(context, Factory.Clock, new OnlinePaymentPolicy(true, new HashSet<Guid> { PropertyId }, OnlineProvider));
                var result = await new PaymentAttemptCreation(customer, store).CreateAsync(Guid.NewGuid().ToString("D"), accountId is null ? NewToken() : null, request, CancellationToken.None);
                attempt = Assert.IsType<PaymentAttemptView>(result.Attempt);
            }

            await using (var context = Factory.CreateDbContext())
            {
                await new PaymentChargeStore(context).RecordAsync(
                    new PaymentChargeObservation(OnlineProvider, attempt.ProviderReference, txn, attempt.PayableAmount, "VND", "merchant-synthetic", attempt.AttemptId, true, PaymentChargeReview.None, false,
                        created.AddMinutes(4), created.AddMinutes(2).AddTicks(1_234_567)),
                    CancellationToken.None);
            }

            await using (var context = Factory.CreateDbContext())
            {
                var settled = await new PaymentChargeSettlementStore(
                    context, new PostgreSqlWebApplicationFactory.MutableTimeProvider(created.AddMinutes(5)), new OnlineIds(), new CancellationPilot(new HashSet<Guid> { PropertyId }), new NoHint())
                    .SettleAsync(OnlineProvider, txn, CancellationToken.None);
                Assert.Equal(PaymentChargeSettlementStatus.Settled, settled.Status);
                return settled.ReservationId!.Value;
            }
        }
        finally
        {
            Factory.Clock.UtcNow = restore;
        }
    }

    private static async Task<HttpResponseMessage> OwnerCancelAsync(HttpClient client, Guid reservation)
    {
        var csrf = (await (await client.GetAsync("/api/v1/auth/csrf")).Content.ReadFromJsonAsync<Csrf>())!;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/reservations/{reservation}/cancel") { Content = JsonContent.Create(new { reason = "changed plans" }) };
        request.Headers.Add(csrf.HeaderName, csrf.Token);
        return await client.SendAsync(request);
    }

    /// <summary>The refusal D12 promises: 409, the stable code, the fixed detail and nothing about the payment.</summary>
    private static async Task AssertOnlineRefusedAsync(HttpResponseMessage response, bool manageResource = true)
    {
        // Only the management resource sends no-store; the older cancel route never did and this slice does not change that.
        var problem = manageResource ? await ScRefusedAsync(response, HttpStatusCode.Conflict, OnlineCode) : await JsonAsync(response);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(OnlineCode, Code(problem));
        Assert.Equal(OnlineDetail, problem.GetProperty("detail").GetString());
        Assert.Equal("Online self-cancel unavailable", problem.GetProperty("title").GetString());
    }

    private async Task<string> PaymentRowsAsync() =>
        string.Join(", ", await Task.WhenAll(new[] { "PaymentAttempts", "PaymentTransactions", "PaymentChargeEvidence" }.Select(async table =>
            $"{table}=" + await ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text || t.xmin::text, '|' ORDER BY to_jsonb(t)::text)), '') AS "Value" FROM "{table}" t"""))));

    private async Task<string> OnlineWrittenAsync() => await WrittenStateAsync() + "; " + await PaymentRowsAsync();

    [Theory]
    [InlineData(PaymentOption.Full)]
    [InlineData(PaymentOption.Deposit30)]
    public async Task An_online_order_of_a_signed_in_owner_is_refused_on_both_self_cancel_paths_with_canSelfCancel_false_and_nothing_is_written(PaymentOption option)
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        using var owner = Https(rig.Host);
        var account = await CreateCustomerAsync(rig.Host, owner, $"online-owner-{option}@example.com");
        var online = await OnlineOrderAsync(account, option);
        var ordinaryBooked = await PostAsync(owner, "online-control", Body());
        Assert.Equal(HttpStatusCode.Created, ordinaryBooked.StatusCode);
        var ordinary = (await JsonAsync(ordinaryBooked)).GetProperty("reservationId").GetGuid();

        Assert.False(Signal(await ReadManageAsync(owner, online, null))); // the cutoff and the pilot would allow it; the payment does not
        Assert.True(Signal(await ReadManageAsync(owner, ordinary, null))); // control: an ordinary order of the same owner
        var before = await OnlineWrittenAsync();
        _hints.Clear();

        await AssertOnlineRefusedAsync(await SelfCancelAsync(owner, online, null)); // POST /manage/cancel
        await AssertOnlineRefusedAsync(await OwnerCancelAsync(owner, online), manageResource: false); // POST /reservations/{id}/cancel: the account owner's route that was open before this slice

        Assert.Equal(before, await OnlineWrittenAsync());
        Assert.Empty(_hints);
        Assert.Equal("Confirmed", await StatusAsync(online));
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(owner, ordinary, null)).StatusCode); // control: the ordinary order still cancels
        Assert.Equal("Cancelled", await StatusAsync(ordinary));
    }

    [Fact]
    public async Task An_online_order_of_a_guest_is_refused_on_manage_cancel_an_expired_session_stays_a_401_and_a_stranger_learns_nothing()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var online = await OnlineOrderAsync(null, PaymentOption.Deposit30);
        var (ordinary, ordinaryToken) = await BookAsync(rig, "online-guest-control");
        var cookie = await ScSessionAsync(rig.Host, online);
        var ordinaryCookie = await ScSessionAsync(rig.Host, ordinary);
        using var anonymous = Https(rig.Host);
        Assert.False(Signal(await ReadManageAsync(anonymous, online, cookie)));
        Assert.True(Signal(await ReadManageAsync(anonymous, ordinary, ordinaryCookie)));
        var before = await OnlineWrittenAsync();
        _hints.Clear();

        // Not a valid caller: the answer is the one an ordinary order gives, so the payment type is never named.
        var strangerOnline = await SelfCancelAsync(anonymous, online, ordinaryCookie);
        var strangerOrdinary = await SelfCancelAsync(anonymous, ordinary, cookie);
        Assert.Equal((strangerOrdinary.StatusCode, Code(await JsonAsync(strangerOrdinary))), (strangerOnline.StatusCode, Code(await JsonAsync(strangerOnline))));
        Assert.Equal(HttpStatusCode.Unauthorized, strangerOnline.StatusCode);
        var wrongToken = await GuestCancelAsync(anonymous, online, ordinaryToken); // the guest has no booking token (the hash is random); another booking's token is no credential
        var wrongTokenOrdinary = await GuestCancelAsync(anonymous, ordinary, NewToken());
        Assert.Equal((wrongTokenOrdinary.StatusCode, Code(await JsonAsync(wrongTokenOrdinary))), (wrongToken.StatusCode, Code(await JsonAsync(wrongToken))));

        await AssertOnlineRefusedAsync(await SelfCancelAsync(anonymous, online, cookie));
        Assert.Equal(before, await OnlineWrittenAsync());
        Assert.Empty(_hints);

        // A session that has ended is a 401 first, online or not (the clock moves past its 24 hours).
        var restore = Factory.Clock.UtcNow;
        try
        {
            Factory.Clock.UtcNow = restore.AddHours(25);
            await ScRefusedAsync(await SelfCancelAsync(anonymous, online, cookie), HttpStatusCode.Unauthorized, NoSession);
        }
        finally
        {
            Factory.Clock.UtcNow = restore;
        }

        Assert.Equal(before, await OnlineWrittenAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(anonymous, ordinary, ordinaryCookie)).StatusCode); // control
    }

    [Fact]
    public async Task After_a_Manager_ends_an_online_order_both_self_cancel_paths_still_answer_409_while_an_ordinary_order_keeps_its_replay()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        using var owner = Https(rig.Host);
        var account = await CreateCustomerAsync(rig.Host, owner, "online-replay@example.com");
        var online = await OnlineOrderAsync(account, PaymentOption.Full);
        var guestOnline = await OnlineOrderAsync(null, PaymentOption.Deposit30, offset: 5, txn: "txn_guest");
        var (ordinary, _) = await BookAsync(rig, "online-replay-control");
        var guestCookie = await ScSessionAsync(rig.Host, guestOnline);
        var ordinaryCookie = await ScSessionAsync(rig.Host, ordinary);
        var manager = await Login(rig, Manager);
        foreach (var id in new[] { online, guestOnline, ordinary })
        {
            var cancelled = await StaffCancelAsync(rig.Staff, id, await VersionAsync(rig, id, manager), manager);
            Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        }

        var before = await OnlineWrittenAsync();
        await AssertOnlineRefusedAsync(await SelfCancelAsync(owner, online, null));
        await AssertOnlineRefusedAsync(await OwnerCancelAsync(owner, online), manageResource: false);
        using var anonymous = Https(rig.Host);
        await AssertOnlineRefusedAsync(await SelfCancelAsync(anonymous, guestOnline, guestCookie));
        Assert.Equal(before, await OnlineWrittenAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(anonymous, ordinary, ordinaryCookie)).StatusCode); // control: an ordinary order's replay is unchanged
    }

    [Fact]
    public async Task A_refusal_comes_before_the_unit_and_inventory_locks_while_an_ordinary_cancel_waits_on_them()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        var online = await OnlineOrderAsync(null, PaymentOption.Full);
        var (ordinary, _) = await BookAsync(rig, "online-lock-control");
        var onlineCookie = await ScSessionAsync(rig.Host, online);
        var ordinaryCookie = await ScSessionAsync(rig.Host, ordinary);
        using var anonymous = Https(rig.Host);
        var inventory = BookingAdvisoryLockKeys.ForInventory(PropertyId, DeluxeId, CheckIn);

        var attempt = BookingAdvisoryLockKeys.ForPaymentAttempt(await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "PaymentAttempts" WHERE "ReservationId" = '{online}'"""));
        var charge = BookingAdvisoryLockKeys.ForPaymentTransaction(OnlineProvider, "txn_online");

        await using var blocker = await HoldAdvisoryAsync(inventory);
        await using var attemptBlocker = await HoldAdvisoryAsync(attempt);
        await using var chargeBlocker = await HoldAdvisoryAsync(charge);
        try
        {
            await AssertOnlineRefusedAsync(await SelfCancelAsync(anonymous, online, onlineCookie).WaitAsync(Limit)); // answered while the keys are held: it never asked for them
            Assert.Equal((0, 0, 0), (await AdvisoryAsync(inventory, granted: false), await AdvisoryAsync(attempt, granted: false), await AdvisoryAsync(charge, granted: false))); // the payment's attempt and charge locks included

            var waiting = SelfCancelAsync(anonymous, ordinary, ordinaryCookie);
            await WaitForWaitersAsync(inventory, 1); // control: an ordinary cancel does wait on that very key
            Assert.False(waiting.IsCompleted);
            await ReleaseAsync(blocker, inventory);
            Assert.Equal(HttpStatusCode.NoContent, (await waiting.WaitAsync(Limit)).StatusCode);
        }
        finally
        {
            await ReleaseAsync(blocker, inventory);
            await ReleaseAsync(attemptBlocker, attempt);
            await ReleaseAsync(chargeBlocker, charge);
        }
    }

    [Fact]
    public async Task A_cash_payment_or_a_pay_at_property_order_is_not_an_online_order_and_keeps_its_self_cancel()
    {
        using var rig = await StartAsync(cancellationPilot: true, selfCancelPilot: true);
        using var anonymous = Https(rig.Host);
        var (paid, _) = await BookAsync(rig, "online-cash-control");
        var cookie = await ScSessionAsync(rig.Host, paid);
        // A folio Payment from the desk (a standalone cash payment): a ledger row, but no payment attempt links this order.
        await PostFolioAsync(rig, paid, FolioEntryKind.Payment, 500_000m, "cash:control");

        Assert.True(Signal(await JsonAsync(await GetManageAsync(anonymous, paid, cookie))));
        Assert.Equal(HttpStatusCode.NoContent, (await SelfCancelAsync(anonymous, paid, cookie)).StatusCode);
    }
}
