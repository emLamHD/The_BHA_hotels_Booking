using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR15C1: the two HTTP routes of a payment attempt through the real host, on PostgreSQL. This part is the wire contract of C1 (gates, credentials, CORS, no-store, rate limit, problem codes, logs); the session part of C2
/// (create, replay, recovery) is in <c>PaymentAttemptSessionHttpTests.cs</c>. GET reads an attempt that the B2 core created as a fixture. Covers the wire contract, owners and credentials, the gates, CSRF, CORS, no-store, the rate limit, the problem codes and that no secret reaches a log. Synthetic data only.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed partial class PaymentAttemptHttpTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string Route = "/api/v1/payment-attempts";
    private const string CustomerOrigin = "https://customer.example";
    private static readonly string[] PublicFields = ["attemptId", "checkoutUrl", "currencyCode", "expiresAtUtc", "payableAmount", "status", "totalAmount"];
    private static readonly string[] ReadFields = [.. PublicFields.Append("serverTimeUtc").Order()]; // the GET alone

    private WebApplicationFactory<Program> PayHost(Action<IWebHostBuilder>? configure = null, bool realLimit = false, params (string Key, string Value)[] settings) =>
        Host(
            enableDirect: false,
            builder =>
            {
                if (!realLimit)
                {
                    builder.UseSetting("Booking:OnlinePayment:RateLimiting:PermitLimit", "100000");
                }

                builder.UseSetting("Cors:AllowedOrigins:0", CustomerOrigin);
                configure?.Invoke(builder);
            },
            settings);

    private static Dictionary<string, object?> Body(
        int offset = 3, string option = "Full", Guid? roomType = null, string email = ContactEmail, string? total = null, string? payable = null, int adults = 1)
    {
        var req = Req(offset, option == "Deposit30" ? TheBha.Domain.Payments.PaymentOption.Deposit30 : TheBha.Domain.Payments.PaymentOption.Full, roomType, email);
        return new Dictionary<string, object?>
        {
            ["propertyId"] = PropertyId,
            ["roomTypeId"] = req.RoomTypeId,
            ["ratePlanId"] = RatePlanId,
            ["checkIn"] = req.CheckIn.ToString("yyyy-MM-dd"),
            ["checkOut"] = req.CheckOut.ToString("yyyy-MM-dd"),
            ["adults"] = adults,
            ["children"] = 0,
            ["rooms"] = 1,
            ["fullName"] = "Guest Name",
            ["email"] = email,
            ["phone"] = "+84 123 4567",
            ["option"] = option,
            ["expectedTotalAmount"] = total ?? req.ExpectedTotalAmount.ToString(),
            ["expectedPayableAmount"] = payable ?? req.ExpectedPayableAmount.ToString()
        };
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, object? body, string? key, string? token, bool csrf = true, Action<HttpRequestMessage>? tweak = null, string? rawJson = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = rawJson is null ? JsonContent.Create(body) : new StringContent(rawJson, Encoding.UTF8, "application/json")
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        if (token is not null)
        {
            request.Headers.Add("X-Payment-Attempt-Token", token);
        }

        if (csrf)
        {
            var pair = (await client.GetFromJsonAsync<Csrf>("/api/v1/auth/csrf", cancellationToken))!;
            request.Headers.Add(pair.HeaderName, pair.Token);
        }

        tweak?.Invoke(request);
        return await client.SendAsync(request, cancellationToken);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string id, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Route}/{id}");
        if (token is not null)
        {
            request.Headers.Add("X-Payment-Attempt-Token", token);
        }

        return await client.SendAsync(request);
    }

    private static void AssertNoStore(HttpResponseMessage response) =>
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty);

    private static async Task<(HttpStatusCode Status, string Code)> ProblemAsync(HttpResponseMessage response)
    {
        var problem = await JsonAsync(response);
        return (response.StatusCode, Code(problem));
    }

    private async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code, string? written = null)
    {
        Assert.Equal((status, code), await ProblemAsync(response));
        AssertNoStore(response);
        if (written is not null)
        {
            Assert.Equal(written, await WrittenAsync());
        }
    }

    private static readonly (string Name, string Value)[] Allowed = [("Booking:OnlinePayment:PropertyIds:0", "10000000-0000-0000-0000-000000000001")];

    /// <summary>One attempt made by the B2 core (a fixture: nothing over HTTP can create one in this slice).</summary>
    private async Task<Guid> FixtureAsync(string token, string key = "", int offset = 3, string email = ContactEmail) =>
        (await CreateAsync(Req(offset, email: email), key.Length == 0 ? NewKey() : key, token)).Attempt!.AttemptId;

    [Fact]
    public async Task The_owner_reads_the_attempt_with_only_the_public_fields_and_money_as_strings_and_the_read_writes_nothing()
    {
        await SeedAsync();
        var token = NewToken();
        var id = (await CreateAsync(Req(option: TheBha.Domain.Payments.PaymentOption.Deposit30), NewKey(), token)).Attempt!.AttemptId;
        using var host = PayHost();
        using var client = host.CreateClient();
        var written = await WrittenAsync();

        var read = await GetAsync(client, id.ToString(), token);

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        AssertNoStore(read);
        var raw = await read.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(raw).RootElement;
        Assert.Equal(ReadFields, json.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.Equal(Factory.Clock.UtcNow, json.GetProperty("serverTimeUtc").GetDateTimeOffset());
        Assert.Equal((id, "Initiated", "VND", "1500000", "450000", JsonValueKind.Null), (json.GetProperty("attemptId").GetGuid(), json.GetProperty("status").GetString(),
            json.GetProperty("currencyCode").GetString(), json.GetProperty("totalAmount").GetString(), json.GetProperty("payableAmount").GetString(), json.GetProperty("checkoutUrl").ValueKind));
        Assert.Equal(FixedUtc.AddMinutes(15), json.GetProperty("expiresAtUtc").GetDateTimeOffset());
        Assert.DoesNotContain(FakeProvider, raw);
        Assert.DoesNotContain("bha_", raw);
        Assert.DoesNotContain(token, raw);
        Assert.Equal(written, await WrittenAsync());

        // The id in the URL parses like any GUID (any case) and still has to pass the owner check.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, id.ToString().ToUpperInvariant(), token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(client, id.ToString().ToUpperInvariant(), NewToken())).StatusCode);
    }

    [Fact]
    public async Task Every_other_caller_of_the_read_gets_one_identical_404_and_a_guest_loses_it_after_24_hours()
    {
        await SeedAsync();
        var token = NewToken();
        var id = (await FixtureAsync(token)).ToString();
        using var host = PayHost();
        using var client = host.CreateClient();

        var bodies = new List<string>();
        foreach (var response in new[]
                 {
                     await GetAsync(client, id, null), await GetAsync(client, id, NewToken()), await GetAsync(client, id, "not-a-token"), await GetAsync(client, Guid.NewGuid().ToString(), token),
                     await GetAsync(client, "not-a-guid", token), await GetAsync(client, Guid.Empty.ToString(), token)
                 })
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            AssertNoStore(response);
            var problem = await JsonAsync(response);
            bodies.Add($"{problem.GetProperty("title")}|{problem.GetProperty("detail")}|{problem.GetProperty("status")}|{Code(problem)}");
        }

        Assert.Single(bodies.Distinct());
        Assert.EndsWith("payment.attempt-not-found", bodies[0]);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, id, token)).StatusCode);
        Factory.Clock.UtcNow = FixedUtc.AddHours(24); // the guest window has closed
        Assert.Equal(bodies[0], await NotFoundBodyAsync(await GetAsync(client, id, token)));
    }

    private static async Task<string> NotFoundBodyAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await JsonAsync(response);
        return $"{problem.GetProperty("title")}|{problem.GetProperty("detail")}|{problem.GetProperty("status")}|{Code(problem)}";
    }

    [Fact]
    public async Task A_customer_session_reads_its_own_attempt_and_a_bad_session_or_a_mixed_credential_is_refused_not_downgraded_to_a_guest()
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var account = host.CreateClient();
        var owner = await CreateCustomerAsync(host, account, "owner@example.com");
        var id = (await CreateAsync(Req(), NewKey(), null, Account(owner))).Attempt!.AttemptId.ToString();
        using var anonymous = host.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(account, id, null)).StatusCode);
        await AssertRefusedAsync(await GetAsync(anonymous, id, null), HttpStatusCode.NotFound, "payment.attempt-not-found");
        await AssertRefusedAsync(await GetAsync(account, id, NewToken()), HttpStatusCode.NotFound, "payment.attempt-not-found");
        using var other = host.CreateClient();
        await CreateCustomerAsync(host, other, "someone-else@example.com");
        await AssertRefusedAsync(await GetAsync(other, id, null), HttpStatusCode.NotFound, "payment.attempt-not-found");

        var written = await WrittenAsync();
        await AssertRefusedAsync(await PostAsync(account, Body(offset: 6), NewKey(), NewToken()), HttpStatusCode.BadRequest, "validation.guest-token-with-session", written);
        await AssertRefusedAsync(
            await PostAsync(anonymous, Body(offset: 6), NewKey(), NewToken(), tweak: request => request.Headers.Add("Cookie", ".TheBha.Customer=junk")), HttpStatusCode.Unauthorized, "auth.session-invalid", written);
        using var read = new HttpRequestMessage(HttpMethod.Get, $"{Route}/{id}");
        read.Headers.Add("Cookie", ".TheBha.Customer=junk");
        await AssertRefusedAsync(await anonymous.SendAsync(read), HttpStatusCode.Unauthorized, "auth.session-invalid");
    }

    [Fact]
    public async Task Credentials_are_one_header_each_and_nothing_else_is_a_credential()
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();
        var token = NewToken();
        var written = await WrittenAsync();

        await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), token, tweak: r => r.Headers.Add("Idempotency-Key", NewKey())), HttpStatusCode.BadRequest, "validation.idempotency-key-invalid", written);
        await AssertRefusedAsync(await PostAsync(client, Body(), $"{NewKey()},{NewKey()}", token), HttpStatusCode.BadRequest, "validation.idempotency-key-invalid", written);
        await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), token, tweak: r => r.Headers.Add("X-Payment-Attempt-Token", NewToken())), HttpStatusCode.BadRequest, "validation.attempt-token-invalid", written);
        await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), $"{token},{NewToken()}"), HttpStatusCode.BadRequest, "validation.attempt-token-invalid", written);
        await AssertRefusedAsync(await PostAsync(client, Body(), null, token), HttpStatusCode.BadRequest, "validation.idempotency-key-invalid", written);
        await AssertRefusedAsync(await PostAsync(client, Body(), NewKey().ToUpperInvariant(), token), HttpStatusCode.BadRequest, "validation.idempotency-key-invalid", written);
        await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), null), HttpStatusCode.Unauthorized, "payment.credential-invalid", written);
        await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), "AAAA"), HttpStatusCode.Unauthorized, "payment.credential-invalid", written);

        // The Direct and Hold credential header, the URL and the body are not credentials of this route.
        await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), null, tweak: r => r.Headers.Add("X-Booking-Access-Token", token)), HttpStatusCode.Unauthorized, "payment.credential-invalid", written);
        await AssertRefusedAsync(
            await PostAsync(client, Body(), NewKey(), null, tweak: r => r.RequestUri = new Uri($"{Route}?token={token}&X-Payment-Attempt-Token={token}", UriKind.Relative)), HttpStatusCode.Unauthorized, "payment.credential-invalid", written);
        var withToken = Body();
        withToken["token"] = token;
        await AssertRefusedAsync(await PostAsync(client, withToken, NewKey(), token), HttpStatusCode.BadRequest, "validation.body-invalid", written);

        var id = (await FixtureAsync(token)).ToString();
        await AssertRefusedAsync(
            await SendGetAsync(client, id, r => { r.Headers.Add("X-Payment-Attempt-Token", token); r.Headers.Add("X-Payment-Attempt-Token", token); }),
            HttpStatusCode.BadRequest, "validation.attempt-token-invalid");
        await AssertRefusedAsync(await SendGetAsync(client, id, r => r.Headers.Add("X-Booking-Access-Token", token)), HttpStatusCode.NotFound, "payment.attempt-not-found");
        await AssertRefusedAsync(await SendGetAsync(client, $"{id}?token={token}", _ => { }), HttpStatusCode.NotFound, "payment.attempt-not-found");
    }

    private static async Task<HttpResponseMessage> SendGetAsync(HttpClient client, string idAndQuery, Action<HttpRequestMessage> tweak)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Route}/{idAndQuery}");
        tweak(request);
        return await client.SendAsync(request);
    }

    [Theory]
    [InlineData("""{"propertyId":"10000000-0000-0000-0000-000000000001","expectedTotalAmount":1500000}""")]
    [InlineData("""{"adults":"one"}""")]
    [InlineData("""{"checkIn":"not a date"}""")]
    [InlineData("""{"propertyId":""")]
    [InlineData("""["x"]""")]
    [InlineData("null")]
    public async Task An_unreadable_body_is_a_400_without_framework_type_or_path_text_and_writes_nothing(string rawJson)
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();
        var written = await WrittenAsync();

        var response = await PostAsync(client, null, NewKey(), NewToken(), rawJson: rawJson);

        await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "validation.body-invalid", written);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("System.", text);
        Assert.DoesNotContain("$.", text);
        Assert.DoesNotContain("errors", text);
        Assert.DoesNotContain("Path:", text);
    }

    [Theory]
    [InlineData("01", "validation.expected-amounts-invalid")]
    [InlineData("-5", "validation.expected-amounts-invalid")]
    [InlineData("+5", "validation.expected-amounts-invalid")]
    [InlineData("1,500,000", "validation.expected-amounts-invalid")]
    [InlineData("1500000.0", "validation.expected-amounts-invalid")]
    [InlineData(" 1500000", "validation.expected-amounts-invalid")]
    [InlineData("1_500_000", "validation.expected-amounts-invalid")]
    [InlineData("", "validation.expected-amounts-invalid")]
    [InlineData("0", "validation.expected-amounts-invalid")]
    [InlineData("10000000000000000", "validation.expected-amounts-invalid")]
    [InlineData("１５００００００", "validation.expected-amounts-invalid")]
    public async Task Money_must_be_plain_digits_inside_the_supported_range(string amount, string code)
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();
        var written = await WrittenAsync();

        await AssertRefusedAsync(await PostAsync(client, Body(total: amount), NewKey(), NewToken()), HttpStatusCode.BadRequest, code, written);
        await AssertRefusedAsync(await PostAsync(client, Body(payable: amount), NewKey(), NewToken()), HttpStatusCode.BadRequest, code, written);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("FULL")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("Full,Deposit30")]
    [InlineData("Deposit")]
    [InlineData("")]
    public async Task The_option_is_one_of_the_two_exact_names(string option)
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();
        var written = await WrittenAsync();

        await AssertRefusedAsync(await PostAsync(client, Body(option: option), NewKey(), NewToken()), HttpStatusCode.BadRequest, "validation.option-invalid", written);
        var missing = Body();
        missing.Remove("option");
        await AssertRefusedAsync(await PostAsync(client, missing, NewKey(), NewToken()), HttpStatusCode.BadRequest, "validation.option-invalid", written);
    }

    [Theory]
    [InlineData("adults", 0, "validation.adults-required")]
    [InlineData("rooms", 0, "validation.rooms-required")]
    [InlineData("children", -1, "validation.children-negative")]
    public async Task The_field_rules_of_the_core_keep_their_stable_codes(string field, int value, string code)
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();
        var body = Body();
        body[field] = value;

        await AssertRefusedAsync(await PostAsync(client, body, NewKey(), NewToken()), HttpStatusCode.BadRequest, code, await WrittenAsync());
        body = Body(email: "not-an-email");
        await AssertRefusedAsync(await PostAsync(client, body, NewKey(), NewToken()), HttpStatusCode.BadRequest, "validation.email-invalid", await WrittenAsync());
    }

    [Fact]
    public async Task The_gates_decide_in_order_default_to_off_and_without_a_capability_a_request_that_passes_them_is_refused_with_nothing_held()
    {
        await SeedAsync();
        var token = NewToken();
        var key = NewKey();
        await FixtureAsync(token, key); // an Initiated attempt (no session yet) exists for this exact key, owner and body: with no capability it cannot be continued either
        var written = await WrittenAsync();

        // Runtime default: no allowlist.
        using (var host = PayHost())
        {
            using var client = host.CreateClient();
            await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), NewToken()), HttpStatusCode.Conflict, "payment.online-unavailable", written);
        }

        // Direct's allowlist is not this one.
        using (var host = PayHost(settings: [("Booking:DirectCheckout:PropertyIds:0", PropertyId.ToString())]))
        {
            using var client = host.CreateClient();
            await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), NewToken()), HttpStatusCode.Conflict, "payment.online-unavailable", written);
        }

        // The global stop is checked before the allowlist, so it wins over an allowed Property and over a Property that is not allowed.
        foreach (var settings in new (string, string)[][] { [("Booking:AcceptingNewReservations", "false")], [("Booking:OnlinePayment:PropertyIds:0", PropertyId.ToString()), ("Booking:AcceptingNewReservations", "false")] })
        {
            using var host = PayHost(settings: settings);
            using var client = host.CreateClient();
            await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), NewToken()), HttpStatusCode.ServiceUnavailable, "booking.closed", written);
        }

        // Allowed Property, valid request, but no capability (the runtime default): 503 provider-unavailable with nothing held. The exact tuple of the existing Initiated attempt gets the same answer because continuing it needs the capability too
        // (a replay of an attempt that already has a session, with the gates closed, is a 200: see PaymentAttemptSessionHttpTests).
        using (var host = PayHost(settings: Allowed))
        {
            using var client = host.CreateClient();
            await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), NewToken()), HttpStatusCode.ServiceUnavailable, "payment.provider-unavailable", written);
            await AssertRefusedAsync(await PostAsync(client, Body(), key, token), HttpStatusCode.ServiceUnavailable, "payment.provider-unavailable", written);
            Assert.Equal((1, 1), ((int)await CountAsync("PaymentAttempts"), (int)await CountAsync("InventoryHolds")));
        }
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void A_bad_property_allowlist_stops_the_host_before_it_listens(string value)
    {
        var failure = Assert.ThrowsAny<Exception>(() => { using var host = PayHost(settings: [("Booking:OnlinePayment:PropertyIds:0", value)]); using var _ = host.CreateClient(); });
        Assert.Contains("Booking:OnlinePayment:PropertyIds", failure.ToString());
        var twice = Assert.ThrowsAny<Exception>(() =>
        {
            using var host = PayHost(settings: [("Booking:OnlinePayment:PropertyIds:0", PropertyId.ToString()), ("Booking:OnlinePayment:PropertyIds:1", PropertyId.ToString())]);
            using var _ = host.CreateClient();
        });
        Assert.Contains("twice", twice.ToString());
    }

    [Fact]
    public async Task A_request_without_the_antiforgery_pair_is_refused_before_anything_runs_and_writes_nothing()
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();
        var written = await WrittenAsync();

        await AssertRefusedAsync(await PostAsync(client, Body(), NewKey(), NewToken(), csrf: false), HttpStatusCode.BadRequest, "auth.csrf-invalid", written);
    }

    [Fact]
    public async Task The_preflight_lists_exactly_the_methods_and_headers_of_the_two_routes_and_other_requests_are_not_widened()
    {
        await SeedAsync();
        var token = NewToken();
        var id = await FixtureAsync(token);
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();

        // Each path advertises exactly its own method and its own headers (a browser may cache every method a path lists, so a shared list would grant the other one).
        var create = ("POST", "idempotency-key,x-payment-attempt-token,x-csrf-token,content-type", new[] { "POST" }, new[] { "content-type", "idempotency-key", "x-csrf-token", "x-payment-attempt-token" });
        var read = ("GET", "x-payment-attempt-token", new[] { "GET" }, new[] { "x-payment-attempt-token" });
        foreach (var (path, (method, requested, methods, headers)) in new[] { (Route, create), ($"{Route}/{id}", read) })
        {
            var preflight = await PreflightAsync(client, path, method, requested, CustomerOrigin);
            Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
            AssertNoStore(preflight);
            Assert.Equal(CustomerOrigin, preflight.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.Equal("true", preflight.Headers.GetValues("Access-Control-Allow-Credentials").Single());
            Assert.Equal(methods, preflight.Headers.GetValues("Access-Control-Allow-Methods").Single().Split(',').Select(value => value.Trim()).Order().ToArray());
            Assert.Equal(headers, preflight.Headers.GetValues("Access-Control-Allow-Headers").Single().Split(',').Select(value => value.Trim().ToLowerInvariant()).Order().ToArray());
            Assert.True(Grants(preflight, CustomerOrigin, method, requested));

            var foreign = await PreflightAsync(client, path, method, "content-type", "https://evil.example");
            Assert.False(foreign.Headers.Contains("Access-Control-Allow-Origin"));
            AssertNoStore(foreign);
        }

        // A real call from the Customer origin gets the credentialed answer; one with no Origin (same site) needs no CORS at all.
        using var real = new HttpRequestMessage(HttpMethod.Get, $"{Route}/{id}");
        real.Headers.Add("Origin", CustomerOrigin);
        real.Headers.Add("X-Payment-Attempt-Token", token);
        var answer = await client.SendAsync(real);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(CustomerOrigin, answer.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("true", answer.Headers.GetValues("Access-Control-Allow-Credentials").Single());
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, id.ToString(), token)).StatusCode);

        // The shared Customer policy of another route is untouched: it still allows its own header.
        Assert.Equal(
            CustomerOrigin,
            (await PreflightAsync(client, "/api/v1/reservations", "POST", "x-booking-access-token,idempotency-key", CustomerOrigin)).Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    /// <summary>What a browser checks before it sends the real request: the origin is echoed AND the method AND every requested header are listed.</summary>
    private static bool Grants(HttpResponseMessage preflight, string origin, string method, string headers)
    {
        static string[] Values(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out var found) ? found.SelectMany(value => value.Split(',')).Select(value => value.Trim()).Where(value => value.Length > 0).ToArray() : [];

        return Values(preflight, "Access-Control-Allow-Origin").Contains(origin, StringComparer.Ordinal) &&
               Values(preflight, "Access-Control-Allow-Methods").Contains(method, StringComparer.OrdinalIgnoreCase) &&
               headers.Split(',').All(header => Values(preflight, "Access-Control-Allow-Headers").Contains(header.Trim(), StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_browser_is_granted_exactly_POST_on_the_create_path_and_GET_on_the_read_path_and_nothing_else()
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();
        var create = Route;
        var read = $"{Route}/{Guid.NewGuid()}";
        const string all = "idempotency-key,x-payment-attempt-token,x-csrf-token,content-type";

        Assert.True(Grants(await PreflightAsync(client, create, "POST", all, CustomerOrigin), CustomerOrigin, "POST", all));
        Assert.True(Grants(await PreflightAsync(client, read, "GET", "x-payment-attempt-token", CustomerOrigin), CustomerOrigin, "GET", "x-payment-attempt-token"));

        // The wrong verb for the path, and any verb neither route has: asked with only content-type (a header the policy does allow), so a refusal can only come from the method.
        foreach (var (path, method) in new[]
                 {
                     (create, "GET"), (read, "POST"), (create, "DELETE"), (read, "DELETE"), (create, "PUT"), (read, "PUT"), (create, "PATCH"), (read, "PATCH"), (create, "HEAD"), (read, "HEAD")
                 })
        {
            var preflight = await PreflightAsync(client, path, method, "content-type", CustomerOrigin);
            Assert.False(Grants(preflight, CustomerOrigin, method, "content-type"), $"{method} {path} was granted: {preflight.Headers}");
            AssertNoStore(preflight);
        }

        // A header outside the list is never granted on either route, and a foreign origin is granted nothing.
        foreach (var (path, method) in new[] { (create, "POST"), (read, "GET") })
        {
            // Headers outside the path's own list (the read path does not take the create path's headers either).
            foreach (var header in path == create ? new[] { "x-booking-access-token", "authorization", "x-custom" } : new[] { "idempotency-key", "x-csrf-token", "content-type", "x-booking-access-token", "x-custom" })
            {
                Assert.False(Grants(await PreflightAsync(client, path, method, header, CustomerOrigin), CustomerOrigin, method, header), $"{header} on {method} {path}");
            }

            var foreign = await PreflightAsync(client, path, method, "content-type", "https://evil.example");
            Assert.False(foreign.Headers.Contains("Access-Control-Allow-Origin"));
            Assert.False(Grants(foreign, "https://evil.example", method, "content-type"));
        }
    }

    private static async Task<HttpResponseMessage> PreflightAsync(HttpClient client, string path, string method, string headers, string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", headers);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task The_real_limit_of_10_a_minute_answers_429_with_a_payment_code_writes_nothing_and_leaves_the_read_open()
    {
        await SeedAsync();
        var token = NewToken();
        var id = (await FixtureAsync(token)).ToString();
        using var host = PayHost(realLimit: true, settings: Allowed);
        using var client = host.CreateClient();
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, Body(adults: 0), NewKey(), token)).StatusCode);
        }

        var written = await WrittenAsync();
        var limited = await PostAsync(client, Body(offset: 6), NewKey(), NewToken());

        await AssertRefusedAsync(limited, HttpStatusCode.TooManyRequests, "payment.rate-limited", written);
        Assert.Equal((1, 1), ((int)await CountAsync("PaymentAttempts"), (int)await CountAsync("InventoryHolds")));
        for (var i = 0; i < 12; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, id, token)).StatusCode);
        }
    }

    [Fact]
    public async Task Every_answer_of_the_two_routes_is_no_store_including_routing_binding_and_method_refusals()
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();

        foreach (var response in new[]
                 {
                     await client.GetAsync(Route), await client.GetAsync($"{Route}/a/b"), await client.DeleteAsync($"{Route}/{Guid.NewGuid()}"), await GetAsync(client, "x", null),
                     await PostAsync(client, null, NewKey(), NewToken(), rawJson: "{"), await PostAsync(client, Body(), NewKey(), NewToken(), tweak: r => r.Content = new StringContent("x", Encoding.UTF8, "text/plain"))
                 })
        {
            AssertNoStore(response);
        }
    }

    [Fact]
    public async Task An_unexpected_failure_is_a_sanitized_500_and_still_no_store()
    {
        await SeedAsync();
        using var host = PayHost(builder => builder.ConfigureServices(services =>
            services.AddScoped<TheBha.Application.Payments.IPaymentAttemptRead>(_ => throw new InvalidOperationException("secret-internal-detail"))));
        using var client = host.CreateClient();

        var response = await GetAsync(client, Guid.NewGuid().ToString(), NewToken());

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        AssertNoStore(response);
        Assert.DoesNotContain("secret-internal-detail", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_openapi_document_publishes_both_routes_their_headers_money_as_strings_and_no_internal_field()
    {
        await SeedAsync();
        using var host = PayHost(settings: Allowed);
        using var client = host.CreateClient();
        var swagger = await client.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var paths = swagger.GetProperty("paths");

        var post = paths.GetProperty(Route).GetProperty("post");
        var get = paths.GetProperty($"{Route}/{{attemptId}}").GetProperty("get");
        string[] Headers(JsonElement operation) => operation.GetProperty("parameters").EnumerateArray().Where(p => p.GetProperty("in").GetString() == "header").Select(p => p.GetProperty("name").GetString()!).Order().ToArray();
        Assert.Equal(["Idempotency-Key", "X-CSRF-TOKEN", "X-Payment-Attempt-Token"], Headers(post));
        Assert.Equal(["X-Payment-Attempt-Token"], Headers(get));
        Assert.Equal(["200", "201", "400", "401", "404", "409", "429", "503"], post.GetProperty("responses").EnumerateObject().Select(response => response.Name).Order().ToArray());
        Assert.Equal(["200", "400", "401", "404"], get.GetProperty("responses").EnumerateObject().Select(response => response.Name).Order().ToArray());
        Assert.Contains("payment.rate-limited", post.GetProperty("responses").GetProperty("429").GetProperty("description").GetString());
        var created = post.GetProperty("responses").GetProperty("201");
        Assert.Equal("string", created.GetProperty("headers").GetProperty("Location").GetProperty("schema").GetProperty("type").GetString());
        Assert.Contains("PaymentAttemptDto", created.GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString());
        Assert.Contains("PaymentAttemptDto", post.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString());

        var schemas = swagger.GetProperty("components").GetProperty("schemas");
        var request = schemas.GetProperty("CreatePaymentAttemptApiRequest").GetProperty("properties");
        Assert.Equal(["string", "string", "string"], new[] { "option", "expectedTotalAmount", "expectedPayableAmount" }.Select(name => request.GetProperty(name).GetProperty("type").GetString()!).ToArray());
        var dto = schemas.GetProperty("PaymentAttemptDto").GetProperty("properties");
        Assert.Equal(PublicFields, dto.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.EndsWith("/PaymentAttemptReadDto", get.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString());
        Assert.Equal(ReadFields, schemas.GetProperty("PaymentAttemptReadDto").GetProperty("properties").EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.True(dto.GetProperty("checkoutUrl").GetProperty("nullable").GetBoolean()); // null whenever no session can be paid
        Assert.Equal(["string", "string"], new[] { "totalAmount", "payableAmount" }.Select(name => dto.GetProperty(name).GetProperty("type").GetString()!).ToArray());
        Assert.Equal("uuid", get.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("in").GetString() == "path").GetProperty("schema").GetProperty("format").GetString());
    }

    [Fact]
    public async Task Neither_the_guest_token_nor_the_idempotency_key_reaches_any_log_on_any_path()
    {
        await SeedAsync();
        var logs = new CapturingLoggerProvider();
        using var host = PayHost(builder => builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)), settings: Allowed);
        using var client = host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        await FixtureAsync(token, key);
        await PostAsync(client, Body(), key, token);
        await PostAsync(client, Body(option: "Deposit30"), key, token);
        await PostAsync(client, Body(), key, token, csrf: false);
        await PostAsync(client, Body(adults: 0), key, token);
        await PostAsync(client, null, key, token, rawJson: "{");
        await PostAsync(client, Body(), key, $"{token},{token}");
        await GetAsync(client, Guid.NewGuid().ToString(), token);
        await GetAsync(client, "x", $"{token},{token}");

        Assert.NotEmpty(logs.Messages);
        Assert.DoesNotContain(logs.Messages, message => message.Contains(token, StringComparison.Ordinal) || message.Contains(key, StringComparison.Ordinal));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => [.. _messages];

        public ILogger CreateLogger(string categoryName) => new Capture(_messages);

        public void Dispose()
        {
        }

        private sealed class Capture(System.Collections.Concurrent.ConcurrentQueue<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                sink.Enqueue($"{formatter(state, exception)} {exception} {string.Join(' ', (state as IEnumerable<KeyValuePair<string, object?>>)?.Select(pair => $"{pair.Key}={pair.Value}") ?? [])}");
        }
    }
}
