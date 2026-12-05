using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.OpenApi.Models;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using TheBha.Api;
using TheBha.Api.Authentication;
using TheBha.Api.Bookings;
using TheBha.Api.Controllers;
using TheBha.Api.Realtime;
using TheBha.Api.Seeding;
using TheBha.Application.Activity;
using TheBha.Application.Customers;
using TheBha.Application.Website;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

var rateLimits = builder.Configuration
    .GetSection(AuthRateLimitOptions.SectionName)
    .Get<AuthRateLimitOptions>() ?? new AuthRateLimitOptions();
if (rateLimits.RegisterPermitLimit <= 0 ||
    rateLimits.LoginPermitLimit <= 0 ||
    rateLimits.WindowSeconds <= 0)
{
    throw new InvalidOperationException("Authentication rate-limit values must be positive.");
}

var staffLoginRateLimit = builder.Configuration
    .GetSection(StaffLoginRateLimitOptions.SectionName)
    .Get<StaffLoginRateLimitOptions>() ?? new StaffLoginRateLimitOptions();
if (staffLoginRateLimit.PermitLimit <= 0 || staffLoginRateLimit.WindowSeconds <= 0)
{
    throw new InvalidOperationException("Staff login rate-limit values must be positive.");
}

var newsletterRateLimit = builder.Configuration
    .GetSection(NewsletterRateLimitOptions.SectionName)
    .Get<NewsletterRateLimitOptions>() ?? new NewsletterRateLimitOptions();
if (newsletterRateLimit.PermitLimit <= 0 || newsletterRateLimit.WindowSeconds <= 0)
{
    throw new InvalidOperationException("Newsletter rate-limit values must be positive.");
}

var directReservationRateLimit = builder.Configuration
    .GetSection(DirectReservationRateLimitOptions.SectionName)
    .Get<DirectReservationRateLimitOptions>() ?? new DirectReservationRateLimitOptions();
if (directReservationRateLimit.PermitLimit <= 0 || directReservationRateLimit.WindowSeconds <= 0)
{
    throw new InvalidOperationException("Booking:DirectCheckout:RateLimiting values must be positive.");
}

var paymentAttemptRateLimit = builder.Configuration
    .GetSection(PaymentAttemptRateLimitOptions.SectionName)
    .Get<PaymentAttemptRateLimitOptions>() ?? new PaymentAttemptRateLimitOptions();
if (paymentAttemptRateLimit.PermitLimit <= 0 || paymentAttemptRateLimit.WindowSeconds <= 0)
{
    throw new InvalidOperationException("Booking:OnlinePayment:RateLimiting values must be positive.");
}

var reservationManagementRateLimit = builder.Configuration
    .GetSection(ReservationManagementRateLimitOptions.SectionName)
    .Get<ReservationManagementRateLimitOptions>() ?? new ReservationManagementRateLimitOptions();
if (reservationManagementRateLimit.PermitLimit <= 0 || reservationManagementRateLimit.WindowSeconds <= 0)
{
    throw new InvalidOperationException("Booking:ReservationManagement:RateLimiting values must be positive.");
}

var cookieSession = builder.Configuration
    .GetSection(CookieSessionOptions.SectionName)
    .Get<CookieSessionOptions>() ?? new CookieSessionOptions();
if (!Enum.TryParse<SameSiteMode>(cookieSession.SameSite, true, out var cookieSameSite) ||
    cookieSameSite is not (SameSiteMode.Strict or SameSiteMode.Lax or SameSiteMode.None))
{
    throw new InvalidOperationException(
        "Authentication:Cookie:SameSite must be Strict, Lax, or None.");
}

// CUST-WEB-SHOWCASE-001-CP02: forwarded headers are trusted only from an explicitly configured
// TLS terminator. Validated here so a bad value stops the host before it listens.
var trustedProxy = builder.Configuration
    .GetSection(TrustedProxyOptions.SectionName)
    .Get<TrustedProxyOptions>() ?? new TrustedProxyOptions();
var forwardedHeaders = trustedProxy.Build();

var cors = builder.Configuration
    .GetSection(CorsOptions.SectionName)
    .Get<CorsOptions>() ?? new CorsOptions();
if (cors.AllowedOrigins.Any(origin =>
        string.IsNullOrWhiteSpace(origin) || origin.Contains('*', StringComparison.Ordinal)))
{
    throw new InvalidOperationException(
        "Cors:AllowedOrigins must contain explicit origins and cannot contain wildcards.");
}

if (cors.AdminOrigins.Any(origin =>
        string.IsNullOrWhiteSpace(origin) ||
        origin.Contains('*', StringComparison.Ordinal) ||
        !origin.StartsWith("https://", StringComparison.Ordinal)))
{
    throw new InvalidOperationException(
        "Cors:AdminOrigins must contain explicit HTTPS origins and cannot contain wildcards.");
}

// Startup guard: refuses to boot a misconfigured Production host at all. It
// binds one configuration snapshot, so it cannot see a value a reloadable
// source supplies later — AdminReservationBoardReadGateFilter (correction C5)
// is what actually keeps every non-Development host closed at request time.
// Both are kept: this one fails loudly and early, that one fails closed.
var adminCalendarOptions = builder.Configuration
    .GetSection(AdminCalendarOptions.SectionName)
    .Get<AdminCalendarOptions>() ?? new AdminCalendarOptions();
if (builder.Environment.IsProduction() && adminCalendarOptions.EnableUnauthenticatedRead)
{
    throw new InvalidOperationException(
        "AdminCalendar:EnableUnauthenticatedRead must never be true in Production — the " +
        "Admin Reservation Board read endpoint has no authentication/RBAC yet (PMS-CAL-001.1).");
}

