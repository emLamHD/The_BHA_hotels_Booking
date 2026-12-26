using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using TheBha.Application.Payments;

namespace TheBha.Api.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-R16-01A: the guest's read-only proof for one attempt, off unless <see cref="EnabledKey"/> is true. The protected payload is <c>1|attemptId|deadline (Unix seconds)</c> and nothing else; it authorizes the GET of that attempt
/// only, never a POST. It is issued and used only for a request the browser marks <c>Sec-Fetch-Site: same-origin</c>; issuing also needs an origin of the create CORS policy. <c>Host</c> and forwarding headers are not consulted.
/// </summary>
public static class PaymentAttemptGuestReadCookie
{
    public const string Name = ".TheBha.PaymentAttemptRead";
    public const string Purpose = "TheBha.PaymentAttempt.GuestRead.v1";
    public const string EnabledKey = "Booking:OnlinePayment:GuestReadCookie:Enabled";

    /// <summary>Call only for a guest whose create or replay succeeded, with the attempt as the store returned it.</summary>
    public static async Task IssueAsync(HttpContext context, PaymentAttemptView attempt)
    {
        var deadline = Deadline(attempt.CreatedAtUtc);
        var origin = context.Request.Headers.Origin;
        if (!Enabled(context) || !SameOriginFetch(context) || origin.Count != 1 || Now(context) >= deadline)
        {
            return;
        }

        var policy = await context.RequestServices.GetRequiredService<ICorsPolicyProvider>().GetPolicyAsync(context, PaymentAttemptRoutes.CreateCorsPolicy);
        if (policy?.IsOriginAllowed(origin[0]!) != true)
        {
            return;
        }

        context.Response.Cookies.Append(
            Name,
            Protector(context).Protect($"1|{attempt.AttemptId:D}|{deadline.ToString(CultureInfo.InvariantCulture)}"),
            new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
                Path = $"{context.Request.PathBase}{PaymentAttemptRoutes.PathPrefix}/{attempt.AttemptId:D}",
                Expires = DateTimeOffset.FromUnixTimeSeconds(deadline),
                IsEssential = true
            });
    }

    /// <summary>The read the request's cookie allows for this exact locator, or null when there is none: off, not a same-origin fetch, absent, repeated, unreadable, of another purpose or attempt, or past its deadline.</summary>
    public static IPaymentAttemptRead? ReadFor(HttpContext context, string locator)
    {
        if (!Enabled(context) || !SameOriginFetch(context))
        {
            return null;
        }

        // Request.Cookies keeps only one of several same-named values, so the raw header is counted.
        var sent = context.Request.Headers.Cookie
            .SelectMany(header => (header ?? string.Empty).Split(';'))
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair[0].Trim().Equals(Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (sent is not [[_, var value]])
        {
            return null;
        }

        string payload;
        try
        {
            payload = Protector(context).Unprotect(value.Trim());
        }
        catch (CryptographicException)
        {
            return null;
        }

        if (payload.Split('|') is not ["1", var id, var seconds] ||
            !Guid.TryParseExact(id, "D", out var attemptId) || !string.Equals(id, locator, StringComparison.Ordinal) ||
            !long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var deadline) || Now(context) >= deadline)
        {
            return null;
        }

        var services = context.RequestServices;
        return new PaymentAttemptSessionRead(
            new PaymentAttemptBoundRead(services.GetRequiredService<IPaymentAttemptStore>(), attemptId, deadline),
            services.GetService<IPaymentCheckoutGateway>(),
            services.GetRequiredService<TimeProvider>());
    }

    // The browser sets this and page script cannot: exactly one value, exactly this one. Anything else, a client without it included, gets no cookie authority.
    private static bool SameOriginFetch(HttpContext context) => context.Request.Headers["Sec-Fetch-Site"] is ["same-origin"];

    // Whole seconds, so the value is the same whether CreatedAtUtc kept its ticks or came back from PostgreSQL in microseconds.
    private static long Deadline(DateTimeOffset createdAtUtc) => (createdAtUtc + PaymentAttemptLimits.GuestAccessWindow).ToUnixTimeSeconds();

    private static bool Enabled(HttpContext context) =>
        bool.TryParse(context.RequestServices.GetRequiredService<IConfiguration>()[EnabledKey], out var enabled) && enabled;

    private static long Now(HttpContext context) => context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds();

    private static IDataProtector Protector(HttpContext context) => context.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose);
}
