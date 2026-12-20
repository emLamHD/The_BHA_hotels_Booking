using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Application.Properties;
using TheBha.Application.Scheduling;
using TheBha.Application.Website;

namespace TheBha.Infrastructure.Persistence;

public static class InfrastructureServiceCollectionExtensions
{
    public const string DatabaseConnectionStringName = "TheBhaDatabase";
    public const string DatabaseReadinessTag = "database-ready";

    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = configuration.GetConnectionString(DatabaseConnectionStringName);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Connection string 'ConnectionStrings:TheBhaDatabase' is not configured.");
        }

        services.AddDbContext<TheBhaDbContext>(options =>
            options.UseNpgsql(
                connectionString,
                npgsqlOptions => npgsqlOptions.MigrationsAssembly("TheBha.Infrastructure")));

        services.AddScoped<IPropertyCatalogQueries, PropertyCatalogQueries>();
        services.AddScoped<IAdminCatalog, AdminCatalogService>();
        services.AddScoped<TheBha.Application.Promotions.IAdminPromotions, AdminPromotionService>();
        services.AddScoped<TheBha.Application.Promotions.IWebsitePromotions, WebsitePromotionService>();
        services.AddScoped<TheBha.Application.Blog.IAdminBlog, AdminBlogService>();
        services.AddScoped<TheBha.Application.Blog.IWebsiteBlog, WebsiteBlogService>();
        // BHA-BLOG-001-CP02: one pipeline per process, so the limit on pictures decoded at once holds across requests.
        services.AddSingleton<TheBha.Application.Blog.IBlogImagePipeline, TheBha.Infrastructure.BlogImages.SkiaBlogImagePipeline>();
        services.AddScoped<TheBha.Application.Blog.IBlogMediaMaintenance, BlogMediaMaintenanceService>();
        services.AddSingleton<ICatalogMediaStorage>(new TheBha.Infrastructure.CatalogMedia.LocalCatalogMediaStorage(configuration["WebsiteMedia:RootPath"]));
        services.AddSingleton<ICatalogImageDecoder, TheBha.Infrastructure.CatalogMedia.CatalogImageDecoder>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IDailyRoomRateStore, DailyRoomRateStore>();
        services.AddScoped<IDailyRoomRatePricing, DailyRoomRatePricing>();
        services.AddScoped<IDailyRoomRateQueries, DailyRoomRateQueries>();
        services.AddScoped<IDailyInventoryControlStore, DailyInventoryControlStore>();
        services.AddScoped<IDailyInventoryControlCommands, DailyInventoryControlCommands>();
        services.AddScoped<IDailyInventoryQueries, DailyInventoryQueries>();
        services.AddScoped<IAvailabilityDataSource, AvailabilityDataSource>();
        services.AddScoped<IAvailabilitySearch, AvailabilitySearch>();
        // BHA-CHECKOUT-001-PR05: the intake switches, validated here so a bad value stops the host before it listens. Direct is off for every Property and new reservations are accepted unless configured otherwise.
        services.AddSingleton((configuration.GetSection(BookingIntakeOptions.SectionName).Get<BookingIntakeOptions>() ?? new BookingIntakeOptions()).Build());
        services.AddScoped<IBookingHoldCreationStore, BookingHoldCreationStore>();
        services.AddScoped<IBookingHoldCreation, BookingHoldCreation>();
        // BHA-CHECKOUT-001-PR15C1/C2: online-payment attempts. The Property allowlist is validated here (a bad value stops the host before it listens). The provider of a NEW attempt can only come from a registered IPaymentCheckoutGateway, never from
        // configuration: none is registered at runtime (no adapter exists), so the policy has no provider: a new attempt is refused at the gates (stop, then allowlist, then provider; the empty default allowlist is 409 payment.online-unavailable) before the quota and stock locks, with no Hold or attempt written, and an existing attempt is still replayed. The capability is resolved lazily,
        // at first use, so a test host that registers a fake after this method still reaches the policy and the session steps.
        var onlinePaymentPropertyIds = (configuration.GetSection(OnlinePaymentOptions.SectionName).Get<OnlinePaymentOptions>() ?? new OnlinePaymentOptions()).BuildPropertyIds();
        services.AddSingleton(provider => new OnlinePaymentPolicy(
            provider.GetRequiredService<BookingIntake>().AcceptingNewReservations,
            onlinePaymentPropertyIds,
            provider.GetService<IPaymentCheckoutGateway>() is { Provider: { Length: > 0 } capabilityProvider } && !string.IsNullOrWhiteSpace(capabilityProvider) ? capabilityProvider : null,
            provider.GetService<IPaymentCheckoutGateway>()?.BindsMerchant ?? false));
        services.AddScoped<IPaymentAttemptStore, PaymentAttemptStore>();
        // BHA-CHECKOUT-001 webhook intake: the inbox store of POST /api/v1/payments/webhooks/{provider}. No gateway is registered at runtime (a test host registers a fake), so the route answers 404 on every real host; no worker is registered here.
        services.AddScoped<IPaymentProviderEventStore, PaymentProviderEventStore>();
        // BHA-CHECKOUT-001 payment inbox worker host wiring: Booking:OnlinePayment:InboxWorker:Enabled (default false). Off, nothing of the inbox worker path is registered; on, see PaymentInboxRecoveryWorkerRegistration.
        services.AddPaymentInboxRecoveryWorkerIfEnabled(configuration);
        services.AddScoped<IPaymentAttemptCreation>(provider =>
        {
            var store = provider.GetRequiredService<IPaymentAttemptStore>();
            return new PaymentAttemptSessionCreation(
                new PaymentAttemptCreation(provider.GetRequiredService<TheBha.Application.Customers.ICurrentCustomer>(), store),
                store,
                provider.GetService<IPaymentCheckoutGateway>(),
                provider.GetRequiredService<TimeProvider>());
        });
        services.AddScoped<IPaymentAttemptRead>(provider => new PaymentAttemptSessionRead(
            new PaymentAttemptRead(provider.GetRequiredService<TheBha.Application.Customers.ICurrentCustomer>(), provider.GetRequiredService<IPaymentAttemptStore>()),
            provider.GetService<IPaymentCheckoutGateway>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddScoped<IDirectReservationCreationStore, DirectReservationCreationStore>();
        services.AddScoped<IDirectReservationCreation, DirectReservationCreation>();
        services.AddScoped<IBookingHoldConfirmationStore, BookingHoldConfirmationStore>();
        services.AddScoped<IBookingHoldConfirmation, BookingHoldConfirmation>();
        services.AddSingleton<IReservationIdGenerator, CryptographicReservationIdGenerator>();
        services.AddScoped<IReservationReadStore, ReservationReadStore>();
        services.AddScoped<IReservationRead, ReservationRead>();
        services.AddScoped<IBookingHoldReadStore, BookingHoldReadStore>();
        services.AddScoped<IBookingHoldRead, BookingHoldRead>();
        services.AddScoped<IBookingHoldCancellationStore, BookingHoldCancellationStore>();
        services.AddScoped<IBookingHoldCancellation, BookingHoldCancellation>();
        services.AddScoped<ReservationCancellationStore>(); // PR12A: also used directly by the /manage cancel, for the one shared cancellation transaction
        services.AddScoped<IReservationCancellationStore>(provider => provider.GetRequiredService<ReservationCancellationStore>());
        // BHA-CHECKOUT-001-PR12A: the self-cancel list (Booking:ReservationManagement:SelfCancel:PropertyIds) for POST /manage/cancel, empty = off everywhere; its own gate, independent of the pilots above.
        services.AddSingleton((configuration.GetSection(SelfCancelPilotOptions.SectionName).Get<SelfCancelPilotOptions>() ?? new SelfCancelPilotOptions()).Build());
        // BHA-CHECKOUT-001-PR12C: the arrival-request list (Booking:ReservationManagement:ArrivalRequests:PropertyIds) for POST /manage/arrival-requests, empty = off everywhere; its own gate.
        services.AddSingleton((configuration.GetSection(ArrivalRequestPilotOptions.SectionName).Get<ArrivalRequestPilotOptions>() ?? new ArrivalRequestPilotOptions()).Build());
        services.AddScoped<IReservationCheckInStore, ReservationCheckInStore>();
        services.AddScoped<IReservationNoShowStore, ReservationNoShowStore>();
        services.AddScoped<IReservationStaffCancellationStore, ReservationStaffCancellationStore>();
        // BHA-CHECKOUT-001-PR10B: the no-show pilot list (Booking:NoShow:PropertyIds), empty = off everywhere; independent of the Direct sale switch above.
        services.AddSingleton((configuration.GetSection(NoShowPilotOptions.SectionName).Get<NoShowPilotOptions>() ?? new NoShowPilotOptions()).Build());
        // BHA-CHECKOUT-001-PR10C: the cancellation pilot list (Booking:Cancellation:PropertyIds), empty = off everywhere; independent of the Direct sale switch and of the no-show pilot.
        services.AddSingleton((configuration.GetSection(CancellationPilotOptions.SectionName).Get<CancellationPilotOptions>() ?? new CancellationPilotOptions()).Build());
        // BHA-CHECKOUT-001-PR11B: the Arrivals pilot list (Booking:Arrivals:PropertyIds), empty = off everywhere; independent of the no-show and cancellation pilots.
        services.AddSingleton((configuration.GetSection(ArrivalsPilotOptions.SectionName).Get<ArrivalsPilotOptions>() ?? new ArrivalsPilotOptions()).Build());
        services.AddScoped<IReservationArrivalsQuery, ReservationArrivalsQuery>();
        services.AddScoped<IStaffArrivalRequestQuery, StaffArrivalRequestQuery>(); // BHA-CHECKOUT-001-PR12D: read only, behind the same arrival-request gate as the intake.
        services.AddScoped<IStaffArrivalRequestDecisionStore, StaffArrivalRequestDecisionStore>(); // BHA-CHECKOUT-001-PR12E: the Manager's decision, behind the same gate.
        // BHA-CHECKOUT-001-PR11D: the no-show review reminder PRODUCER (queues an internal outbox event only). Off by default (Booking:NoShowReminders:WorkerEnabled=false, PropertyIds empty); needs the Arrivals AND no-show pilots too.
        // Not ready to switch on before PR11E (handler, template, recipients, pre-send guards).
        var noShowReminders = (configuration.GetSection(NoShowReminderOptions.SectionName).Get<NoShowReminderOptions>() ?? new NoShowReminderOptions()).Build(); // throws at start-up on a bad list or origin, never printing the value
        services.AddSingleton(noShowReminders);
        services.AddScoped<INoShowReminderScan, TheBha.Infrastructure.Persistence.Notifications.NoShowReminderScan>();
        services.AddHostedService<TheBha.Infrastructure.Persistence.Notifications.NoShowReminderWorker>();
        services.AddScoped<IReservationCancellation, ReservationCancellation>();
        services.AddSingleton<IGuestAccessTokenGenerator, CryptographicGuestAccessTokenGenerator>();
        services.AddScoped<IFolioPosting, FolioPostingStore>();
        services.AddScoped<IFolioReader, FolioReader>();
        // BHA-CHECKOUT-001-PR13A: the Staff folio balance read (Booking:Folio:PropertyIds), empty = off everywhere; its own gate, independent of every list above.
        services.AddSingleton((configuration.GetSection(FolioPilotOptions.SectionName).Get<FolioPilotOptions>() ?? new FolioPilotOptions()).Build());
        services.AddScoped<IStaffFolioBalanceQuery, StaffFolioBalanceQuery>();
        // BHA-CHECKOUT-001-PR17: the payment exception queue read (Booking:PaymentExceptionQueue:PropertyIds), empty = off everywhere; its own list, never Booking:Folio or Booking:OnlinePayment.
        services.AddSingleton((configuration.GetSection(PaymentExceptionQueuePilotOptions.SectionName).Get<PaymentExceptionQueuePilotOptions>() ?? new PaymentExceptionQueuePilotOptions()).Build());
        services.AddScoped<IPaymentExceptionQueueReader, PaymentExceptionQueueReader>(); // BHA-CHECKOUT-001-PR17: the one GET behind PaymentExceptionQueueRead; nothing else resolves it
        // BHA-CHECKOUT-001-PR13B: the Staff cash payment write (Booking:Folio:CashPaymentPropertyIds), a second, independent gate; empty = off everywhere.
        services.AddSingleton((configuration.GetSection(FolioPilotOptions.SectionName).Get<FolioCashPaymentPilotOptions>() ?? new FolioCashPaymentPilotOptions()).Build());
        services.AddScoped<IStaffCashPaymentStore, StaffCashPaymentStore>();
        services.AddScoped<IReservationManagementLinkIssuer, ReservationManagementLinkIssuer>();
        services.AddScoped<IReservationManagementExchangeStore, ReservationManagementExchangeStore>();
        services.AddScoped<IReservationManagementExchange, ReservationManagementExchange>();
        services.AddScoped<IReservationManagementStore, ReservationManagementStore>();
        services.AddScoped<IReservationManagement, ReservationManagement>();
        services.AddScoped<IAssignmentMutationStore, AssignmentMutationStore>();
        services.AddScoped<IOperationalBlockMutationStore, OperationalBlockMutationStore>();
        services.AddScoped<IReservationBoardDataSource, ReservationBoardDataLoader>();
        services.AddScoped<IReservationBoardQuery, ReservationBoardQuery>();
        services.AddScoped<TheBha.Application.Activity.IAdminActivityRecorder, TheBha.Infrastructure.Persistence.Activity.AdminActivityRecorder>();
        services.AddScoped<IWebsiteSettingsStore, WebsiteSettingsStore>();
        services.AddScoped<IWebsitePublicReader, WebsitePublicReader>();
        services.AddScoped<IContentCatalog, ContentCatalog>();
        services.AddScoped<IWebsiteLanguagePacks, WebsiteLanguagePackService>();
        services.AddScoped<IWebsiteDisplayPricing, WebsiteDisplayPricing>();
        services.AddScoped<IWebsiteMenus, WebsiteMenuService>();
        // CUST-WEB-HERO-001-CP01: where uploaded hero pictures live is the host's choice (WebsiteMedia:RootPath); unset = uploads unavailable, nothing else changes.
        services.AddSingleton<IHeroMediaStorage>(new TheBha.Infrastructure.HeroMedia.LocalHeroMediaStorage(configuration["WebsiteMedia:RootPath"]));
        services.AddScoped<IWebsiteHero, WebsiteHeroService>();
        services.AddScoped<IWebsiteSocialSettings, WebsiteSocialSettingsService>();
        services.AddScoped<INewsletterSubscriptions, NewsletterSubscriptionService>();
        // BHA-NEWSLETTER-003: Staff add, edit, invite, unsubscribe, archive and delete.
        services.AddScoped<INewsletterSubscriptionAdmin, NewsletterSubscriptionAdminService>();
        services.AddScoped<IMenuUnseen, MenuUnseenService>();
        // BHA-ADMIN-BADGE-001-PR14: the Newsletter cutover, run only by its operator command.
        services.AddScoped<INewsletterActivityCutover, TheBha.Infrastructure.Persistence.Newsletter.NewsletterActivityCutover>();
        // BHA-ADMIN-BADGE-001-PR03: one class reads the shared per-menu unseen state and judges who may read a menu; the host supplies AdminMenuRoles from its permission map.
        services.AddScoped<TheBha.Infrastructure.Persistence.Activity.AdminMenuUnseenService>();
        services.AddScoped<TheBha.Application.Activity.IAdminMenuUnseen>(sp => sp.GetRequiredService<TheBha.Infrastructure.Persistence.Activity.AdminMenuUnseenService>());
        services.AddScoped<TheBha.Application.Activity.IAdminMenuAccess>(sp => sp.GetRequiredService<TheBha.Infrastructure.Persistence.Activity.AdminMenuUnseenService>());
        // BHA-NEWSLETTER-002: Gmail sender, confirmation e-mails (outbox) and the worker that sends them. NewsletterOptions is registered by the host.
        services.AddSingleton<TheBha.Infrastructure.Persistence.Newsletter.NewsletterSecretProtector>();
        services.AddHttpClient<IGoogleMailGateway, TheBha.Infrastructure.Persistence.Newsletter.GoogleMailGateway>(
                TheBha.Infrastructure.Persistence.Newsletter.GoogleMailGateway.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddScoped<INewsletterSender, TheBha.Infrastructure.Persistence.Newsletter.NewsletterSenderService>();
        services.AddScoped<INewsletterVerificationDispatcher, TheBha.Infrastructure.Persistence.Newsletter.NewsletterVerificationDispatcher>();
        services.AddHostedService<TheBha.Infrastructure.Persistence.Newsletter.NewsletterVerificationWorker>();
        // BHA-CHECKOUT-001-PR03: the transactional e-mail outbox. Everything is off by default (Email:Outbox:DispatchEnabled / WorkerEnabled) and no handler or template is registered here: the booking mails belong to PR07.
        var emailOutbox = configuration.GetSection(TheBha.Application.Notifications.EmailOutboxOptions.SectionName).Get<TheBha.Application.Notifications.EmailOutboxOptions>() ?? new TheBha.Application.Notifications.EmailOutboxOptions();
        emailOutbox.Validate();
        services.AddSingleton(emailOutbox);
        services.AddSingleton<TheBha.Infrastructure.Persistence.Notifications.EmailOutboxProtector>();
        services.AddSingleton<TheBha.Application.Notifications.EmailTemplateRenderer>();
        services.AddHttpClient<TheBha.Application.Notifications.IEmailTransport, TheBha.Infrastructure.Persistence.Notifications.ResendEmailTransport>(
                TheBha.Infrastructure.Persistence.Notifications.ResendEmailTransport.HttpClientName, (provider, client) => client.Timeout = TimeSpan.FromSeconds(provider.GetRequiredService<TheBha.Application.Notifications.EmailOutboxOptions>().HttpTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddScoped<TheBha.Application.Notifications.IEmailOutbox, TheBha.Infrastructure.Persistence.Notifications.EmailOutboxStore>();
        services.AddScoped<TheBha.Application.Notifications.IEmailOutboxFailures, TheBha.Infrastructure.Persistence.Notifications.EmailOutboxFailureReader>();
        services.AddScoped<TheBha.Application.Notifications.IEmailOutboxDispatcher, TheBha.Infrastructure.Persistence.Notifications.EmailOutboxDispatcher>();
        services.AddHostedService<TheBha.Infrastructure.Persistence.Notifications.EmailOutboxWorker>();
        // BHA-CHECKOUT-001-PR04: who receives booking notifications. The chain Managers are declared by the operator (BookingNotifications:ChainManagers, empty by default) and validated here, at start-up.
        var bookingNotifications = configuration.GetSection(TheBha.Application.Notifications.BookingNotificationOptions.SectionName).Get<TheBha.Application.Notifications.BookingNotificationOptions>() ?? new TheBha.Application.Notifications.BookingNotificationOptions();
        services.AddSingleton(new TheBha.Infrastructure.Persistence.Notifications.BookingNotificationChain(bookingNotifications.Validate()));
        services.AddScoped<TheBha.Application.Notifications.IBookingNotificationRecipients, TheBha.Infrastructure.Persistence.Notifications.BookingNotificationRecipientResolver>();
        services.AddScoped<TheBha.Application.Notifications.IAdminBookingNotifications, TheBha.Infrastructure.Persistence.Notifications.AdminBookingNotificationService>();
        // BHA-CHECKOUT-001-PR07: the booking-confirmation mails. The pre-send guards are always registered (a delivery queued earlier is still re-checked after the feature is switched off). The handler and the templates exist
        // only when the feature is on, the Customer_Web origin is valid AND the provider is configured: otherwise ReservationConfirmed has no handler, so it stays Pending, spends no attempt and issues no link.
        var bookingConfirmation = configuration.GetSection(TheBha.Application.Notifications.BookingConfirmationEmailOptions.SectionName).Get<TheBha.Application.Notifications.BookingConfirmationEmailOptions>() ?? new TheBha.Application.Notifications.BookingConfirmationEmailOptions();
        bookingConfirmation.CustomerWebOrigin = bookingConfirmation.NormalizedOrigin(); // throws on a malformed origin, at start-up
        services.AddSingleton(bookingConfirmation);
        services.AddScoped<TheBha.Application.Notifications.IEmailDeliveryPreSendGuard, TheBha.Infrastructure.Persistence.Notifications.StaffRecipientStillEligibleGuard>();
        services.AddScoped<TheBha.Application.Notifications.IEmailDeliveryPreSendGuard, TheBha.Infrastructure.Persistence.Notifications.GuestLinkStillValidGuard>();
        services.AddScoped<TheBha.Application.Notifications.IEmailDeliveryPreSendGuard, TheBha.Infrastructure.Persistence.Notifications.AccountReservationStillConfirmedGuard>();
        if (bookingConfirmation.IsActive(emailOutbox))
        {
            services.AddSingleton<TheBha.Application.Notifications.IEmailTemplate, TheBha.Application.Notifications.BookingGuestEmailTemplate>();
            services.AddSingleton<TheBha.Application.Notifications.IEmailTemplate, TheBha.Application.Notifications.BookingAccountEmailTemplate>();
            services.AddSingleton<TheBha.Application.Notifications.IEmailTemplate, TheBha.Application.Notifications.BookingStaffEmailTemplate>();
            services.AddScoped<TheBha.Application.Notifications.IEmailOutboxEventHandler, TheBha.Infrastructure.Persistence.Notifications.BookingConfirmationEmailHandler>();
        }
        // BHA-CHECKOUT-001-PR11F: the reminder DIGEST mail (it replaces PR11E's one-mail-per-booking path; there is no parallel mode). The pre-send guards are always registered, so a delivery fanned out earlier is still judged even
        // though the handler is absent: the digest guard stops it when delivery is off, and the legacy guard stops any PR11E per-booking delivery that was already queued (that purpose has no handler any more). The digest handler
        // and template exist only when delivery is on (its Admin_Web origin was validated above) AND the outbox provider is configured; otherwise ReservationNoShowReviewDigest has no handler, stays Pending and creates no delivery.
        // The collector (and its worker) gathers PR11D's due events into digests; it runs only while delivery, outbox dispatch and the provider are all on. Dispatch itself stays under the outbox's own switches.
        services.AddScoped<TheBha.Application.Notifications.IEmailDeliveryPreSendGuard, TheBha.Infrastructure.Persistence.Notifications.NoShowReviewDigestStillDueGuard>();
        services.AddScoped<TheBha.Application.Notifications.IEmailDeliveryPreSendGuard, TheBha.Infrastructure.Persistence.Notifications.NoShowReviewLegacyRetiredGuard>();
        if (noShowReminders.DeliveryEnabled && emailOutbox.Resend.IsConfigured)
        {
            services.AddSingleton<TheBha.Application.Notifications.IEmailTemplate, TheBha.Application.Notifications.NoShowReviewDigestEmailTemplate>();
            services.AddScoped<TheBha.Application.Notifications.IEmailOutboxEventHandler, TheBha.Infrastructure.Persistence.Notifications.NoShowReviewDigestHandler>();
        }

        services.AddScoped<INoShowReminderDigestCollector, TheBha.Infrastructure.Persistence.Notifications.NoShowReminderDigestCollector>();
        services.AddHostedService<TheBha.Infrastructure.Persistence.Notifications.NoShowReminderDigestWorker>();
        services.AddScoped<DevelopmentDataSeeder>();
        services.AddScoped<TheBha.Infrastructure.Persistence.Demo.RiversideDemoSeeder>();
        services.AddScoped<TheBha.Infrastructure.Persistence.Demo.PromotionDemoSeeder>();

        services
            .AddHealthChecks()
            .AddDbContextCheck<TheBhaDbContext>(
                name: "postgresql",
                failureStatus: HealthStatus.Unhealthy,
                tags: [DatabaseReadinessTag]);

        return services;
    }
}