// PMS-CAL-001.2-CP01: the write opt-in is guarded separately from the read
// one, with its own message, because they are independent capabilities — a
// host may legitimately have one on and the other off, and a startup failure
// should name the flag that is actually wrong. Unlike the read flag, the
// snapshot bound here is also the value the write gate uses at request time
// (correction C1, finding 1), so for the write boundary there is no later
// value for a reloadable source to supply.
if (builder.Environment.IsProduction() && adminCalendarOptions.EnableUnauthenticatedWrite)
{
    throw new InvalidOperationException(
        "AdminCalendar:EnableUnauthenticatedWrite must never be true in Production — the " +
        "Admin Calendar write boundary has no authentication/RBAC yet (PMS-CAL-001.2).");
}

// PMS-ADMIN-AUTH-001-CP04 (D7): the access mode is validated and frozen here, before anything
// is registered. CP07: a missing key is Staff; an empty or unknown value stops the host. The
// Production guards above still apply to the local flags in either mode.
var adminCalendarAccess = AdminCalendarAccess.FromConfiguration(builder.Configuration);
var staffCalendarMode = adminCalendarAccess.Mode == AdminCalendarAccessMode.Staff;

// PMS-ADMIN-AUTH-001-CP07: LocalGate is an explicit Development-only opt-in. Production, Staging
// and any other environment refuse to start with it, so the anonymous local gates can never be
// a fallback (or a rollback) outside a developer's machine.
if (!staffCalendarMode && !builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException(
        $"{AdminCalendarAccess.ModeKey}=LocalGate is a Development-only opt-in; this host's environment is " +
        $"'{builder.Environment.EnvironmentName}'. Remove the setting to use Staff (the default).");
}
builder.Services.AddSingleton(adminCalendarAccess);
builder.Services.AddScoped<IStaffAccessEvaluator, StaffAccessEvaluator>();

builder.Services.Configure<AdminCalendarOptions>(
    builder.Configuration.GetSection(AdminCalendarOptions.SectionName));
builder.Services.AddScoped<AdminReservationBoardReadGateFilter>();

// PMS-CAL-001.2-CP01: registered as a scoped filter an Admin Calendar write
// action opts into with [ServiceFilter], never added to MvcOptions.Filters.
// CP02 is the one action that applies it — AdminReservationAssignmentsController
// .Create. Every remaining Admin mutation is still unexposed.
//
// Correction C1, finding 1: the filter receives the write opt-in as a value
// frozen from the configuration snapshot above, not IOptions<T> resolved per
// request. IOptions<T> binds lazily on first access, so a Development host
// started with the opt-in off could have it bound to true by a reloadable
// source before the first Admin request — and Development is precisely where
// this gate is meant to operate, so environment-first ordering does not cover
// it. Frozen here, only a restart can change it. The Admin origins are passed
// the same way, and for the same reason: neither can be widened past the
// validation performed above without restarting.
//
// Services.Configure<AdminCalendarOptions> above stays: the read gate still
// resolves IOptions<AdminCalendarOptions>, and that gate is out of scope here.
builder.Services.AddScoped(serviceProvider => new AdminCalendarWriteGateFilter(
    serviceProvider.GetRequiredService<IHostEnvironment>(),
    adminCalendarOptions.EnableUnauthenticatedWrite,
    cors.AdminOrigins));

// PMS-ADMIN-AUTH-001-CP03: the Staff session boundary takes the same startup-frozen,
// startup-validated Admin origins as the local write gate.
builder.Services.AddScoped(_ => new StaffRequestBoundaryFilter(cors.AdminOrigins));

// ADR 0009: the booking-promotion routes carry StaffCalendarPermission (a Property role decides) and do not exist in LocalGate mode.
builder.Services.AddSingleton<WebsiteClosedInLocalGateFilter>();

// BHA-CHECKOUT-001-PR12E: the arrival-request decision route's gate and active-Property check, applied with [ServiceFilter] on that one action.
builder.Services.AddScoped<ArrivalRequestDecisionGateFilter>();

// BHA-CHECKOUT-001-PR13B: the cash-payment route's two gates and its reservation scope, applied with [ServiceFilter] before the body is bound.
builder.Services.AddScoped<FolioCashPaymentGateFilter>();

var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (builder.Environment.IsProduction() && string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    throw new InvalidOperationException(
        "DataProtection:KeysPath must point to durable shared storage in Production.");
}

var dataProtection = builder.Services
    .AddDataProtection()
    .SetApplicationName("TheBha.Booking");
if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));
}

builder.Services
    .AddControllersWithViews(options =>
    {
        options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
        options.Filters.Add(new AntiforgeryProblemDetailsResultFilter());
    })
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
    // CUST-WEB-HERO-001-CP01: an IFormFile parameter (only the hero picture upload has one) would otherwise add an inferred
    // [Consumes("multipart/form-data")], answering a wrong body type at action selection, ahead of the Staff boundary filter that
    // must answer it (415 after 401/403/Origin, like every other Staff route).
    .ConfigureApiBehaviorOptions(options =>
    {
        options.SuppressConsumesConstraintForFormFileParameters = true;

        // CUST-WEB-HERO-001-CP01: a multipart body the framework could not read (over the upload's size limit, or not valid multipart)
        // fails model binding before the action runs. On the upload action that is a refusal with the hero's own code and field, the
        // shape the Admin already shows; every other route keeps the framework's default answer.
        var framework = options.InvalidModelStateResponseFactory;
        options.InvalidModelStateResponseFactory = context =>
            // BHA-CHECKOUT-001-PR15C: the payment-attempt routes answer an unreadable body without the framework's per-member text (CLR type names, JSON paths).
            context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<PaymentAttemptRouteAttribute>() is not null
                ? new ObjectResult(new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "Invalid payment attempt request",
                    Detail = "The request body could not be read.",
                    Extensions = { ["code"] = "validation.body-invalid" }
                })
                { StatusCode = StatusCodes.Status400BadRequest, ContentTypes = { "application/problem+json" } }
                : context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<AllowStaffMultipartUploadAttribute>() is not null
                ? new ObjectResult(new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "Invalid website setting",
                    Detail = "The upload could not be read: it is larger than 11 MB or is not a valid file upload.",
                    Extensions = { ["code"] = TheBha.Application.Website.HeroErrorCodes.UploadUnreadable, ["field"] = "file" }
                })
                { StatusCode = StatusCodes.Status400BadRequest, ContentTypes = { "application/problem+json" } }
                : framework(context);
    });
