using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// PMS-CAL-001.1 correction C9: the connection addresses a test host should
/// present to the application.
///
/// <para>
/// TestServer never populates <c>HttpContext.Connection</c> — both addresses
/// are <c>null</c> — whereas real Kestrel always populates both. The board
/// gate now fails closed on a null or non-loopback address, so leaving the
/// TestServer default in place would mean every board test exercised a
/// connection shape that cannot occur in production, and the loopback rule
/// would be untestable. This models the real thing instead: loopback to
/// loopback by default, and whatever a boundary test explicitly asks for
/// otherwise (including <c>null</c>, which must fail closed).
/// </para>
///
/// <para>
/// This type lives in the test assembly and is applied only by the test
/// factory below. Production code has no knowledge of it: there is no header,
/// no configuration key and no branch in <c>TheBha.Api</c> that a caller could
/// use to declare its own address.
/// </para>
/// </summary>
public sealed class TestConnectionAddresses
{
    public IPAddress? LocalIpAddress { get; init; } = IPAddress.Loopback;
    public IPAddress? RemoteIpAddress { get; init; } = IPAddress.Loopback;
}

/// <summary>
/// Applies <see cref="TestConnectionAddresses"/> to every request before the
/// application's own pipeline runs, which is the only place a TestServer host
/// can stand in for what Kestrel would have set from the real socket.
/// </summary>
internal sealed class TestConnectionAddressStartupFilter(TestConnectionAddresses addresses) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
        app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                context.Connection.LocalIpAddress = addresses.LocalIpAddress;
                context.Connection.RemoteIpAddress = addresses.RemoteIpAddress;
                await nextMiddleware(context);
            });

            next(app);
        };
}

public sealed class PostgreSqlWebApplicationFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string _administrativeConnectionString;

    public PostgreSqlWebApplicationFactory()
    {
        var configuredConnectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__TheBhaDatabase");
        if (string.IsNullOrWhiteSpace(configuredConnectionString))
        {
            throw new InvalidOperationException(
                "ConnectionStrings__TheBhaDatabase must target a real PostgreSQL test server.");
        }

        var applicationBuilder = new NpgsqlConnectionStringBuilder(configuredConnectionString);
        var databasePrefix = new string(
            (applicationBuilder.Database ?? "thebha")
                .Where(character => char.IsAsciiLetterOrDigit(character) || character == '_')
                .ToArray());
        databasePrefix = string.IsNullOrWhiteSpace(databasePrefix) ? "thebha" : databasePrefix;
        databasePrefix = databasePrefix[..Math.Min(databasePrefix.Length, 20)];

        DatabaseName = $"{databasePrefix}_integration_{Guid.NewGuid():N}";
        applicationBuilder.Database = DatabaseName;
        applicationBuilder.Pooling = false;
        ConnectionString = applicationBuilder.ConnectionString;

        var administrativeBuilder = new NpgsqlConnectionStringBuilder(configuredConnectionString)
        {
            Database = "postgres",
            Pooling = false
        };
        _administrativeConnectionString = administrativeBuilder.ConnectionString;
    }

    public string DatabaseName { get; }

    /// <summary>CUST-WEB-HERO-001-CP01: this host's own picture directory, outside the source and build output, removed with the host.</summary>
    public string MediaRoot { get; } = Path.Combine(Path.GetTempPath(), "bha-hero-media-" + Guid.NewGuid().ToString("N"));
    /// <summary>BHA-NEWSLETTER-002: one Data Protection key ring for every host of this factory (a host built by <c>WithWebHostBuilder</c> would otherwise get its own and could not read what another stored), removed with the factory.</summary>
    public string KeysRoot { get; } = Path.Combine(Path.GetTempPath(), "bha-dp-keys-" + Guid.NewGuid().ToString("N"));
    public string ConnectionString { get; }
    public MutableTimeProvider Clock { get; } = new(TimeProvider.System.GetUtcNow());

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:TheBhaDatabase", ConnectionString);
        builder.UseSetting("WebsiteMedia:RootPath", MediaRoot);
        builder.UseSetting("DataProtection:KeysPath", KeysRoot);
        // BHA-NEWSLETTER-002: no host starts the confirmation-mail worker on its own; the tests drive the dispatcher by hand.
        builder.UseSetting("Website:Newsletter:WorkerEnabled", "false");
        // BHA-CHECKOUT-001-PR03: no host starts the e-mail outbox timer either; the tests that enable dispatch drive the dispatcher by hand.
        builder.UseSetting("Email:Outbox:WorkerEnabled", "false");

        // The host default (`reloadOnChange: true`) puts an inotify watch on
        // every appsettings file, and this suite builds one host per boundary
        // case. On Linux the per-user limit is 128 inotify instances (the
        // GitHub Actions runner's default too), so once the suite grew past
        // that the failures were `IOException: The configured user limit (128)
        // on the number of inotify instances has been reached` at
        // `WebApplication.CreateBuilder` — a resource exhaustion in the test
        // host, unrelated to anything under test, and one that would have hit
        // CI as readily as a workstation. No test depends on a configuration
        // *file* being re-read at runtime: the late-value cases deliberately
        // rebind the bound options object instead, which is what the gates
        // guard against.
        builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");

        // PMS-CAL-001.1 correction C9: model the supported local launch. The
        // Development configuration no longer enables the unauthenticated board
        // read on its own — a local LocalGate run opts in explicitly — so a test
        // host that wants the board must opt in the same way, rather than
        // inheriting it from an environment name.
        //
        // PMS-ADMIN-AUTH-001-CP07: this is only the read *flag*. The mode itself
        // is not set here: an ordinary host runs the Staff default, where the flag
        // is not consulted, and a suite that tests the local gates selects
        // LocalGate explicitly with WithLocalGate (below).
        //
        // This is applied as real configuration, and only when the host really
        // is Development, so a derived factory that switches to Production or
        // Staging is unaffected: it still starts from the shipped default, and
        // Program.cs's startup guard (which reads configuration, not options)
        // still sees false. Tests asserting gate-off behaviour override the
        // bound option instead.
        builder.ConfigureAppConfiguration((context, configuration) =>
        {
            if (context.HostingEnvironment.IsDevelopment())
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AdminCalendar:EnableUnauthenticatedRead"] = "true",
                });
            }
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);

            // Loopback to loopback unless a boundary test replaces it.
            services.TryAddSingleton(new TestConnectionAddresses());
            services.AddSingleton<IStartupFilter, TestConnectionAddressStartupFilter>();
        });
    }

    public sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    async Task IAsyncLifetime.InitializeAsync()
    {
        await using (var connection = new NpgsqlConnection(_administrativeConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE \"{DatabaseName}\"";
            await command.ExecuteNonQueryAsync();
        }

        await using var context = CreateDbContext();
        await context.Database.MigrateAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        Dispose();
        NpgsqlConnection.ClearAllPools();

        await using var connection = new NpgsqlConnection(_administrativeConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)";
        await command.ExecuteNonQueryAsync();

        if (Directory.Exists(MediaRoot))
        {
            Directory.Delete(MediaRoot, recursive: true);
        }

        if (Directory.Exists(KeysRoot))
        {
            Directory.Delete(KeysRoot, recursive: true);
        }
    }

    public TheBhaDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<TheBhaDbContext>()
            .UseNpgsql(
                ConnectionString,
                options => options.MigrationsAssembly("TheBha.Infrastructure"))
            .Options;
        return new TheBhaDbContext(options);
    }

    public async Task ResetDatabaseAsync()
    {
        await using var context = CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(
            """
            TRUNCATE TABLE
                "NoShowReminderDigestMembers",
                "EmailOutboxDeliveries",
                "EmailOutboxEvents",
                "BookingNotificationAudits",
                "BookingNotificationFallbacks",
                "StaffBookingNotificationPreferences",
                "ReservationManagementSessions",
                "ReservationManagementLinks",
                "ReservationArrivalEstimates",
                "ReservationArrivalRequests",
                "ReservationCreationRequests",
                "PaymentIpnObservations",
                "PaymentProviderEvents",
                "PaymentChargeEvidence",
                "RefundCancellations",
                "RefundApprovals",
                "RefundRequests",
                "StaffRefundGrants",
                "PaymentTransactions",
                "PaymentAttempts",
                "FolioEntries",
                "ReservationUnitNights",
                "ReservationUnits",
                "Reservations",
                "InventoryHoldItemNights",
                "InventoryHoldItems",
                "InventoryHolds",
                "StaffPropertyMemberships",
                "StaffAccounts",
                "AspNetUsers",
                "DailyInventoryControls",
                "DailyRoomRates",
                "RatePlans",
                "PhysicalRooms",
                "PropertyAmenities",
                "PropertyMedia",
                "RoomTypeAmenities",
                "RoomTypeMedia",
                "Amenities",
                "Media",
                "RoomTypes",
                "Properties",
                "WebsiteMenuItems",
                "WebsiteHeroSlides",
                "WebsiteHeroMedia",
                "WebsiteHero",
                "WebsiteSocialSettings",
                "NewsletterSubscriptions",
                "MenuActivityCutovers",
                "NewsletterVerificationRequests",
                "NewsletterOAuthStates",
                "NewsletterSenderSettings",
                "BlogAudits",
                "BlogCategoryPins",
                "BlogRevisionMedia",
                "BlogRevisionCategories",
                "BlogPostSlugs",
                "BlogPostRevisions",
                "BlogPostTranslations",
                "BlogPosts",
                "BlogMedia",
                "BlogSettings",
                "BlogCategorySlugs",
                "BlogCategoryTranslations",
                "BlogCategories"
            CASCADE;
            """);
        // BHA-NEWSLETTER-BADGE-001: the truncate emptied the activity (and the cursors) but not the stream's counter row (the migration seeds it and nothing it references was truncated):
        // a test starts at the stream's beginning.
        await context.Database.ExecuteSqlRawAsync("""UPDATE "MenuActivityStreams" SET "LastSequence" = 0""");

        // The CASCADE above also emptied the website tables (they reference StaffAccounts); every test starts
        // from the migration's seed, rebuilt from the catalog (CUST-WEB-HEADER-001-CP02).
        // ExecuteSqlRaw formats its text: the literal braces of a placeholder such as {what} are doubled.
        await context.Database.ExecuteSqlRawAsync(WebsiteTestSeed.InsertSql().Replace("{", "{{").Replace("}", "}}"));
        // CUST-WEB-HEADER-001-CP04: and the header menu as migration 12 seeds it (the tree, its version row and the en labels).
        await context.Database.ExecuteSqlRawAsync(TheBha.Infrastructure.Persistence.WebsiteMenuSeed.Sql);
        // CUST-WEB-HERO-001-CP01: and the home hero as migration 13 seeds it.
        await context.Database.ExecuteSqlRawAsync(TheBha.Infrastructure.Persistence.WebsiteHeroSeed.Sql);
        await context.Database.ExecuteSqlRawAsync(TheBha.Infrastructure.Persistence.WebsiteSocialSeed.Sql);
        // BHA-BLOG-001-CP01: and the featured-destinations category with the settings row, as migration AddBlogFoundation seeds them
        // (for the languages that exist now: Vietnamese and English).
        await context.Database.ExecuteSqlRawAsync(TheBha.Infrastructure.Persistence.BlogSeed.Sql);
    }
}

/// <summary>
/// PMS-ADMIN-AUTH-001-CP07: Staff is the default access mode, so a host that exercises the local
/// Development gates selects LocalGate explicitly, as a local operator does
/// (<c>AdminCalendar__AccessMode=LocalGate</c>) — never by inheriting it. Only Development hosts
/// can start with it; other environments refuse at startup.
/// </summary>
public static class LocalGateHosts
{
    public static WebApplicationFactory<Program> WithLocalGate(
        this WebApplicationFactory<Program> factory,
        Action<IWebHostBuilder>? configure = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting(TheBha.Api.AdminCalendarAccess.ModeKey, nameof(TheBha.Api.AdminCalendarAccessMode.LocalGate));
            configure?.Invoke(builder);
        });
}
