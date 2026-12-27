CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE TABLE "Amenities" (
        "Id" uuid NOT NULL,
        "Code" character varying(50) NOT NULL,
        "Name" character varying(200) NOT NULL,
        "Category" character varying(100) NOT NULL,
        "IsActive" boolean NOT NULL,
        CONSTRAINT "PK_Amenities" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE TABLE "Media" (
        "Id" uuid NOT NULL,
        "Url" character varying(2000) NOT NULL,
        "AltText" character varying(500),
        "MediaType" character varying(30) NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_Media" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE TABLE "Properties" (
        "Id" uuid NOT NULL,
        "Name" character varying(200) NOT NULL,
        "Slug" character varying(200) NOT NULL,
        "Description" character varying(4000),
        "Address" character varying(500) NOT NULL,
        "City" character varying(120) NOT NULL,
        "Country" character varying(120) NOT NULL,
        "TimeZone" character varying(100) NOT NULL,
        "CheckInTime" time without time zone NOT NULL,
        "CheckOutTime" time without time zone NOT NULL,
        "IsActive" boolean NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_Properties" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE TABLE "PropertyAmenities" (
        "PropertyId" uuid NOT NULL,
        "AmenityId" uuid NOT NULL,
        CONSTRAINT "PK_PropertyAmenities" PRIMARY KEY ("PropertyId", "AmenityId"),
        CONSTRAINT "FK_PropertyAmenities_Amenities_AmenityId" FOREIGN KEY ("AmenityId") REFERENCES "Amenities" ("Id") ON DELETE CASCADE,
        CONSTRAINT "FK_PropertyAmenities_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE TABLE "PropertyMedia" (
        "PropertyId" uuid NOT NULL,
        "MediaId" uuid NOT NULL,
        "SortOrder" integer NOT NULL,
        "IsCover" boolean NOT NULL,
        CONSTRAINT "PK_PropertyMedia" PRIMARY KEY ("PropertyId", "MediaId"),
        CONSTRAINT "CK_PropertyMedia_SortOrder" CHECK ("SortOrder" >= 0),
        CONSTRAINT "FK_PropertyMedia_Media_MediaId" FOREIGN KEY ("MediaId") REFERENCES "Media" ("Id") ON DELETE CASCADE,
        CONSTRAINT "FK_PropertyMedia_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE TABLE "RoomTypes" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "Code" character varying(50) NOT NULL,
        "Name" character varying(200) NOT NULL,
        "Slug" character varying(200) NOT NULL,
        "Description" character varying(4000),
        "BaseOccupancy" integer NOT NULL,
        "MaxOccupancy" integer NOT NULL,
        "IsActive" boolean NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_RoomTypes" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_RoomTypes_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_RoomTypes_BaseOccupancy" CHECK ("BaseOccupancy" > 0),
        CONSTRAINT "CK_RoomTypes_MaxOccupancy" CHECK ("MaxOccupancy" >= "BaseOccupancy"),
        CONSTRAINT "FK_RoomTypes_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE TABLE "PhysicalRooms" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RoomTypeId" uuid NOT NULL,
        "RoomNumber" character varying(50) NOT NULL,
        "Floor" integer NOT NULL,
        "OperationalStatus" character varying(30) NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_PhysicalRooms" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_PhysicalRooms_OperationalStatus" CHECK ("OperationalStatus" IN ('Active', 'Inactive', 'OutOfService')),
        CONSTRAINT "FK_PhysicalRooms_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_PhysicalRooms_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE TABLE "RoomTypeAmenities" (
        "RoomTypeId" uuid NOT NULL,
        "AmenityId" uuid NOT NULL,
        CONSTRAINT "PK_RoomTypeAmenities" PRIMARY KEY ("RoomTypeId", "AmenityId"),
        CONSTRAINT "FK_RoomTypeAmenities_Amenities_AmenityId" FOREIGN KEY ("AmenityId") REFERENCES "Amenities" ("Id") ON DELETE CASCADE,
        CONSTRAINT "FK_RoomTypeAmenities_RoomTypes_RoomTypeId" FOREIGN KEY ("RoomTypeId") REFERENCES "RoomTypes" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE TABLE "RoomTypeMedia" (
        "RoomTypeId" uuid NOT NULL,
        "MediaId" uuid NOT NULL,
        "SortOrder" integer NOT NULL,
        "IsCover" boolean NOT NULL,
        CONSTRAINT "PK_RoomTypeMedia" PRIMARY KEY ("RoomTypeId", "MediaId"),
        CONSTRAINT "CK_RoomTypeMedia_SortOrder" CHECK ("SortOrder" >= 0),
        CONSTRAINT "FK_RoomTypeMedia_Media_MediaId" FOREIGN KEY ("MediaId") REFERENCES "Media" ("Id") ON DELETE CASCADE,
        CONSTRAINT "FK_RoomTypeMedia_RoomTypes_RoomTypeId" FOREIGN KEY ("RoomTypeId") REFERENCES "RoomTypes" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE UNIQUE INDEX "IX_Amenities_Code" ON "Amenities" ("Code");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE UNIQUE INDEX "IX_PhysicalRooms_PropertyId_RoomNumber" ON "PhysicalRooms" ("PropertyId", "RoomNumber");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE INDEX "IX_PhysicalRooms_PropertyId_RoomTypeId" ON "PhysicalRooms" ("PropertyId", "RoomTypeId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE UNIQUE INDEX "IX_Properties_Slug" ON "Properties" ("Slug");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE INDEX "IX_PropertyAmenities_AmenityId" ON "PropertyAmenities" ("AmenityId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE INDEX "IX_PropertyMedia_MediaId" ON "PropertyMedia" ("MediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE UNIQUE INDEX "IX_PropertyMedia_PropertyId" ON "PropertyMedia" ("PropertyId") WHERE "IsCover";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE INDEX "IX_RoomTypeAmenities_AmenityId" ON "RoomTypeAmenities" ("AmenityId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE INDEX "IX_RoomTypeMedia_MediaId" ON "RoomTypeMedia" ("MediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE UNIQUE INDEX "IX_RoomTypeMedia_RoomTypeId" ON "RoomTypeMedia" ("RoomTypeId") WHERE "IsCover";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE UNIQUE INDEX "IX_RoomTypes_PropertyId_Code" ON "RoomTypes" ("PropertyId", "Code");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    CREATE UNIQUE INDEX "IX_RoomTypes_PropertyId_Slug" ON "RoomTypes" ("PropertyId", "Slug");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260721175848_InitialPropertyRoomInventory') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260721175848_InitialPropertyRoomInventory', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722102552_AddRatePlanFoundation') THEN
    CREATE TABLE "RatePlans" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "Code" character varying(50) NOT NULL,
        "Name" character varying(200) NOT NULL,
        "Description" character varying(4000),
        "CurrencyCode" character varying(3) NOT NULL,
        "IsActive" boolean NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_RatePlans" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_RatePlans_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_RatePlans_Code_NotBlank" CHECK (btrim("Code") <> ''),
        CONSTRAINT "CK_RatePlans_CurrencyCode" CHECK ("CurrencyCode" ~ '^[A-Z]{3}$'),
        CONSTRAINT "CK_RatePlans_Name_NotBlank" CHECK (btrim("Name") <> ''),
        CONSTRAINT "CK_RatePlans_Timestamps" CHECK ("UpdatedAt" >= "CreatedAt"),
        CONSTRAINT "FK_RatePlans_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722102552_AddRatePlanFoundation') THEN
    CREATE UNIQUE INDEX "IX_RatePlans_PropertyId_Code" ON "RatePlans" ("PropertyId", "Code");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722102552_AddRatePlanFoundation') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260722102552_AddRatePlanFoundation', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722112304_AddDailyRoomRates') THEN
    CREATE TABLE "DailyRoomRates" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RoomTypeId" uuid NOT NULL,
        "RatePlanId" uuid NOT NULL,
        "StayDate" date NOT NULL,
        "Amount" numeric(18,2) NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_DailyRoomRates" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_DailyRoomRates_Amount" CHECK ("Amount" > 0),
        CONSTRAINT "CK_DailyRoomRates_Timestamps" CHECK ("UpdatedAt" >= "CreatedAt"),
        CONSTRAINT "FK_DailyRoomRates_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_DailyRoomRates_RatePlans_PropertyId_RatePlanId" FOREIGN KEY ("PropertyId", "RatePlanId") REFERENCES "RatePlans" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_DailyRoomRates_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722112304_AddDailyRoomRates') THEN
    CREATE INDEX "IX_DailyRoomRates_PropertyId_RatePlanId_StayDate" ON "DailyRoomRates" ("PropertyId", "RatePlanId", "StayDate");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722112304_AddDailyRoomRates') THEN
    CREATE UNIQUE INDEX "IX_DailyRoomRates_PropertyId_RoomTypeId_RatePlanId_StayDate" ON "DailyRoomRates" ("PropertyId", "RoomTypeId", "RatePlanId", "StayDate");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722112304_AddDailyRoomRates') THEN
    CREATE INDEX "IX_DailyRoomRates_PropertyId_RoomTypeId_StayDate" ON "DailyRoomRates" ("PropertyId", "RoomTypeId", "StayDate");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722112304_AddDailyRoomRates') THEN
    CREATE INDEX "IX_DailyRoomRates_PropertyId_StayDate" ON "DailyRoomRates" ("PropertyId", "StayDate");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722112304_AddDailyRoomRates') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260722112304_AddDailyRoomRates', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722121010_AddDailyInventoryControls') THEN
    CREATE TABLE "DailyInventoryControls" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RoomTypeId" uuid NOT NULL,
        "StayDate" date NOT NULL,
        "SellableLimit" integer,
        "IsStopSell" boolean NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_DailyInventoryControls" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_DailyInventoryControls_Effect" CHECK ("SellableLimit" IS NOT NULL OR "IsStopSell" = TRUE),
        CONSTRAINT "CK_DailyInventoryControls_SellableLimit" CHECK ("SellableLimit" IS NULL OR "SellableLimit" >= 0),
        CONSTRAINT "CK_DailyInventoryControls_Timestamps" CHECK ("UpdatedAt" >= "CreatedAt"),
        CONSTRAINT "FK_DailyInventoryControls_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_DailyInventoryControls_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722121010_AddDailyInventoryControls') THEN
    CREATE UNIQUE INDEX "IX_DailyInventoryControls_PropertyId_RoomTypeId_StayDate" ON "DailyInventoryControls" ("PropertyId", "RoomTypeId", "StayDate");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722121010_AddDailyInventoryControls') THEN
    CREATE INDEX "IX_DailyInventoryControls_PropertyId_StayDate" ON "DailyInventoryControls" ("PropertyId", "StayDate");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260722121010_AddDailyInventoryControls') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260722121010_AddDailyInventoryControls', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723085814_CustomerBookingIdentity') THEN
    CREATE TABLE "AspNetUsers" (
        "Id" uuid NOT NULL,
        "UserName" character varying(256),
        "NormalizedUserName" character varying(256),
        "Email" character varying(256) NOT NULL,
        "NormalizedEmail" character varying(256) NOT NULL,
        "EmailConfirmed" boolean NOT NULL,
        "PasswordHash" text,
        "SecurityStamp" text,
        "ConcurrencyStamp" text,
        "PhoneNumber" text,
        "PhoneNumberConfirmed" boolean NOT NULL,
        "TwoFactorEnabled" boolean NOT NULL,
        "LockoutEnd" timestamp with time zone,
        "LockoutEnabled" boolean NOT NULL,
        "AccessFailedCount" integer NOT NULL,
        CONSTRAINT "PK_AspNetUsers" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723085814_CustomerBookingIdentity') THEN
    CREATE TABLE "AspNetUserClaims" (
        "Id" integer GENERATED BY DEFAULT AS IDENTITY,
        "UserId" uuid NOT NULL,
        "ClaimType" text,
        "ClaimValue" text,
        CONSTRAINT "PK_AspNetUserClaims" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_AspNetUserClaims_AspNetUsers_UserId" FOREIGN KEY ("UserId") REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723085814_CustomerBookingIdentity') THEN
    CREATE TABLE "AspNetUserLogins" (
        "LoginProvider" text NOT NULL,
        "ProviderKey" text NOT NULL,
        "ProviderDisplayName" text,
        "UserId" uuid NOT NULL,
        CONSTRAINT "PK_AspNetUserLogins" PRIMARY KEY ("LoginProvider", "ProviderKey"),
        CONSTRAINT "FK_AspNetUserLogins_AspNetUsers_UserId" FOREIGN KEY ("UserId") REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723085814_CustomerBookingIdentity') THEN
    CREATE TABLE "AspNetUserTokens" (
        "UserId" uuid NOT NULL,
        "LoginProvider" text NOT NULL,
        "Name" text NOT NULL,
        "Value" text,
        CONSTRAINT "PK_AspNetUserTokens" PRIMARY KEY ("UserId", "LoginProvider", "Name"),
        CONSTRAINT "FK_AspNetUserTokens_AspNetUsers_UserId" FOREIGN KEY ("UserId") REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723085814_CustomerBookingIdentity') THEN
    CREATE INDEX "IX_AspNetUserClaims_UserId" ON "AspNetUserClaims" ("UserId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723085814_CustomerBookingIdentity') THEN
    CREATE INDEX "IX_AspNetUserLogins_UserId" ON "AspNetUserLogins" ("UserId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723085814_CustomerBookingIdentity') THEN
    CREATE UNIQUE INDEX "UserNameIndex" ON "AspNetUsers" ("NormalizedUserName");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723085814_CustomerBookingIdentity') THEN
    CREATE UNIQUE INDEX "UX_CustomerAccounts_NormalizedEmail" ON "AspNetUsers" ("NormalizedEmail");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723085814_CustomerBookingIdentity') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260723085814_CustomerBookingIdentity', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE TABLE "BookingHolds" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RoomTypeId" uuid NOT NULL,
        "RatePlanId" uuid NOT NULL,
        "CustomerAccountId" uuid,
        "FullName" character varying(200) NOT NULL,
        "Email" character varying(256) NOT NULL,
        "Phone" character varying(32) NOT NULL,
        "CheckIn" date NOT NULL,
        "CheckOut" date NOT NULL,
        "Adults" integer NOT NULL,
        "Children" integer NOT NULL,
        "Rooms" integer NOT NULL,
        "CurrencyCode" character varying(3) NOT NULL,
        "TotalAmount" numeric(18,2) NOT NULL,
        "Status" character varying(20) NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "ExpiresAtUtc" timestamp with time zone NOT NULL,
        "IdempotencyKeyHash" character(64) NOT NULL,
        "RequestFingerprint" character(64) NOT NULL,
        "GuestAccessTokenHash" character(64),
        CONSTRAINT "PK_BookingHolds" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_BookingHolds_Contact" CHECK (btrim("FullName") <> '' AND btrim("Email") <> '' AND btrim("Phone") <> ''),
        CONSTRAINT "CK_BookingHolds_Currency" CHECK ("CurrencyCode" ~ '^[A-Z]{3}$'),
        CONSTRAINT "CK_BookingHolds_FixedLifetime" CHECK ("ExpiresAtUtc" = "CreatedAtUtc" + INTERVAL '15 minutes'),
        CONSTRAINT "CK_BookingHolds_Hashes" CHECK ("IdempotencyKeyHash" ~ '^[0-9a-f]{64}$' AND "RequestFingerprint" ~ '^[0-9a-f]{64}$' AND ("GuestAccessTokenHash" IS NULL OR "GuestAccessTokenHash" ~ '^[0-9a-f]{64}$')),
        CONSTRAINT "CK_BookingHolds_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "RoomTypeId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "RatePlanId" <> '00000000-0000-0000-0000-000000000000'::uuid AND ("CustomerAccountId" IS NULL OR "CustomerAccountId" <> '00000000-0000-0000-0000-000000000000'::uuid)),
        CONSTRAINT "CK_BookingHolds_Occupancy" CHECK ("Adults" >= 1 AND "Children" >= 0 AND "Rooms" >= 1),
        CONSTRAINT "CK_BookingHolds_Ownership" CHECK (("CustomerAccountId" IS NOT NULL AND "GuestAccessTokenHash" IS NULL) OR ("CustomerAccountId" IS NULL AND "GuestAccessTokenHash" IS NOT NULL)),
        CONSTRAINT "CK_BookingHolds_Status" CHECK ("Status" IN ('Active', 'Confirmed', 'Cancelled')),
        CONSTRAINT "CK_BookingHolds_Stay" CHECK ("CheckIn" < "CheckOut"),
        CONSTRAINT "CK_BookingHolds_TotalAmount" CHECK ("TotalAmount" > 0),
        CONSTRAINT "FK_BookingHolds_AspNetUsers_CustomerAccountId" FOREIGN KEY ("CustomerAccountId") REFERENCES "AspNetUsers" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BookingHolds_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BookingHolds_RatePlans_PropertyId_RatePlanId" FOREIGN KEY ("PropertyId", "RatePlanId") REFERENCES "RatePlans" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BookingHolds_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE TABLE "BookingHoldNights" (
        "BookingHoldId" uuid NOT NULL,
        "StayDate" date NOT NULL,
        "Rooms" integer NOT NULL,
        "UnitAmount" numeric(18,2) NOT NULL,
        "NightTotal" numeric(18,2) NOT NULL,
        CONSTRAINT "PK_BookingHoldNights" PRIMARY KEY ("BookingHoldId", "StayDate"),
        CONSTRAINT "CK_BookingHoldNights_Amounts" CHECK ("UnitAmount" > 0 AND "NightTotal" > 0 AND "NightTotal" = "UnitAmount" * "Rooms"),
        CONSTRAINT "CK_BookingHoldNights_BookingHoldId" CHECK ("BookingHoldId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_BookingHoldNights_Rooms" CHECK ("Rooms" >= 1),
        CONSTRAINT "FK_BookingHoldNights_BookingHolds_BookingHoldId" FOREIGN KEY ("BookingHoldId") REFERENCES "BookingHolds" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE TABLE "Reservations" (
        "Id" uuid NOT NULL,
        "ConfirmationNumber" character varying(32) NOT NULL,
        "SourceHoldId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RoomTypeId" uuid NOT NULL,
        "RatePlanId" uuid NOT NULL,
        "CustomerAccountId" uuid,
        "FullName" character varying(200) NOT NULL,
        "Email" character varying(256) NOT NULL,
        "Phone" character varying(32) NOT NULL,
        "CheckIn" date NOT NULL,
        "CheckOut" date NOT NULL,
        "Adults" integer NOT NULL,
        "Children" integer NOT NULL,
        "Rooms" integer NOT NULL,
        "CurrencyCode" character varying(3) NOT NULL,
        "TotalAmount" numeric(18,2) NOT NULL,
        "Status" character varying(20) NOT NULL,
        "ConfirmedAtUtc" timestamp with time zone NOT NULL,
        "CancelledAtUtc" timestamp with time zone,
        "CancellationReason" character varying(500),
        "GuestAccessTokenHash" character(64),
        CONSTRAINT "PK_Reservations" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_Reservations_Cancellation" CHECK (("Status" = 'Confirmed' AND "CancelledAtUtc" IS NULL AND "CancellationReason" IS NULL) OR ("Status" = 'Cancelled' AND "CancelledAtUtc" IS NOT NULL AND "CancelledAtUtc" >= "ConfirmedAtUtc" AND "CancellationReason" IS NOT NULL AND btrim("CancellationReason") <> '')),
        CONSTRAINT "CK_Reservations_ConfirmationNumber" CHECK ("ConfirmationNumber" ~ '^[A-Z0-9-]+$'),
        CONSTRAINT "CK_Reservations_Contact" CHECK (btrim("FullName") <> '' AND btrim("Email") <> '' AND btrim("Phone") <> ''),
        CONSTRAINT "CK_Reservations_Currency" CHECK ("CurrencyCode" ~ '^[A-Z]{3}$'),
        CONSTRAINT "CK_Reservations_Hash" CHECK ("GuestAccessTokenHash" IS NULL OR "GuestAccessTokenHash" ~ '^[0-9a-f]{64}$'),
        CONSTRAINT "CK_Reservations_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "SourceHoldId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "RoomTypeId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "RatePlanId" <> '00000000-0000-0000-0000-000000000000'::uuid AND ("CustomerAccountId" IS NULL OR "CustomerAccountId" <> '00000000-0000-0000-0000-000000000000'::uuid)),
        CONSTRAINT "CK_Reservations_Occupancy" CHECK ("Adults" >= 1 AND "Children" >= 0 AND "Rooms" >= 1),
        CONSTRAINT "CK_Reservations_Ownership" CHECK (("CustomerAccountId" IS NOT NULL AND "GuestAccessTokenHash" IS NULL) OR ("CustomerAccountId" IS NULL AND "GuestAccessTokenHash" IS NOT NULL)),
        CONSTRAINT "CK_Reservations_Status" CHECK ("Status" IN ('Confirmed', 'Cancelled')),
        CONSTRAINT "CK_Reservations_Stay" CHECK ("CheckIn" < "CheckOut"),
        CONSTRAINT "CK_Reservations_TotalAmount" CHECK ("TotalAmount" > 0),
        CONSTRAINT "FK_Reservations_AspNetUsers_CustomerAccountId" FOREIGN KEY ("CustomerAccountId") REFERENCES "AspNetUsers" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_Reservations_BookingHolds_SourceHoldId" FOREIGN KEY ("SourceHoldId") REFERENCES "BookingHolds" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_Reservations_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_Reservations_RatePlans_PropertyId_RatePlanId" FOREIGN KEY ("PropertyId", "RatePlanId") REFERENCES "RatePlans" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_Reservations_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE TABLE "ReservationNights" (
        "ReservationId" uuid NOT NULL,
        "StayDate" date NOT NULL,
        "Rooms" integer NOT NULL,
        "UnitAmount" numeric(18,2) NOT NULL,
        "NightTotal" numeric(18,2) NOT NULL,
        CONSTRAINT "PK_ReservationNights" PRIMARY KEY ("ReservationId", "StayDate"),
        CONSTRAINT "CK_ReservationNights_Amounts" CHECK ("UnitAmount" > 0 AND "NightTotal" > 0 AND "NightTotal" = "UnitAmount" * "Rooms"),
        CONSTRAINT "CK_ReservationNights_ReservationId" CHECK ("ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_ReservationNights_Rooms" CHECK ("Rooms" >= 1),
        CONSTRAINT "FK_ReservationNights_Reservations_ReservationId" FOREIGN KEY ("ReservationId") REFERENCES "Reservations" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE INDEX "IX_BookingHoldNights_StayDate_BookingHoldId" ON "BookingHoldNights" ("StayDate", "BookingHoldId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE INDEX "IX_BookingHolds_CustomerAccountId" ON "BookingHolds" ("CustomerAccountId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE UNIQUE INDEX "IX_BookingHolds_IdempotencyKeyHash" ON "BookingHolds" ("IdempotencyKeyHash");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE INDEX "IX_BookingHolds_PropertyId_RatePlanId" ON "BookingHolds" ("PropertyId", "RatePlanId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE INDEX "IX_BookingHolds_PropertyId_RoomTypeId_Status_ExpiresAtUtc" ON "BookingHolds" ("PropertyId", "RoomTypeId", "Status", "ExpiresAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE INDEX "IX_ReservationNights_StayDate_ReservationId" ON "ReservationNights" ("StayDate", "ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE UNIQUE INDEX "IX_Reservations_ConfirmationNumber" ON "Reservations" ("ConfirmationNumber");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE INDEX "IX_Reservations_CustomerAccountId" ON "Reservations" ("CustomerAccountId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE INDEX "IX_Reservations_PropertyId_RatePlanId" ON "Reservations" ("PropertyId", "RatePlanId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE INDEX "IX_Reservations_PropertyId_RoomTypeId_Status" ON "Reservations" ("PropertyId", "RoomTypeId", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    CREATE UNIQUE INDEX "IX_Reservations_SourceHoldId" ON "Reservations" ("SourceHoldId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260723105404_AddBookingHoldReservationFoundation') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260723105404_AddBookingHoldReservationFoundation', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE FUNCTION pg_temp.thebha_v2_uuid(seed text) RETURNS uuid
    LANGUAGE sql IMMUTABLE AS $$
        SELECT (
            substr(h, 1, 8) || '-' || substr(h, 9, 4) || '-' || substr(h, 13, 4) ||
            '-' || substr(h, 17, 4) || '-' || substr(h, 21, 12)
        )::uuid
        FROM (SELECT md5(seed) AS h) source
    $$;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "AK_Reservations_PropertyId_Id" UNIQUE ("PropertyId", "Id");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE TABLE "InventoryHolds" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "CustomerAccountId" uuid,
        "FullName" character varying(200) NOT NULL,
        "Email" character varying(256) NOT NULL,
        "Phone" character varying(32) NOT NULL,
        "CheckIn" date NOT NULL,
        "CheckOut" date NOT NULL,
        "Adults" integer NOT NULL,
        "Children" integer NOT NULL,
        "CurrencyCode" character varying(3) NOT NULL,
        "TotalAmount" numeric(18,2) NOT NULL,
        "Status" character varying(20) NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "ExpiresAtUtc" timestamp with time zone NOT NULL,
        "IdempotencyKeyHash" character(64) NOT NULL,
        "RequestFingerprint" character(64) NOT NULL,
        "GuestAccessTokenHash" character(64),
        CONSTRAINT "PK_InventoryHolds" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_InventoryHolds_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_InventoryHolds_Contact" CHECK (btrim("FullName") <> '' AND btrim("Email") <> '' AND btrim("Phone") <> ''),
        CONSTRAINT "CK_InventoryHolds_Currency" CHECK ("CurrencyCode" ~ '^[A-Z]{3}$'),
        CONSTRAINT "CK_InventoryHolds_FixedLifetime" CHECK ("ExpiresAtUtc" = "CreatedAtUtc" + INTERVAL '15 minutes'),
        CONSTRAINT "CK_InventoryHolds_Hashes" CHECK ("IdempotencyKeyHash" ~ '^[0-9a-f]{64}$' AND "RequestFingerprint" ~ '^[0-9a-f]{64}$' AND ("GuestAccessTokenHash" IS NULL OR "GuestAccessTokenHash" ~ '^[0-9a-f]{64}$')),
        CONSTRAINT "CK_InventoryHolds_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND ("CustomerAccountId" IS NULL OR "CustomerAccountId" <> '00000000-0000-0000-0000-000000000000'::uuid)),
        CONSTRAINT "CK_InventoryHolds_Occupancy" CHECK ("Adults" >= 1 AND "Children" >= 0),
        CONSTRAINT "CK_InventoryHolds_Ownership" CHECK (("CustomerAccountId" IS NOT NULL AND "GuestAccessTokenHash" IS NULL) OR ("CustomerAccountId" IS NULL AND "GuestAccessTokenHash" IS NOT NULL)),
        CONSTRAINT "CK_InventoryHolds_Status" CHECK ("Status" IN ('Active', 'Confirmed', 'Cancelled')),
        CONSTRAINT "CK_InventoryHolds_Stay" CHECK ("CheckIn" < "CheckOut"),
        CONSTRAINT "CK_InventoryHolds_TotalAmount" CHECK ("TotalAmount" > 0),
        CONSTRAINT "FK_InventoryHolds_AspNetUsers_CustomerAccountId" FOREIGN KEY ("CustomerAccountId") REFERENCES "AspNetUsers" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_InventoryHolds_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE TABLE "InventoryHoldItems" (
        "Id" uuid NOT NULL,
        "InventoryHoldId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RoomTypeId" uuid NOT NULL,
        CONSTRAINT "PK_InventoryHoldItems" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_InventoryHoldItems_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_InventoryHoldItems_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "InventoryHoldId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "RoomTypeId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "FK_InventoryHoldItems_InventoryHolds_PropertyId_InventoryHoldId" FOREIGN KEY ("PropertyId", "InventoryHoldId") REFERENCES "InventoryHolds" ("PropertyId", "Id") ON DELETE CASCADE,
        CONSTRAINT "FK_InventoryHoldItems_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE TABLE "InventoryHoldItemNights" (
        "InventoryHoldItemId" uuid NOT NULL,
        "StayDate" date NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RatePlanId" uuid NOT NULL,
        "UnitAmount" numeric(18,2) NOT NULL,
        CONSTRAINT "PK_InventoryHoldItemNights" PRIMARY KEY ("InventoryHoldItemId", "StayDate"),
        CONSTRAINT "CK_InventoryHoldItemNights_Amount" CHECK ("UnitAmount" > 0),
        CONSTRAINT "CK_InventoryHoldItemNights_Ids" CHECK ("InventoryHoldItemId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "RatePlanId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "FK_InventoryHoldItemNights_InventoryHoldItems_PropertyId_Inven~" FOREIGN KEY ("PropertyId", "InventoryHoldItemId") REFERENCES "InventoryHoldItems" ("PropertyId", "Id") ON DELETE CASCADE,
        CONSTRAINT "FK_InventoryHoldItemNights_RatePlans_PropertyId_RatePlanId" FOREIGN KEY ("PropertyId", "RatePlanId") REFERENCES "RatePlans" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE TABLE "ReservationUnits" (
        "Id" uuid NOT NULL,
        "ReservationId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RoomTypeId" uuid NOT NULL,
        "SourceInventoryHoldItemId" uuid,
        "CommitmentStatus" character varying(20) NOT NULL,
        CONSTRAINT "PK_ReservationUnits" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_ReservationUnits_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_ReservationUnits_CommitmentStatus" CHECK ("CommitmentStatus" IN ('Committed', 'Cancelled')),
        CONSTRAINT "CK_ReservationUnits_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "RoomTypeId" <> '00000000-0000-0000-0000-000000000000'::uuid AND ("SourceInventoryHoldItemId" IS NULL OR "SourceInventoryHoldItemId" <> '00000000-0000-0000-0000-000000000000'::uuid)),
        CONSTRAINT "FK_ReservationUnits_InventoryHoldItems_PropertyId_SourceInvent~" FOREIGN KEY ("PropertyId", "SourceInventoryHoldItemId") REFERENCES "InventoryHoldItems" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_ReservationUnits_Reservations_PropertyId_ReservationId" FOREIGN KEY ("PropertyId", "ReservationId") REFERENCES "Reservations" ("PropertyId", "Id") ON DELETE CASCADE,
        CONSTRAINT "FK_ReservationUnits_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE TABLE "ReservationUnitNights" (
        "ReservationUnitId" uuid NOT NULL,
        "StayDate" date NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RatePlanId" uuid NOT NULL,
        "UnitAmount" numeric(18,2) NOT NULL,
        CONSTRAINT "PK_ReservationUnitNights" PRIMARY KEY ("ReservationUnitId", "StayDate"),
        CONSTRAINT "CK_ReservationUnitNights_Amount" CHECK ("UnitAmount" > 0),
        CONSTRAINT "CK_ReservationUnitNights_Ids" CHECK ("ReservationUnitId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "RatePlanId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "FK_ReservationUnitNights_RatePlans_PropertyId_RatePlanId" FOREIGN KEY ("PropertyId", "RatePlanId") REFERENCES "RatePlans" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_ReservationUnitNights_ReservationUnits_PropertyId_Reservati~" FOREIGN KEY ("PropertyId", "ReservationUnitId") REFERENCES "ReservationUnits" ("PropertyId", "Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_InventoryHoldItemNights_PropertyId_InventoryHoldItemId" ON "InventoryHoldItemNights" ("PropertyId", "InventoryHoldItemId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_InventoryHoldItemNights_PropertyId_RatePlanId" ON "InventoryHoldItemNights" ("PropertyId", "RatePlanId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_InventoryHoldItemNights_StayDate_InventoryHoldItemId" ON "InventoryHoldItemNights" ("StayDate", "InventoryHoldItemId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_InventoryHoldItems_InventoryHoldId" ON "InventoryHoldItems" ("InventoryHoldId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_InventoryHoldItems_PropertyId_InventoryHoldId" ON "InventoryHoldItems" ("PropertyId", "InventoryHoldId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_InventoryHoldItems_PropertyId_RoomTypeId" ON "InventoryHoldItems" ("PropertyId", "RoomTypeId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_InventoryHolds_CustomerAccountId" ON "InventoryHolds" ("CustomerAccountId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE UNIQUE INDEX "IX_InventoryHolds_IdempotencyKeyHash" ON "InventoryHolds" ("IdempotencyKeyHash");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_InventoryHolds_Status_ExpiresAtUtc" ON "InventoryHolds" ("Status", "ExpiresAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_ReservationUnitNights_PropertyId_RatePlanId" ON "ReservationUnitNights" ("PropertyId", "RatePlanId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_ReservationUnitNights_PropertyId_ReservationUnitId" ON "ReservationUnitNights" ("PropertyId", "ReservationUnitId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_ReservationUnitNights_StayDate_ReservationUnitId" ON "ReservationUnitNights" ("StayDate", "ReservationUnitId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_ReservationUnits_PropertyId_ReservationId" ON "ReservationUnits" ("PropertyId", "ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_ReservationUnits_PropertyId_RoomTypeId_CommitmentStatus" ON "ReservationUnits" ("PropertyId", "RoomTypeId", "CommitmentStatus");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE UNIQUE INDEX "IX_ReservationUnits_PropertyId_SourceInventoryHoldItemId" ON "ReservationUnits" ("PropertyId", "SourceInventoryHoldItemId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE INDEX "IX_ReservationUnits_ReservationId" ON "ReservationUnits" ("ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE UNIQUE INDEX "IX_ReservationUnits_SourceInventoryHoldItemId" ON "ReservationUnits" ("SourceInventoryHoldItemId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    INSERT INTO "InventoryHolds"
        ("Id", "PropertyId", "CustomerAccountId", "FullName", "Email", "Phone",
         "CheckIn", "CheckOut", "Adults", "Children", "CurrencyCode", "TotalAmount",
         "Status", "CreatedAtUtc", "ExpiresAtUtc", "IdempotencyKeyHash",
         "RequestFingerprint", "GuestAccessTokenHash")
    SELECT
        "Id", "PropertyId", "CustomerAccountId", "FullName", "Email", "Phone",
        "CheckIn", "CheckOut", "Adults", "Children", "CurrencyCode", "TotalAmount",
        "Status", "CreatedAtUtc", "ExpiresAtUtc", "IdempotencyKeyHash",
        "RequestFingerprint", "GuestAccessTokenHash"
    FROM "BookingHolds";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    INSERT INTO "InventoryHoldItems" ("Id", "InventoryHoldId", "PropertyId", "RoomTypeId")
    SELECT
        pg_temp.thebha_v2_uuid('thebha-v2-item:' || bh."Id"::text || ':' || ord::text),
        bh."Id", bh."PropertyId", bh."RoomTypeId"
    FROM "BookingHolds" bh
    CROSS JOIN LATERAL generate_series(1, bh."Rooms") AS ord;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    INSERT INTO "InventoryHoldItemNights"
        ("InventoryHoldItemId", "PropertyId", "StayDate", "RatePlanId", "UnitAmount")
    SELECT ihi."Id", bh."PropertyId", bhn."StayDate", bh."RatePlanId", bhn."UnitAmount"
    FROM "BookingHoldNights" bhn
    JOIN "BookingHolds" bh ON bh."Id" = bhn."BookingHoldId"
    JOIN "InventoryHoldItems" ihi ON ihi."InventoryHoldId" = bh."Id";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    INSERT INTO "ReservationUnits"
        ("Id", "ReservationId", "PropertyId", "RoomTypeId", "SourceInventoryHoldItemId",
         "CommitmentStatus")
    SELECT
        pg_temp.thebha_v2_uuid('thebha-v2-unit:' || r."Id"::text || ':' || ord::text),
        r."Id", r."PropertyId", r."RoomTypeId",
        pg_temp.thebha_v2_uuid('thebha-v2-item:' || r."SourceHoldId"::text || ':' || ord::text),
        CASE WHEN r."Status" = 'Confirmed' THEN 'Committed' ELSE 'Cancelled' END
    FROM "Reservations" r
    CROSS JOIN LATERAL generate_series(1, r."Rooms") AS ord;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    INSERT INTO "ReservationUnitNights"
        ("ReservationUnitId", "PropertyId", "StayDate", "RatePlanId", "UnitAmount")
    SELECT ru."Id", r."PropertyId", rn."StayDate", r."RatePlanId", rn."UnitAmount"
    FROM "ReservationNights" rn
    JOIN "Reservations" r ON r."Id" = rn."ReservationId"
    JOIN "ReservationUnits" ru ON ru."ReservationId" = r."Id";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    DO $$
    DECLARE
        expected_items bigint;
        actual_items bigint;
        expected_item_nights bigint;
        actual_item_nights bigint;
        expected_units bigint;
        actual_units bigint;
        expected_unit_nights bigint;
        actual_unit_nights bigint;
        duplicate_item_ids bigint;
        duplicate_unit_ids bigint;
        orphan_units bigint;
        duplicate_source_items bigint;
        legacy_hold_total numeric(18,2);
        normalized_hold_total numeric(18,2);
        legacy_reservation_total numeric(18,2);
        normalized_reservation_total numeric(18,2);
        mismatch_count bigint;
    BEGIN
        SELECT COALESCE(SUM("Rooms"), 0) INTO expected_items FROM "BookingHolds";
        SELECT COUNT(*) INTO actual_items FROM "InventoryHoldItems";
        IF expected_items <> actual_items THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: InventoryHoldItems count % does not match expected % (sum of legacy BookingHolds.Rooms)',
                actual_items, expected_items;
        END IF;

        SELECT COUNT(*) INTO duplicate_item_ids
        FROM (SELECT "Id" FROM "InventoryHoldItems" GROUP BY "Id" HAVING COUNT(*) > 1) d;
        IF duplicate_item_ids > 0 THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: % duplicate InventoryHoldItem ids were generated',
                duplicate_item_ids;
        END IF;

        SELECT COALESCE(SUM(bh."Rooms"), 0) INTO expected_item_nights
        FROM "BookingHoldNights" bhn JOIN "BookingHolds" bh ON bh."Id" = bhn."BookingHoldId";
        SELECT COUNT(*) INTO actual_item_nights FROM "InventoryHoldItemNights";
        IF expected_item_nights <> actual_item_nights THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: InventoryHoldItemNights count % does not match expected % — a missing or duplicate legacy night would surface here',
                actual_item_nights, expected_item_nights;
        END IF;

        SELECT COALESCE(SUM("Rooms"), 0) INTO expected_units FROM "Reservations";
        SELECT COUNT(*) INTO actual_units FROM "ReservationUnits";
        IF expected_units <> actual_units THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: ReservationUnits count % does not match expected % (sum of legacy Reservations.Rooms)',
                actual_units, expected_units;
        END IF;

        SELECT COUNT(*) INTO duplicate_unit_ids
        FROM (SELECT "Id" FROM "ReservationUnits" GROUP BY "Id" HAVING COUNT(*) > 1) d;
        IF duplicate_unit_ids > 0 THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: % duplicate ReservationUnit ids were generated',
                duplicate_unit_ids;
        END IF;

        SELECT COALESCE(SUM(r."Rooms"), 0) INTO expected_unit_nights
        FROM "ReservationNights" rn JOIN "Reservations" r ON r."Id" = rn."ReservationId";
        SELECT COUNT(*) INTO actual_unit_nights FROM "ReservationUnitNights";
        IF expected_unit_nights <> actual_unit_nights THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: ReservationUnitNights count % does not match expected %',
                actual_unit_nights, expected_unit_nights;
        END IF;

        SELECT COUNT(*) INTO orphan_units
        FROM "ReservationUnits" ru
        LEFT JOIN "InventoryHoldItems" ihi ON ihi."Id" = ru."SourceInventoryHoldItemId"
        WHERE ihi."Id" IS NULL;
        IF orphan_units > 0 THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: % ReservationUnits reference a missing source InventoryHoldItem',
                orphan_units;
        END IF;

        SELECT COUNT(*) INTO duplicate_source_items FROM (
            SELECT "SourceInventoryHoldItemId" FROM "ReservationUnits"
            GROUP BY "SourceInventoryHoldItemId" HAVING COUNT(*) > 1
        ) d;
        IF duplicate_source_items > 0 THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: % source InventoryHoldItems are claimed by more than one ReservationUnit (uniqueness rule 9 violated)',
                duplicate_source_items;
        END IF;

        SELECT COALESCE(SUM("TotalAmount"), 0) INTO legacy_hold_total FROM "BookingHolds";
        SELECT COALESCE(SUM("UnitAmount"), 0) INTO normalized_hold_total FROM "InventoryHoldItemNights";
        IF legacy_hold_total <> normalized_hold_total THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: normalized Hold accepted-money total % does not match legacy total %',
                normalized_hold_total, legacy_hold_total;
        END IF;

        SELECT COALESCE(SUM("TotalAmount"), 0) INTO legacy_reservation_total FROM "Reservations";
        SELECT COALESCE(SUM("UnitAmount"), 0) INTO normalized_reservation_total FROM "ReservationUnitNights";
        IF legacy_reservation_total <> normalized_reservation_total THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: normalized Reservation accepted-money total % does not match legacy total %',
                normalized_reservation_total, legacy_reservation_total;
        END IF;

        SELECT COUNT(*) INTO mismatch_count
        FROM "InventoryHoldItemNights" ihn
        JOIN "InventoryHoldItems" ihi ON ihi."Id" = ihn."InventoryHoldItemId"
        WHERE ihn."PropertyId" <> ihi."PropertyId";
        IF mismatch_count > 0 THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: % InventoryHoldItemNights have a PropertyId inconsistent with their Item',
                mismatch_count;
        END IF;

        SELECT COUNT(*) INTO mismatch_count
        FROM "ReservationUnitNights" run
        JOIN "ReservationUnits" ru ON ru."Id" = run."ReservationUnitId"
        WHERE run."PropertyId" <> ru."PropertyId";
        IF mismatch_count > 0 THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: % ReservationUnitNights have a PropertyId inconsistent with their Unit',
                mismatch_count;
        END IF;

        SELECT COUNT(*) INTO mismatch_count
        FROM "InventoryHoldItems" ihi
        JOIN "InventoryHolds" ih ON ih."Id" = ihi."InventoryHoldId"
        WHERE ihi."PropertyId" <> ih."PropertyId";
        IF mismatch_count > 0 THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: % InventoryHoldItems have a PropertyId inconsistent with their Hold',
                mismatch_count;
        END IF;

        SELECT COUNT(*) INTO mismatch_count
        FROM "ReservationUnits" ru
        JOIN "Reservations" r ON r."Id" = ru."ReservationId"
        WHERE ru."PropertyId" <> r."PropertyId";
        IF mismatch_count > 0 THEN
            RAISE EXCEPTION
                'CommercialCommitmentV2Foundation: % ReservationUnits have a PropertyId inconsistent with their Reservation',
                mismatch_count;
        END IF;
    END $$;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" DROP CONSTRAINT "FK_Reservations_BookingHolds_SourceHoldId";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" DROP CONSTRAINT "FK_Reservations_RatePlans_PropertyId_RatePlanId";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" DROP CONSTRAINT "FK_Reservations_RoomTypes_PropertyId_RoomTypeId";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    DROP INDEX "IX_Reservations_PropertyId_RatePlanId";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    DROP INDEX "IX_Reservations_PropertyId_RoomTypeId_Status";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" DROP CONSTRAINT "CK_Reservations_Ids";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" DROP CONSTRAINT "CK_Reservations_Occupancy";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" DROP COLUMN "RatePlanId";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" DROP COLUMN "RoomTypeId";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" DROP COLUMN "Rooms";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "CK_Reservations_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "SourceHoldId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND ("CustomerAccountId" IS NULL OR "CustomerAccountId" <> '00000000-0000-0000-0000-000000000000'::uuid));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "CK_Reservations_Occupancy" CHECK ("Adults" >= 1 AND "Children" >= 0);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    CREATE UNIQUE INDEX "IX_Reservations_PropertyId_SourceHoldId" ON "Reservations" ("PropertyId", "SourceHoldId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "FK_Reservations_InventoryHolds_PropertyId_SourceHoldId" FOREIGN KEY ("PropertyId", "SourceHoldId") REFERENCES "InventoryHolds" ("PropertyId", "Id") ON DELETE RESTRICT;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    DROP TABLE "BookingHoldNights";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    DROP TABLE "ReservationNights";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    DROP TABLE "BookingHolds";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260823084717_CommercialCommitmentV2Foundation') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260823084717_CommercialCommitmentV2Foundation', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    ALTER TABLE "PhysicalRooms" ADD CONSTRAINT "AK_PhysicalRooms_PropertyId_Id" UNIQUE ("PropertyId", "Id");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE TABLE "RoomBlocks" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "Reason" character varying(500) NOT NULL,
        "CreatedByActorReference" character varying(200) NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_RoomBlocks" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_RoomBlocks_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_RoomBlocks_CreatedByActorReference" CHECK (btrim("CreatedByActorReference") <> ''),
        CONSTRAINT "CK_RoomBlocks_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_RoomBlocks_Reason" CHECK (btrim("Reason") <> ''),
        CONSTRAINT "FK_RoomBlocks_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE TABLE "RoomOccupancySegments" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "PhysicalRoomId" uuid NOT NULL,
        "Type" character varying(30) NOT NULL,
        "Status" character varying(20) NOT NULL,
        "StartDate" date NOT NULL,
        "EndDate" date NOT NULL,
        "ReservationUnitId" uuid,
        "RoomBlockId" uuid,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_RoomOccupancySegments" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_RoomOccupancySegments_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_RoomOccupancySegments_DateRange" CHECK ("StartDate" < "EndDate"),
        CONSTRAINT "CK_RoomOccupancySegments_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PhysicalRoomId" <> '00000000-0000-0000-0000-000000000000'::uuid AND ("ReservationUnitId" IS NULL OR "ReservationUnitId" <> '00000000-0000-0000-0000-000000000000'::uuid) AND ("RoomBlockId" IS NULL OR "RoomBlockId" <> '00000000-0000-0000-0000-000000000000'::uuid)),
        CONSTRAINT "CK_RoomOccupancySegments_Status" CHECK ("Status" IN ('Effective', 'Cancelled')),
        CONSTRAINT "CK_RoomOccupancySegments_Type" CHECK ("Type" IN ('ReservationAssignment', 'OperationalBlock')),
        CONSTRAINT "CK_RoomOccupancySegments_TypeReference" CHECK (("Type" = 'ReservationAssignment' AND "ReservationUnitId" IS NOT NULL AND "RoomBlockId" IS NULL) OR ("Type" = 'OperationalBlock' AND "RoomBlockId" IS NOT NULL AND "ReservationUnitId" IS NULL)),
        CONSTRAINT "FK_RoomOccupancySegments_PhysicalRooms_PropertyId_PhysicalRoom~" FOREIGN KEY ("PropertyId", "PhysicalRoomId") REFERENCES "PhysicalRooms" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_RoomOccupancySegments_ReservationUnits_PropertyId_Reservati~" FOREIGN KEY ("PropertyId", "ReservationUnitId") REFERENCES "ReservationUnits" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_RoomOccupancySegments_RoomBlocks_PropertyId_RoomBlockId" FOREIGN KEY ("PropertyId", "RoomBlockId") REFERENCES "RoomBlocks" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE TABLE "RoomOccupancySegmentAudits" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "SegmentId" uuid NOT NULL,
        "MutationGroupId" uuid NOT NULL,
        "EventType" character varying(20) NOT NULL,
        "ActorReference" character varying(200) NOT NULL,
        "AuthorizationEvidence" character varying(500),
        "Reason" character varying(500),
        "OccurredAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_RoomOccupancySegmentAudits" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_RoomOccupancySegmentAudits_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_RoomOccupancySegmentAudits_ActorReference" CHECK (btrim("ActorReference") <> ''),
        CONSTRAINT "CK_RoomOccupancySegmentAudits_EventType" CHECK ("EventType" IN ('Created', 'Cancelled')),
        CONSTRAINT "CK_RoomOccupancySegmentAudits_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "SegmentId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "MutationGroupId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "FK_RoomOccupancySegmentAudits_RoomOccupancySegments_PropertyId~" FOREIGN KEY ("PropertyId", "SegmentId") REFERENCES "RoomOccupancySegments" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE INDEX "IX_RoomBlocks_PropertyId_CreatedAtUtc" ON "RoomBlocks" ("PropertyId", "CreatedAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE INDEX "IX_RoomOccupancySegmentAudits_MutationGroupId" ON "RoomOccupancySegmentAudits" ("MutationGroupId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE INDEX "IX_RoomOccupancySegmentAudits_PropertyId_OccurredAtUtc" ON "RoomOccupancySegmentAudits" ("PropertyId", "OccurredAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE INDEX "IX_RoomOccupancySegmentAudits_PropertyId_SegmentId" ON "RoomOccupancySegmentAudits" ("PropertyId", "SegmentId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE INDEX "IX_RoomOccupancySegmentAudits_SegmentId" ON "RoomOccupancySegmentAudits" ("SegmentId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE INDEX "IX_RoomOccupancySegments_PropertyId_PhysicalRoomId_Status" ON "RoomOccupancySegments" ("PropertyId", "PhysicalRoomId", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE INDEX "IX_RoomOccupancySegments_PropertyId_ReservationUnitId_Status" ON "RoomOccupancySegments" ("PropertyId", "ReservationUnitId", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE INDEX "IX_RoomOccupancySegments_PropertyId_RoomBlockId_Status" ON "RoomOccupancySegments" ("PropertyId", "RoomBlockId", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE INDEX "IX_RoomOccupancySegments_PropertyId_Type_Status" ON "RoomOccupancySegments" ("PropertyId", "Type", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE EXTENSION IF NOT EXISTS btree_gist;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    ALTER TABLE "RoomOccupancySegments"
        ADD CONSTRAINT "EX_RoomOccupancySegments_EffectiveRoomOverlap"
        EXCLUDE USING gist (
            "PropertyId" WITH =,
            "PhysicalRoomId" WITH =,
            daterange("StartDate", "EndDate", '[)') WITH &&
        )
        WHERE ("Status" = 'Effective')
        DEFERRABLE INITIALLY DEFERRED;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    ALTER TABLE "RoomOccupancySegments"
        ADD CONSTRAINT "EX_RoomOccupancySegments_EffectiveUnitOverlap"
        EXCLUDE USING gist (
            "PropertyId" WITH =,
            "ReservationUnitId" WITH =,
            daterange("StartDate", "EndDate", '[)') WITH &&
        )
        WHERE ("Status" = 'Effective' AND "Type" = 'ReservationAssignment')
        DEFERRABLE INITIALLY DEFERRED;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE FUNCTION thebha_check_booked_night_coverage() RETURNS trigger AS $$
    DECLARE
        affected_unit_id uuid;
        bad_date date;
    BEGIN
        IF TG_TABLE_NAME = 'RoomOccupancySegments' THEN
            affected_unit_id := COALESCE(NEW."ReservationUnitId", OLD."ReservationUnitId");
        ELSIF TG_TABLE_NAME = 'ReservationUnitNights' THEN
            -- ReservationUnitNight.ReservationUnitId is immutable commercial
            -- evidence (it participates in the row's primary key together with
            -- StayDate): no approved operation transfers a booked night between
            -- ReservationUnits. Reject the transfer outright rather than
            -- re-validating coverage for only one of the two affected Units.
            IF TG_OP = 'UPDATE' AND OLD."ReservationUnitId" IS DISTINCT FROM NEW."ReservationUnitId" THEN
                RAISE EXCEPTION
                    'thebha_booked_night_coverage_violation: ReservationUnitNight (%, %) cannot change ReservationUnitId from % to % — ownership is immutable',
                    OLD."ReservationUnitId", OLD."StayDate", OLD."ReservationUnitId", NEW."ReservationUnitId"
                    USING ERRCODE = 'XBHA1';
            END IF;
            affected_unit_id := COALESCE(NEW."ReservationUnitId", OLD."ReservationUnitId");
        END IF;

        IF affected_unit_id IS NULL THEN
            RETURN NULL;
        END IF;

        SELECT d::date INTO bad_date
        FROM "RoomOccupancySegments" s
        CROSS JOIN LATERAL generate_series(
            s."StartDate"::timestamp,
            (s."EndDate" - 1)::timestamp,
            interval '1 day'
        ) AS d
        WHERE s."ReservationUnitId" = affected_unit_id
            AND s."Type" = 'ReservationAssignment'
            AND s."Status" = 'Effective'
            AND NOT EXISTS (
                SELECT 1 FROM "ReservationUnitNights" n
                WHERE n."ReservationUnitId" = affected_unit_id
                    AND n."StayDate" = d::date
            )
        LIMIT 1;

        IF bad_date IS NOT NULL THEN
            RAISE EXCEPTION
                'thebha_booked_night_coverage_violation: ReservationUnit % has an Effective assignment segment covering % with no ReservationUnitNight row',
                affected_unit_id, bad_date
                USING ERRCODE = 'XBHA1';
        END IF;

        RETURN NULL;
    END;
    $$ LANGUAGE plpgsql;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE CONSTRAINT TRIGGER trg_room_occupancy_segments_booked_night_coverage
        AFTER INSERT OR UPDATE ON "RoomOccupancySegments"
        DEFERRABLE INITIALLY DEFERRED
        FOR EACH ROW
        EXECUTE FUNCTION thebha_check_booked_night_coverage();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE CONSTRAINT TRIGGER trg_reservation_unit_nights_booked_night_coverage
        AFTER INSERT OR UPDATE OR DELETE ON "ReservationUnitNights"
        DEFERRABLE INITIALLY DEFERRED
        FOR EACH ROW
        EXECUTE FUNCTION thebha_check_booked_night_coverage();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE FUNCTION thebha_check_unit_commitment_consistency() RETURNS trigger AS $$
    DECLARE
        affected_unit_id uuid;
        affected_reservation_id uuid;
        violating_segment_id uuid;
        violating_unit_id uuid;
    BEGIN
        IF TG_TABLE_NAME = 'RoomOccupancySegments' THEN
            affected_unit_id := COALESCE(NEW."ReservationUnitId", OLD."ReservationUnitId");
            IF affected_unit_id IS NOT NULL THEN
                SELECT "ReservationId" INTO affected_reservation_id
                FROM "ReservationUnits" WHERE "Id" = affected_unit_id;
            END IF;
        ELSIF TG_TABLE_NAME = 'ReservationUnits' THEN
            affected_unit_id := COALESCE(NEW."Id", OLD."Id");
            affected_reservation_id := COALESCE(NEW."ReservationId", OLD."ReservationId");
        ELSIF TG_TABLE_NAME = 'Reservations' THEN
            affected_reservation_id := COALESCE(NEW."Id", OLD."Id");
        END IF;

        IF affected_unit_id IS NOT NULL THEN
            SELECT s."Id" INTO violating_segment_id
            FROM "RoomOccupancySegments" s
            JOIN "ReservationUnits" u ON u."Id" = s."ReservationUnitId"
            WHERE s."ReservationUnitId" = affected_unit_id
                AND s."Type" = 'ReservationAssignment'
                AND s."Status" = 'Effective'
                AND u."CommitmentStatus" <> 'Committed'
            LIMIT 1;

            IF violating_segment_id IS NOT NULL THEN
                RAISE EXCEPTION
                    'thebha_unit_commitment_consistency_violation: RoomOccupancySegment % is Effective but references a non-Committed ReservationUnit %',
                    violating_segment_id, affected_unit_id
                    USING ERRCODE = 'XBHA2';
            END IF;
        END IF;

        IF affected_reservation_id IS NOT NULL THEN
            SELECT u."Id" INTO violating_unit_id
            FROM "ReservationUnits" u
            JOIN "Reservations" r ON r."Id" = u."ReservationId"
            WHERE u."ReservationId" = affected_reservation_id
                AND r."Status" = 'Cancelled'
                AND u."CommitmentStatus" = 'Committed'
            LIMIT 1;

            IF violating_unit_id IS NOT NULL THEN
                RAISE EXCEPTION
                    'thebha_unit_commitment_consistency_violation: Reservation % is Cancelled but ReservationUnit % remains Committed',
                    affected_reservation_id, violating_unit_id
                    USING ERRCODE = 'XBHA2';
            END IF;
        END IF;

        RETURN NULL;
    END;
    $$ LANGUAGE plpgsql;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE CONSTRAINT TRIGGER trg_room_occupancy_segments_unit_commitment
        AFTER INSERT OR UPDATE ON "RoomOccupancySegments"
        DEFERRABLE INITIALLY DEFERRED
        FOR EACH ROW
        EXECUTE FUNCTION thebha_check_unit_commitment_consistency();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE CONSTRAINT TRIGGER trg_reservation_units_commitment_status
        AFTER UPDATE ON "ReservationUnits"
        DEFERRABLE INITIALLY DEFERRED
        FOR EACH ROW
        WHEN (OLD."CommitmentStatus" IS DISTINCT FROM NEW."CommitmentStatus")
        EXECUTE FUNCTION thebha_check_unit_commitment_consistency();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    CREATE CONSTRAINT TRIGGER trg_reservations_status
        AFTER UPDATE ON "Reservations"
        DEFERRABLE INITIALLY DEFERRED
        FOR EACH ROW
        WHEN (OLD."Status" IS DISTINCT FROM NEW."Status")
        EXECUTE FUNCTION thebha_check_unit_commitment_consistency();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260826035254_PhysicalRoomScheduleAvailabilityAuthority') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260826035254_PhysicalRoomScheduleAvailabilityAuthority', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261001141847_AddStaffIdentityFoundation') THEN
    CREATE TABLE "StaffAccounts" (
        "Id" uuid NOT NULL,
        "IsActive" boolean NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "DisabledAtUtc" timestamp with time zone,
        "UserName" character varying(256) NOT NULL,
        "NormalizedUserName" character varying(256) NOT NULL,
        "Email" character varying(256) NOT NULL,
        "NormalizedEmail" character varying(256) NOT NULL,
        "EmailConfirmed" boolean NOT NULL,
        "PasswordHash" text,
        "SecurityStamp" text,
        "ConcurrencyStamp" text,
        "PhoneNumber" text,
        "PhoneNumberConfirmed" boolean NOT NULL,
        "TwoFactorEnabled" boolean NOT NULL,
        "LockoutEnd" timestamp with time zone,
        "LockoutEnabled" boolean NOT NULL,
        "AccessFailedCount" integer NOT NULL,
        CONSTRAINT "PK_StaffAccounts" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_StaffAccounts_DisabledAtUtc" CHECK (("IsActive" AND "DisabledAtUtc" IS NULL) OR (NOT "IsActive" AND "DisabledAtUtc" IS NOT NULL))
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261001141847_AddStaffIdentityFoundation') THEN
    CREATE TABLE "StaffPropertyMemberships" (
        "StaffAccountId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "Role" character varying(32) NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_StaffPropertyMemberships" PRIMARY KEY ("StaffAccountId", "PropertyId"),
        CONSTRAINT "CK_StaffPropertyMemberships_Role" CHECK ("Role" IN ('FrontDesk', 'Manager')),
        CONSTRAINT "FK_StaffPropertyMemberships_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_StaffPropertyMemberships_StaffAccounts_StaffAccountId" FOREIGN KEY ("StaffAccountId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261001141847_AddStaffIdentityFoundation') THEN
    CREATE UNIQUE INDEX "UX_StaffAccounts_NormalizedEmail" ON "StaffAccounts" ("NormalizedEmail");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261001141847_AddStaffIdentityFoundation') THEN
    CREATE UNIQUE INDEX "UX_StaffAccounts_NormalizedUserName" ON "StaffAccounts" ("NormalizedUserName");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261001141847_AddStaffIdentityFoundation') THEN
    CREATE INDEX "IX_StaffPropertyMemberships_PropertyId" ON "StaffPropertyMemberships" ("PropertyId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261001141847_AddStaffIdentityFoundation') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261001141847_AddStaffIdentityFoundation', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    ALTER TABLE "StaffAccounts" ADD "CanManageWebsite" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE TABLE "WebsiteCurrencies" (
        "Code" character(3) NOT NULL,
        "Name" character varying(100) NOT NULL,
        "Symbol" character varying(10) NOT NULL,
        "MinorUnits" integer NOT NULL,
        "SortOrder" integer NOT NULL,
        "IsActive" boolean NOT NULL,
        "IsDefault" boolean NOT NULL,
        "IsBase" boolean NOT NULL,
        "VndPerUnit" numeric(20,8),
        "RateUpdatedAtUtc" timestamp with time zone,
        "RateUpdatedByStaffId" uuid,
        "RateSource" character varying(20) NOT NULL,
        "Version" integer NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedByStaffId" uuid,
        CONSTRAINT "PK_WebsiteCurrencies" PRIMARY KEY ("Code"),
        CONSTRAINT "CK_WebsiteCurrencies_ActiveNeedsRate" CHECK (NOT "IsActive" OR "VndPerUnit" IS NOT NULL),
        CONSTRAINT "CK_WebsiteCurrencies_Base" CHECK (("IsBase" = ("Code" = 'VND')) AND (NOT "IsBase" OR ("VndPerUnit" = 1 AND "MinorUnits" = 0 AND "IsActive"))),
        CONSTRAINT "CK_WebsiteCurrencies_Code" CHECK ("Code" ~ '^[A-Z]{3}$'),
        CONSTRAINT "CK_WebsiteCurrencies_DefaultIsActive" CHECK (NOT "IsDefault" OR "IsActive"),
        CONSTRAINT "CK_WebsiteCurrencies_MinorUnits" CHECK ("MinorUnits" BETWEEN 0 AND 4),
        CONSTRAINT "CK_WebsiteCurrencies_Names" CHECK (btrim("Name") <> '' AND btrim("Symbol") <> ''),
        CONSTRAINT "CK_WebsiteCurrencies_Rate" CHECK ("VndPerUnit" IS NULL OR ("VndPerUnit" > 0 AND "VndPerUnit" < 1000000000000)),
        CONSTRAINT "CK_WebsiteCurrencies_RateSource" CHECK ("RateSource" = 'manual'),
        CONSTRAINT "CK_WebsiteCurrencies_RateStamp" CHECK (("VndPerUnit" IS NULL) = ("RateUpdatedAtUtc" IS NULL)),
        CONSTRAINT "CK_WebsiteCurrencies_SortOrder" CHECK ("SortOrder" BETWEEN 0 AND 10000),
        CONSTRAINT "CK_WebsiteCurrencies_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_WebsiteCurrencies_StaffAccounts_RateUpdatedByStaffId" FOREIGN KEY ("RateUpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_WebsiteCurrencies_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE TABLE "WebsiteLanguages" (
        "Id" uuid NOT NULL,
        "Code" character varying(20) NOT NULL,
        "NormalizedCode" character varying(20) NOT NULL,
        "DisplayName" character varying(100) NOT NULL,
        "NativeName" character varying(100) NOT NULL,
        "SortOrder" integer NOT NULL,
        "IsActive" boolean NOT NULL,
        "IsDefault" boolean NOT NULL,
        "Version" integer NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedByStaffId" uuid,
        CONSTRAINT "PK_WebsiteLanguages" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_WebsiteLanguages_Code" CHECK ("NormalizedCode" = lower("Code") AND "NormalizedCode" ~ '^[a-z]{2,3}(-[a-z]{4})?(-([a-z]{2}|[0-9]{3}))?$'),
        CONSTRAINT "CK_WebsiteLanguages_DefaultIsActive" CHECK (NOT "IsDefault" OR "IsActive"),
        CONSTRAINT "CK_WebsiteLanguages_Names" CHECK (btrim("DisplayName") <> '' AND btrim("NativeName") <> ''),
        CONSTRAINT "CK_WebsiteLanguages_SortOrder" CHECK ("SortOrder" BETWEEN 0 AND 10000),
        CONSTRAINT "CK_WebsiteLanguages_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_WebsiteLanguages_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE TABLE "WebsiteTranslations" (
        "LanguageId" uuid NOT NULL,
        "Key" character varying(200) NOT NULL,
        "Value" character varying(1000) NOT NULL,
        "Version" integer NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedByStaffId" uuid,
        CONSTRAINT "PK_WebsiteTranslations" PRIMARY KEY ("LanguageId", "Key"),
        CONSTRAINT "CK_WebsiteTranslations_Key" CHECK ("Key" ~ '^[a-z][a-zA-Z0-9]*(\.[a-z][a-zA-Z0-9]*)+$'),
        CONSTRAINT "CK_WebsiteTranslations_Value" CHECK (btrim("Value") <> '' AND char_length("Value") <= 1000),
        CONSTRAINT "CK_WebsiteTranslations_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_WebsiteTranslations_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_WebsiteTranslations_WebsiteLanguages_LanguageId" FOREIGN KEY ("LanguageId") REFERENCES "WebsiteLanguages" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE INDEX "IX_WebsiteCurrencies_RateUpdatedByStaffId" ON "WebsiteCurrencies" ("RateUpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE INDEX "IX_WebsiteCurrencies_UpdatedByStaffId" ON "WebsiteCurrencies" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE UNIQUE INDEX "UX_WebsiteCurrencies_OneBase" ON "WebsiteCurrencies" ("IsBase") WHERE "IsBase";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE UNIQUE INDEX "UX_WebsiteCurrencies_OneDefault" ON "WebsiteCurrencies" ("IsDefault") WHERE "IsDefault";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE INDEX "IX_WebsiteLanguages_UpdatedByStaffId" ON "WebsiteLanguages" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE UNIQUE INDEX "UX_WebsiteLanguages_NormalizedCode" ON "WebsiteLanguages" ("NormalizedCode");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE UNIQUE INDEX "UX_WebsiteLanguages_OneDefault" ON "WebsiteLanguages" ("IsDefault") WHERE "IsDefault";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE INDEX "IX_WebsiteTranslations_UpdatedByStaffId" ON "WebsiteTranslations" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    CREATE FUNCTION "WebsiteSettings_AssertOneDefaultLanguage"() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
        IF (SELECT count(*) FROM "WebsiteLanguages" WHERE "IsDefault") <> 1 THEN
            RAISE EXCEPTION 'The website must have exactly one default language.' USING ERRCODE = 'XBHA3';
        END IF;
        RETURN NULL;
    END $$;

    CREATE CONSTRAINT TRIGGER "TR_WebsiteLanguages_ExactlyOneDefault"
        AFTER INSERT OR UPDATE OR DELETE ON "WebsiteLanguages"
        DEFERRABLE INITIALLY DEFERRED
        FOR EACH ROW EXECUTE FUNCTION "WebsiteSettings_AssertOneDefaultLanguage"();

    CREATE FUNCTION "WebsiteSettings_AssertOneDefaultCurrency"() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
        IF (SELECT count(*) FROM "WebsiteCurrencies" WHERE "IsDefault") <> 1 THEN
            RAISE EXCEPTION 'The website must have exactly one default currency.' USING ERRCODE = 'XBHA4';
        END IF;
        RETURN NULL;
    END $$;

    CREATE CONSTRAINT TRIGGER "TR_WebsiteCurrencies_ExactlyOneDefault"
        AFTER INSERT OR UPDATE OR DELETE ON "WebsiteCurrencies"
        DEFERRABLE INITIALLY DEFERRED
        FOR EACH ROW EXECUTE FUNCTION "WebsiteSettings_AssertOneDefaultCurrency"();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    INSERT INTO "WebsiteLanguages"
        ("Id", "Code", "NormalizedCode", "DisplayName", "NativeName", "SortOrder", "IsActive", "IsDefault", "Version", "CreatedAtUtc", "UpdatedAtUtc", "UpdatedByStaffId")
    VALUES
        ('7b0c8a10-0001-4000-8000-000000000001', 'vi', 'vi', 'Vietnamese', 'Tiếng Việt', 10, true, true, 1, now(), now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'en', 'en', 'English', 'English', 20, false, false, 1, now(), now(), NULL);

    INSERT INTO "WebsiteCurrencies"
        ("Code", "Name", "Symbol", "MinorUnits", "SortOrder", "IsActive", "IsDefault", "IsBase", "VndPerUnit", "RateUpdatedAtUtc", "RateUpdatedByStaffId", "RateSource", "Version", "CreatedAtUtc", "UpdatedAtUtc", "UpdatedByStaffId")
    VALUES
        ('VND', 'Vietnamese đồng', '₫', 0, 10, true, true, true, 1, now(), NULL, 'manual', 1, now(), now(), NULL),
        ('USD', 'US dollar', '$', 2, 20, false, false, false, NULL, NULL, NULL, 'manual', 1, now(), now(), NULL),
        ('EUR', 'Euro', '€', 2, 30, false, false, false, NULL, NULL, NULL, 'manual', 1, now(), now(), NULL);

    INSERT INTO "WebsiteTranslations" ("LanguageId", "Key", "Value", "Version", "UpdatedAtUtc", "UpdatedByStaffId")
    VALUES
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.riverside', 'Riverside', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.offers', 'Ưu đãi', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.blog', 'Blog', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.services', 'Dịch vụ', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.templates', 'Giao diện mẫu', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.languageCurrency', 'Ngôn ngữ và tiền tệ', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.language', 'Ngôn ngữ', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.currency', 'Tiền tệ', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.openMenu', 'Mở menu', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.menu.menu', 'Menu', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.theme.toDark', 'Bật chế độ tối', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.theme.toLight', 'Bật chế độ sáng', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.note.languageCurrencyDemo', 'Bản demo: lựa chọn này chưa được áp dụng. Trang vẫn hiển thị tiếng Việt và giá bằng VND.', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.account.account', 'Tài khoản', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.account.myAccount', 'Tài khoản của tôi', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.account.signIn', 'Đăng nhập', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.account.createAccount', 'Tạo tài khoản', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'header.account.signOut', 'Đăng xuất', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'common.close', 'Đóng', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'common.retry', 'Thử lại', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'common.loading', 'Đang tải…', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'common.clearFilters', 'Xoá bộ lọc', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'common.error.generic', 'Hệ thống đặt phòng đang gặp sự cố. Hãy thử lại sau.', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'common.error.network', 'Không kết nối được tới hệ thống đặt phòng. Kiểm tra kết nối rồi thử lại.', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000001', 'common.error.loadFailed', 'Đã có lỗi khi tải {what}.', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.riverside', 'Riverside', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.offers', 'Offers', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.blog', 'Blog', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.services', 'Services', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.templates', 'Sample templates', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.languageCurrency', 'Language and currency', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.language', 'Language', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.currency', 'Currency', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.openMenu', 'Open menu', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.menu.menu', 'Menu', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.theme.toDark', 'Switch to dark mode', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.theme.toLight', 'Switch to light mode', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.note.languageCurrencyDemo', 'Demo: this choice is not applied yet. The page still shows Vietnamese and prices in VND.', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.account.account', 'Account', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.account.myAccount', 'My account', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.account.signIn', 'Sign in', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.account.createAccount', 'Create account', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'header.account.signOut', 'Sign out', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'common.close', 'Close', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'common.retry', 'Try again', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'common.loading', 'Loading…', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'common.clearFilters', 'Clear filters', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'common.error.generic', 'The booking system is having a problem. Please try again later.', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'common.error.network', 'Could not reach the booking system. Check your connection and try again.', 1, now(), NULL),
        ('7b0c8a10-0001-4000-8000-000000000002', 'common.error.loadFailed', 'Something went wrong while loading {what}.', 1, now(), NULL);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015050047_AddWebsiteLocalizationSettings') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261015050047_AddWebsiteLocalizationSettings', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteTranslations" DROP CONSTRAINT "CK_WebsiteTranslations_Key";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteTranslations" DROP CONSTRAINT "CK_WebsiteTranslations_Value";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteTranslations" ALTER COLUMN "Value" TYPE character varying(4000);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteTranslations" ADD "IsManual" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteTranslations" ADD "SourceHash" character varying(16);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteLanguages" ADD "DefaultCurrencyCode" character(3);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteLanguages" ADD "Direction" character varying(3) NOT NULL DEFAULT 'ltr';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteLanguages" ADD "FormatLocale" character varying(35) NOT NULL DEFAULT '';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteLanguages" ADD "PackId" character varying(100);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteLanguages" ADD "PackVersion" character varying(50);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    UPDATE "WebsiteLanguages" SET "FormatLocale" = "Code";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    UPDATE "WebsiteLanguages" SET "FormatLocale" = 'vi-VN', "DefaultCurrencyCode" = 'VND' WHERE "NormalizedCode" = 'vi';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    UPDATE "WebsiteLanguages" SET "FormatLocale" = 'en-US', "DefaultCurrencyCode" = 'USD' WHERE "NormalizedCode" = 'en';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    DELETE FROM "WebsiteTranslations" WHERE "Key" = 'header.note.languageCurrencyDemo';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    UPDATE "WebsiteTranslations" SET "Key" = 'customer.' || "Key" WHERE "Key" LIKE 'header.%';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    UPDATE "WebsiteTranslations" SET "Key" = 'shared.' || "Key" WHERE "Key" LIKE 'common.%';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    SET CONSTRAINTS ALL IMMEDIATE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteTranslations" ADD CONSTRAINT "CK_WebsiteTranslations_Key" CHECK ("Key" ~ '^[a-z][a-zA-Z0-9]*(\.[a-zA-Z0-9][a-zA-Z0-9_-]*)+$');
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteTranslations" ADD CONSTRAINT "CK_WebsiteTranslations_Value" CHECK (btrim("Value") <> '' AND char_length("Value") <= 4000);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    CREATE INDEX "IX_WebsiteLanguages_DefaultCurrencyCode" ON "WebsiteLanguages" ("DefaultCurrencyCode");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteLanguages" ADD CONSTRAINT "CK_WebsiteLanguages_Direction" CHECK ("Direction" IN ('ltr', 'rtl'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteLanguages" ADD CONSTRAINT "CK_WebsiteLanguages_FormatLocale" CHECK (btrim("FormatLocale") <> '');
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    ALTER TABLE "WebsiteLanguages" ADD CONSTRAINT "FK_WebsiteLanguages_WebsiteCurrencies_DefaultCurrencyCode" FOREIGN KEY ("DefaultCurrencyCode") REFERENCES "WebsiteCurrencies" ("Code") ON DELETE RESTRICT;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261015095908_AddRuntimeLanguagePacks') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261015095908_AddRuntimeLanguagePacks', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261016014037_AddWebsiteMenus') THEN
    CREATE TABLE "WebsiteMenu" (
        "Id" integer NOT NULL,
        "Version" integer NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedByStaffId" uuid,
        CONSTRAINT "PK_WebsiteMenu" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_WebsiteMenu_Singleton" CHECK ("Id" = 1),
        CONSTRAINT "CK_WebsiteMenu_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_WebsiteMenu_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261016014037_AddWebsiteMenus') THEN
    CREATE TABLE "WebsiteMenuItems" (
        "Id" uuid NOT NULL,
        "ParentId" uuid,
        "Placement" character varying(9),
        "SortOrder" integer NOT NULL,
        "Label" character varying(80) NOT NULL,
        "Href" character varying(2048) NOT NULL,
        "OpenInNewTab" boolean NOT NULL,
        "IsEnabled" boolean NOT NULL,
        CONSTRAINT "PK_WebsiteMenuItems" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_WebsiteMenuItems_Href" CHECK (char_length("Href") BETWEEN 1 AND 2048 AND "Href" !~ '[[:cntrl:][:space:]\\]'),
        CONSTRAINT "CK_WebsiteMenuItems_Label" CHECK (btrim("Label") <> '' AND char_length("Label") <= 80),
        CONSTRAINT "CK_WebsiteMenuItems_NotOwnParent" CHECK ("ParentId" IS NULL OR "ParentId" <> "Id"),
        CONSTRAINT "CK_WebsiteMenuItems_Placement" CHECK (("ParentId" IS NULL) = ("Placement" IS NOT NULL) AND ("Placement" IS NULL OR "Placement" IN ('primary', 'secondary'))),
        CONSTRAINT "CK_WebsiteMenuItems_SortOrder" CHECK ("SortOrder" BETWEEN 0 AND 10000),
        CONSTRAINT "FK_WebsiteMenuItems_WebsiteMenuItems_ParentId" FOREIGN KEY ("ParentId") REFERENCES "WebsiteMenuItems" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261016014037_AddWebsiteMenus') THEN
    CREATE INDEX "IX_WebsiteMenu_UpdatedByStaffId" ON "WebsiteMenu" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261016014037_AddWebsiteMenus') THEN
    CREATE INDEX "IX_WebsiteMenuItems_Parent_Sort" ON "WebsiteMenuItems" ("ParentId", "SortOrder");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261016014037_AddWebsiteMenus') THEN
    INSERT INTO "WebsiteMenu" ("Id", "Version", "UpdatedAtUtc", "UpdatedByStaffId") VALUES (1, 1, now(), NULL);
    INSERT INTO "WebsiteMenuItems" ("Id", "ParentId", "Placement", "SortOrder", "Label", "Href", "OpenInNewTab", "IsEnabled") VALUES
    ('a5b5f379-96cb-5391-b235-16920156c8a5', NULL, 'primary', 0, 'Riverside', '/riverside', false, true),
    ('03bba1d3-e34b-524a-b5da-856534f27e6e', NULL, 'primary', 1, 'Ưu đãi', '/offers', false, true),
    ('fa36bc5d-a855-54ab-b810-6ee3b96b9e37', NULL, 'primary', 2, 'Blog', '/blog', false, true),
    ('f6e11f08-0934-5db8-924a-156bb698a092', 'fa36bc5d-a855-54ab-b810-6ee3b96b9e37', NULL, 0, 'Tất cả bài viết', '/blog', false, true),
    ('5e2367e3-53cb-590e-b245-68ec385a7b4d', 'fa36bc5d-a855-54ab-b810-6ee3b96b9e37', NULL, 1, 'Điểm đến nổi bật', '/blog?category=diem-den-noi-bat', false, true),
    ('739aec08-1ac0-5d48-8126-69a55f90ba8f', 'fa36bc5d-a855-54ab-b810-6ee3b96b9e37', NULL, 2, 'Tin du lịch', '/blog?category=tin-du-lich', false, true),
    ('281d29ca-d8be-595c-82ff-15371647416c', NULL, 'primary', 3, 'FAQ', '/faq', false, true),
    ('b780bf02-ecd7-55c4-8575-0c34a2f06a61', NULL, 'primary', 4, 'Dịch vụ', '#', false, true),
    ('a3cc63d5-713a-5989-a510-5a1a2743fe74', 'b780bf02-ecd7-55c4-8575-0c34a2f06a61', NULL, 0, 'Lưu trú — đặt phòng The BHA Riverside', '/listing-stay', false, true),
    ('3b67b468-fa21-5b1c-bf40-3d1b2fe140fe', 'b780bf02-ecd7-55c4-8575-0c34a2f06a61', NULL, 1, 'Bất động sản (trang mẫu)', '/listing-real-estate', false, true),
    ('55ad403b-a945-59d3-8bbc-e2301df0a14b', 'b780bf02-ecd7-55c4-8575-0c34a2f06a61', NULL, 2, 'Thuê xe (trang mẫu)', '/listing-car', false, true),
    ('5bbea9b8-2dbc-5f3f-8565-e3970506eed1', 'b780bf02-ecd7-55c4-8575-0c34a2f06a61', NULL, 3, 'Trải nghiệm (trang mẫu)', '/listing-experiences', false, true),
    ('637d447a-36ab-53c4-8c05-5da05e8a5253', 'b780bf02-ecd7-55c4-8575-0c34a2f06a61', NULL, 4, 'Chuyến bay (trang mẫu)', '/listing-flights', false, true),
    ('eca349b7-5663-51a9-ab62-0c4851985588', NULL, 'secondary', 0, 'Giao diện mẫu', '#', false, true),
    ('162458b2-71c1-5e6f-b6dc-661364c52a1c', 'eca349b7-5663-51a9-ab62-0c4851985588', NULL, 0, 'Trang danh sách', '/listing-stay', false, true),
    ('6b76f8e3-a5b7-5111-b323-82cd2bed9c0e', '162458b2-71c1-5e6f-b6dc-661364c52a1c', NULL, 0, 'Danh sách lưu trú', '/listing-stay', false, true),
    ('996c3b94-340d-5b7b-ad8a-85d1c8a018be', '6b76f8e3-a5b7-5111-b323-82cd2bed9c0e', NULL, 0, 'Trang lưu trú', '/listing-stay', false, true),
    ('1458faf5-5d7b-56c8-ba52-c049f7b5e71b', '6b76f8e3-a5b7-5111-b323-82cd2bed9c0e', NULL, 1, 'Trang lưu trú (bản đồ)', '/listing-stay-map', false, true),
    ('50d0df33-0988-5a5d-9114-a507c80106f0', '6b76f8e3-a5b7-5111-b323-82cd2bed9c0e', NULL, 2, 'Chi tiết lưu trú', '/listing-stay-detail', false, true),
    ('8806ad42-fe39-5ece-9e27-97626dbf6d0d', '162458b2-71c1-5e6f-b6dc-661364c52a1c', NULL, 1, 'Danh sách trải nghiệm', '/listing-experiences', false, true),
    ('7096d51c-4c00-5443-9537-63ef25ffe86e', '8806ad42-fe39-5ece-9e27-97626dbf6d0d', NULL, 0, 'Trang trải nghiệm', '/listing-experiences', false, true),
    ('3a8a35d1-d980-5783-9ea8-ff4cb11b488e', '8806ad42-fe39-5ece-9e27-97626dbf6d0d', NULL, 1, 'Trang trải nghiệm (bản đồ)', '/listing-experiences-map', false, true),
    ('0c7f3556-ce93-526e-b2ef-b3630dec676c', '8806ad42-fe39-5ece-9e27-97626dbf6d0d', NULL, 2, 'Chi tiết trải nghiệm', '/listing-experiences-detail', false, true),
    ('2411e5af-c8eb-5e44-bbe1-7a61818f765d', '162458b2-71c1-5e6f-b6dc-661364c52a1c', NULL, 2, 'Danh sách xe cho thuê', '/listing-car', false, true),
    ('0fae72dc-ff47-5729-b14a-7be577735b71', '2411e5af-c8eb-5e44-bbe1-7a61818f765d', NULL, 0, 'Trang xe cho thuê', '/listing-car', false, true),
    ('cc97c50c-d4ff-57f4-b8d1-ca1a61e77624', '2411e5af-c8eb-5e44-bbe1-7a61818f765d', NULL, 1, 'Trang xe cho thuê (bản đồ)', '/listing-car-map', false, true),
    ('5d3401ec-841a-5c8e-830e-3317a0c61c6f', '2411e5af-c8eb-5e44-bbe1-7a61818f765d', NULL, 2, 'Chi tiết xe', '/listing-car-detail', false, true),
    ('a252e1d8-20c9-5513-9400-2c7357bbc8a6', '162458b2-71c1-5e6f-b6dc-661364c52a1c', NULL, 3, 'Danh sách bất động sản', '/listing-real-estate', false, true),
    ('631996da-4d07-5603-8cc1-337bfb0a49e0', 'a252e1d8-20c9-5513-9400-2c7357bbc8a6', NULL, 0, 'Danh sách bất động sản', '/listing-real-estate', false, true),
    ('001873a5-f0c1-56e2-826c-33d51418eb98', 'a252e1d8-20c9-5513-9400-2c7357bbc8a6', NULL, 1, 'Bản đồ bất động sản', '/listing-real-estate-map', false, true),
    ('9f2cf725-40a5-5456-a4ca-b5a61793d844', '162458b2-71c1-5e6f-b6dc-661364c52a1c', NULL, 4, 'Danh sách chuyến bay', '/listing-flights', false, true),
    ('b8a98b32-457a-59eb-83b9-9f7c7fcda23d', 'eca349b7-5663-51a9-ab62-0c4851985588', NULL, 1, 'Trang mẫu', '/author', false, true),
    ('e732c9a7-7806-5544-84d5-45b3586b1aa7', 'b8a98b32-457a-59eb-83b9-9f7c7fcda23d', NULL, 0, 'Thêm cơ sở lưu trú', '/add-listing/1', false, true),
    ('c4605eed-e97e-5737-9c6b-8123d286c1c8', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 0, 'Thêm cơ sở lưu trú 1', '/add-listing/1', false, true),
    ('38add9df-a832-5c51-9d89-4e4187229b42', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 1, 'Thêm cơ sở lưu trú 2', '/add-listing/2', false, true),
    ('9334cc07-adac-5edf-981c-9a08caf93256', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 2, 'Thêm cơ sở lưu trú 3', '/add-listing/3', false, true),
    ('d71269cf-459d-5a4c-9dde-137b2d513935', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 3, 'Thêm cơ sở lưu trú 4', '/add-listing/4', false, true),
    ('48819dc8-a919-506e-aff5-ef56f7e990ce', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 4, 'Thêm cơ sở lưu trú 5', '/add-listing/5', false, true),
    ('9ffb9277-c574-56ee-8ca6-59429592ebb1', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 5, 'Thêm cơ sở lưu trú 6', '/add-listing/6', false, true),
    ('6bd746d9-7fc2-50aa-ad48-64ca532186cd', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 6, 'Thêm cơ sở lưu trú 7', '/add-listing/7', false, true),
    ('dc4612d9-a727-541a-b217-61ff78f25933', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 7, 'Thêm cơ sở lưu trú 8', '/add-listing/8', false, true),
    ('9b99329a-eab3-554b-bde1-605cf9f0b576', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 8, 'Thêm cơ sở lưu trú 9', '/add-listing/9', false, true),
    ('495ee3f9-9d38-5ca8-876f-777e334f3ed3', 'e732c9a7-7806-5544-84d5-45b3586b1aa7', NULL, 9, 'Thêm cơ sở lưu trú 10', '/add-listing/10', false, true),
    ('eb83e3f1-f972-594d-bd2f-46adbdd6bab3', 'b8a98b32-457a-59eb-83b9-9f7c7fcda23d', NULL, 1, 'Thanh toán', '/checkout', false, true),
    ('85c24cbb-0036-5aa1-8e86-de3aa60f77b4', 'b8a98b32-457a-59eb-83b9-9f7c7fcda23d', NULL, 2, 'Hoàn tất thanh toán', '/pay-done', false, true),
    ('b3e1a2d5-d633-56ab-a068-fd9c63278ebe', 'b8a98b32-457a-59eb-83b9-9f7c7fcda23d', NULL, 3, 'Trang tác giả', '/author', false, true),
    ('18e45a3a-3bde-5ab2-b2fd-1f9446038576', 'b8a98b32-457a-59eb-83b9-9f7c7fcda23d', NULL, 4, 'Trang tài khoản', '/account', false, true),
    ('13fb7212-21ab-56ff-b57e-701eca978a11', 'b8a98b32-457a-59eb-83b9-9f7c7fcda23d', NULL, 5, 'Gói đăng ký', '/subscription', false, true),
    ('2e10f33d-0e64-50e6-bca9-99554a7ce026', 'eca349b7-5663-51a9-ab62-0c4851985588', NULL, 2, 'Trang khác', '/blog', false, true),
    ('364cd031-926b-51ef-8077-ae9bc6edd55c', '2e10f33d-0e64-50e6-bca9-99554a7ce026', NULL, 0, 'Blog', '/blog', false, true),
    ('ff37b16a-d458-53c0-a6b0-1bf27344926f', '2e10f33d-0e64-50e6-bca9-99554a7ce026', NULL, 1, 'Giới thiệu', '/about', false, true),
    ('7a8d7b8a-0e1b-5a9c-bf6f-0d592d75c5e4', '2e10f33d-0e64-50e6-bca9-99554a7ce026', NULL, 2, 'Liên hệ', '/contact', false, true),
    ('3a4a1560-9eb4-5538-8c26-896b90d42acb', '2e10f33d-0e64-50e6-bca9-99554a7ce026', NULL, 3, 'Đăng nhập', '/login', false, true),
    ('bd75c9d8-52ec-5e43-9f27-9a4396e4d9bb', '2e10f33d-0e64-50e6-bca9-99554a7ce026', NULL, 4, 'Đăng ký', '/signup', false, true);
    INSERT INTO "WebsiteTranslations" ("LanguageId", "Key", "Value", "Version", "UpdatedAtUtc", "UpdatedByStaffId", "IsManual", "SourceHash")
    SELECT l."Id", v.key, v.value, 1, now(), NULL, false, v.hash
    FROM "WebsiteLanguages" l
    JOIN (VALUES
    ('en', 'content.menuItem.a5b5f379-96cb-5391-b235-16920156c8a5.label', 'Riverside', '59987f8f2140768b'),
    ('fr', 'content.menuItem.a5b5f379-96cb-5391-b235-16920156c8a5.label', 'Riverside', '59987f8f2140768b'),
    ('en', 'content.menuItem.03bba1d3-e34b-524a-b5da-856534f27e6e.label', 'Offers', '150a013e54c60cf6'),
    ('fr', 'content.menuItem.03bba1d3-e34b-524a-b5da-856534f27e6e.label', 'Offres', '150a013e54c60cf6'),
    ('en', 'content.menuItem.fa36bc5d-a855-54ab-b810-6ee3b96b9e37.label', 'Blog', '8c6bc099534a0251'),
    ('fr', 'content.menuItem.fa36bc5d-a855-54ab-b810-6ee3b96b9e37.label', 'Blog', '8c6bc099534a0251'),
    ('en', 'content.menuItem.f6e11f08-0934-5db8-924a-156bb698a092.label', 'All posts', '3c1e7c8cee113564'),
    ('fr', 'content.menuItem.f6e11f08-0934-5db8-924a-156bb698a092.label', 'Tous les articles', '3c1e7c8cee113564'),
    ('en', 'content.menuItem.5e2367e3-53cb-590e-b245-68ec385a7b4d.label', 'Featured destinations', '7f3c8ee422cc4253'),
    ('fr', 'content.menuItem.5e2367e3-53cb-590e-b245-68ec385a7b4d.label', 'Destinations à la une', '7f3c8ee422cc4253'),
    ('en', 'content.menuItem.739aec08-1ac0-5d48-8126-69a55f90ba8f.label', 'Travel news', 'e76b434a37082f23'),
    ('fr', 'content.menuItem.739aec08-1ac0-5d48-8126-69a55f90ba8f.label', 'Actualités voyage', 'e76b434a37082f23'),
    ('en', 'content.menuItem.281d29ca-d8be-595c-82ff-15371647416c.label', 'FAQ', 'dbc468a14b601d5d'),
    ('fr', 'content.menuItem.281d29ca-d8be-595c-82ff-15371647416c.label', 'FAQ', 'dbc468a14b601d5d'),
    ('en', 'content.menuItem.b780bf02-ecd7-55c4-8575-0c34a2f06a61.label', 'Services', '99785e73d2ef353e'),
    ('fr', 'content.menuItem.b780bf02-ecd7-55c4-8575-0c34a2f06a61.label', 'Services', '99785e73d2ef353e'),
    ('en', 'content.menuItem.a3cc63d5-713a-5989-a510-5a1a2743fe74.label', 'Stays — book The BHA Riverside', '94d849e1dc756d51'),
    ('fr', 'content.menuItem.a3cc63d5-713a-5989-a510-5a1a2743fe74.label', 'Hébergement — réservez The BHA Riverside', '94d849e1dc756d51'),
    ('en', 'content.menuItem.3b67b468-fa21-5b1c-bf40-3d1b2fe140fe.label', 'Real estate (sample page)', '6207a7461d84d7b4'),
    ('fr', 'content.menuItem.3b67b468-fa21-5b1c-bf40-3d1b2fe140fe.label', 'Immobilier (page d’exemple)', '6207a7461d84d7b4'),
    ('en', 'content.menuItem.55ad403b-a945-59d3-8bbc-e2301df0a14b.label', 'Car rental (sample page)', 'b1ef42c21f9fce6e'),
    ('fr', 'content.menuItem.55ad403b-a945-59d3-8bbc-e2301df0a14b.label', 'Location de voitures (page d’exemple)', 'b1ef42c21f9fce6e'),
    ('en', 'content.menuItem.5bbea9b8-2dbc-5f3f-8565-e3970506eed1.label', 'Experiences (sample page)', 'e2ad211bb52379ca'),
    ('fr', 'content.menuItem.5bbea9b8-2dbc-5f3f-8565-e3970506eed1.label', 'Expériences (page d’exemple)', 'e2ad211bb52379ca'),
    ('en', 'content.menuItem.637d447a-36ab-53c4-8c05-5da05e8a5253.label', 'Flights (sample page)', '921dca3dc91fca32'),
    ('fr', 'content.menuItem.637d447a-36ab-53c4-8c05-5da05e8a5253.label', 'Vols (page d’exemple)', '921dca3dc91fca32'),
    ('en', 'content.menuItem.eca349b7-5663-51a9-ab62-0c4851985588.label', 'Sample templates', '82b8ad6b0f7895da'),
    ('fr', 'content.menuItem.eca349b7-5663-51a9-ab62-0c4851985588.label', 'Modèles d’exemple', '82b8ad6b0f7895da'),
    ('en', 'content.menuItem.162458b2-71c1-5e6f-b6dc-661364c52a1c.label', 'Listing Page', '372c5512fb1eab75'),
    ('fr', 'content.menuItem.162458b2-71c1-5e6f-b6dc-661364c52a1c.label', 'Pages de liste', '372c5512fb1eab75'),
    ('en', 'content.menuItem.6b76f8e3-a5b7-5111-b323-82cd2bed9c0e.label', 'Stay listings', '43a3b27c5bc9a971'),
    ('fr', 'content.menuItem.6b76f8e3-a5b7-5111-b323-82cd2bed9c0e.label', 'Liste des hébergements', '43a3b27c5bc9a971'),
    ('en', 'content.menuItem.996c3b94-340d-5b7b-ad8a-85d1c8a018be.label', 'Stay page', '53be561551d8849c'),
    ('fr', 'content.menuItem.996c3b94-340d-5b7b-ad8a-85d1c8a018be.label', 'Page hébergements', '53be561551d8849c'),
    ('en', 'content.menuItem.1458faf5-5d7b-56c8-ba52-c049f7b5e71b.label', 'Stay page (map)', '137c7ea6b88e44a1'),
    ('fr', 'content.menuItem.1458faf5-5d7b-56c8-ba52-c049f7b5e71b.label', 'Page hébergements (carte)', '137c7ea6b88e44a1'),
    ('en', 'content.menuItem.50d0df33-0988-5a5d-9114-a507c80106f0.label', 'Stay Detail', '66e8be04d5434eaf'),
    ('fr', 'content.menuItem.50d0df33-0988-5a5d-9114-a507c80106f0.label', 'Détail de l’hébergement', '66e8be04d5434eaf'),
    ('en', 'content.menuItem.8806ad42-fe39-5ece-9e27-97626dbf6d0d.label', 'Experiences listings', 'd90be2fea82cfebe'),
    ('fr', 'content.menuItem.8806ad42-fe39-5ece-9e27-97626dbf6d0d.label', 'Liste des expériences', 'd90be2fea82cfebe'),
    ('en', 'content.menuItem.7096d51c-4c00-5443-9537-63ef25ffe86e.label', 'Experiences page', 'c1a44a136b5b9300'),
    ('fr', 'content.menuItem.7096d51c-4c00-5443-9537-63ef25ffe86e.label', 'Page expériences', 'c1a44a136b5b9300'),
    ('en', 'content.menuItem.3a8a35d1-d980-5783-9ea8-ff4cb11b488e.label', 'Experiences page (map)', '68594f73af54eb87'),
    ('fr', 'content.menuItem.3a8a35d1-d980-5783-9ea8-ff4cb11b488e.label', 'Page expériences (carte)', '68594f73af54eb87'),
    ('en', 'content.menuItem.0c7f3556-ce93-526e-b2ef-b3630dec676c.label', 'Experiences Detail', 'ab9eaa13aa345c8c'),
    ('fr', 'content.menuItem.0c7f3556-ce93-526e-b2ef-b3630dec676c.label', 'Détail de l’expérience', 'ab9eaa13aa345c8c'),
    ('en', 'content.menuItem.2411e5af-c8eb-5e44-bbe1-7a61818f765d.label', 'Cars listings', 'cd2f62451469f736'),
    ('fr', 'content.menuItem.2411e5af-c8eb-5e44-bbe1-7a61818f765d.label', 'Liste des voitures de location', 'cd2f62451469f736'),
    ('en', 'content.menuItem.0fae72dc-ff47-5729-b14a-7be577735b71.label', 'Cars page', '38ffd0236c67b31e'),
    ('fr', 'content.menuItem.0fae72dc-ff47-5729-b14a-7be577735b71.label', 'Page voitures', '38ffd0236c67b31e'),
    ('en', 'content.menuItem.cc97c50c-d4ff-57f4-b8d1-ca1a61e77624.label', 'Cars page (map)', 'b1fa743f24522ab9'),
    ('fr', 'content.menuItem.cc97c50c-d4ff-57f4-b8d1-ca1a61e77624.label', 'Page voitures (carte)', 'b1fa743f24522ab9'),
    ('en', 'content.menuItem.5d3401ec-841a-5c8e-830e-3317a0c61c6f.label', 'Car Detail', '586fc0363551aa0d'),
    ('fr', 'content.menuItem.5d3401ec-841a-5c8e-830e-3317a0c61c6f.label', 'Détail de la voiture', '586fc0363551aa0d'),
    ('en', 'content.menuItem.a252e1d8-20c9-5513-9400-2c7357bbc8a6.label', 'Real Estate Listings', '77922df51c334df5'),
    ('fr', 'content.menuItem.a252e1d8-20c9-5513-9400-2c7357bbc8a6.label', 'Liste des biens immobiliers', '77922df51c334df5'),
    ('en', 'content.menuItem.631996da-4d07-5603-8cc1-337bfb0a49e0.label', 'Real Estate Listings', '77922df51c334df5'),
    ('fr', 'content.menuItem.631996da-4d07-5603-8cc1-337bfb0a49e0.label', 'Liste des biens immobiliers', '77922df51c334df5'),
    ('en', 'content.menuItem.001873a5-f0c1-56e2-826c-33d51418eb98.label', 'Real Estate Maps', '7ab6e4e288f69161'),
    ('fr', 'content.menuItem.001873a5-f0c1-56e2-826c-33d51418eb98.label', 'Carte des biens immobiliers', '7ab6e4e288f69161'),
    ('en', 'content.menuItem.9f2cf725-40a5-5456-a4ca-b5a61793d844.label', 'Flights listings', '504f18741062af45'),
    ('fr', 'content.menuItem.9f2cf725-40a5-5456-a4ca-b5a61793d844.label', 'Liste des vols', '504f18741062af45'),
    ('en', 'content.menuItem.b8a98b32-457a-59eb-83b9-9f7c7fcda23d.label', 'Templates', '901b32398ebe3f28'),
    ('fr', 'content.menuItem.b8a98b32-457a-59eb-83b9-9f7c7fcda23d.label', 'Modèles de pages', '901b32398ebe3f28'),
    ('en', 'content.menuItem.e732c9a7-7806-5544-84d5-45b3586b1aa7.label', 'Add listing', '5573a030d9e5bc67'),
    ('fr', 'content.menuItem.e732c9a7-7806-5544-84d5-45b3586b1aa7.label', 'Ajouter une annonce', '5573a030d9e5bc67'),
    ('en', 'content.menuItem.c4605eed-e97e-5737-9c6b-8123d286c1c8.label', 'Add listing 1', '1084b79517725b66'),
    ('fr', 'content.menuItem.c4605eed-e97e-5737-9c6b-8123d286c1c8.label', 'Ajouter une annonce 1', '1084b79517725b66'),
    ('en', 'content.menuItem.38add9df-a832-5c51-9d89-4e4187229b42.label', 'Add listing 2', '15ac558e4dc17e64'),
    ('fr', 'content.menuItem.38add9df-a832-5c51-9d89-4e4187229b42.label', 'Ajouter une annonce 2', '15ac558e4dc17e64'),
    ('en', 'content.menuItem.9334cc07-adac-5edf-981c-9a08caf93256.label', 'Add listing 3', '179b6ce6003784ad'),
    ('fr', 'content.menuItem.9334cc07-adac-5edf-981c-9a08caf93256.label', 'Ajouter une annonce 3', '179b6ce6003784ad'),
    ('en', 'content.menuItem.d71269cf-459d-5a4c-9dde-137b2d513935.label', 'Add listing 4', '6ab1f68e3f79fabb'),
    ('fr', 'content.menuItem.d71269cf-459d-5a4c-9dde-137b2d513935.label', 'Ajouter une annonce 4', '6ab1f68e3f79fabb'),
    ('en', 'content.menuItem.48819dc8-a919-506e-aff5-ef56f7e990ce.label', 'Add listing 5', 'c3ec24ae492f25eb'),
    ('fr', 'content.menuItem.48819dc8-a919-506e-aff5-ef56f7e990ce.label', 'Ajouter une annonce 5', 'c3ec24ae492f25eb'),
    ('en', 'content.menuItem.9ffb9277-c574-56ee-8ca6-59429592ebb1.label', 'Add listing 6', 'ad46fe3b96c022c2'),
    ('fr', 'content.menuItem.9ffb9277-c574-56ee-8ca6-59429592ebb1.label', 'Ajouter une annonce 6', 'ad46fe3b96c022c2'),
    ('en', 'content.menuItem.6bd746d9-7fc2-50aa-ad48-64ca532186cd.label', 'Add listing 7', '55e59205053726f7'),
    ('fr', 'content.menuItem.6bd746d9-7fc2-50aa-ad48-64ca532186cd.label', 'Ajouter une annonce 7', '55e59205053726f7'),
    ('en', 'content.menuItem.dc4612d9-a727-541a-b217-61ff78f25933.label', 'Add listing 8', '04620a2fbf806b4a'),
    ('fr', 'content.menuItem.dc4612d9-a727-541a-b217-61ff78f25933.label', 'Ajouter une annonce 8', '04620a2fbf806b4a'),
    ('en', 'content.menuItem.9b99329a-eab3-554b-bde1-605cf9f0b576.label', 'Add listing 9', '4d18cb33e094d2d8'),
    ('fr', 'content.menuItem.9b99329a-eab3-554b-bde1-605cf9f0b576.label', 'Ajouter une annonce 9', '4d18cb33e094d2d8'),
    ('en', 'content.menuItem.495ee3f9-9d38-5ca8-876f-777e334f3ed3.label', 'Add listing 10', '0a144ce471fc618c'),
    ('fr', 'content.menuItem.495ee3f9-9d38-5ca8-876f-777e334f3ed3.label', 'Ajouter une annonce 10', '0a144ce471fc618c'),
    ('en', 'content.menuItem.eb83e3f1-f972-594d-bd2f-46adbdd6bab3.label', 'Checkout', 'd4b946cc5932b6e7'),
    ('fr', 'content.menuItem.eb83e3f1-f972-594d-bd2f-46adbdd6bab3.label', 'Paiement', 'd4b946cc5932b6e7'),
    ('en', 'content.menuItem.85c24cbb-0036-5aa1-8e86-de3aa60f77b4.label', 'Pay done', 'a35903da721bc5b7'),
    ('fr', 'content.menuItem.85c24cbb-0036-5aa1-8e86-de3aa60f77b4.label', 'Paiement terminé', 'a35903da721bc5b7'),
    ('en', 'content.menuItem.b3e1a2d5-d633-56ab-a068-fd9c63278ebe.label', 'Author page', 'ff09841997bfc506'),
    ('fr', 'content.menuItem.b3e1a2d5-d633-56ab-a068-fd9c63278ebe.label', 'Page de l’auteur', 'ff09841997bfc506'),
    ('en', 'content.menuItem.18e45a3a-3bde-5ab2-b2fd-1f9446038576.label', 'Account page', '7b1f285289be1916'),
    ('fr', 'content.menuItem.18e45a3a-3bde-5ab2-b2fd-1f9446038576.label', 'Page du compte', '7b1f285289be1916'),
    ('en', 'content.menuItem.13fb7212-21ab-56ff-b57e-701eca978a11.label', 'Subscription', '65fb338416a45032'),
    ('fr', 'content.menuItem.13fb7212-21ab-56ff-b57e-701eca978a11.label', 'Abonnement', '65fb338416a45032'),
    ('en', 'content.menuItem.2e10f33d-0e64-50e6-bca9-99554a7ce026.label', 'Other pages', 'b783e118a44b0b5c'),
    ('fr', 'content.menuItem.2e10f33d-0e64-50e6-bca9-99554a7ce026.label', 'Autres pages', 'b783e118a44b0b5c'),
    ('en', 'content.menuItem.364cd031-926b-51ef-8077-ae9bc6edd55c.label', 'Blog', '8c6bc099534a0251'),
    ('fr', 'content.menuItem.364cd031-926b-51ef-8077-ae9bc6edd55c.label', 'Blog', '8c6bc099534a0251'),
    ('en', 'content.menuItem.ff37b16a-d458-53c0-a6b0-1bf27344926f.label', 'About', '0c84d33fc96bd5f2'),
    ('fr', 'content.menuItem.ff37b16a-d458-53c0-a6b0-1bf27344926f.label', 'À propos', '0c84d33fc96bd5f2'),
    ('en', 'content.menuItem.7a8d7b8a-0e1b-5a9c-bf6f-0d592d75c5e4.label', 'Contact us', '30814846ae924c82'),
    ('fr', 'content.menuItem.7a8d7b8a-0e1b-5a9c-bf6f-0d592d75c5e4.label', 'Contact', '30814846ae924c82'),
    ('en', 'content.menuItem.3a4a1560-9eb4-5538-8c26-896b90d42acb.label', 'Login', '9a402bdfdea79e64'),
    ('fr', 'content.menuItem.3a4a1560-9eb4-5538-8c26-896b90d42acb.label', 'Connexion', '9a402bdfdea79e64'),
    ('en', 'content.menuItem.bd75c9d8-52ec-5e43-9f27-9a4396e4d9bb.label', 'Signup', 'cb18c60444eb413d'),
    ('fr', 'content.menuItem.bd75c9d8-52ec-5e43-9f27-9a4396e4d9bb.label', 'Inscription', 'cb18c60444eb413d')
    ) AS v(code, key, value, hash) ON v.code = l."NormalizedCode";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261016014037_AddWebsiteMenus') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261016014037_AddWebsiteMenus', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    CREATE TABLE "WebsiteHero" (
        "Id" integer NOT NULL,
        "Version" integer NOT NULL,
        "FontKey" character varying(16) NOT NULL,
        "AutoplayEnabled" boolean NOT NULL,
        "IntervalSeconds" integer NOT NULL,
        "Title" character varying(80) NOT NULL,
        "Description" character varying(160) NOT NULL,
        "PrimaryActionLabel" character varying(24) NOT NULL,
        "SecondaryActionLabel" character varying(24) NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedByStaffId" uuid,
        CONSTRAINT "PK_WebsiteHero" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_WebsiteHero_Font" CHECK ("FontKey" IN ('default', 'be-vietnam-pro', 'system-sans', 'system-serif')),
        CONSTRAINT "CK_WebsiteHero_Interval" CHECK ("IntervalSeconds" BETWEEN 3 AND 60),
        CONSTRAINT "CK_WebsiteHero_Singleton" CHECK ("Id" = 1),
        CONSTRAINT "CK_WebsiteHero_Texts" CHECK (btrim("Title") <> '' AND char_length("Title") <= 80 AND btrim("Description") <> '' AND char_length("Description") <= 160 AND btrim("PrimaryActionLabel") <> '' AND char_length("PrimaryActionLabel") <= 24 AND btrim("SecondaryActionLabel") <> '' AND char_length("SecondaryActionLabel") <= 24),
        CONSTRAINT "CK_WebsiteHero_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_WebsiteHero_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    CREATE TABLE "WebsiteHeroMedia" (
        "Id" uuid NOT NULL,
        "Kind" character varying(8) NOT NULL,
        "StorageKey" character varying(80) NOT NULL,
        "ContentType" character varying(40) NOT NULL,
        "ByteSize" bigint NOT NULL,
        "Width" integer NOT NULL,
        "Height" integer NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "CreatedByStaffId" uuid,
        CONSTRAINT "PK_WebsiteHeroMedia" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_WebsiteHeroMedia_ContentType" CHECK ("ContentType" IN ('image/jpeg', 'image/png', 'image/webp')),
        CONSTRAINT "CK_WebsiteHeroMedia_Kind" CHECK ("Kind" IN ('seed', 'upload')),
        CONSTRAINT "CK_WebsiteHeroMedia_Size" CHECK ("ByteSize" BETWEEN 1 AND 10485760 AND "Width" BETWEEN 1 AND 8000 AND "Height" BETWEEN 1 AND 8000),
        CONSTRAINT "CK_WebsiteHeroMedia_StorageKey" CHECK ("StorageKey" ~ '^(seed|hero)/[A-Za-z0-9][A-Za-z0-9._-]*$' AND "StorageKey" !~ '\.\.'),
        CONSTRAINT "FK_WebsiteHeroMedia_StaffAccounts_CreatedByStaffId" FOREIGN KEY ("CreatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    CREATE TABLE "WebsiteHeroSlides" (
        "Id" uuid NOT NULL,
        "MediaId" uuid NOT NULL,
        "SortOrder" integer NOT NULL,
        "FocalPosition" character varying(16) NOT NULL,
        "Alt" character varying(200) NOT NULL,
        "Caption" character varying(60) NOT NULL,
        CONSTRAINT "PK_WebsiteHeroSlides" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_WebsiteHeroSlides_Alt" CHECK (btrim("Alt") <> '' AND char_length("Alt") <= 200),
        CONSTRAINT "CK_WebsiteHeroSlides_Caption" CHECK (btrim("Caption") <> '' AND char_length("Caption") <= 60),
        CONSTRAINT "CK_WebsiteHeroSlides_Focal" CHECK ("FocalPosition" ~ '^[0-9]{1,3}% [0-9]{1,3}%$'),
        CONSTRAINT "CK_WebsiteHeroSlides_SortOrder" CHECK ("SortOrder" BETWEEN 0 AND 9),
        CONSTRAINT "FK_WebsiteHeroSlides_WebsiteHeroMedia_MediaId" FOREIGN KEY ("MediaId") REFERENCES "WebsiteHeroMedia" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    CREATE INDEX "IX_WebsiteHero_UpdatedByStaffId" ON "WebsiteHero" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    CREATE INDEX "IX_WebsiteHeroMedia_CreatedAt" ON "WebsiteHeroMedia" ("CreatedAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    CREATE INDEX "IX_WebsiteHeroMedia_CreatedByStaffId" ON "WebsiteHeroMedia" ("CreatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    CREATE UNIQUE INDEX "UX_WebsiteHeroMedia_StorageKey" ON "WebsiteHeroMedia" ("StorageKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    CREATE INDEX "IX_WebsiteHeroSlides_Media" ON "WebsiteHeroSlides" ("MediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    CREATE UNIQUE INDEX "UX_WebsiteHeroSlides_Sort" ON "WebsiteHeroSlides" ("SortOrder");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    INSERT INTO "WebsiteHero" ("Id", "Version", "FontKey", "AutoplayEnabled", "IntervalSeconds", "Title", "Description", "PrimaryActionLabel", "SecondaryActionLabel", "UpdatedAtUtc", "UpdatedByStaffId")
    VALUES (1, 1, 'default', true, 6, 'The BHA — Đà Nẵng', 'Đặt phòng trực tiếp, xem giá từng đêm.', 'Tìm phòng', 'Xem Riverside', now(), NULL);
    INSERT INTO "WebsiteHeroMedia" ("Id", "Kind", "StorageKey", "ContentType", "ByteSize", "Width", "Height", "CreatedAtUtc", "CreatedByStaffId") VALUES
    ('e51f4612-9102-5afa-99f0-c9bf9d4d7c67', 'seed', 'seed/hero-dragon-bridge-dusk.webp', 'image/webp', 93254, 1920, 900, now(), NULL),
    ('65d3f728-975b-5bcb-80ee-d066ebe66541', 'seed', 'seed/hero-my-khe-beach.webp', 'image/webp', 471546, 1920, 900, now(), NULL),
    ('6d223738-150f-5794-92d8-4a9d842fee79', 'seed', 'seed/hero-danang-skyline.webp', 'image/webp', 78088, 1920, 900, now(), NULL),
    ('129367df-d78e-5287-9642-7f27e182fb74', 'seed', 'seed/hero-han-river-night.webp', 'image/webp', 138810, 1920, 900, now(), NULL);
    INSERT INTO "WebsiteHeroSlides" ("Id", "MediaId", "SortOrder", "FocalPosition", "Alt", "Caption") VALUES
    ('a60b7be4-abc5-5c14-b06b-174284175fd6', 'e51f4612-9102-5afa-99f0-c9bf9d4d7c67', 0, '40% 50%', 'Cầu Rồng và sông Hàn lúc hoàng hôn, Đà Nẵng', 'Cầu Rồng và sông Hàn lúc hoàng hôn'),
    ('77a9cc93-3bbf-5525-8472-2be985210fb3', '65d3f728-975b-5bcb-80ee-d066ebe66541', 1, '50% 50%', 'Bãi biển Mỹ Khê với hàng dừa, Đà Nẵng', 'Bãi biển Mỹ Khê'),
    ('1cf044a5-6b89-59d0-8c1c-fce0ffdbacb1', '6d223738-150f-5794-92d8-4a9d842fee79', 2, '50% 50%', 'Đường chân trời Đà Nẵng lúc chạng vạng', 'Đường chân trời Đà Nẵng lúc chạng vạng'),
    ('1d6f7a55-c0ff-554e-a4df-4d1927280ba7', '129367df-d78e-5287-9642-7f27e182fb74', 3, '60% 50%', 'Cầu quay sông Hàn về đêm, Đà Nẵng', 'Sông Hàn về đêm');
    INSERT INTO "WebsiteTranslations" ("LanguageId", "Key", "Value", "Version", "UpdatedAtUtc", "UpdatedByStaffId", "IsManual", "SourceHash")
    SELECT l."Id", v.key, v.value, 1, now(), NULL, false, v.hash
    FROM "WebsiteLanguages" l JOIN (VALUES
    ('en', 'content.heroSlideshow.main.title', 'The BHA — Da Nang', '4144d8e24f20c439'),
    ('fr', 'content.heroSlideshow.main.title', 'The BHA — Da Nang', '4144d8e24f20c439'),
    ('en', 'content.heroSlideshow.main.description', 'Book direct and see the price night by night.', 'a42eaea3f727a766'),
    ('fr', 'content.heroSlideshow.main.description', 'Réservez en direct et consultez le prix nuit par nuit.', 'a42eaea3f727a766'),
    ('en', 'content.heroSlideshow.main.primaryAction', 'Find a room', 'f90c3231e88057d6'),
    ('fr', 'content.heroSlideshow.main.primaryAction', 'Trouver une chambre', 'f90c3231e88057d6'),
    ('en', 'content.heroSlideshow.main.secondaryAction', 'View Riverside', '1779aa5b9500bac6'),
    ('fr', 'content.heroSlideshow.main.secondaryAction', 'Voir Riverside', '1779aa5b9500bac6'),
    ('en', 'content.heroSlide.a60b7be4-abc5-5c14-b06b-174284175fd6.alt', 'The Dragon Bridge and the Han River at dusk, Da Nang', '8c2818b344dfb69d'),
    ('fr', 'content.heroSlide.a60b7be4-abc5-5c14-b06b-174284175fd6.alt', 'Le Pont du Dragon et la rivière Han au crépuscule, Da Nang', '8c2818b344dfb69d'),
    ('en', 'content.heroSlide.a60b7be4-abc5-5c14-b06b-174284175fd6.caption', 'The Dragon Bridge and the Han River at dusk', '93f13e6f14a2c75c'),
    ('fr', 'content.heroSlide.a60b7be4-abc5-5c14-b06b-174284175fd6.caption', 'Le Pont du Dragon et la rivière Han au crépuscule', '93f13e6f14a2c75c'),
    ('en', 'content.heroSlide.77a9cc93-3bbf-5525-8472-2be985210fb3.alt', 'My Khe Beach with a row of coconut palms, Da Nang', '9c275c9304e18ff6'),
    ('fr', 'content.heroSlide.77a9cc93-3bbf-5525-8472-2be985210fb3.alt', 'La plage de My Khe et ses cocotiers, Da Nang', '9c275c9304e18ff6'),
    ('en', 'content.heroSlide.77a9cc93-3bbf-5525-8472-2be985210fb3.caption', 'My Khe Beach', 'b36fc9337da82c85'),
    ('fr', 'content.heroSlide.77a9cc93-3bbf-5525-8472-2be985210fb3.caption', 'La plage de My Khe', 'b36fc9337da82c85'),
    ('en', 'content.heroSlide.1cf044a5-6b89-59d0-8c1c-fce0ffdbacb1.alt', 'The Da Nang skyline at dusk', 'ea67fc98f6d29a69'),
    ('fr', 'content.heroSlide.1cf044a5-6b89-59d0-8c1c-fce0ffdbacb1.alt', 'La ligne d’horizon de Da Nang au crépuscule', 'ea67fc98f6d29a69'),
    ('en', 'content.heroSlide.1cf044a5-6b89-59d0-8c1c-fce0ffdbacb1.caption', 'The Da Nang skyline at dusk', 'ea67fc98f6d29a69'),
    ('fr', 'content.heroSlide.1cf044a5-6b89-59d0-8c1c-fce0ffdbacb1.caption', 'La ligne d’horizon de Da Nang au crépuscule', 'ea67fc98f6d29a69'),
    ('en', 'content.heroSlide.1d6f7a55-c0ff-554e-a4df-4d1927280ba7.alt', 'A Han River bridge at night, Da Nang', '079f250f6ad087a2'),
    ('fr', 'content.heroSlide.1d6f7a55-c0ff-554e-a4df-4d1927280ba7.alt', 'Un pont de la rivière Han de nuit, Da Nang', '079f250f6ad087a2'),
    ('en', 'content.heroSlide.1d6f7a55-c0ff-554e-a4df-4d1927280ba7.caption', 'A Han River bridge at night', '9ed542369c12502d'),
    ('fr', 'content.heroSlide.1d6f7a55-c0ff-554e-a4df-4d1927280ba7.caption', 'Un pont de la rivière Han de nuit', '9ed542369c12502d')
    ) AS v(code, key, value, hash) ON v.code = l."NormalizedCode";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017084454_AddWebsiteHero') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261017084454_AddWebsiteHero', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017160333_AddWebsiteSocialSettings') THEN
    CREATE TABLE "WebsiteSocialSettings" (
        "Id" integer NOT NULL,
        "Version" integer NOT NULL,
        "PhoneEnabled" boolean NOT NULL,
        "PhoneNumber" character varying(20) NOT NULL,
        "PhoneHref" character varying(32) NOT NULL,
        "MessengerEnabled" boolean NOT NULL,
        "MessengerUrl" character varying(240),
        "ZaloEnabled" boolean NOT NULL,
        "ZaloNumber" character varying(20),
        "ZaloUrl" character varying(64),
        "BackToTopEnabled" boolean NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedByStaffId" uuid,
        CONSTRAINT "PK_WebsiteSocialSettings" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_WebsiteSocialSettings_Singleton" CHECK ("Id" = 1),
        CONSTRAINT "CK_WebsiteSocialSettings_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_WebsiteSocialSettings_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017160333_AddWebsiteSocialSettings') THEN
    CREATE INDEX "IX_WebsiteSocialSettings_UpdatedByStaffId" ON "WebsiteSocialSettings" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017160333_AddWebsiteSocialSettings') THEN
    INSERT INTO "WebsiteSocialSettings" ("Id", "Version", "PhoneEnabled", "PhoneNumber", "PhoneHref", "MessengerEnabled", "MessengerUrl", "ZaloEnabled", "ZaloNumber", "ZaloUrl", "BackToTopEnabled", "UpdatedAtUtc", "UpdatedByStaffId")
    VALUES (1, 1, true, '0899474888', 'tel:+84899474888', false, NULL, false, NULL, NULL, true, TIMESTAMPTZ '2026-10-17 00:00:00+00', NULL);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261017160333_AddWebsiteSocialSettings') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261017160333_AddWebsiteSocialSettings', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    ALTER TABLE "RoomTypes" ADD "AreaSquareMeters" numeric(8,2);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    ALTER TABLE "RoomTypes" ADD "BedDescription" character varying(500);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    ALTER TABLE "RoomTypes" ADD "Bedrooms" integer;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    ALTER TABLE "RoomTypes" ADD "ContentUpdatedByStaffId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    ALTER TABLE "RoomTypes" ADD "ContentVersion" integer NOT NULL DEFAULT 1;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    ALTER TABLE "RoomTypeMedia" ADD "AltTextOverride" character varying(500);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    ALTER TABLE "PropertyMedia" ADD "AltTextOverride" character varying(500);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    ALTER TABLE "Properties" ADD "ContentUpdatedByStaffId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    ALTER TABLE "Properties" ADD "ContentVersion" integer NOT NULL DEFAULT 1;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    CREATE TABLE "CatalogContentAudits" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RoomTypeId" uuid,
        "ActorStaffId" uuid NOT NULL,
        "AtUtc" timestamp with time zone NOT NULL,
        "Action" character varying(50) NOT NULL,
        "Before" jsonb NOT NULL,
        "After" jsonb NOT NULL,
        CONSTRAINT "PK_CatalogContentAudits" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_CatalogContentAudits_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_CatalogContentAudits_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    CREATE TABLE "CatalogUploads" (
        "MediaId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RoomTypeId" uuid,
        "StorageKey" character varying(100) NOT NULL,
        "ContentType" character varying(30) NOT NULL,
        CONSTRAINT "PK_CatalogUploads" PRIMARY KEY ("MediaId"),
        CONSTRAINT "FK_CatalogUploads_Media_MediaId" FOREIGN KEY ("MediaId") REFERENCES "Media" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_CatalogUploads_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_CatalogUploads_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    CREATE INDEX "IX_CatalogContentAudits_PropertyId_AtUtc" ON "CatalogContentAudits" ("PropertyId", "AtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    CREATE INDEX "IX_CatalogContentAudits_PropertyId_RoomTypeId" ON "CatalogContentAudits" ("PropertyId", "RoomTypeId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    CREATE INDEX "IX_CatalogUploads_PropertyId_RoomTypeId" ON "CatalogUploads" ("PropertyId", "RoomTypeId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018044944_AddAdminCatalogContent') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261018044944_AddAdminCatalogContent', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018154408_AddAdminCatalogCreateOperations') THEN
    CREATE TABLE "AdminCatalogCreateOperations" (
        "OperationId" uuid NOT NULL,
        "ActorStaffId" uuid NOT NULL,
        "EntityType" character varying(30) NOT NULL,
        "EntityId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RequestFingerprint" character varying(64) NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_AdminCatalogCreateOperations" PRIMARY KEY ("ActorStaffId", "OperationId"),
        CONSTRAINT "CK_AdminCatalogCreateOperations_Fingerprint" CHECK ("RequestFingerprint" ~ '^[0-9a-f]{64}$'),
        CONSTRAINT "FK_AdminCatalogCreateOperations_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018154408_AddAdminCatalogCreateOperations') THEN
    CREATE INDEX "IX_AdminCatalogCreateOperations_PropertyId" ON "AdminCatalogCreateOperations" ("PropertyId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261018154408_AddAdminCatalogCreateOperations') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261018154408_AddAdminCatalogCreateOperations', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    ALTER TABLE "ReservationUnitNights" ADD "ListUnitAmount" numeric(18,2);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    UPDATE "ReservationUnitNights" SET "ListUnitAmount" = "UnitAmount";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    SET CONSTRAINTS ALL IMMEDIATE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    ALTER TABLE "ReservationUnitNights" ALTER COLUMN "ListUnitAmount" SET NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    ALTER TABLE "InventoryHoldItemNights" ADD "ListUnitAmount" numeric(18,2);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    UPDATE "InventoryHoldItemNights" SET "ListUnitAmount" = "UnitAmount";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    SET CONSTRAINTS ALL IMMEDIATE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    ALTER TABLE "InventoryHoldItemNights" ALTER COLUMN "ListUnitAmount" SET NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE TABLE "PromotionMedia" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "StorageKey" character varying(100) NOT NULL,
        "ContentType" character varying(40) NOT NULL,
        "ByteSize" bigint NOT NULL,
        "Width" integer NOT NULL,
        "Height" integer NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "CreatedByStaffId" uuid NOT NULL,
        CONSTRAINT "PK_PromotionMedia" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_PromotionMedia_Key" CHECK ("StorageKey" ~ '^promo/[0-9a-f]{32}\.(jpg|png|webp)$'),
        CONSTRAINT "CK_PromotionMedia_Size" CHECK ("ByteSize" > 0 AND "Width" > 0 AND "Height" > 0),
        CONSTRAINT "FK_PromotionMedia_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE TABLE "Promotions" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "Slug" character varying(120) NOT NULL,
        "Status" character varying(20) NOT NULL,
        "Kind" character varying(20) NOT NULL,
        "Value" numeric(18,2) NOT NULL,
        "CurrencyCode" character(3),
        "AllRoomTypes" boolean NOT NULL,
        "BookingFrom" date,
        "BookingTo" date,
        "StayFrom" date,
        "StayTo" date,
        "MinNights" integer NOT NULL,
        "Title" character varying(200) NOT NULL,
        "Summary" character varying(300) NOT NULL,
        "BodyParagraphs" text[] NOT NULL,
        "CoverMediaId" uuid,
        "CoverAltText" character varying(300),
        "ShowOnHomepage" boolean NOT NULL,
        "SortOrder" integer NOT NULL,
        "DisplayFrom" date,
        "DisplayTo" date,
        "Version" integer NOT NULL DEFAULT 1,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "CreatedByStaffId" uuid NOT NULL,
        "UpdatedByStaffId" uuid NOT NULL,
        "CreateOperationId" uuid NOT NULL,
        "CreateFingerprint" character(64) NOT NULL,
        CONSTRAINT "PK_Promotions" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_Promotions_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_Promotions_BookingWindow" CHECK ("BookingFrom" IS NULL OR "BookingTo" IS NULL OR "BookingTo" >= "BookingFrom"),
        CONSTRAINT "CK_Promotions_DisplayWindow" CHECK ("DisplayFrom" IS NULL OR "DisplayTo" IS NULL OR "DisplayTo" >= "DisplayFrom"),
        CONSTRAINT "CK_Promotions_Fingerprint" CHECK ("CreateFingerprint" ~ '^[0-9a-f]{64}$'),
        CONSTRAINT "CK_Promotions_FixedCurrency" CHECK ("Kind" <> 'FixedAmount' OR "CurrencyCode" ~ '^[A-Z]{3}$'),
        CONSTRAINT "CK_Promotions_Homepage" CHECK (NOT "ShowOnHomepage" OR "CoverMediaId" IS NOT NULL),
        CONSTRAINT "CK_Promotions_MinNights" CHECK ("MinNights" BETWEEN 1 AND 30),
        CONSTRAINT "CK_Promotions_Percent" CHECK ("Kind" <> 'Percent' OR ("Value" < 100 AND "CurrencyCode" IS NULL)),
        CONSTRAINT "CK_Promotions_SortOrder" CHECK ("SortOrder" BETWEEN 0 AND 9999),
        CONSTRAINT "CK_Promotions_StayWindow" CHECK ("StayFrom" IS NULL OR "StayTo" IS NULL OR "StayTo" >= "StayFrom"),
        CONSTRAINT "CK_Promotions_Value" CHECK ("Value" > 0),
        CONSTRAINT "CK_Promotions_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_Promotions_PromotionMedia_CoverMediaId" FOREIGN KEY ("CoverMediaId") REFERENCES "PromotionMedia" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_Promotions_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE TABLE "BookingPromotionApplications" (
        "HoldId" uuid NOT NULL,
        "ReservationId" uuid,
        "PromotionId" uuid NOT NULL,
        "PromotionVersion" integer NOT NULL,
        "Slug" character varying(120) NOT NULL,
        "Title" character varying(200) NOT NULL,
        "Kind" character varying(20) NOT NULL,
        "Value" numeric(18,2) NOT NULL,
        "CurrencyCode" character(3),
        "ListTotalAmount" numeric(18,2) NOT NULL,
        "DiscountTotalAmount" numeric(18,2) NOT NULL,
        CONSTRAINT "PK_BookingPromotionApplications" PRIMARY KEY ("HoldId"),
        CONSTRAINT "CK_BookingPromotionApplications_Amounts" CHECK ("DiscountTotalAmount" > 0 AND "ListTotalAmount" > "DiscountTotalAmount"),
        CONSTRAINT "CK_BookingPromotionApplications_Value" CHECK ("Value" > 0 AND "PromotionVersion" >= 1),
        CONSTRAINT "FK_BookingPromotionApplications_InventoryHolds_HoldId" FOREIGN KEY ("HoldId") REFERENCES "InventoryHolds" ("Id") ON DELETE CASCADE,
        CONSTRAINT "FK_BookingPromotionApplications_Promotions_PromotionId" FOREIGN KEY ("PromotionId") REFERENCES "Promotions" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BookingPromotionApplications_Reservations_ReservationId" FOREIGN KEY ("ReservationId") REFERENCES "Reservations" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE TABLE "PromotionAudits" (
        "Id" uuid NOT NULL,
        "PromotionId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "ActorStaffId" uuid NOT NULL,
        "AtUtc" timestamp with time zone NOT NULL,
        "Action" character varying(50) NOT NULL,
        "Before" jsonb,
        "After" jsonb,
        CONSTRAINT "PK_PromotionAudits" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_PromotionAudits_Promotions_PropertyId_PromotionId" FOREIGN KEY ("PropertyId", "PromotionId") REFERENCES "Promotions" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE TABLE "PromotionRoomTypes" (
        "PromotionId" uuid NOT NULL,
        "RoomTypeId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        CONSTRAINT "PK_PromotionRoomTypes" PRIMARY KEY ("PromotionId", "RoomTypeId"),
        CONSTRAINT "FK_PromotionRoomTypes_Promotions_PropertyId_PromotionId" FOREIGN KEY ("PropertyId", "PromotionId") REFERENCES "Promotions" ("PropertyId", "Id") ON DELETE CASCADE,
        CONSTRAINT "FK_PromotionRoomTypes_RoomTypes_PropertyId_RoomTypeId" FOREIGN KEY ("PropertyId", "RoomTypeId") REFERENCES "RoomTypes" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    ALTER TABLE "ReservationUnitNights" ADD CONSTRAINT "CK_ReservationUnitNights_ListAmount" CHECK ("ListUnitAmount" >= "UnitAmount");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    ALTER TABLE "InventoryHoldItemNights" ADD CONSTRAINT "CK_InventoryHoldItemNights_ListAmount" CHECK ("ListUnitAmount" >= "UnitAmount");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_BookingPromotionApplications_PromotionId" ON "BookingPromotionApplications" ("PromotionId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE UNIQUE INDEX "IX_BookingPromotionApplications_ReservationId" ON "BookingPromotionApplications" ("ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_PromotionAudits_PromotionId_AtUtc" ON "PromotionAudits" ("PromotionId", "AtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_PromotionAudits_PropertyId_PromotionId" ON "PromotionAudits" ("PropertyId", "PromotionId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_PromotionMedia_PropertyId_CreatedAtUtc" ON "PromotionMedia" ("PropertyId", "CreatedAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE UNIQUE INDEX "IX_PromotionMedia_StorageKey" ON "PromotionMedia" ("StorageKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_PromotionRoomTypes_PropertyId_PromotionId" ON "PromotionRoomTypes" ("PropertyId", "PromotionId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_PromotionRoomTypes_PropertyId_RoomTypeId" ON "PromotionRoomTypes" ("PropertyId", "RoomTypeId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_PromotionRoomTypes_RoomTypeId" ON "PromotionRoomTypes" ("RoomTypeId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_Promotions_CoverMediaId" ON "Promotions" ("CoverMediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_Promotions_PropertyId_Status" ON "Promotions" ("PropertyId", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE INDEX "IX_Promotions_Status_ShowOnHomepage_SortOrder" ON "Promotions" ("Status", "ShowOnHomepage", "SortOrder");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE UNIQUE INDEX "UX_Promotions_CreateOperation" ON "Promotions" ("CreatedByStaffId", "CreateOperationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    CREATE UNIQUE INDEX "UX_Promotions_Slug" ON "Promotions" ("Slug");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021083007_AddBookingPromotions') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261021083007_AddBookingPromotions', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    ALTER TABLE "StaffAccounts" ADD "CanEditBlog" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    ALTER TABLE "StaffAccounts" ADD "CanPublishBlog" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogAudits" (
        "Id" uuid NOT NULL,
        "AtUtc" timestamp with time zone NOT NULL,
        "ActorStaffId" uuid NOT NULL,
        "Action" character varying(50) NOT NULL,
        "PostId" uuid,
        "TranslationId" uuid,
        "CategoryId" uuid,
        "Locale" character varying(35),
        "RevisionId" uuid,
        "VersionAfter" integer,
        "Detail" jsonb,
        CONSTRAINT "PK_BlogAudits" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_BlogAudits_StaffAccounts_ActorStaffId" FOREIGN KEY ("ActorStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogCategories" (
        "Id" uuid NOT NULL,
        "SystemKey" character varying(60),
        "SortOrder" integer NOT NULL,
        "Version" integer NOT NULL DEFAULT 1,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "CreatedByStaffId" uuid,
        "UpdatedByStaffId" uuid,
        CONSTRAINT "PK_BlogCategories" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_BlogCategories_SortOrder" CHECK ("SortOrder" BETWEEN 0 AND 9999),
        CONSTRAINT "CK_BlogCategories_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_BlogCategories_StaffAccounts_CreatedByStaffId" FOREIGN KEY ("CreatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogCategories_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogMedia" (
        "Id" uuid NOT NULL,
        "StorageKey" character varying(100) NOT NULL,
        "ContentType" character varying(40) NOT NULL,
        "ByteSize" bigint NOT NULL,
        "Width" integer NOT NULL,
        "Height" integer NOT NULL,
        "CreatedByStaffId" uuid NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_BlogMedia" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_BlogMedia_Key" CHECK ("StorageKey" ~ '^blog/[0-9a-f]{32}\.(jpg|png|webp)$'),
        CONSTRAINT "CK_BlogMedia_Size" CHECK ("ByteSize" > 0 AND "Width" > 0 AND "Height" > 0),
        CONSTRAINT "FK_BlogMedia_StaffAccounts_CreatedByStaffId" FOREIGN KEY ("CreatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogPosts" (
        "Id" uuid NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "CreatedByStaffId" uuid NOT NULL,
        CONSTRAINT "PK_BlogPosts" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_BlogPosts_StaffAccounts_CreatedByStaffId" FOREIGN KEY ("CreatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogCategorySlugs" (
        "Locale" character varying(35) NOT NULL,
        "Slug" character varying(120) NOT NULL,
        "CategoryId" uuid NOT NULL,
        "IsCurrent" boolean NOT NULL,
        CONSTRAINT "PK_BlogCategorySlugs" PRIMARY KEY ("Locale", "Slug"),
        CONSTRAINT "FK_BlogCategorySlugs_BlogCategories_CategoryId" FOREIGN KEY ("CategoryId") REFERENCES "BlogCategories" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogCategoryTranslations" (
        "CategoryId" uuid NOT NULL,
        "Locale" character varying(35) NOT NULL,
        "Name" character varying(80) NOT NULL,
        "Slug" character varying(120) NOT NULL,
        "Description" character varying(300),
        CONSTRAINT "PK_BlogCategoryTranslations" PRIMARY KEY ("CategoryId", "Locale"),
        CONSTRAINT "FK_BlogCategoryTranslations_BlogCategories_CategoryId" FOREIGN KEY ("CategoryId") REFERENCES "BlogCategories" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogSettings" (
        "Id" integer NOT NULL,
        "HomeSectionCategoryId" uuid,
        "Version" integer NOT NULL DEFAULT 1,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedByStaffId" uuid,
        CONSTRAINT "PK_BlogSettings" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_BlogSettings_Single" CHECK ("Id" = 1),
        CONSTRAINT "CK_BlogSettings_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_BlogSettings_BlogCategories_HomeSectionCategoryId" FOREIGN KEY ("HomeSectionCategoryId") REFERENCES "BlogCategories" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogSettings_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogCategoryPins" (
        "CategoryId" uuid NOT NULL,
        "PostId" uuid NOT NULL,
        "Position" integer NOT NULL,
        "PinnedByStaffId" uuid NOT NULL,
        "PinnedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_BlogCategoryPins" PRIMARY KEY ("CategoryId", "PostId"),
        CONSTRAINT "CK_BlogCategoryPins_Position" CHECK ("Position" BETWEEN 0 AND 999),
        CONSTRAINT "FK_BlogCategoryPins_BlogCategories_CategoryId" FOREIGN KEY ("CategoryId") REFERENCES "BlogCategories" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogCategoryPins_BlogPosts_PostId" FOREIGN KEY ("PostId") REFERENCES "BlogPosts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogCategoryPins_StaffAccounts_PinnedByStaffId" FOREIGN KEY ("PinnedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogPostRevisions" (
        "Id" uuid NOT NULL,
        "TranslationId" uuid NOT NULL,
        "Number" integer NOT NULL,
        "State" character varying(10) NOT NULL,
        "Origin" character varying(10) NOT NULL,
        "RestoredFromRevisionId" uuid,
        "Title" character varying(150) NOT NULL,
        "Slug" character varying(120) NOT NULL,
        "Summary" character varying(300) NOT NULL,
        "BodyJson" jsonb NOT NULL,
        "CoverMediaId" uuid,
        "CoverAlt" character varying(200) NOT NULL,
        "AuthorName" character varying(120) NOT NULL,
        "MetaTitle" character varying(70) NOT NULL,
        "MetaDescription" character varying(170) NOT NULL,
        "OgImageMediaId" uuid,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "CreatedByStaffId" uuid NOT NULL,
        "UpdatedByStaffId" uuid NOT NULL,
        "PublishedAtUtc" timestamp with time zone,
        "PublishedByStaffId" uuid,
        CONSTRAINT "PK_BlogPostRevisions" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_BlogPostRevisions_TranslationId_Id" UNIQUE ("TranslationId", "Id"),
        CONSTRAINT "CK_BlogPostRevisions_Number" CHECK ("Number" >= 1),
        CONSTRAINT "CK_BlogPostRevisions_Published" CHECK ("PublishedAtUtc" IS NULL OR "State" = 'Frozen'),
        CONSTRAINT "FK_BlogPostRevisions_BlogMedia_CoverMediaId" FOREIGN KEY ("CoverMediaId") REFERENCES "BlogMedia" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogPostRevisions_BlogMedia_OgImageMediaId" FOREIGN KEY ("OgImageMediaId") REFERENCES "BlogMedia" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogPostRevisions_StaffAccounts_CreatedByStaffId" FOREIGN KEY ("CreatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogPostRevisions_StaffAccounts_PublishedByStaffId" FOREIGN KEY ("PublishedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogPostRevisions_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogPostTranslations" (
        "Id" uuid NOT NULL,
        "PostId" uuid NOT NULL,
        "Locale" character varying(35) NOT NULL,
        "Status" character varying(20) NOT NULL,
        "Version" integer NOT NULL DEFAULT 1,
        "DraftRevisionId" uuid,
        "PublishedRevisionId" uuid,
        "FirstPublishedAtUtc" timestamp with time zone,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedByStaffId" uuid NOT NULL,
        CONSTRAINT "PK_BlogPostTranslations" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_BlogPostTranslations_FirstPublished" CHECK ("PublishedRevisionId" IS NULL OR "FirstPublishedAtUtc" IS NOT NULL),
        CONSTRAINT "CK_BlogPostTranslations_Published" CHECK ("Status" <> 'Published' OR "PublishedRevisionId" IS NOT NULL),
        CONSTRAINT "CK_BlogPostTranslations_Unpublished" CHECK ("Status" <> 'Unpublished' OR "PublishedRevisionId" IS NOT NULL),
        CONSTRAINT "CK_BlogPostTranslations_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_BlogPostTranslations_BlogPostRevisions_Id_DraftRevisionId" FOREIGN KEY ("Id", "DraftRevisionId") REFERENCES "BlogPostRevisions" ("TranslationId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogPostTranslations_BlogPostRevisions_Id_PublishedRevision~" FOREIGN KEY ("Id", "PublishedRevisionId") REFERENCES "BlogPostRevisions" ("TranslationId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogPostTranslations_BlogPosts_PostId" FOREIGN KEY ("PostId") REFERENCES "BlogPosts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogPostTranslations_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogRevisionCategories" (
        "RevisionId" uuid NOT NULL,
        "CategoryId" uuid NOT NULL,
        "IsPrimary" boolean NOT NULL,
        CONSTRAINT "PK_BlogRevisionCategories" PRIMARY KEY ("RevisionId", "CategoryId"),
        CONSTRAINT "FK_BlogRevisionCategories_BlogCategories_CategoryId" FOREIGN KEY ("CategoryId") REFERENCES "BlogCategories" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogRevisionCategories_BlogPostRevisions_RevisionId" FOREIGN KEY ("RevisionId") REFERENCES "BlogPostRevisions" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogRevisionMedia" (
        "RevisionId" uuid NOT NULL,
        "MediaId" uuid NOT NULL,
        CONSTRAINT "PK_BlogRevisionMedia" PRIMARY KEY ("RevisionId", "MediaId"),
        CONSTRAINT "FK_BlogRevisionMedia_BlogMedia_MediaId" FOREIGN KEY ("MediaId") REFERENCES "BlogMedia" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BlogRevisionMedia_BlogPostRevisions_RevisionId" FOREIGN KEY ("RevisionId") REFERENCES "BlogPostRevisions" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE TABLE "BlogPostSlugs" (
        "Locale" character varying(35) NOT NULL,
        "Slug" character varying(120) NOT NULL,
        "TranslationId" uuid NOT NULL,
        "State" character varying(10) NOT NULL,
        CONSTRAINT "PK_BlogPostSlugs" PRIMARY KEY ("Locale", "Slug"),
        CONSTRAINT "FK_BlogPostSlugs_BlogPostTranslations_TranslationId" FOREIGN KEY ("TranslationId") REFERENCES "BlogPostTranslations" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogAudits_ActorStaffId" ON "BlogAudits" ("ActorStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogAudits_CategoryId_AtUtc" ON "BlogAudits" ("CategoryId", "AtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogAudits_PostId_AtUtc" ON "BlogAudits" ("PostId", "AtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogCategories_CreatedByStaffId" ON "BlogCategories" ("CreatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogCategories_UpdatedByStaffId" ON "BlogCategories" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE UNIQUE INDEX "UX_BlogCategories_SystemKey" ON "BlogCategories" ("SystemKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogCategoryPins_CategoryId_Position" ON "BlogCategoryPins" ("CategoryId", "Position");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogCategoryPins_PinnedByStaffId" ON "BlogCategoryPins" ("PinnedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogCategoryPins_PostId" ON "BlogCategoryPins" ("PostId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE UNIQUE INDEX "UX_BlogCategorySlugs_Current" ON "BlogCategorySlugs" ("CategoryId", "Locale") WHERE "IsCurrent";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogMedia_CreatedByStaffId" ON "BlogMedia" ("CreatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE UNIQUE INDEX "IX_BlogMedia_StorageKey" ON "BlogMedia" ("StorageKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPostRevisions_CoverMediaId" ON "BlogPostRevisions" ("CoverMediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPostRevisions_CreatedByStaffId" ON "BlogPostRevisions" ("CreatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPostRevisions_OgImageMediaId" ON "BlogPostRevisions" ("OgImageMediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPostRevisions_PublishedByStaffId" ON "BlogPostRevisions" ("PublishedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPostRevisions_UpdatedByStaffId" ON "BlogPostRevisions" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE UNIQUE INDEX "UX_BlogPostRevisions_Number" ON "BlogPostRevisions" ("TranslationId", "Number");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE UNIQUE INDEX "UX_BlogPostRevisions_OneDraft" ON "BlogPostRevisions" ("TranslationId") WHERE "State" = 'Draft';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPosts_CreatedByStaffId" ON "BlogPosts" ("CreatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE UNIQUE INDEX "UX_BlogPostSlugs_OneCurrent" ON "BlogPostSlugs" ("TranslationId") WHERE "State" = 'Current';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE UNIQUE INDEX "UX_BlogPostSlugs_OneDraft" ON "BlogPostSlugs" ("TranslationId") WHERE "State" = 'Draft';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPostTranslations_Id_DraftRevisionId" ON "BlogPostTranslations" ("Id", "DraftRevisionId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPostTranslations_Id_PublishedRevisionId" ON "BlogPostTranslations" ("Id", "PublishedRevisionId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPostTranslations_Locale_Status" ON "BlogPostTranslations" ("Locale", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogPostTranslations_UpdatedByStaffId" ON "BlogPostTranslations" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE UNIQUE INDEX "UX_BlogPostTranslations_PostLocale" ON "BlogPostTranslations" ("PostId", "Locale");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogRevisionCategories_CategoryId" ON "BlogRevisionCategories" ("CategoryId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE UNIQUE INDEX "UX_BlogRevisionCategories_Primary" ON "BlogRevisionCategories" ("RevisionId") WHERE "IsPrimary";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogRevisionMedia_MediaId" ON "BlogRevisionMedia" ("MediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogSettings_HomeSectionCategoryId" ON "BlogSettings" ("HomeSectionCategoryId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    CREATE INDEX "IX_BlogSettings_UpdatedByStaffId" ON "BlogSettings" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    ALTER TABLE "BlogPostRevisions" ADD CONSTRAINT "FK_BlogPostRevisions_BlogPostTranslations_TranslationId" FOREIGN KEY ("TranslationId") REFERENCES "BlogPostTranslations" ("Id") ON DELETE RESTRICT;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    INSERT INTO "BlogCategories" ("Id", "SystemKey", "SortOrder", "Version", "CreatedAtUtc", "UpdatedAtUtc", "CreatedByStaffId", "UpdatedByStaffId")
    VALUES ('b10c0001-0000-4000-8000-000000000001', 'featured-destinations', 10, 1, now(), now(), NULL, NULL)
    ON CONFLICT DO NOTHING;
    INSERT INTO "BlogCategoryTranslations" ("CategoryId", "Locale", "Name", "Slug", "Description")
    SELECT 'b10c0001-0000-4000-8000-000000000001', l."NormalizedCode", v.name, v.slug, v.description
    FROM "WebsiteLanguages" l JOIN (VALUES
    ('vi', 'Điểm đến nổi bật', 'diem-den-noi-bat', 'Những nơi nên biết khi ở Đà Nẵng và vùng lân cận: biển, núi, cầu, phố cổ và cố đô.'),
    ('en', 'Featured destinations', 'featured-destinations', 'Places worth knowing in Da Nang and nearby, with references.'),
    ('fr', 'Destinations phares', 'destinations-phares', 'Les lieux à connaître à Da Nang et aux alentours, avec leurs sources.')
    ) AS v(code, name, slug, description) ON v.code = l."NormalizedCode"
    ON CONFLICT DO NOTHING;
    INSERT INTO "BlogCategorySlugs" ("Locale", "Slug", "CategoryId", "IsCurrent")
    SELECT t."Locale", t."Slug", t."CategoryId", true FROM "BlogCategoryTranslations" t WHERE t."CategoryId" = 'b10c0001-0000-4000-8000-000000000001'
    ON CONFLICT DO NOTHING;
    INSERT INTO "BlogSettings" ("Id", "HomeSectionCategoryId", "Version", "UpdatedAtUtc", "UpdatedByStaffId")
    VALUES (1, 'b10c0001-0000-4000-8000-000000000001', 1, now(), NULL)
    ON CONFLICT DO NOTHING;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021120804_AddBlogFoundation') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261021120804_AddBlogFoundation', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "Credit" character varying(200) NOT NULL DEFAULT '';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "Description" character varying(300) NOT NULL DEFAULT '';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "DisplayName" character varying(150) NOT NULL DEFAULT '';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "FocalX" double precision NOT NULL DEFAULT 0.5;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "FocalY" double precision NOT NULL DEFAULT 0.5;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "Generation" integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "Licence" character varying(300) NOT NULL DEFAULT '';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "OriginalFileName" character varying(255) NOT NULL DEFAULT '';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "OriginalSha256" character(64);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "SourceUrl" character varying(500) NOT NULL DEFAULT '';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT TIMESTAMPTZ '-infinity';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "UpdatedByStaffId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD "Version" integer NOT NULL DEFAULT 1;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    UPDATE "BlogMedia" SET "DisplayName" = 'Picture ' || left("Id"::text, 8), "UpdatedAtUtc" = "CreatedAtUtc";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    CREATE TABLE "BlogMediaVariants" (
        "Id" uuid NOT NULL,
        "MediaId" uuid NOT NULL,
        "Preset" character varying(20) NOT NULL,
        "Format" character varying(8) NOT NULL,
        "StorageKey" character varying(100) NOT NULL,
        "Width" integer NOT NULL,
        "Height" integer NOT NULL,
        "ByteSize" bigint NOT NULL,
        "Sha256" character(64) NOT NULL,
        CONSTRAINT "PK_BlogMediaVariants" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_BlogMediaVariants_Key" CHECK ("StorageKey" ~ '^blog/[0-9a-f]{32}\.(jpg|png|webp)$'),
        CONSTRAINT "CK_BlogMediaVariants_Kind" CHECK ("Preset" IN ('thumb','card','article') AND "Format" IN ('webp','jpg','png')),
        CONSTRAINT "CK_BlogMediaVariants_Size" CHECK ("ByteSize" > 0 AND "Width" > 0 AND "Height" > 0),
        CONSTRAINT "FK_BlogMediaVariants_BlogMedia_MediaId" FOREIGN KEY ("MediaId") REFERENCES "BlogMedia" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    CREATE INDEX "IX_BlogMedia_CreatedAtUtc" ON "BlogMedia" ("CreatedAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    CREATE INDEX "IX_BlogMedia_UpdatedByStaffId" ON "BlogMedia" ("UpdatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD CONSTRAINT "CK_BlogMedia_Focal" CHECK ("FocalX" BETWEEN 0 AND 1 AND "FocalY" BETWEEN 0 AND 1);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD CONSTRAINT "CK_BlogMedia_Version" CHECK ("Version" >= 1 AND "Generation" >= 0);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    CREATE UNIQUE INDEX "IX_BlogMediaVariants_MediaId_Preset_Format" ON "BlogMediaVariants" ("MediaId", "Preset", "Format");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    CREATE UNIQUE INDEX "IX_BlogMediaVariants_StorageKey" ON "BlogMediaVariants" ("StorageKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    ALTER TABLE "BlogMedia" ADD CONSTRAINT "FK_BlogMedia_StaffAccounts_UpdatedByStaffId" FOREIGN KEY ("UpdatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261021153708_AddBlogMediaLibrary') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261021153708_AddBlogMediaLibrary', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261026093905_AddContentPackLedger') THEN
    CREATE TABLE "ContentPackLedger" (
        "TableName" character varying(100) NOT NULL,
        "RowKey" character varying(400) NOT NULL,
        "PackSha256" character(64) NOT NULL,
        "ImportedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_ContentPackLedger" PRIMARY KEY ("TableName", "RowKey")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261026093905_AddContentPackLedger') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261026093905_AddContentPackLedger', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261116043442_AddNewsletterSubscriptions') THEN
    CREATE TABLE "NewsletterSubscriptions" (
        "Id" uuid NOT NULL,
        "Email" character varying(254) NOT NULL,
        "Source" character varying(30) NOT NULL,
        "Status" character varying(30) NOT NULL,
        "ReceivedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_NewsletterSubscriptions" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_NewsletterSubscriptions_Email" CHECK ("Email" = lower(btrim("Email")) AND char_length("Email") BETWEEN 3 AND 254 AND "Email" LIKE '_%@_%'),
        CONSTRAINT "CK_NewsletterSubscriptions_Source" CHECK ("Source" IN ('homepage')),
        CONSTRAINT "CK_NewsletterSubscriptions_Status" CHECK ("Status" IN ('PendingVerification'))
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261116043442_AddNewsletterSubscriptions') THEN
    CREATE INDEX "IX_NewsletterSubscriptions_ReceivedAtUtc_Id" ON "NewsletterSubscriptions" ("ReceivedAtUtc" DESC, "Id" DESC);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261116043442_AddNewsletterSubscriptions') THEN
    CREATE UNIQUE INDEX "UX_NewsletterSubscriptions_Email" ON "NewsletterSubscriptions" ("Email");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261116043442_AddNewsletterSubscriptions') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261116043442_AddNewsletterSubscriptions', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    ALTER TABLE "NewsletterSubscriptions" DROP CONSTRAINT "CK_NewsletterSubscriptions_Status";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD "LastVerificationRequestedAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD "VerifiedAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    CREATE TABLE "NewsletterOAuthStates" (
        "Id" uuid NOT NULL,
        "StateHash" character varying(64) NOT NULL,
        "StaffId" uuid NOT NULL,
        "ProtectedCodeVerifier" character varying(2048) NOT NULL,
        "ClientId" character varying(256) NOT NULL,
        "ProtectedClientSecret" character varying(2048) NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "ExpiresAtUtc" timestamp with time zone NOT NULL,
        "ConsumedAtUtc" timestamp with time zone,
        CONSTRAINT "PK_NewsletterOAuthStates" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    CREATE TABLE "NewsletterSenderSettings" (
        "Id" integer NOT NULL,
        "ClientId" character varying(256),
        "ProtectedClientSecret" character varying(2048),
        "ProtectedRefreshToken" character varying(4096),
        "ConnectedEmail" character varying(254),
        "SenderName" character varying(100),
        "ReplyTo" character varying(254),
        "Status" character varying(30) NOT NULL,
        "SenderGeneration" integer NOT NULL,
        "ConnectedAtUtc" timestamp with time zone,
        "ConnectedByStaffId" uuid,
        "Version" integer NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_NewsletterSenderSettings" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_NewsletterSenderSettings_Connected" CHECK ("Status" = 'NotConnected' AND "ProtectedRefreshToken" IS NULL OR "Status" <> 'NotConnected' AND "ProtectedRefreshToken" IS NOT NULL AND "ConnectedEmail" IS NOT NULL AND "ClientId" IS NOT NULL AND "ProtectedClientSecret" IS NOT NULL),
        CONSTRAINT "CK_NewsletterSenderSettings_Singleton" CHECK ("Id" = 1),
        CONSTRAINT "CK_NewsletterSenderSettings_Status" CHECK ("Status" IN ('NotConnected', 'Connected', 'NeedsReconnect'))
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    CREATE TABLE "NewsletterVerificationRequests" (
        "Id" uuid NOT NULL,
        "SubscriptionId" uuid NOT NULL,
        "TokenHash" character varying(64) NOT NULL,
        "ProtectedToken" character varying(2048),
        "Language" character varying(2) NOT NULL,
        "Status" character varying(20) NOT NULL,
        "Attempts" integer NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "ExpiresAtUtc" timestamp with time zone NOT NULL,
        "NextAttemptAtUtc" timestamp with time zone NOT NULL,
        "LeaseUntilUtc" timestamp with time zone,
        "UsedAtUtc" timestamp with time zone,
        "SentAtUtc" timestamp with time zone,
        "LastOutcome" character varying(60),
        "SenderGeneration" integer,
        "FromEmail" character varying(254),
        "FromName" character varying(100),
        "ReplyTo" character varying(254),
        CONSTRAINT "PK_NewsletterVerificationRequests" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_NewsletterVerificationRequests_Attempts" CHECK ("Attempts" >= 0),
        CONSTRAINT "CK_NewsletterVerificationRequests_Language" CHECK ("Language" IN ('vi', 'en', 'fr')),
        CONSTRAINT "CK_NewsletterVerificationRequests_Status" CHECK ("Status" IN ('Pending', 'Sending', 'Sent', 'Failed', 'Cancelled')),
        CONSTRAINT "FK_NewsletterVerificationRequests_NewsletterSubscriptions_Subs~" FOREIGN KEY ("SubscriptionId") REFERENCES "NewsletterSubscriptions" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "CK_NewsletterSubscriptions_Status" CHECK ("Status" IN ('PendingVerification', 'Verified'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "CK_NewsletterSubscriptions_VerifiedAt" CHECK (("Status" = 'Verified') = ("VerifiedAtUtc" IS NOT NULL));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    CREATE INDEX "IX_NewsletterOAuthStates_ExpiresAtUtc" ON "NewsletterOAuthStates" ("ExpiresAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    CREATE UNIQUE INDEX "UX_NewsletterOAuthStates_StateHash" ON "NewsletterOAuthStates" ("StateHash");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    CREATE INDEX "IX_NewsletterVerificationRequests_Status_NextAttemptAtUtc" ON "NewsletterVerificationRequests" ("Status", "NextAttemptAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    CREATE INDEX "IX_NewsletterVerificationRequests_SubscriptionId" ON "NewsletterVerificationRequests" ("SubscriptionId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    CREATE UNIQUE INDEX "UX_NewsletterVerificationRequests_TokenHash" ON "NewsletterVerificationRequests" ("TokenHash");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117103618_AddNewsletterVerification') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261117103618_AddNewsletterVerification', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117141958_AddNewsletterClaimFences') THEN
    ALTER TABLE "NewsletterVerificationRequests" ADD "ClaimId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117141958_AddNewsletterClaimFences') THEN
    ALTER TABLE "NewsletterSenderSettings" ADD "ConnectionEpoch" integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261117141958_AddNewsletterClaimFences') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261117141958_AddNewsletterClaimFences', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" DROP CONSTRAINT "CK_NewsletterSubscriptions_Source";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" DROP CONSTRAINT "CK_NewsletterSubscriptions_Status";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" DROP CONSTRAINT "CK_NewsletterSubscriptions_VerifiedAt";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterVerificationRequests" ADD "ForVerifiedAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterVerificationRequests" ADD "Purpose" character varying(20) NOT NULL DEFAULT 'Verification';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterVerificationRequests" ADD "RevokedAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD "ArchivedAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD "CreatedByStaffId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD "Language" character varying(2) NOT NULL DEFAULT 'vi';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD "UnsubscribedAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    UPDATE "NewsletterSubscriptions" AS s SET "Language" = r."Language"
    FROM (SELECT DISTINCT ON ("SubscriptionId") "SubscriptionId", "Language"
          FROM "NewsletterVerificationRequests"
          ORDER BY "SubscriptionId", "CreatedAtUtc" DESC, "Id" DESC) AS r
    WHERE r."SubscriptionId" = s."Id";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD "Version" integer NOT NULL DEFAULT 1;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    CREATE TABLE "NewsletterSubscriptionAudits" (
        "Id" uuid NOT NULL,
        "SubscriptionId" uuid NOT NULL,
        "Action" character varying(20) NOT NULL,
        "ActorStaffId" uuid NOT NULL,
        "OccurredAtUtc" timestamp with time zone NOT NULL,
        "Detail" character varying(100),
        CONSTRAINT "PK_NewsletterSubscriptionAudits" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_NewsletterSubscriptionAudits_Action" CHECK ("Action" IN ('created', 'edited', 'invited', 'unsubscribed', 'archived', 'restored', 'deleted')),
        CONSTRAINT "FK_NewsletterSubscriptionAudits_StaffAccounts_ActorStaffId" FOREIGN KEY ("ActorStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    CREATE UNIQUE INDEX "UX_NewsletterVerificationRequests_WelcomePerVerification" ON "NewsletterVerificationRequests" ("SubscriptionId", "ForVerifiedAtUtc") WHERE "Purpose" = 'Welcome';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterVerificationRequests" ADD CONSTRAINT "CK_NewsletterVerificationRequests_ForVerifiedAt" CHECK (("Purpose" = 'Welcome') = ("ForVerifiedAtUtc" IS NOT NULL));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterVerificationRequests" ADD CONSTRAINT "CK_NewsletterVerificationRequests_Purpose" CHECK ("Purpose" IN ('Verification', 'Welcome'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    CREATE INDEX "IX_NewsletterSubscriptions_CreatedByStaffId" ON "NewsletterSubscriptions" ("CreatedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "CK_NewsletterSubscriptions_CreatedBy" CHECK (("Source" = 'admin') = ("CreatedByStaffId" IS NOT NULL));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "CK_NewsletterSubscriptions_Language" CHECK ("Language" IN ('vi', 'en', 'fr'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "CK_NewsletterSubscriptions_Source" CHECK ("Source" IN ('homepage', 'admin'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "CK_NewsletterSubscriptions_Status" CHECK ("Status" IN ('PendingVerification', 'Verified', 'Unsubscribed'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "CK_NewsletterSubscriptions_UnsubscribedAt" CHECK (("Status" = 'Unsubscribed') = ("UnsubscribedAtUtc" IS NOT NULL));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "CK_NewsletterSubscriptions_VerifiedAt" CHECK (("Status" = 'Verified' AND "VerifiedAtUtc" IS NOT NULL) OR ("Status" = 'PendingVerification' AND "VerifiedAtUtc" IS NULL) OR "Status" = 'Unsubscribed');
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "CK_NewsletterSubscriptions_Version" CHECK ("Version" >= 1);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    CREATE INDEX "IX_NewsletterSubscriptionAudits_ActorStaffId" ON "NewsletterSubscriptionAudits" ("ActorStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    CREATE INDEX "IX_NewsletterSubscriptionAudits_SubscriptionId_OccurredAtUtc" ON "NewsletterSubscriptionAudits" ("SubscriptionId", "OccurredAtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    ALTER TABLE "NewsletterSubscriptions" ADD CONSTRAINT "FK_NewsletterSubscriptions_StaffAccounts_CreatedByStaffId" FOREIGN KEY ("CreatedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261118050849_AddNewsletterManagement') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261118050849_AddNewsletterManagement', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261119162454_AddNewsletterUnseenBadge') THEN
    CREATE TABLE "MenuActivityStreams" (
        "MenuKey" character varying(40) NOT NULL,
        "LastSequence" bigint NOT NULL,
        CONSTRAINT "PK_MenuActivityStreams" PRIMARY KEY ("MenuKey"),
        CONSTRAINT "CK_MenuActivityStreams_LastSequence" CHECK ("LastSequence" >= 0)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261119162454_AddNewsletterUnseenBadge') THEN
    CREATE TABLE "NewsletterVerificationActivities" (
        "Sequence" bigint NOT NULL,
        "SubscriptionId" uuid NOT NULL,
        "OccurredAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_NewsletterVerificationActivities" PRIMARY KEY ("Sequence"),
        CONSTRAINT "CK_NewsletterVerificationActivities_Sequence" CHECK ("Sequence" >= 1),
        CONSTRAINT "FK_NewsletterVerificationActivities_NewsletterSubscriptions_Su~" FOREIGN KEY ("SubscriptionId") REFERENCES "NewsletterSubscriptions" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261119162454_AddNewsletterUnseenBadge') THEN
    CREATE TABLE "StaffMenuSeen" (
        "StaffAccountId" uuid NOT NULL,
        "MenuKey" character varying(40) NOT NULL,
        "LastSeenSequence" bigint NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_StaffMenuSeen" PRIMARY KEY ("StaffAccountId", "MenuKey"),
        CONSTRAINT "CK_StaffMenuSeen_LastSeenSequence" CHECK ("LastSeenSequence" >= 0),
        CONSTRAINT "FK_StaffMenuSeen_MenuActivityStreams_MenuKey" FOREIGN KEY ("MenuKey") REFERENCES "MenuActivityStreams" ("MenuKey") ON DELETE RESTRICT,
        CONSTRAINT "FK_StaffMenuSeen_StaffAccounts_StaffAccountId" FOREIGN KEY ("StaffAccountId") REFERENCES "StaffAccounts" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261119162454_AddNewsletterUnseenBadge') THEN
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('newsletter', 0);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261119162454_AddNewsletterUnseenBadge') THEN
    CREATE INDEX "IX_NewsletterVerificationActivities_SubscriptionId" ON "NewsletterVerificationActivities" ("SubscriptionId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261119162454_AddNewsletterUnseenBadge') THEN
    CREATE INDEX "IX_StaffMenuSeen_MenuKey" ON "StaffMenuSeen" ("MenuKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261119162454_AddNewsletterUnseenBadge') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261119162454_AddNewsletterUnseenBadge', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE TABLE "AdminActivities" (
        "MenuKey" character varying(40) NOT NULL,
        "Sequence" bigint NOT NULL,
        "Id" uuid NOT NULL,
        "PropertyId" uuid,
        "ActorKind" character varying(10) NOT NULL,
        "ActorStaffId" uuid,
        "Action" character varying(40) NOT NULL,
        "EntityKind" character varying(40) NOT NULL,
        "EntityKey" character varying(80) NOT NULL,
        "TitleSnapshot" character varying(200) NOT NULL,
        "ItemCount" integer NOT NULL DEFAULT 1,
        "CorrelationId" uuid,
        "OccurredAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_AdminActivities" PRIMARY KEY ("MenuKey", "Sequence"),
        CONSTRAINT "CK_AdminActivities_ActorKind" CHECK ("ActorKind" IN ('Staff', 'Public', 'System')),
        CONSTRAINT "CK_AdminActivities_ActorStaff" CHECK (("ActorKind" = 'Staff') = ("ActorStaffId" IS NOT NULL)),
        CONSTRAINT "CK_AdminActivities_ItemCount" CHECK ("ItemCount" >= 1),
        CONSTRAINT "CK_AdminActivities_Sequence" CHECK ("Sequence" >= 1),
        CONSTRAINT "FK_AdminActivities_MenuActivityStreams_MenuKey" FOREIGN KEY ("MenuKey") REFERENCES "MenuActivityStreams" ("MenuKey") ON DELETE RESTRICT,
        CONSTRAINT "FK_AdminActivities_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_AdminActivities_StaffAccounts_ActorStaffId" FOREIGN KEY ("ActorStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE TABLE "StaffEntitySeen" (
        "StaffAccountId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "EntityKind" character varying(40) NOT NULL,
        "EntityKey" character varying(80) NOT NULL,
        "LastSeenSequence" bigint NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_StaffEntitySeen" PRIMARY KEY ("StaffAccountId", "PropertyId", "EntityKind", "EntityKey"),
        CONSTRAINT "CK_StaffEntitySeen_LastSeenSequence" CHECK ("LastSeenSequence" >= 0),
        CONSTRAINT "FK_StaffEntitySeen_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_StaffEntitySeen_StaffAccounts_StaffAccountId" FOREIGN KEY ("StaffAccountId") REFERENCES "StaffAccounts" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE TABLE "StaffMenuPropertySeen" (
        "StaffAccountId" uuid NOT NULL,
        "MenuKey" character varying(40) NOT NULL,
        "PropertyId" uuid NOT NULL,
        "LastSeenSequence" bigint NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_StaffMenuPropertySeen" PRIMARY KEY ("StaffAccountId", "MenuKey", "PropertyId"),
        CONSTRAINT "CK_StaffMenuPropertySeen_LastSeenSequence" CHECK ("LastSeenSequence" >= 0),
        CONSTRAINT "FK_StaffMenuPropertySeen_MenuActivityStreams_MenuKey" FOREIGN KEY ("MenuKey") REFERENCES "MenuActivityStreams" ("MenuKey") ON DELETE RESTRICT,
        CONSTRAINT "FK_StaffMenuPropertySeen_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_StaffMenuPropertySeen_StaffAccounts_StaffAccountId" FOREIGN KEY ("StaffAccountId") REFERENCES "StaffAccounts" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('blog-categories', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('blog-media', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('blog-posts', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('blog-settings', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('calendar', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('catalog', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('newsletter-sender', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('promotions', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('website-currencies', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('website-hero', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('website-languages', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('website-menus', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('website-social', 0);
    INSERT INTO "MenuActivityStreams" ("MenuKey", "LastSequence")
    VALUES ('website-translations', 0);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE INDEX "IX_AdminActivities_ActorStaffId" ON "AdminActivities" ("ActorStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE INDEX "IX_AdminActivities_MenuKey_EntityKind_EntityKey_Sequence" ON "AdminActivities" ("MenuKey", "EntityKind", "EntityKey", "Sequence");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE INDEX "IX_AdminActivities_MenuKey_PropertyId_Sequence" ON "AdminActivities" ("MenuKey", "PropertyId", "Sequence");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE INDEX "IX_AdminActivities_PropertyId" ON "AdminActivities" ("PropertyId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE UNIQUE INDEX "UX_AdminActivities_Correlation" ON "AdminActivities" ("MenuKey", "CorrelationId", "Action") WHERE "CorrelationId" IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE UNIQUE INDEX "UX_AdminActivities_Id" ON "AdminActivities" ("Id");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE INDEX "IX_StaffEntitySeen_PropertyId" ON "StaffEntitySeen" ("PropertyId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE INDEX "IX_StaffMenuPropertySeen_MenuKey" ON "StaffMenuPropertySeen" ("MenuKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    CREATE INDEX "IX_StaffMenuPropertySeen_PropertyId" ON "StaffMenuPropertySeen" ("PropertyId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261120153842_AddAdminMenuActivity') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261120153842_AddAdminMenuActivity', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261121162308_AddNewsletterActivityCutover') THEN
    CREATE TABLE "MenuActivityCutovers" (
        "MenuKey" character varying(40) NOT NULL,
        "LegacyMaxSequence" bigint NOT NULL,
        "CutoverAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MenuActivityCutovers" PRIMARY KEY ("MenuKey"),
        CONSTRAINT "CK_MenuActivityCutovers_LegacyMaxSequence" CHECK ("LegacyMaxSequence" >= 0),
        CONSTRAINT "FK_MenuActivityCutovers_MenuActivityStreams_MenuKey" FOREIGN KEY ("MenuKey") REFERENCES "MenuActivityStreams" ("MenuKey") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261121162308_AddNewsletterActivityCutover') THEN
    CREATE FUNCTION "NewsletterVerificationActivities_Fence"() RETURNS trigger LANGUAGE plpgsql AS $fn$ BEGIN IF EXISTS (SELECT 1 FROM "MenuActivityCutovers" WHERE "MenuKey" = 'newsletter') THEN RAISE EXCEPTION 'The Newsletter activity moved to AdminActivities: a legacy insert is refused.' USING ERRCODE = 'BH014'; END IF; RETURN NEW; END $fn$;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261121162308_AddNewsletterActivityCutover') THEN
    CREATE TRIGGER "TR_NewsletterVerificationActivities_Fence" BEFORE INSERT ON "NewsletterVerificationActivities" FOR EACH ROW EXECUTE FUNCTION "NewsletterVerificationActivities_Fence"();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261121162308_AddNewsletterActivityCutover') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261121162308_AddNewsletterActivityCutover', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    ALTER TABLE "Reservations" ALTER COLUMN "SourceHoldId" DROP NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    ALTER TABLE "Reservations" ADD "Source" character varying(20) NOT NULL DEFAULT 'Hold';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "CK_Reservations_Source" CHECK (("Source" = 'Hold' AND "SourceHoldId" IS NOT NULL) OR ("Source" = 'Direct' AND "SourceHoldId" IS NULL));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    ALTER TABLE "BookingPromotionApplications" ADD "Id" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    UPDATE "BookingPromotionApplications" SET "Id" = "HoldId";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    UPDATE "BookingPromotionApplications" SET "Id" = gen_random_uuid() WHERE "Id" IS NULL;
    ALTER TABLE "BookingPromotionApplications" ALTER COLUMN "Id" SET NOT NULL;
    ALTER TABLE "BookingPromotionApplications" ALTER COLUMN "Id" SET DEFAULT (gen_random_uuid());
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    ALTER TABLE "BookingPromotionApplications" DROP CONSTRAINT "PK_BookingPromotionApplications";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    ALTER TABLE "BookingPromotionApplications" ADD CONSTRAINT "PK_BookingPromotionApplications" PRIMARY KEY ("Id");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    ALTER TABLE "BookingPromotionApplications" ALTER COLUMN "HoldId" DROP NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    CREATE UNIQUE INDEX "IX_BookingPromotionApplications_HoldId" ON "BookingPromotionApplications" ("HoldId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    ALTER TABLE "BookingPromotionApplications" ADD CONSTRAINT "CK_BookingPromotionApplications_Source" CHECK ("HoldId" IS NOT NULL OR "ReservationId" IS NOT NULL);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122070757_AddDirectReservationSource') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261122070757_AddDirectReservationSource', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122085005_AddReservationFolio') THEN
    CREATE TABLE "FolioEntries" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "ReservationId" uuid NOT NULL,
        "Kind" character varying(20) NOT NULL,
        "Amount" bigint NOT NULL,
        "CurrencyCode" character(3) NOT NULL,
        "PostingKey" character varying(128) NOT NULL,
        "ReferenceEntryId" uuid,
        "ActorKind" character varying(10) NOT NULL,
        "ActorStaffId" uuid,
        "Reason" character varying(500),
        "OccurredAtUtc" timestamp with time zone NOT NULL,
        "RecordedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_FolioEntries" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_FolioEntries_ReservationId_Id" UNIQUE ("ReservationId", "Id"),
        CONSTRAINT "CK_FolioEntries_Actor" CHECK ("ActorKind" IN ('System', 'Staff', 'Public', 'Gateway') AND ("ActorKind" = 'Staff') = ("ActorStaffId" IS NOT NULL)),
        CONSTRAINT "CK_FolioEntries_Amount" CHECK ("Amount" > 0),
        CONSTRAINT "CK_FolioEntries_Currency" CHECK ("CurrencyCode" = 'VND'),
        CONSTRAINT "CK_FolioEntries_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "ReferenceEntryId" IS DISTINCT FROM "Id"),
        CONSTRAINT "CK_FolioEntries_Kind" CHECK ("Kind" IN ('RoomCharge', 'RoomChargeReversal', 'Payment', 'Refund', 'GatewayFee')),
        CONSTRAINT "CK_FolioEntries_PostingKey" CHECK (btrim("PostingKey") <> ''),
        CONSTRAINT "CK_FolioEntries_Reason" CHECK (("Reason" IS NULL OR btrim("Reason") <> '') AND ("Kind" NOT IN ('RoomChargeReversal', 'Refund') OR "Reason" IS NOT NULL)),
        CONSTRAINT "CK_FolioEntries_Reference" CHECK (("Kind" IN ('RoomChargeReversal', 'Refund', 'GatewayFee')) = ("ReferenceEntryId" IS NOT NULL)),
        CONSTRAINT "FK_FolioEntries_FolioEntries_ReservationId_ReferenceEntryId" FOREIGN KEY ("ReservationId", "ReferenceEntryId") REFERENCES "FolioEntries" ("ReservationId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_FolioEntries_Reservations_PropertyId_ReservationId" FOREIGN KEY ("PropertyId", "ReservationId") REFERENCES "Reservations" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_FolioEntries_StaffAccounts_ActorStaffId" FOREIGN KEY ("ActorStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122085005_AddReservationFolio') THEN
    CREATE INDEX "IX_FolioEntries_ActorStaffId" ON "FolioEntries" ("ActorStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122085005_AddReservationFolio') THEN
    CREATE INDEX "IX_FolioEntries_PropertyId_ReservationId" ON "FolioEntries" ("PropertyId", "ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122085005_AddReservationFolio') THEN
    CREATE UNIQUE INDEX "IX_FolioEntries_ReservationId_PostingKey" ON "FolioEntries" ("ReservationId", "PostingKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122085005_AddReservationFolio') THEN
    CREATE INDEX "IX_FolioEntries_ReservationId_ReferenceEntryId" ON "FolioEntries" ("ReservationId", "ReferenceEntryId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122085005_AddReservationFolio') THEN
    CREATE FUNCTION thebha_folio_entries_guard() RETURNS trigger AS $$
    DECLARE
        reservation_currency text;
        reference_kind text;
        required_kind text;
    BEGIN
        IF TG_OP <> 'INSERT' THEN
            RAISE EXCEPTION 'thebha_folio_append_only: FolioEntries is append-only, % is not allowed; post a new entry instead', TG_OP
                USING ERRCODE = 'XBHA5';
        END IF;

        SELECT r."CurrencyCode" INTO reservation_currency
        FROM "Reservations" r
        WHERE r."Id" = NEW."ReservationId" AND r."PropertyId" = NEW."PropertyId";
        IF FOUND AND reservation_currency <> 'VND' THEN
            RAISE EXCEPTION 'thebha_folio_currency: Reservation % is in %, only a VND Reservation has a folio', NEW."ReservationId", reservation_currency
                USING ERRCODE = 'XBHA6';
        END IF;

        IF NEW."ReferenceEntryId" IS NOT NULL THEN
            required_kind := CASE WHEN NEW."Kind" = 'RoomChargeReversal' THEN 'RoomCharge' ELSE 'Payment' END;
            SELECT e."Kind" INTO reference_kind
            FROM "FolioEntries" e
            WHERE e."Id" = NEW."ReferenceEntryId" AND e."ReservationId" = NEW."ReservationId";
            IF FOUND AND reference_kind <> required_kind THEN
                RAISE EXCEPTION 'thebha_folio_reference_kind: % cannot reference an entry of kind %', NEW."Kind", reference_kind
                    USING ERRCODE = 'XBHA7';
            END IF;
        END IF;

        RETURN NEW;
    END;
    $$ LANGUAGE plpgsql;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122085005_AddReservationFolio') THEN
    CREATE TRIGGER trg_folio_entries_append_only
        BEFORE UPDATE OR DELETE ON "FolioEntries"
        FOR EACH ROW EXECUTE FUNCTION thebha_folio_entries_guard();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122085005_AddReservationFolio') THEN
    CREATE TRIGGER trg_folio_entries_insert_guard
        BEFORE INSERT ON "FolioEntries"
        FOR EACH ROW EXECUTE FUNCTION thebha_folio_entries_guard();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122085005_AddReservationFolio') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261122085005_AddReservationFolio', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE TABLE "EmailOutboxEvents" (
        "Id" uuid NOT NULL,
        "EventType" character varying(100) NOT NULL,
        "SchemaVersion" integer NOT NULL,
        "PropertyId" uuid NOT NULL,
        "Payload" jsonb NOT NULL,
        "Status" character varying(16) NOT NULL,
        "FanoutAttempts" integer NOT NULL,
        "NextAttemptAtUtc" timestamp with time zone NOT NULL,
        "LastOutcome" character varying(48),
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "CompletedAtUtc" timestamp with time zone,
        CONSTRAINT "PK_EmailOutboxEvents" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_EmailOutboxEvents_PropertyId_Id" UNIQUE ("PropertyId", "Id"),
        CONSTRAINT "CK_EmailOutboxEvents_Attempts" CHECK ("FanoutAttempts" >= 0),
        CONSTRAINT "CK_EmailOutboxEvents_Completed" CHECK (("Status" = 'Completed') = ("CompletedAtUtc" IS NOT NULL)),
        CONSTRAINT "CK_EmailOutboxEvents_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_EmailOutboxEvents_Payload" CHECK (jsonb_typeof("Payload") = 'object' AND octet_length("Payload"::text) <= 4096),
        CONSTRAINT "CK_EmailOutboxEvents_Status" CHECK ("Status" IN ('Pending', 'Completed', 'Failed')),
        CONSTRAINT "CK_EmailOutboxEvents_Type" CHECK (btrim("EventType") <> ''),
        CONSTRAINT "CK_EmailOutboxEvents_Version" CHECK ("SchemaVersion" > 0),
        CONSTRAINT "FK_EmailOutboxEvents_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE TABLE "EmailOutboxDeliveries" (
        "Id" uuid NOT NULL,
        "EventId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "Purpose" character varying(64) NOT NULL,
        "RecipientKey" character varying(128) NOT NULL,
        "TemplateKey" character varying(64) NOT NULL,
        "Locale" character varying(16) NOT NULL,
        "ProtectedRecipient" text,
        "ProtectedMessage" text,
        "Status" character varying(24) NOT NULL,
        "Attempts" integer NOT NULL,
        "NextAttemptAtUtc" timestamp with time zone NOT NULL,
        "LeaseUntilUtc" timestamp with time zone,
        "ClaimId" uuid,
        "FirstAttemptAtUtc" timestamp with time zone,
        "LastAttemptAtUtc" timestamp with time zone,
        "PinnedFingerprint" character varying(64),
        "PinnedFrom" character varying(320),
        "UncertainSend" boolean NOT NULL,
        "ProviderMessageId" character varying(128),
        "AcceptedAtUtc" timestamp with time zone,
        "LastOutcome" character varying(48),
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_EmailOutboxDeliveries" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_EmailOutboxDeliveries_Accepted" CHECK (("Status" = 'Accepted') = ("AcceptedAtUtc" IS NOT NULL) AND ("Status" <> 'Accepted' OR "ProviderMessageId" IS NOT NULL)),
        CONSTRAINT "CK_EmailOutboxDeliveries_Attempts" CHECK ("Attempts" >= 0),
        CONSTRAINT "CK_EmailOutboxDeliveries_Claim" CHECK (("Status" = 'Sending') = ("ClaimId" IS NOT NULL) AND ("ClaimId" IS NULL) = ("LeaseUntilUtc" IS NULL)),
        CONSTRAINT "CK_EmailOutboxDeliveries_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "EventId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_EmailOutboxDeliveries_Payload" CHECK (("Status" NOT IN ('Pending', 'Sending') OR ("ProtectedRecipient" IS NOT NULL AND "ProtectedMessage" IS NOT NULL)) AND ("Status" <> 'Accepted' OR ("ProtectedRecipient" IS NULL AND "ProtectedMessage" IS NULL))),
        CONSTRAINT "CK_EmailOutboxDeliveries_Pin" CHECK (("FirstAttemptAtUtc" IS NULL) = ("PinnedFingerprint" IS NULL) AND ("PinnedFingerprint" IS NULL) = ("PinnedFrom" IS NULL)),
        CONSTRAINT "CK_EmailOutboxDeliveries_Status" CHECK ("Status" IN ('Pending', 'Sending', 'Accepted', 'Failed', 'NeedsReconciliation')),
        CONSTRAINT "CK_EmailOutboxDeliveries_Text" CHECK (btrim("Purpose") <> '' AND btrim("RecipientKey") <> '' AND btrim("TemplateKey") <> '' AND btrim("Locale") <> ''),
        CONSTRAINT "FK_EmailOutboxDeliveries_EmailOutboxEvents_PropertyId_EventId" FOREIGN KEY ("PropertyId", "EventId") REFERENCES "EmailOutboxEvents" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE UNIQUE INDEX "IX_EmailOutboxDeliveries_EventId_Purpose_RecipientKey" ON "EmailOutboxDeliveries" ("EventId", "Purpose", "RecipientKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE INDEX "IX_EmailOutboxDeliveries_Failures" ON "EmailOutboxDeliveries" ("PropertyId", "CreatedAtUtc") WHERE "Status" IN ('Failed', 'NeedsReconciliation');
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE INDEX "IX_EmailOutboxDeliveries_Lease" ON "EmailOutboxDeliveries" ("LeaseUntilUtc") WHERE "Status" = 'Sending';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE INDEX "IX_EmailOutboxDeliveries_Pending" ON "EmailOutboxDeliveries" ("NextAttemptAtUtc", "Id") WHERE "Status" = 'Pending';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE INDEX "IX_EmailOutboxDeliveries_PropertyId_EventId" ON "EmailOutboxDeliveries" ("PropertyId", "EventId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE INDEX "IX_EmailOutboxEvents_Due" ON "EmailOutboxEvents" ("NextAttemptAtUtc", "CreatedAtUtc", "Id") WHERE "Status" = 'Pending';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE INDEX "IX_EmailOutboxEvents_Failed" ON "EmailOutboxEvents" ("PropertyId", "CreatedAtUtc") WHERE "Status" = 'Failed';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE FUNCTION thebha_email_outbox_deliveries_frozen() RETURNS trigger AS $$
    BEGIN
        IF NEW."Id" <> OLD."Id" OR NEW."EventId" <> OLD."EventId" OR NEW."PropertyId" <> OLD."PropertyId" OR NEW."Purpose" <> OLD."Purpose"
           OR NEW."RecipientKey" <> OLD."RecipientKey" OR NEW."TemplateKey" <> OLD."TemplateKey" OR NEW."Locale" <> OLD."Locale" OR NEW."CreatedAtUtc" <> OLD."CreatedAtUtc" THEN
            RAISE EXCEPTION 'thebha_email_outbox_frozen: the identity of a delivery never changes' USING ERRCODE = 'XBHA8';
        END IF;

        IF (OLD."ProtectedRecipient" IS NOT NULL AND NEW."ProtectedRecipient" IS NOT NULL AND NEW."ProtectedRecipient" <> OLD."ProtectedRecipient")
           OR (OLD."ProtectedMessage" IS NOT NULL AND NEW."ProtectedMessage" IS NOT NULL AND NEW."ProtectedMessage" <> OLD."ProtectedMessage")
           OR (OLD."ProtectedRecipient" IS NULL AND NEW."ProtectedRecipient" IS NOT NULL) OR (OLD."ProtectedMessage" IS NULL AND NEW."ProtectedMessage" IS NOT NULL) THEN
            RAISE EXCEPTION 'thebha_email_outbox_frozen: the recipient and the message of a delivery are fixed once written; they can only be erased' USING ERRCODE = 'XBHA8';
        END IF;

        IF OLD."FirstAttemptAtUtc" IS NOT NULL AND (NEW."FirstAttemptAtUtc" IS DISTINCT FROM OLD."FirstAttemptAtUtc" OR NEW."PinnedFingerprint" IS DISTINCT FROM OLD."PinnedFingerprint"
           OR NEW."PinnedFrom" IS DISTINCT FROM OLD."PinnedFrom") THEN
            RAISE EXCEPTION 'thebha_email_outbox_frozen: the first attempt, the account and the sender are pinned once' USING ERRCODE = 'XBHA8';
        END IF;

        IF OLD."Status" IN ('Accepted', 'Failed') AND NEW."Status" <> OLD."Status" THEN
            RAISE EXCEPTION 'thebha_email_outbox_frozen: a % delivery is final', OLD."Status" USING ERRCODE = 'XBHA8';
        END IF;

        RETURN NEW;
    END;
    $$ LANGUAGE plpgsql;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    CREATE TRIGGER trg_email_outbox_deliveries_frozen
        BEFORE UPDATE ON "EmailOutboxDeliveries"
        FOR EACH ROW EXECUTE FUNCTION thebha_email_outbox_deliveries_frozen();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122104705_AddTransactionalEmailOutbox') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261122104705_AddTransactionalEmailOutbox', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122120541_AddStaffBookingNotificationRecipients') THEN
    CREATE TABLE "BookingNotificationAudits" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "ActorStaffId" uuid NOT NULL,
        "TargetStaffId" uuid,
        "Action" character varying(32) NOT NULL,
        "AtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_BookingNotificationAudits" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_BookingNotificationAudits_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BookingNotificationAudits_StaffAccounts_ActorStaffId" FOREIGN KEY ("ActorStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_BookingNotificationAudits_StaffAccounts_TargetStaffId" FOREIGN KEY ("TargetStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122120541_AddStaffBookingNotificationRecipients') THEN
    CREATE TABLE "BookingNotificationFallbacks" (
        "PropertyId" uuid NOT NULL,
        "Email" character varying(254),
        "Version" integer NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_BookingNotificationFallbacks" PRIMARY KEY ("PropertyId"),
        CONSTRAINT "CK_BookingNotificationFallbacks_Email" CHECK ("Email" IS NULL OR (btrim("Email") <> '' AND "Email" !~ '[[:cntrl:]]')),
        CONSTRAINT "CK_BookingNotificationFallbacks_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_BookingNotificationFallbacks_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122120541_AddStaffBookingNotificationRecipients') THEN
    CREATE TABLE "StaffBookingNotificationPreferences" (
        "PropertyId" uuid NOT NULL,
        "StaffAccountId" uuid NOT NULL,
        "NotificationEmail" character varying(254),
        "IsEnabled" boolean NOT NULL,
        "Version" integer NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_StaffBookingNotificationPreferences" PRIMARY KEY ("PropertyId", "StaffAccountId"),
        CONSTRAINT "CK_StaffBookingNotificationPreferences_Email" CHECK ("NotificationEmail" IS NULL OR (btrim("NotificationEmail") <> '' AND "NotificationEmail" !~ '[[:cntrl:]]')),
        CONSTRAINT "CK_StaffBookingNotificationPreferences_Version" CHECK ("Version" >= 1),
        CONSTRAINT "FK_StaffBookingNotificationPreferences_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_StaffBookingNotificationPreferences_StaffAccounts_StaffAcco~" FOREIGN KEY ("StaffAccountId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122120541_AddStaffBookingNotificationRecipients') THEN
    CREATE INDEX "IX_BookingNotificationAudits_ActorStaffId" ON "BookingNotificationAudits" ("ActorStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122120541_AddStaffBookingNotificationRecipients') THEN
    CREATE INDEX "IX_BookingNotificationAudits_PropertyId_AtUtc" ON "BookingNotificationAudits" ("PropertyId", "AtUtc");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122120541_AddStaffBookingNotificationRecipients') THEN
    CREATE INDEX "IX_BookingNotificationAudits_TargetStaffId" ON "BookingNotificationAudits" ("TargetStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122120541_AddStaffBookingNotificationRecipients') THEN
    CREATE INDEX "IX_StaffBookingNotificationPreferences_StaffAccountId" ON "StaffBookingNotificationPreferences" ("StaffAccountId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122120541_AddStaffBookingNotificationRecipients') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261122120541_AddStaffBookingNotificationRecipients', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122134842_AddDirectReservationCreationRequests') THEN
    CREATE TABLE "ReservationCreationRequests" (
        "ScopeHash" character(64) NOT NULL,
        "KeyHash" character(64) NOT NULL,
        "RequestFingerprint" character(64) NOT NULL,
        "PropertyId" uuid NOT NULL,
        "ReservationId" uuid NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_ReservationCreationRequests" PRIMARY KEY ("ScopeHash", "KeyHash"),
        CONSTRAINT "CK_ReservationCreationRequests_Hashes" CHECK ("ScopeHash" ~ '^[0-9a-f]{64}$' AND "KeyHash" ~ '^[0-9a-f]{64}$' AND "RequestFingerprint" ~ '^[0-9a-f]{64}$'),
        CONSTRAINT "CK_ReservationCreationRequests_Ids" CHECK ("PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "FK_ReservationCreationRequests_Reservations_PropertyId_Reserva~" FOREIGN KEY ("PropertyId", "ReservationId") REFERENCES "Reservations" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122134842_AddDirectReservationCreationRequests') THEN
    CREATE INDEX "IX_ReservationCreationRequests_PropertyId_ReservationId" ON "ReservationCreationRequests" ("PropertyId", "ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122134842_AddDirectReservationCreationRequests') THEN
    CREATE UNIQUE INDEX "IX_ReservationCreationRequests_ReservationId" ON "ReservationCreationRequests" ("ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261122134842_AddDirectReservationCreationRequests') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261122134842_AddDirectReservationCreationRequests', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    CREATE TABLE "ReservationArrivalEstimates" (
        "ReservationId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "ArrivalDate" date NOT NULL,
        "ArrivalTime" time without time zone NOT NULL,
        "TimeZoneId" character varying(100) NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_ReservationArrivalEstimates" PRIMARY KEY ("ReservationId"),
        CONSTRAINT "CK_ReservationArrivalEstimates_Ids" CHECK ("PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_ReservationArrivalEstimates_TimeZone" CHECK (btrim("TimeZoneId") <> ''),
        CONSTRAINT "FK_ReservationArrivalEstimates_Reservations_PropertyId_Reserva~" FOREIGN KEY ("PropertyId", "ReservationId") REFERENCES "Reservations" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    CREATE TABLE "ReservationManagementLinks" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "ReservationId" uuid NOT NULL,
        "TokenHash" character(64) NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "ExpiresAtUtc" timestamp with time zone NOT NULL,
        "ConsumedAtUtc" timestamp with time zone,
        CONSTRAINT "PK_ReservationManagementLinks" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_ReservationManagementLinks_Hash" CHECK ("TokenHash" ~ '^[0-9a-f]{64}$'),
        CONSTRAINT "CK_ReservationManagementLinks_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_ReservationManagementLinks_Times" CHECK ("ExpiresAtUtc" > "CreatedAtUtc" AND ("ConsumedAtUtc" IS NULL OR "ConsumedAtUtc" >= "CreatedAtUtc")),
        CONSTRAINT "FK_ReservationManagementLinks_Reservations_PropertyId_Reservat~" FOREIGN KEY ("PropertyId", "ReservationId") REFERENCES "Reservations" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    CREATE TABLE "ReservationManagementSessions" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "ReservationId" uuid NOT NULL,
        "LinkId" uuid NOT NULL,
        "SessionHash" character(64) NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "ExpiresAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_ReservationManagementSessions" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_ReservationManagementSessions_Hash" CHECK ("SessionHash" ~ '^[0-9a-f]{64}$'),
        CONSTRAINT "CK_ReservationManagementSessions_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "LinkId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_ReservationManagementSessions_Times" CHECK ("ExpiresAtUtc" > "CreatedAtUtc"),
        CONSTRAINT "FK_ReservationManagementSessions_ReservationManagementLinks_Li~" FOREIGN KEY ("LinkId") REFERENCES "ReservationManagementLinks" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_ReservationManagementSessions_Reservations_PropertyId_Reser~" FOREIGN KEY ("PropertyId", "ReservationId") REFERENCES "Reservations" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    CREATE INDEX "IX_ReservationArrivalEstimates_PropertyId_ReservationId" ON "ReservationArrivalEstimates" ("PropertyId", "ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    CREATE INDEX "IX_ReservationManagementLinks_PropertyId_ReservationId" ON "ReservationManagementLinks" ("PropertyId", "ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    CREATE UNIQUE INDEX "IX_ReservationManagementLinks_TokenHash" ON "ReservationManagementLinks" ("TokenHash");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    CREATE UNIQUE INDEX "IX_ReservationManagementSessions_LinkId" ON "ReservationManagementSessions" ("LinkId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    CREATE INDEX "IX_ReservationManagementSessions_PropertyId_ReservationId" ON "ReservationManagementSessions" ("PropertyId", "ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    CREATE UNIQUE INDEX "IX_ReservationManagementSessions_SessionHash" ON "ReservationManagementSessions" ("SessionHash");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124045303_AddReservationManagementAccess') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261124045303_AddReservationManagementAccess', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261128160749_AddReservationCheckIn') THEN
    ALTER TABLE "Reservations" ADD "CheckedInAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261128160749_AddReservationCheckIn') THEN
    ALTER TABLE "Reservations" ADD "CheckedInByStaffId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261128160749_AddReservationCheckIn') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "CK_Reservations_CheckIn" CHECK (("CheckedInAtUtc" IS NULL AND "CheckedInByStaffId" IS NULL) OR ("CheckedInAtUtc" IS NOT NULL AND "CheckedInByStaffId" IS NOT NULL AND "CheckedInByStaffId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "Status" = 'Confirmed'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261128160749_AddReservationCheckIn') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261128160749_AddReservationCheckIn', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129020406_AddReservationNoShow') THEN
    ALTER TABLE "Reservations" ADD "ArrivalDeadlineExtendedUntilUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129020406_AddReservationNoShow') THEN
    ALTER TABLE "Reservations" ADD "NoShowAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129020406_AddReservationNoShow') THEN
    ALTER TABLE "Reservations" ADD "NoShowByStaffId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129020406_AddReservationNoShow') THEN
    ALTER TABLE "Reservations" ADD "NoShowDeadlineUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129020406_AddReservationNoShow') THEN
    ALTER TABLE "Reservations" ADD "NoShowReason" character varying(500);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129020406_AddReservationNoShow') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "CK_Reservations_NoShow" CHECK (("NoShowAtUtc" IS NULL AND "NoShowByStaffId" IS NULL AND "NoShowReason" IS NULL AND "NoShowDeadlineUtc" IS NULL) OR ("NoShowAtUtc" IS NOT NULL AND "NoShowByStaffId" IS NOT NULL AND "NoShowByStaffId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "NoShowReason" IS NOT NULL AND btrim("NoShowReason") <> '' AND "NoShowDeadlineUtc" IS NOT NULL AND "NoShowAtUtc" >= "NoShowDeadlineUtc" AND "Status" = 'Cancelled' AND "CancelledAtUtc" = "NoShowAtUtc" AND "CheckedInAtUtc" IS NULL));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129020406_AddReservationNoShow') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261129020406_AddReservationNoShow', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129112117_AddReservationCancellationPolicy') THEN
    ALTER TABLE "Reservations" ADD "CancellationCutoffUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129112117_AddReservationCancellationPolicy') THEN
    ALTER TABLE "Reservations" ADD "CancelledByStaffId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129112117_AddReservationCancellationPolicy') THEN
    ALTER TABLE "Reservations" ADD "StaffCancellationReason" character varying(500);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129112117_AddReservationCancellationPolicy') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "CK_Reservations_CancellationCutoff" CHECK ("CancellationCutoffUtc" IS NULL OR "Source" = 'Direct');
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129112117_AddReservationCancellationPolicy') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "CK_Reservations_StaffCancellation" CHECK (("CancelledByStaffId" IS NULL AND "StaffCancellationReason" IS NULL) OR ("CancelledByStaffId" IS NOT NULL AND "CancelledByStaffId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "StaffCancellationReason" IS NOT NULL AND btrim("StaffCancellationReason") <> '' AND "Status" = 'Cancelled' AND "CancelledAtUtc" IS NOT NULL AND "NoShowAtUtc" IS NULL AND "CheckedInAtUtc" IS NULL));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261129112117_AddReservationCancellationPolicy') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261129112117_AddReservationCancellationPolicy', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261130131059_AddNoShowReminderDigest') THEN
    CREATE TABLE "NoShowReminderDigestMembers" (
        "SourceEventId" uuid NOT NULL,
        "DigestEventId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "ReservationId" uuid NOT NULL,
        "DeadlineUtc" timestamp with time zone NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_NoShowReminderDigestMembers" PRIMARY KEY ("SourceEventId"),
        CONSTRAINT "CK_NoShowReminderDigestMembers_Distinct" CHECK ("SourceEventId" <> "DigestEventId"),
        CONSTRAINT "CK_NoShowReminderDigestMembers_Ids" CHECK ("SourceEventId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "DigestEventId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "FK_NoShowReminderDigestMembers_EmailOutboxEvents_PropertyId_Di~" FOREIGN KEY ("PropertyId", "DigestEventId") REFERENCES "EmailOutboxEvents" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_NoShowReminderDigestMembers_EmailOutboxEvents_PropertyId_So~" FOREIGN KEY ("PropertyId", "SourceEventId") REFERENCES "EmailOutboxEvents" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261130131059_AddNoShowReminderDigest') THEN
    CREATE INDEX "IX_NoShowReminderDigestMembers_PropertyId_DigestEventId" ON "NoShowReminderDigestMembers" ("PropertyId", "DigestEventId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261130131059_AddNoShowReminderDigest') THEN
    CREATE INDEX "IX_NoShowReminderDigestMembers_PropertyId_SourceEventId" ON "NoShowReminderDigestMembers" ("PropertyId", "SourceEventId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261130131059_AddNoShowReminderDigest') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261130131059_AddNoShowReminderDigest', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202081640_AddReservationArrivalRequests') THEN
    CREATE TABLE "ReservationArrivalRequests" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "ReservationId" uuid NOT NULL,
        "Kind" character varying(32) NOT NULL,
        "ArrivalDate" date NOT NULL,
        "ArrivalTime" time without time zone NOT NULL,
        "TimeZoneId" character varying(100) NOT NULL,
        "ArrivalAtUtc" timestamp with time zone NOT NULL,
        "SubmittedAtUtc" timestamp with time zone NOT NULL,
        "Status" character varying(16) NOT NULL,
        CONSTRAINT "PK_ReservationArrivalRequests" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_ReservationArrivalRequests_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_ReservationArrivalRequests_Kind" CHECK ("Kind" IN ('EarlyCheckIn', 'AfterHoursArrival')),
        CONSTRAINT "CK_ReservationArrivalRequests_Status" CHECK ("Status" IN ('Pending')),
        CONSTRAINT "CK_ReservationArrivalRequests_Times" CHECK ("ArrivalAtUtc" > "SubmittedAtUtc"),
        CONSTRAINT "CK_ReservationArrivalRequests_TimeZone" CHECK (btrim("TimeZoneId") <> ''),
        CONSTRAINT "CK_ReservationArrivalRequests_WholeMinute" CHECK (date_part('second', "ArrivalTime") = 0),
        CONSTRAINT "FK_ReservationArrivalRequests_Reservations_PropertyId_Reservat~" FOREIGN KEY ("PropertyId", "ReservationId") REFERENCES "Reservations" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202081640_AddReservationArrivalRequests') THEN
    CREATE INDEX "IX_ReservationArrivalRequests_PropertyId_ReservationId" ON "ReservationArrivalRequests" ("PropertyId", "ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202081640_AddReservationArrivalRequests') THEN
    CREATE UNIQUE INDEX "IX_ReservationArrivalRequests_ReservationId_Kind" ON "ReservationArrivalRequests" ("ReservationId", "Kind") WHERE "Status" = 'Pending';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202081640_AddReservationArrivalRequests') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261202081640_AddReservationArrivalRequests', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202205401_AddArrivalRequestDecisions') THEN
    ALTER TABLE "ReservationArrivalRequests" DROP CONSTRAINT "CK_ReservationArrivalRequests_Status";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202205401_AddArrivalRequestDecisions') THEN
    ALTER TABLE "ReservationArrivalRequests" ADD "ApprovedNoShowDeadlineUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202205401_AddArrivalRequestDecisions') THEN
    ALTER TABLE "ReservationArrivalRequests" ADD "DecidedAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202205401_AddArrivalRequestDecisions') THEN
    ALTER TABLE "ReservationArrivalRequests" ADD "DecidedByStaffId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202205401_AddArrivalRequestDecisions') THEN
    CREATE INDEX "IX_ReservationArrivalRequests_DecidedByStaffId" ON "ReservationArrivalRequests" ("DecidedByStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202205401_AddArrivalRequestDecisions') THEN
    ALTER TABLE "ReservationArrivalRequests" ADD CONSTRAINT "CK_ReservationArrivalRequests_Decision" CHECK (("Status" = 'Pending' AND "DecidedByStaffId" IS NULL AND "DecidedAtUtc" IS NULL AND "ApprovedNoShowDeadlineUtc" IS NULL) OR ("Status" IN ('Approved', 'Declined') AND "Kind" = 'AfterHoursArrival' AND "DecidedByStaffId" IS NOT NULL AND "DecidedByStaffId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "DecidedAtUtc" IS NOT NULL AND "DecidedAtUtc" >= "SubmittedAtUtc" AND "DecidedAtUtc" < "ArrivalAtUtc" AND (("Status" = 'Approved' AND "ApprovedNoShowDeadlineUtc" IS NOT NULL AND "ApprovedNoShowDeadlineUtc" >= "ArrivalAtUtc") OR ("Status" = 'Declined' AND "ApprovedNoShowDeadlineUtc" IS NULL))));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202205401_AddArrivalRequestDecisions') THEN
    ALTER TABLE "ReservationArrivalRequests" ADD CONSTRAINT "CK_ReservationArrivalRequests_Status" CHECK ("Status" IN ('Pending', 'Approved', 'Declined'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202205401_AddArrivalRequestDecisions') THEN
    ALTER TABLE "ReservationArrivalRequests" ADD CONSTRAINT "FK_ReservationArrivalRequests_StaffAccounts_DecidedByStaffId" FOREIGN KEY ("DecidedByStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261202205401_AddArrivalRequestDecisions') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261202205401_AddArrivalRequestDecisions', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE TABLE "PaymentAttempts" (
        "Id" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "HoldId" uuid NOT NULL,
        "ReservationId" uuid,
        "CustomerAccountId" uuid,
        "GuestAccessTokenHash" character(64),
        "ScopeHash" character(64) NOT NULL,
        "KeyHash" character(64) NOT NULL,
        "RequestFingerprint" character(64) NOT NULL,
        "Option" character varying(16) NOT NULL,
        "CurrencyCode" character(3) NOT NULL,
        "TotalAmount" bigint NOT NULL,
        "PayableAmount" bigint NOT NULL,
        "RulesVersion" integer NOT NULL,
        "Provider" character varying(32) NOT NULL,
        "ProviderReference" character varying(64) NOT NULL,
        "ProviderSessionRef" character varying(256),
        "Status" character varying(20) NOT NULL,
        "ObservedPaidTotal" bigint,
        "ObservedAtUtc" timestamp with time zone,
        "ExpiresAtUtc" timestamp with time zone NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "Version" integer NOT NULL,
        CONSTRAINT "PK_PaymentAttempts" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_PaymentAttempts_Amounts" CHECK ("PayableAmount" > 0 AND "PayableAmount" <= "TotalAmount" AND "TotalAmount" <= 9999999999999999),
        CONSTRAINT "CK_PaymentAttempts_Currency" CHECK ("CurrencyCode" = 'VND'),
        CONSTRAINT "CK_PaymentAttempts_Hashes" CHECK ("ScopeHash" ~ '^[0-9a-f]{64}$' AND "KeyHash" ~ '^[0-9a-f]{64}$' AND "RequestFingerprint" ~ '^[0-9a-f]{64}$' AND ("GuestAccessTokenHash" IS NULL OR "GuestAccessTokenHash" ~ '^[0-9a-f]{64}$')),
        CONSTRAINT "CK_PaymentAttempts_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND "PropertyId" <> '00000000-0000-0000-0000-000000000000'::uuid AND "HoldId" <> '00000000-0000-0000-0000-000000000000'::uuid AND ("ReservationId" IS NULL OR "ReservationId" <> '00000000-0000-0000-0000-000000000000'::uuid) AND ("CustomerAccountId" IS NULL OR "CustomerAccountId" <> '00000000-0000-0000-0000-000000000000'::uuid)),
        CONSTRAINT "CK_PaymentAttempts_Observed" CHECK (("ObservedPaidTotal" IS NULL) = ("ObservedAtUtc" IS NULL) AND ("ObservedPaidTotal" IS NULL OR "ObservedPaidTotal" > 0)),
        CONSTRAINT "CK_PaymentAttempts_Option" CHECK ("Option" IN ('Full', 'Deposit30')),
        CONSTRAINT "CK_PaymentAttempts_Ownership" CHECK (("CustomerAccountId" IS NOT NULL AND "GuestAccessTokenHash" IS NULL) OR ("CustomerAccountId" IS NULL AND "GuestAccessTokenHash" IS NOT NULL)),
        CONSTRAINT "CK_PaymentAttempts_Provider" CHECK (btrim("Provider") <> '' AND btrim("ProviderReference") <> '' AND ("ProviderSessionRef" IS NULL OR btrim("ProviderSessionRef") <> '')),
        CONSTRAINT "CK_PaymentAttempts_Reservation" CHECK (("Status" = 'Confirmed') = ("ReservationId" IS NOT NULL)),
        CONSTRAINT "CK_PaymentAttempts_Rules" CHECK ("RulesVersion" = 1 AND "PayableAmount" = CASE "Option" WHEN 'Full' THEN "TotalAmount" ELSE LEAST("TotalAmount", ("TotalAmount" * 30 + 99) / 100) END),
        CONSTRAINT "CK_PaymentAttempts_Session" CHECK ("Status" <> 'AwaitingPayment' OR "ProviderSessionRef" IS NOT NULL),
        CONSTRAINT "CK_PaymentAttempts_Status" CHECK ("Status" IN ('Initiated', 'AwaitingPayment', 'Confirmed', 'Expired', 'Cancelled', 'Failed', 'NeedsReview')),
        CONSTRAINT "CK_PaymentAttempts_Times" CHECK ("ExpiresAtUtc" = "CreatedAtUtc" + INTERVAL '15 minutes' AND "UpdatedAtUtc" >= "CreatedAtUtc" AND "Version" >= 0),
        CONSTRAINT "FK_PaymentAttempts_AspNetUsers_CustomerAccountId" FOREIGN KEY ("CustomerAccountId") REFERENCES "AspNetUsers" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_PaymentAttempts_InventoryHolds_PropertyId_HoldId" FOREIGN KEY ("PropertyId", "HoldId") REFERENCES "InventoryHolds" ("PropertyId", "Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_PaymentAttempts_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_PaymentAttempts_Reservations_PropertyId_ReservationId" FOREIGN KEY ("PropertyId", "ReservationId") REFERENCES "Reservations" ("PropertyId", "Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE TABLE "PaymentProviderEvents" (
        "Id" uuid NOT NULL,
        "Provider" character varying(32) NOT NULL,
        "ProviderEventId" character varying(128) NOT NULL,
        "ReceivedAtUtc" timestamp with time zone NOT NULL,
        "SignatureValid" boolean NOT NULL,
        "PayloadHash" character(64) NOT NULL,
        "ProcessingStatus" character varying(16) NOT NULL,
        "AttemptId" uuid,
        CONSTRAINT "PK_PaymentProviderEvents" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_PaymentProviderEvents_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND ("AttemptId" IS NULL OR "AttemptId" <> '00000000-0000-0000-0000-000000000000'::uuid)),
        CONSTRAINT "CK_PaymentProviderEvents_Status" CHECK ("ProcessingStatus" IN ('Received', 'Processed', 'Ignored', 'Rejected') AND ("SignatureValid" OR "ProcessingStatus" = 'Rejected')),
        CONSTRAINT "CK_PaymentProviderEvents_Text" CHECK (btrim("Provider") <> '' AND btrim("ProviderEventId") <> '' AND "PayloadHash" ~ '^[0-9a-f]{64}$'),
        CONSTRAINT "FK_PaymentProviderEvents_PaymentAttempts_AttemptId" FOREIGN KEY ("AttemptId") REFERENCES "PaymentAttempts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE TABLE "PaymentTransactions" (
        "Id" uuid NOT NULL,
        "Provider" character varying(32) NOT NULL,
        "ProviderReference" character varying(64) NOT NULL,
        "Kind" character varying(10) NOT NULL,
        "Amount" bigint NOT NULL,
        "CurrencyCode" character(3) NOT NULL,
        "ProviderTransactionId" character varying(128),
        "OriginalTransactionId" uuid,
        "OriginalKind" character varying(10),
        "ReviewReason" character varying(20),
        "VerifiedAtUtc" timestamp with time zone,
        "AttemptId" uuid,
        "Disposition" character varying(20),
        "FolioEntryId" uuid,
        "RefundReservedTotal" bigint,
        "RefundedTotal" bigint,
        "RefundStatus" character varying(20),
        "RefundRequestKey" character varying(128),
        "RequestFingerprint" character(64),
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        "UpdatedAtUtc" timestamp with time zone NOT NULL,
        "Version" integer NOT NULL,
        CONSTRAINT "PK_PaymentTransactions" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_PaymentTransactions_Id_Kind" UNIQUE ("Id", "Kind"),
        CONSTRAINT "CK_PaymentTransactions_Amount" CHECK ("Amount" > 0 AND "Amount" <= 9999999999999999),
        CONSTRAINT "CK_PaymentTransactions_Applied" CHECK (("Disposition" IS NOT DISTINCT FROM 'Applied') = ("FolioEntryId" IS NOT NULL) AND ("Disposition" IS DISTINCT FROM 'Applied' OR "AttemptId" IS NOT NULL)),
        CONSTRAINT "CK_PaymentTransactions_ChargeShape" CHECK ("Kind" <> 'Charge' OR ("ProviderTransactionId" IS NOT NULL AND "Disposition" IS NOT NULL AND "RefundReservedTotal" IS NOT NULL AND "RefundedTotal" IS NOT NULL AND "RefundStatus" IS NULL AND "RefundRequestKey" IS NULL AND "RequestFingerprint" IS NULL AND "OriginalTransactionId" IS NULL AND "OriginalKind" IS NULL)),
        CONSTRAINT "CK_PaymentTransactions_Currency" CHECK ("CurrencyCode" = 'VND'),
        CONSTRAINT "CK_PaymentTransactions_Disposition" CHECK ("Disposition" IN ('Pending', 'Applicable', 'Applied', 'UnderReview', 'Failed')),
        CONSTRAINT "CK_PaymentTransactions_Fingerprint" CHECK ("RequestFingerprint" IS NULL OR "RequestFingerprint" ~ '^[0-9a-f]{64}$'),
        CONSTRAINT "CK_PaymentTransactions_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid AND ("AttemptId" IS NULL OR "AttemptId" <> '00000000-0000-0000-0000-000000000000'::uuid) AND ("OriginalTransactionId" IS NULL OR "OriginalTransactionId" <> '00000000-0000-0000-0000-000000000000'::uuid) AND ("FolioEntryId" IS NULL OR "FolioEntryId" <> '00000000-0000-0000-0000-000000000000'::uuid) AND "OriginalTransactionId" IS DISTINCT FROM "Id"),
        CONSTRAINT "CK_PaymentTransactions_Kind" CHECK ("Kind" IN ('Charge', 'Refund')),
        CONSTRAINT "CK_PaymentTransactions_Provider" CHECK (btrim("Provider") <> '' AND btrim("ProviderReference") <> '' AND ("ProviderTransactionId" IS NULL OR btrim("ProviderTransactionId") <> '')),
        CONSTRAINT "CK_PaymentTransactions_RefundShape" CHECK ("Kind" <> 'Refund' OR ("RefundStatus" IS NOT NULL AND "RefundRequestKey" IS NOT NULL AND btrim("RefundRequestKey") <> '' AND "RequestFingerprint" IS NOT NULL AND "OriginalTransactionId" IS NOT NULL AND "OriginalKind" IS NOT NULL AND "OriginalKind" = 'Charge' AND "Disposition" IS NULL AND "AttemptId" IS NULL AND "FolioEntryId" IS NULL AND "RefundReservedTotal" IS NULL AND "RefundedTotal" IS NULL)),
        CONSTRAINT "CK_PaymentTransactions_RefundStatus" CHECK ("RefundStatus" IN ('Requested', 'Submitted', 'Succeeded', 'Failed', 'Cancelled')),
        CONSTRAINT "CK_PaymentTransactions_RefundTotals" CHECK ("RefundedTotal" IS NULL OR ("RefundedTotal" >= 0 AND "RefundedTotal" <= "RefundReservedTotal" AND "RefundReservedTotal" <= "Amount")),
        CONSTRAINT "CK_PaymentTransactions_Review" CHECK (("Kind" <> 'Charge' OR (("Disposition" = 'UnderReview') = ("ReviewReason" IS NOT NULL) AND "ReviewReason" IS DISTINCT FROM 'RefundMismatch')) AND ("Kind" <> 'Refund' OR "ReviewReason" IS NULL OR ("ReviewReason" = 'RefundMismatch' AND "RefundStatus" = 'Submitted'))),
        CONSTRAINT "CK_PaymentTransactions_ReviewReasonSet" CHECK ("ReviewReason" IN ('AttemptTerminal', 'SecondCharge', 'Mismatch', 'UnknownReference', 'NoStockLate', 'OutsideWindow', 'RefundMismatch')),
        CONSTRAINT "CK_PaymentTransactions_Times" CHECK ("UpdatedAtUtc" >= "CreatedAtUtc" AND "Version" >= 0),
        CONSTRAINT "CK_PaymentTransactions_Verified" CHECK (("Disposition" IS NULL OR "Disposition" NOT IN ('Applicable', 'Applied', 'UnderReview') OR "VerifiedAtUtc" IS NOT NULL) AND ("RefundStatus" IS DISTINCT FROM 'Succeeded' OR "VerifiedAtUtc" IS NOT NULL)),
        CONSTRAINT "FK_PaymentTransactions_FolioEntries_FolioEntryId" FOREIGN KEY ("FolioEntryId") REFERENCES "FolioEntries" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_PaymentTransactions_PaymentAttempts_AttemptId" FOREIGN KEY ("AttemptId") REFERENCES "PaymentAttempts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_PaymentTransactions_PaymentTransactions_OriginalTransaction~" FOREIGN KEY ("OriginalTransactionId", "OriginalKind") REFERENCES "PaymentTransactions" ("Id", "Kind") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE INDEX "IX_PaymentAttempts_CustomerAccountId" ON "PaymentAttempts" ("CustomerAccountId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE UNIQUE INDEX "IX_PaymentAttempts_HoldId" ON "PaymentAttempts" ("HoldId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE INDEX "IX_PaymentAttempts_PropertyId_HoldId" ON "PaymentAttempts" ("PropertyId", "HoldId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE INDEX "IX_PaymentAttempts_PropertyId_ReservationId" ON "PaymentAttempts" ("PropertyId", "ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE UNIQUE INDEX "IX_PaymentAttempts_Provider_ProviderReference" ON "PaymentAttempts" ("Provider", "ProviderReference");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE UNIQUE INDEX "IX_PaymentAttempts_ReservationId" ON "PaymentAttempts" ("ReservationId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE UNIQUE INDEX "IX_PaymentAttempts_ScopeHash_KeyHash" ON "PaymentAttempts" ("ScopeHash", "KeyHash");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE INDEX "IX_PaymentProviderEvents_AttemptId" ON "PaymentProviderEvents" ("AttemptId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE UNIQUE INDEX "IX_PaymentProviderEvents_Provider_ProviderEventId" ON "PaymentProviderEvents" ("Provider", "ProviderEventId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE INDEX "IX_PaymentTransactions_AttemptId" ON "PaymentTransactions" ("AttemptId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE UNIQUE INDEX "IX_PaymentTransactions_FolioEntryId" ON "PaymentTransactions" ("FolioEntryId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE INDEX "IX_PaymentTransactions_OriginalTransactionId_OriginalKind" ON "PaymentTransactions" ("OriginalTransactionId", "OriginalKind");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE UNIQUE INDEX "IX_PaymentTransactions_Provider_ProviderTransactionId_Kind" ON "PaymentTransactions" ("Provider", "ProviderTransactionId", "Kind") WHERE "ProviderTransactionId" IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    CREATE UNIQUE INDEX "IX_PaymentTransactions_RefundRequestKey" ON "PaymentTransactions" ("RefundRequestKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261204190533_AddOnlinePaymentFoundation') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261204190533_AddOnlinePaymentFoundation', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208131102_AddPaymentProviderEventReference') THEN
    ALTER TABLE "PaymentProviderEvents" ADD "ProviderReference" character varying(64);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208131102_AddPaymentProviderEventReference') THEN
    ALTER TABLE "PaymentProviderEvents" ADD CONSTRAINT "CK_PaymentProviderEvents_Reference" CHECK ("ProviderReference" IS NULL OR ("ProviderReference" <> '' AND "ProviderReference" = btrim("ProviderReference")));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208131102_AddPaymentProviderEventReference') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261208131102_AddPaymentProviderEventReference', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208175038_AddPaymentProviderEventSweepIndex') THEN
    CREATE INDEX "IX_PaymentProviderEvents_ReceivedAtUtc_Id_Received" ON "PaymentProviderEvents" ("ReceivedAtUtc", "Id") WHERE "ProcessingStatus" = 'Received' AND "SignatureValid";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208175038_AddPaymentProviderEventSweepIndex') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261208175038_AddPaymentProviderEventSweepIndex', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208202348_AddPaymentChargeEvidence') THEN
    CREATE TABLE "PaymentChargeEvidence" (
        "Id" uuid NOT NULL,
        "Provider" character varying(32) NOT NULL,
        "ProviderTransactionId" character varying(128) NOT NULL,
        "ProviderReference" character varying(64) NOT NULL,
        "ReportedAmount" bigint NOT NULL,
        "ReportedCurrency" character varying(16) NOT NULL,
        "ReportedMerchant" character varying(128) NOT NULL,
        "ReviewReasons" integer NOT NULL,
        "FirstObservedAtUtc" timestamp with time zone NOT NULL,
        "ConflictObservedAtUtc" timestamp with time zone,
        CONSTRAINT "PK_PaymentChargeEvidence" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_PaymentChargeEvidence_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_PaymentChargeEvidence_Review" CHECK ("ReviewReasons" >= 0 AND "ReviewReasons" <= 15),
        CONSTRAINT "CK_PaymentChargeEvidence_Text" CHECK (btrim("Provider") <> '' AND btrim("ProviderTransactionId") <> '' AND btrim("ProviderReference") <> '' AND char_length("ReportedCurrency") >= 1 AND char_length("ReportedMerchant") >= 1),
        CONSTRAINT "CK_PaymentChargeEvidence_Times" CHECK ("ConflictObservedAtUtc" IS NULL OR "ConflictObservedAtUtc" >= "FirstObservedAtUtc")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208202348_AddPaymentChargeEvidence') THEN
    CREATE UNIQUE INDEX "IX_PaymentChargeEvidence_Provider_ProviderTransactionId" ON "PaymentChargeEvidence" ("Provider", "ProviderTransactionId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208202348_AddPaymentChargeEvidence') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261208202348_AddPaymentChargeEvidence', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208214635_AllowUnrecordablePaymentChargeEvidenceFields') THEN
    ALTER TABLE "PaymentChargeEvidence" DROP CONSTRAINT "CK_PaymentChargeEvidence_Review";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208214635_AllowUnrecordablePaymentChargeEvidenceFields') THEN
    ALTER TABLE "PaymentChargeEvidence" DROP CONSTRAINT "CK_PaymentChargeEvidence_Text";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208214635_AllowUnrecordablePaymentChargeEvidenceFields') THEN
    ALTER TABLE "PaymentChargeEvidence" ALTER COLUMN "ReportedMerchant" DROP NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208214635_AllowUnrecordablePaymentChargeEvidenceFields') THEN
    ALTER TABLE "PaymentChargeEvidence" ALTER COLUMN "ReportedCurrency" DROP NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208214635_AllowUnrecordablePaymentChargeEvidenceFields') THEN
    ALTER TABLE "PaymentChargeEvidence" ADD CONSTRAINT "CK_PaymentChargeEvidence_Review" CHECK ("ReviewReasons" >= 0 AND "ReviewReasons" <= 63);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208214635_AllowUnrecordablePaymentChargeEvidenceFields') THEN
    ALTER TABLE "PaymentChargeEvidence" ADD CONSTRAINT "CK_PaymentChargeEvidence_Text" CHECK (btrim("Provider") <> '' AND btrim("ProviderTransactionId") <> '' AND btrim("ProviderReference") <> '' AND ("ReportedCurrency" IS NULL OR char_length("ReportedCurrency") >= 1) AND ("ReportedMerchant" IS NULL OR char_length("ReportedMerchant") >= 1));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208214635_AllowUnrecordablePaymentChargeEvidenceFields') THEN
    ALTER TABLE "PaymentChargeEvidence" ADD CONSTRAINT "CK_PaymentChargeEvidence_Unrecordable" CHECK (("ReportedCurrency" IS NULL) = (("ReviewReasons" & 16) <> 0) AND ("ReportedMerchant" IS NULL) = (("ReviewReasons" & 32) <> 0));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208214635_AllowUnrecordablePaymentChargeEvidenceFields') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261208214635_AllowUnrecordablePaymentChargeEvidenceFields', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261209052245_AddPaymentChargeEvidenceProviderPaidAt') THEN
    ALTER TABLE "PaymentChargeEvidence" ADD "ProviderPaidAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261209052245_AddPaymentChargeEvidenceProviderPaidAt') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261209052245_AddPaymentChargeEvidenceProviderPaidAt', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261209092055_AddReservationOnlinePaymentReview') THEN
    ALTER TABLE "Reservations" ADD "OnlinePaymentReviewRequiredAtUtc" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261209092055_AddReservationOnlinePaymentReview') THEN
    ALTER TABLE "Reservations" ADD CONSTRAINT "CK_Reservations_OnlinePaymentReview" CHECK ("OnlinePaymentReviewRequiredAtUtc" IS NULL OR ("Status" = 'Cancelled' AND "CancelledAtUtc" IS NOT NULL AND "OnlinePaymentReviewRequiredAtUtc" = "CancelledAtUtc"));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261209092055_AddReservationOnlinePaymentReview') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261209092055_AddReservationOnlinePaymentReview', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210124044_AddPaymentSettlementWaitReason') THEN
    ALTER TABLE "PaymentTransactions" DROP CONSTRAINT "CK_PaymentTransactions_ReviewReasonSet";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210124044_AddPaymentSettlementWaitReason') THEN
    ALTER TABLE "PaymentTransactions" ADD "WaitReason" character varying(20);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210124044_AddPaymentSettlementWaitReason') THEN
    ALTER TABLE "PaymentTransactions" ADD CONSTRAINT "CK_PaymentTransactions_ReviewReasonSet" CHECK ("ReviewReason" IN ('AttemptTerminal', 'SecondCharge', 'Mismatch', 'UnknownReference', 'NoStockLate', 'OutsideWindow', 'RefundMismatch', 'StopSell', 'CheckInPassed', 'InconsistentHold', 'SnapshotMismatch', 'PaidAtOutOfRange', 'WaitExpired'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210124044_AddPaymentSettlementWaitReason') THEN
    ALTER TABLE "PaymentTransactions" ADD CONSTRAINT "CK_PaymentTransactions_Wait" CHECK (("WaitReason" IS NULL OR ("Kind" = 'Charge' AND ("Disposition" = 'Pending' OR ("Disposition" = 'UnderReview' AND "ReviewReason" = 'WaitExpired')))) AND ("ReviewReason" IS DISTINCT FROM 'WaitExpired' OR "WaitReason" IS NOT NULL));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210124044_AddPaymentSettlementWaitReason') THEN
    ALTER TABLE "PaymentTransactions" ADD CONSTRAINT "CK_PaymentTransactions_WaitReasonSet" CHECK ("WaitReason" IN ('GatewayTimeMissing', 'HoldValidStockShort', 'PropertyInactive', 'RoomTypeInactive'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210124044_AddPaymentSettlementWaitReason') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261210124044_AddPaymentSettlementWaitReason', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261216071239_AddPaymentReconciliationCandidateIndex') THEN
    CREATE INDEX "IX_PaymentAttempts_ExpiresAtUtc_Id_Candidates" ON "PaymentAttempts" ("ExpiresAtUtc", "Id") WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed');
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261216071239_AddPaymentReconciliationCandidateIndex') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261216071239_AddPaymentReconciliationCandidateIndex', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218050405_AddPaymentAttemptStoredCheckoutLink') THEN
    ALTER TABLE "PaymentAttempts" ADD "CheckoutTransactionDate" character(14);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218050405_AddPaymentAttemptStoredCheckoutLink') THEN
    ALTER TABLE "PaymentAttempts" ADD "CheckoutUrl" character varying(2048);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218050405_AddPaymentAttemptStoredCheckoutLink') THEN
    ALTER TABLE "PaymentAttempts" ADD CONSTRAINT "CK_PaymentAttempts_StoredLink" CHECK (("CheckoutUrl" IS NULL) = ("CheckoutTransactionDate" IS NULL) AND ("CheckoutUrl" IS NULL OR ("ProviderSessionRef" IS NOT NULL AND btrim("CheckoutUrl") <> '' AND "CheckoutTransactionDate" ~ '^[0-9]{4}(0[1-9]|1[0-2])(0[1-9]|[12][0-9]|3[01])([01][0-9]|2[0-3])[0-5][0-9][0-5][0-9]$')));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218050405_AddPaymentAttemptStoredCheckoutLink') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261218050405_AddPaymentAttemptStoredCheckoutLink', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219013029_AddPaymentAttemptProviderMerchant') THEN
    ALTER TABLE "PaymentAttempts" ADD "ProviderMerchant" character varying(128);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219013029_AddPaymentAttemptProviderMerchant') THEN
    ALTER TABLE "PaymentAttempts" ADD CONSTRAINT "CK_PaymentAttempts_ProviderMerchant" CHECK ("ProviderMerchant" IS NULL OR btrim("ProviderMerchant") <> '');
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219013029_AddPaymentAttemptProviderMerchant') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261219013029_AddPaymentAttemptProviderMerchant', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219084025_AddPaymentIpnObservations') THEN
    CREATE TABLE "PaymentIpnObservations" (
        "Id" uuid NOT NULL,
        "Provider" character varying(32) NOT NULL,
        "ProviderEventId" character varying(128) NOT NULL,
        "PayloadHash" character(64) NOT NULL,
        "ProviderReference" character varying(64) NOT NULL,
        "TmnCode" character varying(128) NOT NULL,
        "AmountVnd" bigint NOT NULL,
        "ResponseCode" character(2) NOT NULL,
        "TransactionStatus" character(2) NOT NULL,
        "TransactionNo" character varying(15) NOT NULL,
        "PayDate" character(14),
        "Relation" character varying(16) NOT NULL,
        "ReceivedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_PaymentIpnObservations" PRIMARY KEY ("Id"),
        CONSTRAINT "CK_PaymentIpnObservations_Fields" CHECK ("AmountVnd" > 0 AND "ResponseCode" ~ '^[0-9]{2}$' AND "TransactionStatus" ~ '^[0-9]{2}$' AND "TransactionNo" ~ '^[0-9]{1,15}$' AND ("PayDate" IS NULL OR "PayDate" ~ '^[0-9]{14}$')),
        CONSTRAINT "CK_PaymentIpnObservations_Ids" CHECK ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid),
        CONSTRAINT "CK_PaymentIpnObservations_Relation" CHECK ("Relation" IN ('NoAttempt', 'MerchantNotBound', 'MerchantMismatch')),
        CONSTRAINT "CK_PaymentIpnObservations_Text" CHECK (btrim("Provider") <> '' AND "PayloadHash" ~ '^[0-9a-f]{64}$' AND "ProviderEventId" = 'ipn1:' || "PayloadHash" AND "ProviderReference" <> '' AND "ProviderReference" = btrim("ProviderReference") AND "TmnCode" ~ '^[A-Za-z0-9]+$')
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219084025_AddPaymentIpnObservations') THEN
    CREATE UNIQUE INDEX "IX_PaymentIpnObservations_Provider_ProviderEventId" ON "PaymentIpnObservations" ("Provider", "ProviderEventId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219084025_AddPaymentIpnObservations') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261219084025_AddPaymentIpnObservations', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261220065354_AddPaymentProviderEventSource') THEN
    ALTER TABLE "PaymentProviderEvents" ADD "Source" character varying(32);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261220065354_AddPaymentProviderEventSource') THEN
    ALTER TABLE "PaymentProviderEvents" ADD CONSTRAINT "CK_PaymentProviderEvents_Source" CHECK ("Source" IS NULL OR "Source" IN ('VnpayAuthenticatedIpn'));
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261220065354_AddPaymentProviderEventSource') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261220065354_AddPaymentProviderEventSource', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE TABLE "RefundRequests" (
        "RefundId" uuid NOT NULL,
        "RefundKind" character varying(10) NOT NULL,
        "ChargeId" uuid NOT NULL,
        "ChargeKind" character varying(10) NOT NULL,
        "PropertyId" uuid NOT NULL,
        "Amount" bigint NOT NULL,
        "CurrencyCode" character(3) NOT NULL,
        "Reason" character varying(500) NOT NULL,
        "RequesterStaffId" uuid NOT NULL,
        "ContentDigest" character(64) NOT NULL,
        "CreatedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_RefundRequests" PRIMARY KEY ("RefundId"),
        CONSTRAINT "AK_RefundRequests_RefundId_PropertyId_RequesterStaffId_Content~" UNIQUE ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest"),
        CONSTRAINT "CK_RefundRequests_Amount" CHECK ("Amount" > 0),
        CONSTRAINT "CK_RefundRequests_Currency" CHECK ("CurrencyCode" = 'VND'),
        CONSTRAINT "CK_RefundRequests_Digest" CHECK ("ContentDigest" ~ '^[0-9a-f]{64}$'),
        CONSTRAINT "CK_RefundRequests_Kinds" CHECK ("RefundKind" = 'Refund' AND "ChargeKind" = 'Charge'),
        CONSTRAINT "CK_RefundRequests_Reason" CHECK (btrim("Reason") <> ''),
        CONSTRAINT "FK_RefundRequests_PaymentTransactions_ChargeId_ChargeKind" FOREIGN KEY ("ChargeId", "ChargeKind") REFERENCES "PaymentTransactions" ("Id", "Kind") ON DELETE RESTRICT,
        CONSTRAINT "FK_RefundRequests_PaymentTransactions_RefundId_RefundKind" FOREIGN KEY ("RefundId", "RefundKind") REFERENCES "PaymentTransactions" ("Id", "Kind") ON DELETE RESTRICT,
        CONSTRAINT "FK_RefundRequests_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_RefundRequests_StaffAccounts_RequesterStaffId" FOREIGN KEY ("RequesterStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE TABLE "StaffRefundGrants" (
        "Id" uuid NOT NULL,
        "StaffAccountId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "Action" character varying(10) NOT NULL,
        "GrantedAtUtc" timestamp with time zone NOT NULL,
        "RevokedAtUtc" timestamp with time zone,
        CONSTRAINT "PK_StaffRefundGrants" PRIMARY KEY ("Id"),
        CONSTRAINT "AK_StaffRefundGrants_Id_StaffAccountId_PropertyId_Action" UNIQUE ("Id", "StaffAccountId", "PropertyId", "Action"),
        CONSTRAINT "CK_StaffRefundGrants_Action" CHECK ("Action" IN ('Approve', 'Execute')),
        CONSTRAINT "CK_StaffRefundGrants_Revoked" CHECK ("RevokedAtUtc" IS NULL OR "RevokedAtUtc" >= "GrantedAtUtc"),
        CONSTRAINT "FK_StaffRefundGrants_Properties_PropertyId" FOREIGN KEY ("PropertyId") REFERENCES "Properties" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_StaffRefundGrants_StaffAccounts_StaffAccountId" FOREIGN KEY ("StaffAccountId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE TABLE "RefundApprovals" (
        "RefundId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RequesterStaffId" uuid NOT NULL,
        "ContentDigest" character(64) NOT NULL,
        "ApproverStaffId" uuid NOT NULL,
        "GrantId" uuid NOT NULL,
        "GrantAction" character varying(10) NOT NULL,
        "Basis" character varying(500) NOT NULL,
        "ApprovedAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_RefundApprovals" PRIMARY KEY ("RefundId"),
        CONSTRAINT "CK_RefundApprovals_Action" CHECK ("GrantAction" = 'Approve'),
        CONSTRAINT "CK_RefundApprovals_Approver" CHECK ("ApproverStaffId" <> "RequesterStaffId"),
        CONSTRAINT "CK_RefundApprovals_Basis" CHECK (btrim("Basis") <> ''),
        CONSTRAINT "FK_RefundApprovals_RefundRequests_RefundId_PropertyId_Requeste~" FOREIGN KEY ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest") REFERENCES "RefundRequests" ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest") ON DELETE RESTRICT,
        CONSTRAINT "FK_RefundApprovals_StaffAccounts_ApproverStaffId" FOREIGN KEY ("ApproverStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_RefundApprovals_StaffRefundGrants_GrantId_ApproverStaffId_P~" FOREIGN KEY ("GrantId", "ApproverStaffId", "PropertyId", "GrantAction") REFERENCES "StaffRefundGrants" ("Id", "StaffAccountId", "PropertyId", "Action") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE INDEX "IX_RefundApprovals_ApproverStaffId" ON "RefundApprovals" ("ApproverStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE INDEX "IX_RefundApprovals_GrantId_ApproverStaffId_PropertyId_GrantAct~" ON "RefundApprovals" ("GrantId", "ApproverStaffId", "PropertyId", "GrantAction");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE INDEX "IX_RefundApprovals_RefundId_PropertyId_RequesterStaffId_Conten~" ON "RefundApprovals" ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE INDEX "IX_RefundRequests_ChargeId_ChargeKind" ON "RefundRequests" ("ChargeId", "ChargeKind");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE INDEX "IX_RefundRequests_PropertyId" ON "RefundRequests" ("PropertyId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE INDEX "IX_RefundRequests_RefundId_RefundKind" ON "RefundRequests" ("RefundId", "RefundKind");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE INDEX "IX_RefundRequests_RequesterStaffId" ON "RefundRequests" ("RequesterStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE INDEX "IX_StaffRefundGrants_PropertyId" ON "StaffRefundGrants" ("PropertyId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE UNIQUE INDEX "IX_StaffRefundGrants_StaffAccountId_PropertyId_Action" ON "StaffRefundGrants" ("StaffAccountId", "PropertyId", "Action") WHERE "RevokedAtUtc" IS NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE FUNCTION thebha_refund_request_insert_guard() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
        IF NOT EXISTS (
            SELECT 1
            FROM "PaymentTransactions" refund
            JOIN "PaymentTransactions" charge ON charge."Id" = refund."OriginalTransactionId"
            JOIN "PaymentAttempts" attempt ON attempt."Id" = charge."AttemptId"
            WHERE refund."Id" = NEW."RefundId" AND refund."RefundStatus" = 'Requested' AND refund."OriginalTransactionId" = NEW."ChargeId"
              AND refund."Amount" = NEW."Amount" AND refund."CurrencyCode" = NEW."CurrencyCode" AND refund."RequestFingerprint" = NEW."ContentDigest"
              AND attempt."PropertyId" = NEW."PropertyId") THEN
            RAISE EXCEPTION 'thebha_refund_request_binding_violation: request % does not match its refund row, charge and Property', NEW."RefundId" USING ERRCODE = '23514';
        END IF;
        RETURN NEW;
    END $$;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE FUNCTION thebha_refund_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
        RAISE EXCEPTION 'thebha_refund_append_only: % rows are never updated or deleted', TG_TABLE_NAME USING ERRCODE = '23514';
    END $$;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE FUNCTION thebha_refund_grant_guard() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
        IF TG_OP = 'UPDATE' THEN
            IF OLD."RevokedAtUtc" IS NULL AND NEW."RevokedAtUtc" IS NOT NULL AND (to_jsonb(NEW) - 'RevokedAtUtc') = (to_jsonb(OLD) - 'RevokedAtUtc') THEN
                RETURN NEW;
            END IF;
        END IF;
        RAISE EXCEPTION 'thebha_refund_grant_guard: a grant is only ever revoked, once' USING ERRCODE = '23514';
    END $$;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE TRIGGER trg_refund_requests_insert_guard BEFORE INSERT ON "RefundRequests" FOR EACH ROW EXECUTE FUNCTION thebha_refund_request_insert_guard();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE TRIGGER trg_refund_requests_append_only BEFORE UPDATE OR DELETE ON "RefundRequests" FOR EACH ROW EXECUTE FUNCTION thebha_refund_append_only();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE TRIGGER trg_refund_approvals_append_only BEFORE UPDATE OR DELETE ON "RefundApprovals" FOR EACH ROW EXECUTE FUNCTION thebha_refund_append_only();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    CREATE TRIGGER trg_staff_refund_grants_guard BEFORE UPDATE OR DELETE ON "StaffRefundGrants" FOR EACH ROW EXECUTE FUNCTION thebha_refund_grant_guard();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261226063119_AddRefundRequestApproval') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261226063119_AddRefundRequestApproval', '8.0.29');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261227003929_AddRefundCancellation') THEN
    CREATE TABLE "RefundCancellations" (
        "RefundId" uuid NOT NULL,
        "ChargeId" uuid NOT NULL,
        "PropertyId" uuid NOT NULL,
        "RequesterStaffId" uuid NOT NULL,
        "ContentDigest" character(64) NOT NULL,
        "Action" character varying(10) NOT NULL,
        "ActorStaffId" uuid NOT NULL,
        "GrantId" uuid,
        "GrantAction" character varying(10),
        "CancellationKey" character varying(128) NOT NULL,
        "ReasonCode" character varying(40) NOT NULL,
        "Note" character varying(500) NOT NULL,
        "CancelledAtUtc" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_RefundCancellations" PRIMARY KEY ("RefundId"),
        CONSTRAINT "CK_RefundCancellations_Action" CHECK ("Action" IN ('Withdraw', 'Reject', 'Cancel')),
        CONSTRAINT "CK_RefundCancellations_Actor" CHECK (("Action" = 'Withdraw') = ("ActorStaffId" = "RequesterStaffId")),
        CONSTRAINT "CK_RefundCancellations_Grant" CHECK (("Action" = 'Withdraw') = ("GrantId" IS NULL) AND ("GrantId" IS NULL) = ("GrantAction" IS NULL) AND ("GrantAction" IS NULL OR "GrantAction" = 'Approve')),
        CONSTRAINT "CK_RefundCancellations_Note" CHECK (btrim("Note") <> ''),
        CONSTRAINT "CK_RefundCancellations_ReasonCode" CHECK ("ReasonCode" ~ '^[A-Z][A-Z0-9_]{0,39}$'),
        CONSTRAINT "FK_RefundCancellations_RefundRequests_RefundId_PropertyId_Requ~" FOREIGN KEY ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest") REFERENCES "RefundRequests" ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest") ON DELETE RESTRICT,
        CONSTRAINT "FK_RefundCancellations_StaffAccounts_ActorStaffId" FOREIGN KEY ("ActorStaffId") REFERENCES "StaffAccounts" ("Id") ON DELETE RESTRICT,
        CONSTRAINT "FK_RefundCancellations_StaffRefundGrants_GrantId_ActorStaffId_~" FOREIGN KEY ("GrantId", "ActorStaffId", "PropertyId", "GrantAction") REFERENCES "StaffRefundGrants" ("Id", "StaffAccountId", "PropertyId", "Action") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261227003929_AddRefundCancellation') THEN
    CREATE INDEX "IX_RefundCancellations_ActorStaffId" ON "RefundCancellations" ("ActorStaffId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261227003929_AddRefundCancellation') THEN
    CREATE UNIQUE INDEX "IX_RefundCancellations_CancellationKey" ON "RefundCancellations" ("CancellationKey");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261227003929_AddRefundCancellation') THEN
    CREATE INDEX "IX_RefundCancellations_GrantId_ActorStaffId_PropertyId_GrantAc~" ON "RefundCancellations" ("GrantId", "ActorStaffId", "PropertyId", "GrantAction");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261227003929_AddRefundCancellation') THEN
    CREATE INDEX "IX_RefundCancellations_RefundId_PropertyId_RequesterStaffId_Co~" ON "RefundCancellations" ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261227003929_AddRefundCancellation') THEN
    CREATE FUNCTION thebha_refund_cancellation_insert_guard() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM "PaymentTransactions" refund WHERE refund."Id" = NEW."RefundId" AND refund."RefundStatus" = 'Cancelled' AND refund."OriginalTransactionId" = NEW."ChargeId")
            OR (NEW."Action" = 'Cancel') <> EXISTS (SELECT 1 FROM "RefundApprovals" WHERE "RefundId" = NEW."RefundId") THEN
            RAISE EXCEPTION 'thebha_refund_cancellation_violation: outcome of request % does not match its refund row, charge and approval', NEW."RefundId" USING ERRCODE = '23514';
        END IF;
        RETURN NEW;
    END $$;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261227003929_AddRefundCancellation') THEN
    CREATE TRIGGER trg_refund_cancellations_insert_guard BEFORE INSERT ON "RefundCancellations" FOR EACH ROW EXECUTE FUNCTION thebha_refund_cancellation_insert_guard();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261227003929_AddRefundCancellation') THEN
    CREATE TRIGGER trg_refund_cancellations_append_only BEFORE UPDATE OR DELETE ON "RefundCancellations" FOR EACH ROW EXECUTE FUNCTION thebha_refund_append_only();
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261227003929_AddRefundCancellation') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261227003929_AddRefundCancellation', '8.0.29');
    END IF;
END $EF$;
COMMIT;