// CUST-WEB-HEADER-001-CP02-C2: every problem of a public route (controller, rate limiter, cookie challenge, exception handler)
// carries a stable `code`; the title, detail and status are unchanged.
builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = context => PublicProblemCodes.Apply(context.HttpContext, context.ProblemDetails));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition(
        "CustomerCookie",
        new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Cookie,
            Name = ".TheBha.Customer",
            Description = "Secure HttpOnly customer session cookie; not a bearer token."
        });
    options.AddSecurityDefinition(
        "StaffCookie",
        new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Cookie,
            Name = StaffAuthentication.CookieName,
            Description = "Secure HttpOnly SameSite=Strict staff session cookie (path /api/admin); not a bearer token."
        });
    options.OperationFilter<AuthOperationFilter>();
    options.OperationFilter<StaffAuthOperationFilter>();
    options.OperationFilter<BookingHoldOperationFilter>();
    options.OperationFilter<DirectReservationOperationFilter>();
    options.OperationFilter<PaymentAttemptOperationFilter>();
    options.OperationFilter<ReservationLifecycleOperationFilter>();
    options.OperationFilter<ReservationManagementOperationFilter>();
    options.OperationFilter<AdminReservationAssignmentOpenApiOperationFilter>();
    options.OperationFilter<AdminOperationalBlockOpenApiOperationFilter>();
});
// BHA-NEWSLETTER-002: the newsletter's settings, with the two origins resolved (explicit value, else the first configured Cors origin).
// Google's endpoint addresses can be overridden ONLY in Development (a local stub): the client secret and the tokens are posted to them.
var newsletter = builder.Configuration.GetSection(NewsletterOptions.SectionName).Get<NewsletterOptions>() ?? new NewsletterOptions();
if (newsletter.ResendCooldownSeconds < 0 || newsletter.TokenLifetimeHours <= 0 || newsletter.MaxAttempts <= 0 ||
    newsletter.LeaseSeconds <= 0 || newsletter.WorkerPollSeconds <= 0)
{
    throw new InvalidOperationException("Website:Newsletter values must be positive (ResendCooldownSeconds may be 0).");
}

static string? PickOrigin(string? configured, string[] fromCors, string name)
{
    var value = string.IsNullOrWhiteSpace(configured) ? fromCors.FirstOrDefault(origin => origin.StartsWith("https://", StringComparison.Ordinal)) : configured.Trim();
    if (value is not null && !(Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query)))
    {
        throw new InvalidOperationException($"{name} must be an https origin with no path.");
    }

    return value?.TrimEnd('/');
}

newsletter.CustomerOrigin = PickOrigin(newsletter.CustomerOrigin, cors.AllowedOrigins, "Website:Newsletter:CustomerOrigin");
newsletter.AdminOrigin = PickOrigin(newsletter.AdminOrigin, cors.AdminOrigins, "Website:Newsletter:AdminOrigin");
var googleOverride = builder.Configuration.GetSection($"{NewsletterOptions.SectionName}:Google");
if (googleOverride.Exists())
{
    if (!builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException("Website:Newsletter:Google overrides are allowed only in Development.");
    }

    foreach (var endpoint in new[] { newsletter.Google.AuthorizationEndpoint, newsletter.Google.TokenEndpoint, newsletter.Google.UserInfoEndpoint, newsletter.Google.SendEndpoint, newsletter.Google.RevokeEndpoint })
    {
        if (!(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Website:Newsletter:Google endpoints must be absolute https URLs.");
        }
    }
}

// BHA-CHECKOUT-001-PR03: the e-mail provider's address can be changed only in Development (a local stub): the API key is sent to it.
if (!builder.Environment.IsDevelopment() && builder.Configuration.GetSection($"{TheBha.Application.Notifications.EmailOutboxOptions.SectionName}:Resend:BaseUrl").Exists())
{
    throw new InvalidOperationException("Email:Outbox:Resend:BaseUrl may be set only in Development.");
}

builder.Services.AddSingleton(newsletter);
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services
    .AddIdentityCore<CustomerAccount>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 12;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.ClaimsIdentity.UserNameClaimType = ClaimTypes.Email;
    })
    .AddEntityFrameworkStores<TheBhaDbContext>()
    .AddSignInManager();
// PMS-ADMIN-AUTH-001: a separate Staff user store; it inherits the IdentityOptions above.
builder.Services
    .AddIdentityCore<StaffAccount>()
    .AddEntityFrameworkStores<TheBhaDbContext>();
builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = IdentityConstants.ApplicationScheme;
        options.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ApplicationScheme;
    })
    .AddCookie(IdentityConstants.ApplicationScheme, options =>
    {
        options.Cookie.Name = ".TheBha.Customer";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.Cookie.SameSite = cookieSameSite;
        options.Cookie.Path = "/";
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.Events = new CookieAuthenticationEvents
        {
            OnRedirectToLogin = context => WriteAuthenticationProblemAsync(
                context.HttpContext,
                StatusCodes.Status401Unauthorized,
                "Authentication required",
                "A valid customer session is required."),
            OnRedirectToAccessDenied = context => WriteAuthenticationProblemAsync(
                context.HttpContext,
                StatusCodes.Status403Forbidden,
                "Access denied",
                "The customer session is not authorized for this operation.")
        };
    })
    // PMS-ADMIN-AUTH-001-CP03 (D3): not a default scheme; Staff routes name it explicitly.
    .AddStaffCookie(builder.Environment.IsDevelopment());
builder.Services.AddAuthorization(options =>
{
    StaffNewsletterLiveAccess.AddPolicy(options);
    StaffAdminActivityLiveAccess.AddPolicy(options);
});
builder.Services.AddScoped<IAuthorizationHandler, StaffNewsletterLiveHandler>();
builder.Services.AddScoped<IAuthorizationHandler, StaffAdminActivityLiveHandler>();
// BHA-ADMIN-BADGE-001-PR03: the roles that hold the two Property permissions the menus need, read from the one role map (never repeated in the data layer).
builder.Services.AddSingleton(new AdminMenuRoles(
    [.. new[] { StaffRole.FrontDesk, StaffRole.Manager }.Where(role => StaffPermissions.RoleGrants(role, StaffPermission.PromotionManage))],
    [.. new[] { StaffRole.FrontDesk, StaffRole.Manager }.Where(role => StaffPermissions.RoleGrants(role, StaffPermission.BoardRead))]));
