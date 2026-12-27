using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TheBha.Domain.Blog;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Identity;
using TheBha.Domain.Promotions;
using TheBha.Domain.Properties;
using TheBha.Domain.Scheduling;
using TheBha.Domain.Website;

namespace TheBha.Infrastructure.Persistence;

public sealed class TheBhaDbContext(DbContextOptions<TheBhaDbContext> options)
    : IdentityUserContext<CustomerAccount, Guid>(options)
{
    public DbSet<CustomerAccount> CustomerAccounts => Set<CustomerAccount>();
    public DbSet<StaffAccount> StaffAccounts => Set<StaffAccount>();
    public DbSet<StaffPropertyMembership> StaffPropertyMemberships => Set<StaffPropertyMembership>();
    public DbSet<InventoryHold> InventoryHolds => Set<InventoryHold>();
    public DbSet<InventoryHoldItem> InventoryHoldItems => Set<InventoryHoldItem>();
    public DbSet<InventoryHoldItemNight> InventoryHoldItemNights => Set<InventoryHoldItemNight>();
    public DbSet<Reservation> Reservations => Set<Reservation>();
    public DbSet<FolioEntry> FolioEntries => Set<FolioEntry>();
    public DbSet<PaymentAttempt> PaymentAttempts => Set<PaymentAttempt>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<PaymentProviderEvent> PaymentProviderEvents => Set<PaymentProviderEvent>();
    public DbSet<PaymentChargeEvidence> PaymentChargeEvidence => Set<PaymentChargeEvidence>();
    public DbSet<PaymentIpnObservation> PaymentIpnObservations => Set<PaymentIpnObservation>();
    public DbSet<StaffRefundGrant> StaffRefundGrants => Set<StaffRefundGrant>();
    public DbSet<RefundRequest> RefundRequests => Set<RefundRequest>();
    public DbSet<RefundApproval> RefundApprovals => Set<RefundApproval>();
    public DbSet<RefundCancellation> RefundCancellations => Set<RefundCancellation>();
    public DbSet<ReservationCreationRequest> ReservationCreationRequests => Set<ReservationCreationRequest>();
    public DbSet<ReservationManagementLink> ReservationManagementLinks => Set<ReservationManagementLink>();
    public DbSet<ReservationManagementSession> ReservationManagementSessions => Set<ReservationManagementSession>();
    public DbSet<ReservationArrivalEstimate> ReservationArrivalEstimates => Set<ReservationArrivalEstimate>();
    public DbSet<ReservationArrivalRequest> ReservationArrivalRequests => Set<ReservationArrivalRequest>();
    public DbSet<TheBha.Domain.Notifications.EmailOutboxEvent> EmailOutboxEvents => Set<TheBha.Domain.Notifications.EmailOutboxEvent>();
    public DbSet<TheBha.Domain.Notifications.NoShowReminderDigestMember> NoShowReminderDigestMembers => Set<TheBha.Domain.Notifications.NoShowReminderDigestMember>();
    public DbSet<TheBha.Domain.Notifications.EmailOutboxDelivery> EmailOutboxDeliveries => Set<TheBha.Domain.Notifications.EmailOutboxDelivery>();
    public DbSet<TheBha.Domain.Notifications.StaffBookingNotificationPreference> StaffBookingNotificationPreferences => Set<TheBha.Domain.Notifications.StaffBookingNotificationPreference>();
    public DbSet<TheBha.Domain.Notifications.BookingNotificationFallback> BookingNotificationFallbacks => Set<TheBha.Domain.Notifications.BookingNotificationFallback>();
    public DbSet<TheBha.Domain.Notifications.BookingNotificationAudit> BookingNotificationAudits => Set<TheBha.Domain.Notifications.BookingNotificationAudit>();
    public DbSet<ReservationUnit> ReservationUnits => Set<ReservationUnit>();
    public DbSet<ReservationUnitNight> ReservationUnitNights => Set<ReservationUnitNight>();
    public DbSet<CatalogContentAudit> CatalogContentAudits => Set<CatalogContentAudit>();
    public DbSet<AdminCatalogCreateOperation> AdminCatalogCreateOperations => Set<AdminCatalogCreateOperation>();
    public DbSet<CatalogUpload> CatalogUploads => Set<CatalogUpload>();
    public DbSet<Property> Properties => Set<Property>();
    public DbSet<RoomType> RoomTypes => Set<RoomType>();
    public DbSet<RatePlan> RatePlans => Set<RatePlan>();
    public DbSet<DailyRoomRate> DailyRoomRates => Set<DailyRoomRate>();
    public DbSet<DailyInventoryControl> DailyInventoryControls => Set<DailyInventoryControl>();
    public DbSet<PhysicalRoom> PhysicalRooms => Set<PhysicalRoom>();
    public DbSet<Amenity> Amenities => Set<Amenity>();
    public DbSet<Media> Media => Set<Media>();
    public DbSet<PropertyAmenity> PropertyAmenities => Set<PropertyAmenity>();
    public DbSet<RoomTypeAmenity> RoomTypeAmenities => Set<RoomTypeAmenity>();
    public DbSet<PropertyMedia> PropertyMedia => Set<PropertyMedia>();
    public DbSet<RoomTypeMedia> RoomTypeMedia => Set<RoomTypeMedia>();
    public DbSet<RoomBlock> RoomBlocks => Set<RoomBlock>();
    public DbSet<RoomOccupancySegment> RoomOccupancySegments => Set<RoomOccupancySegment>();
    public DbSet<RoomOccupancySegmentAudit> RoomOccupancySegmentAudits => Set<RoomOccupancySegmentAudit>();
    public DbSet<WebsiteLanguage> WebsiteLanguages => Set<WebsiteLanguage>();
    public DbSet<WebsiteTranslation> WebsiteTranslations => Set<WebsiteTranslation>();
    public DbSet<WebsiteCurrency> WebsiteCurrencies => Set<WebsiteCurrency>();
    public DbSet<WebsiteMenuItem> WebsiteMenuItems => Set<WebsiteMenuItem>();
    public DbSet<WebsiteMenuState> WebsiteMenuState => Set<WebsiteMenuState>();
    public DbSet<WebsiteHeroMedia> WebsiteHeroMedia => Set<WebsiteHeroMedia>();
    public DbSet<WebsiteHeroSlide> WebsiteHeroSlides => Set<WebsiteHeroSlide>();
    public DbSet<WebsiteHeroSettings> WebsiteHero => Set<WebsiteHeroSettings>();
    public DbSet<WebsiteSocialSettings> WebsiteSocialSettings => Set<WebsiteSocialSettings>();
    public DbSet<NewsletterSubscription> NewsletterSubscriptions => Set<NewsletterSubscription>();
    public DbSet<NewsletterSubscriptionAudit> NewsletterSubscriptionAudits => Set<NewsletterSubscriptionAudit>();
    public DbSet<NewsletterSenderSettings> NewsletterSenderSettings => Set<NewsletterSenderSettings>();
    public DbSet<NewsletterOAuthState> NewsletterOAuthStates => Set<NewsletterOAuthState>();
    public DbSet<NewsletterVerificationRequest> NewsletterVerificationRequests => Set<NewsletterVerificationRequest>();
    public DbSet<NewsletterVerificationActivity> NewsletterVerificationActivities => Set<NewsletterVerificationActivity>();
    public DbSet<MenuActivityStream> MenuActivityStreams => Set<MenuActivityStream>();
    public DbSet<StaffMenuSeen> StaffMenuSeen => Set<StaffMenuSeen>();
    public DbSet<MenuActivityCutover> MenuActivityCutovers => Set<MenuActivityCutover>();
    public DbSet<AdminActivity> AdminActivities => Set<AdminActivity>();
    public DbSet<StaffMenuPropertySeen> StaffMenuPropertySeen => Set<StaffMenuPropertySeen>();
    public DbSet<StaffEntitySeen> StaffEntitySeen => Set<StaffEntitySeen>();
    public DbSet<Promotion> Promotions => Set<Promotion>();
    public DbSet<PromotionMedia> PromotionMedia => Set<PromotionMedia>();
    public DbSet<PromotionAudit> PromotionAudits => Set<PromotionAudit>();
    public DbSet<BookingPromotionApplication> BookingPromotionApplications => Set<BookingPromotionApplication>();
    public DbSet<BlogCategory> BlogCategories => Set<BlogCategory>();
    public DbSet<BlogCategoryTranslation> BlogCategoryTranslations => Set<BlogCategoryTranslation>();
    public DbSet<BlogCategorySlug> BlogCategorySlugs => Set<BlogCategorySlug>();
    public DbSet<BlogCategoryPin> BlogCategoryPins => Set<BlogCategoryPin>();
    public DbSet<BlogPost> BlogPosts => Set<BlogPost>();
    public DbSet<BlogPostTranslation> BlogPostTranslations => Set<BlogPostTranslation>();
    public DbSet<BlogPostRevision> BlogPostRevisions => Set<BlogPostRevision>();
    public DbSet<BlogRevisionCategory> BlogRevisionCategories => Set<BlogRevisionCategory>();
    public DbSet<BlogRevisionMedia> BlogRevisionMedia => Set<BlogRevisionMedia>();
    public DbSet<BlogPostSlug> BlogPostSlugs => Set<BlogPostSlug>();
    public DbSet<BlogMedia> BlogMedia => Set<BlogMedia>();
    public DbSet<BlogMediaVariant> BlogMediaVariants => Set<BlogMediaVariant>();
    public DbSet<BlogSettings> BlogSettings => Set<BlogSettings>();

    /// <summary>BHA-CONTENT-PERSIST-001-C1: which content-pack rows an import has placed; see <see cref="ContentPack.ContentPackLedgerEntry"/>.</summary>
    public DbSet<ContentPack.ContentPackLedgerEntry> ContentPackLedger => Set<ContentPack.ContentPackLedgerEntry>();
    public DbSet<BlogAudit> BlogAudits => Set<BlogAudit>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(TheBhaDbContext).Assembly);
    }
}
