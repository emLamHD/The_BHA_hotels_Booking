using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR15A (S2 §4.5, T-H1): the hold a payment attempt points at is internal, so the three public Hold routes must refuse it even to a caller whose credential would otherwise work (the hold's own guest token, or the
/// account that owns it). The attempt row is inserted with SQL because no real attempt owns a hold that a public credential can reach: that is exactly the situation the guard defends in depth. A control hold of the same owner, with no attempt,
/// must behave as before. Without the guard these tests are RED (the guarded hold answers 200/201); with it they are GREEN.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentAttemptHoldGuardTests(PostgreSqlWebApplicationFactory factory) : DirectReservationTestSupport(factory)
{
    private const string AccountEmail = "attempt-guard@example.com";

    [Theory]
    [InlineData("read", false)]
    [InlineData("confirm", false)]
    [InlineData("cancel", false)]
    [InlineData("read", true)]
    [InlineData("confirm", true)]
    [InlineData("cancel", true)]
    public async Task A_hold_with_a_payment_attempt_is_refused_by_the_public_route_to_its_own_owner_and_a_control_hold_still_works(string route, bool ownerIsAccount)
    {
        await SeedAsync();
        using var host = Host(enableDirect: false, settings: ("Authentication:RateLimiting:LoginPermitLimit", "1000"));
        using var client = host.CreateClient();
        if (ownerIsAccount)
        {
            await CreateCustomerAsync(host, client, AccountEmail);
        }

        var guarded = await CreateHoldAsync(client, "guard-a", startOffset: 3);
        var control = await CreateHoldAsync(client, "guard-b", startOffset: 6);
        await AttachAttemptAsync(guarded.HoldId);
        var before = await StateAsync();

        var refused = await CallAsync(client, route, guarded);
        var unknown = await CallAsync(client, route, guarded with { HoldId = Guid.NewGuid() });

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        var refusedBody = await JsonAsync(refused);
        Assert.Equal("hold.not-found", Code(refusedBody));
        // The refusal is the very answer of a hold that does not exist: nothing tells the caller the hold is an attempt's.
        Assert.Equal(Flatten(await JsonAsync(unknown)), Flatten(refusedBody));
        Assert.Equal(before, await StateAsync());

        var allowed = await CallAsync(client, route, control);
        Assert.Equal(route == "confirm" ? HttpStatusCode.Created : HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Confirming_again_a_hold_that_has_a_reservation_and_a_payment_attempt_does_not_replay_the_reservation()
    {
        await SeedAsync();
        using var client = Host(enableDirect: false).CreateClient();
        var hold = await CreateHoldAsync(client, "guard-replay-confirm");
        Assert.Equal(HttpStatusCode.Created, (await CallAsync(client, "confirm", hold)).StatusCode);
        await AttachAttemptAsync(hold.HoldId);
        var before = await StateAsync();

        var again = await CallAsync(client, "confirm", hold);

        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.DoesNotContain("confirmationNumber", await again.Content.ReadAsStringAsync());
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task Cancelling_again_a_cancelled_hold_that_has_a_payment_attempt_does_not_replay_the_hold()
    {
        await SeedAsync();
        using var client = Host(enableDirect: false).CreateClient();
        var hold = await CreateHoldAsync(client, "guard-replay-cancel");
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(client, "cancel", hold)).StatusCode);
        await AttachAttemptAsync(hold.HoldId);
        var before = await StateAsync();

        var again = await CallAsync(client, "cancel", hold);

        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal(before, await StateAsync());
    }

    /// <summary>
    /// The confirm store's backstop for a lost insert race (IX_Reservations_SourceHoldId): it rolls back, reloads and replays what committed. The competing confirm commits at the first save of the confirm under test (a real unique violation, nothing
    /// faked), so the main path has already passed its guard when the recovery runs. For a normal hold the recovery still replays (200, the competitor's reservation); once the hold is an attempt's by then, the recovery must ask the guard again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_confirm_that_loses_the_reservation_insert_race_replays_for_a_normal_hold_and_is_refused_for_the_hold_of_an_attempt(bool holdBecomesAnAttemptsHold)
    {
        await SeedAsync();
        var competitor = new CompetingConfirm(Factory, FixedUtc);
        using var host = Host(enableDirect: false, configure: builder => builder.ConfigureServices(services =>
            services.AddScoped(_ => new TheBhaDbContext(new DbContextOptionsBuilder<TheBhaDbContext>().UseNpgsql(Factory.ConnectionString).AddInterceptors(competitor).Options))));
        using var client = host.CreateClient();
        var hold = await CreateHoldAsync(client, "guard-recovery");
        competitor.Arm(hold.HoldId, holdBecomesAnAttemptsHold ? () => AttachAttemptAsync(hold.HoldId) : null);

        var response = await CallAsync(client, "confirm", hold).WaitAsync(TimeSpan.FromSeconds(60));
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(competitor.Fired, "the competing confirm did not commit, so the unique-violation recovery was not exercised");
        Assert.Equal(1, await CountAsync("Reservations")); // the competitor's: the recovery wrote nothing
        Assert.Equal(0, await CountAsync("FolioEntries"));
        Assert.Equal(0, await CountAsync("EmailOutboxEvents"));
        if (holdBecomesAnAttemptsHold)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("hold.not-found", Code(JsonDocument.Parse(body).RootElement));
            Assert.DoesNotContain("confirmationNumber", body);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("confirmationNumber", body);
        }
    }

    /// <summary>Commits a confirm of the armed hold from another connection the moment the confirm under test first saves a Reservation (before it has written anything of its own), then optionally makes the hold an attempt's.</summary>
    private sealed class CompetingConfirm(PostgreSqlWebApplicationFactory factory, DateTimeOffset now) : SaveChangesInterceptor
    {
        private Guid _holdId;
        private Func<Task>? _then;
        private int _fired;

        public bool Fired => _fired == 2;

        public void Arm(Guid holdId, Func<Task>? then)
        {
            _then = then;
            _holdId = holdId;
            Interlocked.Exchange(ref _fired, 0);
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_holdId != Guid.Empty && eventData.Context!.ChangeTracker.Entries<Reservation>().Any(entry => entry.State == EntityState.Added) && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                await using var context = factory.CreateDbContext();
                var hold = await context.InventoryHolds.Include(item => item.Items).ThenInclude(item => item.Nights).Include(item => item.PromotionApplication).SingleAsync(item => item.Id == _holdId, cancellationToken);
                var reservationId = Guid.NewGuid();
                context.Reservations.Add(hold.Confirm(reservationId, ConfirmationNumberGenerator.Generate(reservationId), now));
                await context.SaveChangesAsync(cancellationToken);
                if (_then is not null)
                {
                    await _then();
                }

                Interlocked.Exchange(ref _fired, 2);
            }

            return result;
        }
    }

    private sealed record HoldRef(Guid HoldId, string? Token);

    private async Task<HoldRef> CreateHoldAsync(HttpClient client, string key, int startOffset = 3)
    {
        var response = await PostHoldAsync(client, key, HoldBody(startOffset: startOffset));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await JsonAsync(response);
        return new HoldRef(body.GetProperty("holdId").GetGuid(), body.GetProperty("guestAccessToken").GetString());
    }

    private static async Task<HttpResponseMessage> CallAsync(HttpClient client, string route, HoldRef hold)
    {
        var read = route == "read";
        var path = route switch
        {
            "read" => $"/api/v1/booking-holds/{hold.HoldId}",
            _ => $"/api/v1/booking-holds/{hold.HoldId}/{route}"
        };
        using var request = new HttpRequestMessage(read ? HttpMethod.Get : HttpMethod.Post, path);
        if (hold.Token is not null)
        {
            request.Headers.Add("X-Booking-Access-Token", hold.Token);
        }

        if (!read)
        {
            var csrf = (await (await client.GetAsync("/api/v1/auth/csrf")).Content.ReadFromJsonAsync<Csrf>())!;
            request.Headers.Add(csrf.HeaderName, csrf.Token);
        }

        return await client.SendAsync(request);
    }

    /// <summary>One attempt for the hold, as a row (the shape PR14B's constraints accept): owned by a hash nobody holds, so only the guard can keep the hold's own owner out.</summary>
    private Task AttachAttemptAsync(Guid holdId) => ExecuteAsync(
        $"""
        INSERT INTO "PaymentAttempts" ("Id","PropertyId","HoldId","ReservationId","CustomerAccountId","GuestAccessTokenHash","ScopeHash","KeyHash","RequestFingerprint","Option","CurrencyCode","TotalAmount","PayableAmount","RulesVersion","Provider","ProviderReference","ProviderSessionRef","Status","ObservedPaidTotal","ObservedAtUtc","ExpiresAtUtc","CreatedAtUtc","UpdatedAtUtc","Version")
        SELECT gen_random_uuid(), h."PropertyId", h."Id", NULL, NULL, repeat('b', 64), repeat('5', 64), repeat('a', 64), repeat('f', 64), 'Full', 'VND', h."TotalAmount"::bigint, h."TotalAmount"::bigint, 1, 'fake', 'ref-' || h."Id", NULL, 'Initiated', NULL, NULL, h."CreatedAtUtc" + INTERVAL '15 minutes', h."CreatedAtUtc", h."CreatedAtUtc", 0
        FROM "InventoryHolds" h WHERE h."Id" = '{holdId}'
        """);

    private async Task<string> StateAsync() =>
        await FootprintAsync() + ", HoldStatuses=" + await ScalarAsync<string>("""SELECT string_agg("Status" || ':' || "ExpiresAtUtc"::text, ',' ORDER BY "Id") AS "Value" FROM "InventoryHolds" """);

    private static string Flatten(JsonElement body) =>
        string.Join('|', body.EnumerateObject().Where(property => property.Name is not ("instance" or "traceId")).Select(property => $"{property.Name}={property.Value}"));
}