// BHA-NEWSLETTER-LIVE-001: the Newsletter live signal. The publisher is registered in every mode (the verification calls it); only Staff mode maps the Hub that
// has connections to publish to, so LocalGate has no endpoint and nothing to send. One API instance: connections live in memory, there is no backplane.
builder.Services.AddSignalR().AddHubOptions<NewsletterLiveHub>(options =>
{
    // The Hub has no method a client may call: anything a client sends is refused, and kept tiny.
    options.MaximumReceiveMessageSize = 1024;
    options.EnableDetailedErrors = false;
});
builder.Services.AddSingleton<NewsletterLiveConnections>();
builder.Services.AddSingleton<NewsletterLiveBroadcaster>();
builder.Services.AddSingleton<INewsletterLiveSignal>(services => services.GetRequiredService<NewsletterLiveBroadcaster>());
// BHA-ADMIN-BADGE-001-PR03: the shared activity hint (nothing calls it in production yet). Same limits as the Newsletter Hub: no client method, in-memory connections.
builder.Services.AddSignalR().AddHubOptions<AdminActivityHub>(options =>
{
    options.MaximumReceiveMessageSize = 1024;
    options.EnableDetailedErrors = false;
});
builder.Services.AddSingleton<AdminActivityConnections>();
builder.Services.AddSingleton<AdminActivityHintBroadcaster>();
builder.Services.AddScoped<IAdminActivityHint, AdminActivityHint>();
if (staffCalendarMode)
{
    builder.Services.AddHostedService<NewsletterLiveSweeper>();
}
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentCustomer, HttpCurrentCustomer>();
builder.Services.AddSingleton(new ReservationManagementCookie(cookieSameSite));
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = ".TheBha.Antiforgery";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
    options.Cookie.SameSite = cookieSameSite;
    options.Cookie.Path = "/";
});
builder.Services.AddCors(options =>
{
    options.AddPolicy("customer-web", policy =>
    {
        if (cors.AllowedOrigins.Length > 0)
        {
            policy.WithOrigins(cors.AllowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        }
    });
    // BHA-CHECKOUT-001-PR15C1: one policy per payment-attempt action (endpoint metadata beats UseCors). A browser may cache every method a path lists, so each path advertises only its own method and only the request headers its own action reads:
    // create = POST with the guest/idempotency/antiforgery headers; read = GET with the guest token. Customer origins and credentials, as the shared Customer policy; the shared policy itself is untouched.
    options.AddPolicy(PaymentAttemptRoutes.CreateCorsPolicy, policy =>
    {
        if (cors.AllowedOrigins.Length > 0)
        {
            policy.WithOrigins(cors.AllowedOrigins)
                .WithHeaders("Content-Type", PaymentAttemptRoutes.IdempotencyHeader, PaymentAttemptRoutes.TokenHeader, "X-CSRF-TOKEN")
                .WithMethods("POST")
                .AllowCredentials();
        }
    });
    options.AddPolicy(PaymentAttemptRoutes.ReadCorsPolicy, policy =>
    {
        if (cors.AllowedOrigins.Length > 0)
        {
            policy.WithOrigins(cors.AllowedOrigins)
                .WithHeaders(PaymentAttemptRoutes.TokenHeader)
                .WithMethods("GET")
                .AllowCredentials();
        }
    });
    // CUST-WEB-HEADER-001-CP02-C2: the anonymous website reads (config, dictionary, display prices) hold no
    // secret and use no cookie, so both front ends may call them from the browser: the Customer origins and the
    // Admin origins, uncredentialed, GET and POST (display prices are a read-only calculation) and Content-Type only.
    options.AddPolicy("website-public", policy =>
    {
        var origins = cors.AllowedOrigins.Concat(cors.AdminOrigins).Distinct(StringComparer.Ordinal).ToArray();
        if (origins.Length > 0)
        {
            policy.WithOrigins(origins)
                .WithHeaders("Content-Type", "If-None-Match")
                .WithMethods("GET", "POST");
        }
    });
    // PMS-CAL-001.1: separate, uncredentialed policy for the unauthenticated
    // Admin Reservation Board read endpoint — never merged with the
    // customer-web policy's credentialed-cookie access.
    options.AddPolicy("admin-calendar", policy =>
    {
        if (cors.AdminOrigins.Length > 0)
        {
            policy.WithOrigins(cors.AdminOrigins)
                .AllowAnyHeader()
                .WithMethods("GET");
        }
    });
    // PMS-CAL-001.2-CP01: the browser half of the local Admin Calendar write
    // boundary, kept separate from the read policy above so neither one can
    // widen the other. Explicit Admin origins, POST only, and only the
    // Content-Type header the gate requires. Deliberately uncredentialed: the
    // Admin client will call it with `credentials: "omit"`, and adding
    // AllowCredentials() here would let a browser attach the Customer session
    // cookie to an Admin write. A policy only tells a browser what it may
    // attempt — AdminCalendarWriteGateFilter is what actually decides, and it
    // re-checks Origin at the server, where curl and server-to-server clients
    // are also subject to it. Nothing opts into this policy in CP01.
    options.AddPolicy("admin-calendar-write", policy =>
    {
        if (cors.AdminOrigins.Length > 0)
        {
            policy.WithOrigins(cors.AdminOrigins)
                .WithHeaders("Content-Type")
                .WithMethods("POST");
        }
    });
    // PMS-CAL-001.1 (correction C1): GET /api/v1/properties is public
    // catalog data read by both Customer_Web (via its shared, credentialed
    // httpClient, which sends withCredentials:true on every request — so
    // this policy must keep AllowCredentials() for the configured Customer
    // origins, or the browser rejects the response) and, for the
    // Reservation Board's Property selector, Admin_Web. It is an explicit
    // union of the two configured origin lists, GET-only, and credentialed
    // — scoped to just this one action, so it never widens the global
    // customer-web policy or grants the Admin origin access to any other
    // Customer-facing route.
    var propertiesReadOrigins = cors.AllowedOrigins
        .Concat(cors.AdminOrigins)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    options.AddPolicy("properties-catalog-read", policy =>
    {
        if (propertiesReadOrigins.Length > 0)
        {
            policy.WithOrigins(propertiesReadOrigins)
                .AllowAnyHeader()
                .WithMethods("GET")
                .AllowCredentials();
        }
    });
    // PMS-ADMIN-AUTH-001-CP03: the only credentialed Admin policy, used by the Staff session
    // routes alone. Explicit HTTPS Admin origins, GET/POST and Content-Type; the two
    // uncredentialed admin-calendar policies above are unchanged. StaffRequestBoundaryFilter
    // still checks Origin at the server.
    options.AddPolicy(StaffAuthentication.CorsPolicy, policy =>
    {
        if (cors.AdminOrigins.Length > 0)
        {
            policy.WithOrigins(cors.AdminOrigins)
                .WithHeaders("Content-Type")
                .WithMethods("GET", "POST")
                .AllowCredentials();
        }
    });
    // BHA-PRODUCT-ADMIN-001-CP01-C3-C1: only the three Admin catalog create routes
    // need this request header. Keep it separate from Calendar and general website writes.
    options.AddPolicy(AdminCatalogController.CreateCorsPolicy, policy =>
    {
        if (cors.AdminOrigins.Length > 0)
        {
            policy.WithOrigins(cors.AdminOrigins)
                .WithHeaders("Content-Type", "Idempotency-Key")
                .WithMethods("POST")
                .AllowCredentials();
        }
    });
    // BHA-BOOKING-PROMOTIONS-001: the one promotion create route needs the same request header.
    options.AddPolicy(AdminPromotionsController.CreateCorsPolicy, policy =>
    {
        if (cors.AdminOrigins.Length > 0)
        {
            policy.WithOrigins(cors.AdminOrigins)
                .WithHeaders("Content-Type", "Idempotency-Key")
                .WithMethods("POST")
                .AllowCredentials();
        }
    });
    // PMS-ADMIN-AUTH-001-CP04: in Staff mode only, the Staff-authorized Calendar reads (the board)
    // are called with the Staff cookie, so they get a credentialed, GET-only policy for the
    // explicit HTTPS Admin origins. It is attached to those endpoints in place of admin-calendar
    // (MapControllers below); the two admin-calendar policies are not changed. CORS still
    // authorizes nothing: StaffCalendarAccessFilter does.
    if (staffCalendarMode)
    {
        options.AddPolicy(StaffCalendarModeGuard.ReadCorsPolicy, policy =>
        {
            if (cors.AdminOrigins.Length > 0)
            {
                policy.WithOrigins(cors.AdminOrigins)
                    .WithMethods("GET")
                    .AllowCredentials();
            }
        });
        // PMS-ADMIN-AUTH-001-CP05: the converted Calendar writes, called with the Staff cookie:
        // credentialed, POST only, Content-Type only, explicit HTTPS Admin origins. In place of
        // admin-calendar-write in Staff mode; Origin and JSON are still checked at the server.
        options.AddPolicy(StaffCalendarModeGuard.WriteCorsPolicy, policy =>
        {
            if (cors.AdminOrigins.Length > 0)
            {
                policy.WithOrigins(cors.AdminOrigins)
                    .WithHeaders("Content-Type")
                    .WithMethods("POST")
                    .AllowCredentials();
            }
        });
        // BHA-ADMIN-BADGE-001-PR06: the Blog's two narrow variants of the shared Staff policies above. Same Admin origins, method and credentials; the write allows one more request header
        // (the optional correlation id) and the read exposes one response header (the categories' view watermark). Attached by marker below, never to another route.
        options.AddPolicy(AdminBlogHeaders.CorrelationCorsPolicy, policy =>
        {
            if (cors.AdminOrigins.Length > 0)
            {
                policy.WithOrigins(cors.AdminOrigins)
                    .WithHeaders("Content-Type", AdminBlogHeaders.CorrelationId)
                    .WithMethods("POST")
                    .AllowCredentials();
            }
        });
        options.AddPolicy(AdminBlogHeaders.WatermarkCorsPolicy, policy =>
        {
            if (cors.AdminOrigins.Length > 0)
            {
                policy.WithOrigins(cors.AdminOrigins)
                    .WithMethods("GET")
                    .WithExposedHeaders(AdminBlogHeaders.ViewWatermark)
                    .AllowCredentials();
            }
        });
        // BHA-CHECKOUT-001-PR13D0: the cash-payment POST's variant of the shared Staff write policy: same HTTPS Admin origins, POST only, credentials, plus the one request header the Admin UI sends it (the
        // Idempotency-Key). Attached by marker below, never to another route; the shared policy above still allows Content-Type alone.
        options.AddPolicy(AdminCashPaymentCors.Policy, policy =>
        {
            if (cors.AdminOrigins.Length > 0)
            {
                policy.WithOrigins(cors.AdminOrigins)
                    .WithHeaders("Content-Type", AdminCashPaymentCors.IdempotencyKey)
                    .WithMethods("POST")
                    .AllowCredentials();
            }
        });
        // BHA-NEWSLETTER-LIVE-001: the Hub's own policy (negotiate is the only cross-origin call: the WebSocket is not CORS), so no other Admin policy is widened.
        options.AddPolicy(StaffNewsletterLiveAccess.CorsPolicy, policy =>
        {
            if (cors.AdminOrigins.Length > 0)
            {
                policy.WithOrigins(cors.AdminOrigins)
                    .WithHeaders(StaffNewsletterLiveAccess.RequestHeaders)
                    .WithMethods("POST")
                    .AllowCredentials();
            }
        });
    }
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (StaffAuthentication.IsSessionPath(context.HttpContext.Request.Path))
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
        }

        var newsletter = context.HttpContext.Request.Path.StartsWithSegments(NewsletterRateLimit.PathPrefix, StringComparison.OrdinalIgnoreCase);
        // BHA-CHECKOUT-001-PR05: a booking write is not an authentication attempt: its own wording and code. Only POST /api/v1/reservations carries a limit (the policy is attached to that action alone).
        var booking = context.HttpContext.Request.Path.StartsWithSegments(DirectReservationRateLimitOptions.PathPrefix, StringComparison.OrdinalIgnoreCase);
        // BHA-CHECKOUT-001-PR15C: the payment-attempt POST is the only limited action under its prefix; its own code.
        var payment = context.HttpContext.Request.Path.StartsWithSegments(PaymentAttemptRoutes.PathPrefix, StringComparison.OrdinalIgnoreCase);
        await Results.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Too many requests",
                detail: newsletter || booking || payment
                    ? "Please wait a moment before sending this again."
                    : "Please wait before attempting this authentication operation again.",
                extensions: booking ? new Dictionary<string, object?> { ["code"] = "booking.rate-limited" }
                    : payment ? new Dictionary<string, object?> { ["code"] = "payment.rate-limited" } : null)
            .ExecuteAsync(context.HttpContext);
    };
    options.AddPolicy("auth-register", context =>
        CreateAuthenticationLimiter(
            context,
            rateLimits.RegisterPermitLimit,
            rateLimits.WindowSeconds));
    options.AddPolicy("auth-login", context =>
        CreateAuthenticationLimiter(
            context,
            rateLimits.LoginPermitLimit,
            rateLimits.WindowSeconds));
    options.AddPolicy(NewsletterRateLimit.PolicyName, context =>
        CreateAuthenticationLimiter(
            context,
            newsletterRateLimit.PermitLimit,
            newsletterRateLimit.WindowSeconds));
    options.AddPolicy(DirectReservationRateLimitOptions.PolicyName, context =>
        CreateAuthenticationLimiter(
            context,
            directReservationRateLimit.PermitLimit,
            directReservationRateLimit.WindowSeconds));
    options.AddPolicy(PaymentAttemptRateLimitOptions.PolicyName, context =>
        CreateAuthenticationLimiter(
            context,
            paymentAttemptRateLimit.PermitLimit,
            paymentAttemptRateLimit.WindowSeconds));
    options.AddPolicy(ReservationManagementRateLimitOptions.PolicyName, context =>
        CreateAuthenticationLimiter(
            context,
            reservationManagementRateLimit.PermitLimit,
            reservationManagementRateLimit.WindowSeconds));
    options.AddPolicy(StaffAuthentication.LoginRateLimitPolicy, context =>
        CreateAuthenticationLimiter(
            context,
            staffLoginRateLimit.PermitLimit,
            staffLoginRateLimit.WindowSeconds));
});

