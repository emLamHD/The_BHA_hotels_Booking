using System.Net;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TheBha.Api.Authentication;
using TheBha.Api.Controllers;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR13D0: the browser half of <c>POST …/folio/cash-payments</c>. The Admin UI calls it across origins (direct mode) with the <c>Idempotency-Key</c> request header, which the shared Staff write policy
/// does not allow, so a browser would refuse the request before the server saw it. These tests send real preflights to the real API host (a partial of <see cref="ReservationCheckInTests"/>: its rig, logins and fingerprint).
/// CORS authorizes nothing: the Staff write boundary, the gates and the idempotency contract are covered by <c>StaffCashPaymentWriteTests</c>.
/// </summary>
public sealed partial class ReservationCheckInTests
{
    private const string CashCorsHeaders = "content-type, idempotency-key";

    private static HttpRequestMessage CashPreflight(string path, string origin, string method, string headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", method);
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", headers);
        return request;
    }

    private static string[] CorsList(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? [.. values.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))] : [];

    /// <summary>A browser lets a preflight through only when the allow-origin matches and every requested method and header is listed.</summary>
    private static bool BrowserWouldSend(HttpResponseMessage response, string origin, string method, string headers) =>
        response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowedOrigin) && allowedOrigin.Contains(origin) &&
        CorsList(response, "Access-Control-Allow-Methods").Contains(method, StringComparer.OrdinalIgnoreCase) &&
        headers.Split(',', StringSplitOptions.TrimEntries).All(header => CorsList(response, "Access-Control-Allow-Headers").Contains(header, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public async Task The_Admin_origin_may_send_the_Idempotency_Key_header_to_the_cash_payment_route_and_to_no_other_Staff_route()
    {
        using var rig = await StartAsync();
        var (id, _) = await BookAsync(rig, "cors-book");
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var cash = CashUrl(PropertyId, id);
        var before = await WrittenStateAsync();
        _hints.Clear();

        // the preflight a browser sends: allowed, with exactly the two headers, POST and credentials, and the origin echoed
        var allowed = await client.SendAsync(CashPreflight(cash, AdminOrigin, "POST", CashCorsHeaders));
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
        Assert.Equal(AdminOrigin, Assert.Single(allowed.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("true", Assert.Single(allowed.Headers.GetValues("Access-Control-Allow-Credentials")));
        Assert.Equal(["POST"], CorsList(allowed, "Access-Control-Allow-Methods"));
        Assert.Equal(["content-type", "idempotency-key"], CorsList(allowed, "Access-Control-Allow-Headers").Select(header => header.ToLowerInvariant()).Order(StringComparer.Ordinal).ToArray());
        Assert.True(BrowserWouldSend(allowed, AdminOrigin, "POST", CashCorsHeaders));

        // header names are case-insensitive, and the first (Content-Type only) request is allowed too
        Assert.True(BrowserWouldSend(await client.SendAsync(CashPreflight(cash, AdminOrigin, "POST", "Content-Type, IDEMPOTENCY-KEY")), AdminOrigin, "POST", "Content-Type, IDEMPOTENCY-KEY"));
        Assert.True(BrowserWouldSend(await client.SendAsync(CashPreflight(cash, AdminOrigin, "POST", "content-type")), AdminOrigin, "POST", "content-type"));

        // not granted: another origin, another method, and any header outside the two
        Assert.False((await client.SendAsync(CashPreflight(cash, "https://evil.example", "POST", CashCorsHeaders))).Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False((await client.SendAsync(CashPreflight(cash, "http://localhost:3001", "POST", CashCorsHeaders))).Headers.Contains("Access-Control-Allow-Origin")); // the allowlist is HTTPS origins only
        foreach (var method in new[] { "GET", "PUT", "PATCH", "DELETE" })
        {
            var refused = await client.SendAsync(CashPreflight(cash, AdminOrigin, method, CashCorsHeaders));
            Assert.False(BrowserWouldSend(refused, AdminOrigin, method, CashCorsHeaders), method);
            Assert.DoesNotContain(method, CorsList(refused, "Access-Control-Allow-Methods"), StringComparer.OrdinalIgnoreCase);
        }

        foreach (var extra in new[] { "content-type, idempotency-key, x-evil", "content-type, idempotency-key, authorization", "content-type, idempotency-key, x-admin-correlation-id", "idempotency-key, x-evil" })
        {
            var refused = await client.SendAsync(CashPreflight(cash, AdminOrigin, "POST", extra));
            Assert.False(BrowserWouldSend(refused, AdminOrigin, "POST", extra), extra);
            // the server may still list what it allows; it never lists the extra header, so the browser refuses
            Assert.All(CorsList(refused, "Access-Control-Allow-Headers"), header => Assert.Contains(header.ToLowerInvariant(), new[] { "content-type", "idempotency-key" }));
        }

        // a route on the shared Staff write policy still does not allow it (Content-Type still is), and the GET balance route stays GET-only
        var shared = $"/api/admin/v1/properties/{PropertyId}/arrival-requests/{Guid.NewGuid()}/decision";
        Assert.False(BrowserWouldSend(await client.SendAsync(CashPreflight(shared, AdminOrigin, "POST", CashCorsHeaders)), AdminOrigin, "POST", CashCorsHeaders));
        Assert.DoesNotContain("idempotency-key", CorsList(await client.SendAsync(CashPreflight(shared, AdminOrigin, "POST", CashCorsHeaders)), "Access-Control-Allow-Headers"), StringComparer.OrdinalIgnoreCase);
        Assert.True(BrowserWouldSend(await client.SendAsync(CashPreflight(shared, AdminOrigin, "POST", "content-type")), AdminOrigin, "POST", "content-type"));
        var balance = $"/api/admin/v1/properties/{PropertyId}/reservations/{id}/folio/balance";
        Assert.False(BrowserWouldSend(await client.SendAsync(CashPreflight(balance, AdminOrigin, "GET", CashCorsHeaders)), AdminOrigin, "GET", CashCorsHeaders));
        Assert.False(BrowserWouldSend(await client.SendAsync(CashPreflight(balance, AdminOrigin, "POST", "content-type")), AdminOrigin, "POST", "content-type"));

        // a preflight is not a request: nothing was written, no hint was sent
        Assert.Equal(before, await WrittenStateAsync());
        Assert.Equal(0, await PaymentsAsync(id));
        Assert.Empty(_hints);

        // and the real POST that follows is still the Staff write: the answer carries the CORS headers the browser needs to read it
        var manager = await LoginOnAsync(client, Manager);
        var created = await client.SendAsync(CashReq(PropertyId, id, manager, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(AdminOrigin, Assert.Single(created.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("true", Assert.Single(created.Headers.GetValues("Access-Control-Allow-Credentials")));
        Assert.Equal(1, await PaymentsAsync(id));
    }

    [Fact]
    public async Task Only_the_cash_payment_endpoint_carries_the_new_policy_and_every_other_Staff_write_keeps_the_shared_one()
    {
        using var rig = await StartAsync();
        var (host, client) = CashHost();
        using var _ = host;
        using var __ = client;
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();
        string? PolicyOf(RouteEndpoint endpoint) => endpoint.Metadata.OfType<IEnableCorsAttribute>().LastOrDefault()?.PolicyName;

        var withPolicy = endpoints.Where(endpoint => PolicyOf(endpoint) == AdminCashPaymentCors.Policy).ToArray();
        var only = Assert.Single(withPolicy);
        Assert.Equal("api/admin/v1/properties/{propertyId:guid}/reservations/{reservationId:guid}/folio/cash-payments", only.RoutePattern.RawText);
        Assert.Equal(["POST"], only.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);

        // the shared Staff write policy is still what every other plain Staff POST uses (the new route no longer does)
        var shared = endpoints.Where(endpoint => PolicyOf(endpoint) == StaffCalendarModeGuard.WriteCorsPolicy).ToArray();
        Assert.NotEmpty(shared);
        Assert.DoesNotContain(shared, endpoint => endpoint.RoutePattern.RawText!.EndsWith("/folio/cash-payments", StringComparison.Ordinal));
        Assert.Contains(shared, endpoint => endpoint.RoutePattern.RawText!.EndsWith("/arrival-requests/{requestId:guid}/decision", StringComparison.Ordinal));
        Assert.Contains(shared, endpoint => endpoint.RoutePattern.RawText!.EndsWith("/reservation-assignments", StringComparison.Ordinal));
    }
}
