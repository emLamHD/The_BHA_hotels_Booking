using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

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