var app = builder.Build();

// PMS-ADMIN-AUTH-001-CP02: a Staff verb runs the operator CLI and exits; no listener, no seed.
if (StaffBootstrapCommand.IsStaffCommand(args))
{
    Environment.ExitCode = await StaffBootstrapCommand.RunAsync(
        args, app.Services, Console.Out, StaffBootstrapCommand.ReadPassword, app.Lifetime.ApplicationStopping);
    return;
}

// CUST-WEB-SHOWCASE-001-CP02: the Riverside demo seed is an explicit operator command that exits
// when done. Its own guard decides whether this process may touch this database; it is refused
// outside Development and never runs as a startup step.
if (RiversideDemoSeedCommand.IsCommand(args))
{
    Environment.ExitCode = await RiversideDemoSeedCommand.RunAsync(
        args, app.Services, app.Environment.EnvironmentName, Console.Out, app.Lifetime.ApplicationStopping);
    return;
}

// BHA-BOOKING-PROMOTIONS-001: the demo promotions, under the same Development-only, named-database guard as the Riverside seed.
if (PromotionDemoSeedCommand.IsCommand(args))
{
    Environment.ExitCode = await PromotionDemoSeedCommand.RunAsync(
        args, app.Services, app.Environment.EnvironmentName, Console.Out, app.Lifetime.ApplicationStopping);
    return;
}

