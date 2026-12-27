using System.Text.Json;
using System.Text.Encodings.Web;

namespace TheBha.Infrastructure.ContentPack;

/// <summary>
/// BHA-CONTENT-PERSIST-001: what a content pack holds, in the order it is written, and why every other table is not in it.
/// A pack is the website's content as one database serves it (catalog, promotions, Blog) as rows plus the picture files those
/// rows need. The exporter refuses a database that has a table this class does not classify, so a new table can never be left
/// out silently.
/// </summary>
public static class ContentPackSpec
{
    public const int FormatVersion = 1;

    /// <summary>Stands for the Customer origin in <c>Media.Url</c>; the importer puts the target's origin there.</summary>
    public const string OriginToken = "{{MEDIA_ORIGIN}}";

    /// <summary>Stands for the Staff account the operator names at import; a pack never carries a source Staff id.</summary>
    public const string ActorToken = "@actor";

    /// <summary>The importer's own advisory-lock key (not the booking registry's): one import at a time per database.</summary>
    public const long AdvisoryLockKey = 0x4248_4143_5041_434B; // "BHACPACK"

    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = false };

    /// <summary>Property-scoped selection: <c>@pids</c> is the uuid[] of the properties the operator named.</summary>
    private const string Roomtypes = "(SELECT \"Id\" FROM \"RoomTypes\" WHERE \"PropertyId\" = ANY(@pids))";

    /// <summary>Included tables in dependency order (a table follows everything it refers to). <c>Where</c> is a predicate on alias <c>t</c>.</summary>
    public static readonly IReadOnlyList<(string Table, string Where)> Included =
    [
        // The website's configuration. Every migrated database already has a default of each; the pack carries what the source holds now, and the importer
        // applies it only over a row that is still the migration's default (see ContentPackImporter).
        ("WebsiteCurrencies", "true"),
        ("WebsiteLanguages", "true"),
        ("WebsiteTranslations", "true"),
        ("WebsiteHero", "true"),
        ("WebsiteHeroMedia", "true"),
        ("WebsiteHeroSlides", "true"),
        ("WebsiteMenu", "true"),
        ("WebsiteMenuItems", "true"),
        ("WebsiteSocialSettings", "true"),
        ("Properties", "t.\"Id\" = ANY(@pids)"),
        ("Amenities", "t.\"Id\" IN (SELECT \"AmenityId\" FROM \"PropertyAmenities\" WHERE \"PropertyId\" = ANY(@pids) UNION SELECT \"AmenityId\" FROM \"RoomTypeAmenities\" WHERE \"RoomTypeId\" IN " + Roomtypes + ")"),
        ("RatePlans", "t.\"PropertyId\" = ANY(@pids)"),
        ("RoomTypes", "t.\"PropertyId\" = ANY(@pids)"),
        ("PropertyAmenities", "t.\"PropertyId\" = ANY(@pids)"),
        ("RoomTypeAmenities", "t.\"RoomTypeId\" IN " + Roomtypes),
        ("PhysicalRooms", "t.\"PropertyId\" = ANY(@pids)"),
        ("Media", "t.\"Id\" IN (SELECT \"MediaId\" FROM \"PropertyMedia\" WHERE \"PropertyId\" = ANY(@pids) UNION SELECT \"MediaId\" FROM \"RoomTypeMedia\" WHERE \"RoomTypeId\" IN " + Roomtypes + ")"),
        ("PropertyMedia", "t.\"PropertyId\" = ANY(@pids)"),
        ("RoomTypeMedia", "t.\"RoomTypeId\" IN " + Roomtypes),
        ("DailyRoomRates", "t.\"PropertyId\" = ANY(@pids)"),
        ("DailyInventoryControls", "t.\"PropertyId\" = ANY(@pids)"),
        ("PromotionMedia", "t.\"PropertyId\" = ANY(@pids)"),
        ("Promotions", "t.\"PropertyId\" = ANY(@pids)"),
        ("PromotionRoomTypes", "t.\"PropertyId\" = ANY(@pids)"),
        ("BlogCategories", "true"),
        ("BlogCategoryTranslations", "true"),
        ("BlogCategorySlugs", "true"),
        ("BlogMedia", "true"),
        ("BlogPosts", "true"),
        ("BlogPostTranslations", "true"),
        ("BlogPostSlugs", "true"),
        ("BlogPostRevisions", "true"),
        ("BlogRevisionCategories", "true"),
        ("BlogRevisionMedia", "true"),
        ("BlogCategoryPins", "true"),
        ("BlogSettings", "true"),
    ];

    /// <summary>Not in a pack, with the reason (reported by the exporter with the row count).</summary>
    public static readonly IReadOnlyDictionary<string, string> Excluded = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["StaffAccounts"] = "people and credentials; the operator names an existing Staff at import",
        ["StaffPropertyMemberships"] = "people; created with the Staff CLI",
        ["StaffRefundGrants"] = "who may act on refunds in one environment (tied to Staff accounts a pack never carries)",
        ["BlogAudits"] = "history of the source's Staff actions",
        ["PromotionAudits"] = "history of the source's Staff actions",
        ["BlogMediaVariants"] = "derived from the originals; the picture pipeline rebuilds them at import (--blog-media-maintain's backfill)",
        ["AspNetUserClaims"] = "identity data", ["AspNetUserLogins"] = "identity data", ["AspNetUserTokens"] = "identity data", ["AspNetUsers"] = "identity data",
        ["__EFMigrationsHistory"] = "schema history",
        ["ContentPackLedger"] = "the content-pack importer's own bookkeeping of what it has placed in that database",
        ["NewsletterSubscriptions"] = "visitors' e-mail addresses (personal data), not site content: a pack never carries them",
        ["NewsletterSenderSettings"] = "the Gmail connection (OAuth client, protected secret and refresh token): a credential of one environment, never content",
        ["NewsletterSubscriptionAudits"] = "history of what Staff did to visitors' subscriptions (who and when, never an address): operational history of one environment, never content",
        ["NewsletterOAuthStates"] = "single-use OAuth sign-in state of one environment: never content",
        ["NewsletterVerificationRequests"] = "confirmation mails queued for visitors' addresses (personal data and link tokens): a pack never carries them",
        ["EmailOutboxEvents"] = "transactional e-mail queue of one environment (what happened to a reservation, by id): runtime data, never content",
        ["NoShowReminderDigestMembers"] = "which no-show review reminder events one digest e-mail event gathered (ids only, no guest data): runtime data of one environment, never content",
        ["ReservationArrivalRequests"] = "guests' early check-in and after-hours arrival requests, received and waiting: per-reservation operational state, never content",
        ["EmailOutboxDeliveries"] = "transactional e-mails queued for guests' and Staff's addresses (protected personal data and rendered messages): a pack never carries them",
        ["StaffBookingNotificationPreferences"] = "which Staff of one environment receive booking e-mails and at which notification address (personal data tied to Staff accounts a pack never carries)",
        ["BookingNotificationFallbacks"] = "a Property's front-desk fallback address for booking e-mails (an operational address of one environment, never content)",
        ["BookingNotificationAudits"] = "who changed a booking-notification setting, where and when (no address): operational history of one environment, never content",
        ["NewsletterVerificationActivities"] = "which verifications happened and when (no address or token), numbered in the commit order of one environment: operational history, never content",
        ["MenuActivityStreams"] = "the counter that numbers one environment's menu activity: operational state, never content (the migration seeds its row)",
        ["MenuActivityCutovers"] = "the one-row marker that says a menu's activity moved to the shared table in one environment (written by its operator command, never updated): operational state, never content",
        ["StaffMenuSeen"] = "how far each Staff member of one environment has seen a menu: per-account operational state, never content",
        ["AdminActivities"] = "what Staff and visitors did in each Admin menu (safe title snapshots, never a person's data), numbered in the commit order of one environment: operational history, never content",
        ["StaffMenuPropertySeen"] = "how far each Staff member of one environment has seen a Property-scoped menu: per-account operational state, never content",
        ["StaffEntitySeen"] = "which Calendar objects each Staff member of one environment has seen: per-account operational state, never content",
    };

    /// <summary>Booking and test-transaction tables: never exported; the exporter reports their row counts so an empty source is a statement, not a guess.</summary>
    public static readonly IReadOnlyList<string> Transactional =
    [
        "Reservations", "ReservationUnits", "ReservationUnitNights", "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "RoomBlocks",
        "RoomOccupancySegments", "RoomOccupancySegmentAudits", "BookingPromotionApplications", "FolioEntries", "PaymentAttempts", "PaymentTransactions", "PaymentProviderEvents", "PaymentChargeEvidence", "PaymentIpnObservations", "RefundRequests", "RefundApprovals", "RefundCancellations", "ReservationCreationRequests", "ReservationManagementLinks", "ReservationManagementSessions", "ReservationArrivalEstimates", "AdminCatalogCreateOperations", "CatalogContentAudits", "CatalogUploads",
    ];

    /// <summary>
    /// The text keys the migrations seed for the hero and the menu (read from the frozen seed scripts, so a key the staff created later is never in it): the only texts the importer may remove
    /// from a target on the strength of the pack's silence. The key's entity (<c>heroSlideshow</c>, <c>heroSlide</c>, <c>menuItem</c>) says which collection it belongs to.
    /// </summary>
    public static readonly IReadOnlySet<string> SeedTextKeys = System.Text.RegularExpressions.Regex
        .Matches(Persistence.WebsiteHeroSeed.Sql + Persistence.WebsiteMenuSeed.Sql, "'(content\\.(?:heroSlideshow|heroSlide|menuItem)\\.[^']+)'")
        .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    public static readonly IReadOnlyList<string> Groups = ["website", "catalog", "promotions", "blog"];

    /// <summary>website = languages, texts, hero, menus, social, currencies; catalog = the properties and everything a guest books; promotions = the offers; blog = categories, posts and pictures.</summary>
    public static string GroupOf(string table) => table.StartsWith("Website", StringComparison.Ordinal) ? "website" : table.StartsWith("Blog", StringComparison.Ordinal) ? "blog" : table.StartsWith("Promotion", StringComparison.Ordinal) || table == "Promotions" ? "promotions" : "catalog";

    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