// BHA-CONTENT-PERSIST-001: the operator's content pack (export from one database, import into another). Any environment; the operator names the database.
if (ContentPackCommand.IsCommand(args))
{
    Environment.ExitCode = await ContentPackCommand.RunAsync(
        args, app.Services, app.Environment.EnvironmentName, Console.Out, app.Lifetime.ApplicationStopping);
    return;
}

// BHA-ADMIN-BADGE-001-PR14: the one-time Newsletter activity cutover (ADR 0011 §E). An explicit operator command with its own confirmations; never a startup step or a migration.
if (NewsletterActivityCutoverCommand.IsCommand(args))
{
    Environment.ExitCode = await NewsletterActivityCutoverCommand.RunAsync(
        args, app.Services, app.Environment.EnvironmentName, Console.Out, app.Lifetime.ApplicationStopping);
    return;
}

// BHA-BLOG-001-CP02: the operator's picture maintenance (backfill of pictures from before the pipeline, files nothing refers to). Any environment; the operator names the database.
if (BlogMediaMaintenanceCommand.IsCommand(args))
{
    Environment.ExitCode = await BlogMediaMaintenanceCommand.RunAsync(
        args, app.Services, app.Environment.EnvironmentName, Console.Out, app.Lifetime.ApplicationStopping);
    return;
}

if (args.Contains("--seed-development", StringComparer.Ordinal))
{
    if (!app.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "Development seed can run only when ASPNETCORE_ENVIRONMENT is Development.");
    }

    await using var scope = app.Services.CreateAsyncScope();
    var seeder = scope.ServiceProvider.GetRequiredService<DevelopmentDataSeeder>();
    await seeder.SeedAsync(app.Lifetime.ApplicationStopping);
    return;
}

// First in the pipeline: every later middleware (the cleartext Admin guard, HTTPS redirection,
// cookies, the rate limiter) must see the client's address and scheme, not the proxy's.
if (forwardedHeaders is not null)
{
    app.UseForwardedHeaders(forwardedHeaders);
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseExceptionHandler();

// PMS-CAL-001.2-CP02-C5: a cleartext Admin mutation is refused here, ahead of
// the redirect. UseHttpsRedirection answers a dual-listener host's HTTP request
// with a 307 before any MVC filter runs, and 307 preserves method and body — so
// a redirect-following client would have completed the write over HTTPS, and
// one that does not follow would see a redirect instead of the closed
// boundary's answer. AdminCalendarWriteGateFilter is a resource filter and
// cannot run earlier than middleware, so its IsHttps check stays as defence in
// depth for any pipeline that does not pass through here. Scope is deliberately
// narrow: only Admin mutation verbs, matched by path segment so /api/administrator
// is untouched; every other request, Customer routes included, redirects as before.
// PMS-ADMIN-AUTH-001-CP03: the Staff session routes (auth/*, me) are refused here for every
// method, GET me included, so cleartext never sets a Staff cookie or returns an identity.
// PMS-ADMIN-AUTH-001-CP04: in Staff mode every /api/admin request is refused in cleartext, the
// board GET included, before the redirect and before authentication; LocalGate is unchanged.
app.Use(async (context, next) =>
{
    if (!context.Request.IsHttps &&
        (StaffAuthentication.IsSessionPath(context.Request.Path) ||
         (staffCalendarMode &&
          context.Request.Path.StartsWithSegments("/api/admin", StringComparison.OrdinalIgnoreCase)) ||
         (context.Request.Path.StartsWithSegments("/api/admin", StringComparison.OrdinalIgnoreCase) &&
          (HttpMethods.IsPost(context.Request.Method) ||
           HttpMethods.IsPut(context.Request.Method) ||
           HttpMethods.IsPatch(context.Request.Method) ||
           HttpMethods.IsDelete(context.Request.Method)))))
    {
        // The same detail-free 404 body the closed gate produces, via the same
        // ProblemDetails service, and no Location: a caller learns nothing it
        // did not already know, and cannot tell this refusal from that one.
        context.Response.Headers.CacheControl = "no-store";
        await Results.Problem(statusCode: StatusCodes.Status404NotFound).ExecuteAsync(context);
        return;
    }

    await next(context);
});

// PMS-ADMIN-AUTH-001-CP04 (D7): in Staff mode, an Admin endpoint that does not enforce a Staff
// permission (or is not a CP03 session action) is closed here, ahead of CORS and authentication.
if (staffCalendarMode)
{
    app.UseStaffCalendarModeGuard();
    app.UseStaffNewsletterLiveOriginGuard(cors.AdminOrigins);
}

// BHA-CHECKOUT-001-PR06: every answer of the guest management resource is private: no-store, set as the response starts so it also covers a refusal made by antiforgery, CORS or the rate limiter before an action runs.
app.Use(async (context, next) =>
{
    if (ReservationManagementRoutes.IsManagePath(context.Request.Path))
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    }

    await next(context);
});

// BHA-CHECKOUT-001-PR15C: every answer of the payment-attempt routes is private (it carries an owner's attempt, or refuses to): no-store, set as the response starts so it also covers a preflight, antiforgery, binding, routing and the rate limiter.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments(PaymentAttemptRoutes.PathPrefix, StringComparison.OrdinalIgnoreCase))
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    }

    await next(context);
});

// BHA-CHECKOUT-001-PR15C1: a preflight for a method these two paths do not have is answered here, with no CORS grant, before the shared Customer policy (any method) can echo it back. Allowed pairings fall through to the routes' own policy.
app.Use(async (context, next) =>
{
    if (HttpMethods.IsOptions(context.Request.Method) &&
        context.Request.Headers.TryGetValue("Access-Control-Request-Method", out var requested) &&
        !PaymentAttemptRoutes.AllowsPreflight(context.Request.Path, requested.ToString()))
    {
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return;
    }

    await next(context);
});

app.UseHttpsRedirection();
app.UseCors("customer-web");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

var controllers = app.MapControllers();
if (staffCalendarMode)
{
    // Endpoint metadata: the last IEnableCorsAttribute wins, so a Staff-authorized Calendar read
    // (GET only) or write (POST only, CP05) uses its credentialed Staff policy instead of its
    // admin-calendar(-write) attribute in Staff mode. Anything else keeps its own attribute.
    controllers.Add(endpoint =>
    {
        // CUST-WEB-HEADER-001-CP02: the website-settings actions ride the same credentialed Staff policies:
        // GET reads and POST mutations (every website mutation is a POST).
        if (!endpoint.Metadata.OfType<StaffCalendarPermissionAttribute>().Any() &&
            !endpoint.Metadata.OfType<StaffWebsitePermissionAttribute>().Any() &&
            !endpoint.Metadata.OfType<StaffSessionAttribute>().Any())
        {
            return;
        }

        // The catalog create actions carry their narrower explicit policy above.
        // Preserve it instead of replacing it with the shared Staff write policy.
        if (endpoint.Metadata.OfType<EnableCorsAttribute>()
            .Any(attribute => attribute.PolicyName == AdminCatalogController.CreateCorsPolicy ||
                              attribute.PolicyName == AdminPromotionsController.CreateCorsPolicy))
        {
            return;
        }

        var policy = endpoint.Metadata.OfType<AdminBlogCorrelationHeaderAttribute>().Any() ? AdminBlogHeaders.CorrelationCorsPolicy
            : endpoint.Metadata.OfType<AdminBlogViewWatermarkHeaderAttribute>().Any() ? AdminBlogHeaders.WatermarkCorsPolicy
            : endpoint.Metadata.OfType<AdminCashPaymentIdempotencyHeaderAttribute>().Any() ? AdminCashPaymentCors.Policy
            : endpoint.Metadata.OfType<IHttpMethodMetadata>().LastOrDefault()?.HttpMethods switch
            {
                ["GET"] => StaffCalendarModeGuard.ReadCorsPolicy,
                ["POST"] => StaffCalendarModeGuard.WriteCorsPolicy,
                _ => null
            };
        if (policy is not null)
        {
            endpoint.Metadata.Add(new EnableCorsAttribute(policy));
        }
    });
}
if (staffCalendarMode)
{
    // BHA-NEWSLETTER-LIVE-001: Staff mode only (LocalGate has no such route). WebSockets only: no long-polling GET/DELETE surface to open or clean up. The policy names the
    // Staff scheme and re-reads the website permission; the metadata is what lets the mode guard open exactly this endpoint, and the Origin guard keys on it too.
    app.MapHub<NewsletterLiveHub>(StaffNewsletterLiveAccess.Path, options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.ApplicationMaxBufferSize = 1024;
            options.TransportMaxBufferSize = 4096;
        })
        .RequireAuthorization(StaffNewsletterLiveAccess.PolicyName)
        .RequireCors(StaffNewsletterLiveAccess.CorsPolicy)
        .WithMetadata(new StaffLiveHubEndpointMetadata());
    // BHA-ADMIN-BADGE-001-PR03: the shared hint Hub, same limits, marker, Origin guard and negotiate CORS policy as above (no other Admin policy is widened).
    app.MapHub<AdminActivityHub>(StaffAdminActivityLiveAccess.Path, options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.ApplicationMaxBufferSize = 1024;
            options.TransportMaxBufferSize = 4096;
        })
        .RequireAuthorization(StaffAdminActivityLiveAccess.PolicyName)
        .RequireCors(StaffNewsletterLiveAccess.CorsPolicy)
        .WithMetadata(new StaffLiveHubEndpointMetadata());
}
app.MapHealthChecks(
    "/health/ready",
    new HealthCheckOptions
    {
        Predicate = registration =>
            registration.Tags.Contains(
                InfrastructureServiceCollectionExtensions.DatabaseReadinessTag)
    });

app.Run();

static RateLimitPartition<string> CreateAuthenticationLimiter(
    HttpContext context,
    int permitLimit,
    int windowSeconds)
{
    var partitionKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    return RateLimitPartition.GetFixedWindowLimiter(
        partitionKey,
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromSeconds(windowSeconds),
            QueueLimit = 0,
            AutoReplenishment = true
        });
}

static Task WriteAuthenticationProblemAsync(
    HttpContext httpContext,
    int status,
    string title,
    string detail)
{
    return Results.Problem(statusCode: status, title: title, detail: detail)
        .ExecuteAsync(httpContext);
}

public partial class Program;
