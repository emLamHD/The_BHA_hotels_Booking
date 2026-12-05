using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOnlinePaymentFoundation : Migration
    {
        // BHA-CHECKOUT-001-PR14. Additive: three new, empty tables (PaymentAttempts, PaymentTransactions, PaymentProviderEvents). No existing table, row, column or index is altered, and nothing is backfilled; the foreign keys point at keys that
        // already exist (InventoryHolds and Reservations by (PropertyId, Id), FolioEntries by Id, Properties, AspNetUsers). No code writes to these tables yet.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HoldId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReservationId = table.Column<Guid>(type: "uuid", nullable: true),
                    CustomerAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    GuestAccessTokenHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true),
                    ScopeHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    KeyHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    RequestFingerprint = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    Option = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CurrencyCode = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    TotalAmount = table.Column<long>(type: "bigint", nullable: false),
                    PayableAmount = table.Column<long>(type: "bigint", nullable: false),
                    RulesVersion = table.Column<int>(type: "integer", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProviderReference = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProviderSessionRef = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ObservedPaidTotal = table.Column<long>(type: "bigint", nullable: true),
                    ObservedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentAttempts", x => x.Id);
                    table.CheckConstraint("CK_PaymentAttempts_Amounts", "\"PayableAmount\" > 0 AND \"PayableAmount\" <= \"TotalAmount\" AND \"TotalAmount\" <= 9999999999999999");
                    table.CheckConstraint("CK_PaymentAttempts_Currency", "\"CurrencyCode\" = 'VND'");
                    table.CheckConstraint("CK_PaymentAttempts_Hashes", "\"ScopeHash\" ~ '^[0-9a-f]{64}$' AND \"KeyHash\" ~ '^[0-9a-f]{64}$' AND \"RequestFingerprint\" ~ '^[0-9a-f]{64}$' AND (\"GuestAccessTokenHash\" IS NULL OR \"GuestAccessTokenHash\" ~ '^[0-9a-f]{64}$')");
                    table.CheckConstraint("CK_PaymentAttempts_Ids", "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"PropertyId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"HoldId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND (\"ReservationId\" IS NULL OR \"ReservationId\" <> '00000000-0000-0000-0000-000000000000'::uuid) AND (\"CustomerAccountId\" IS NULL OR \"CustomerAccountId\" <> '00000000-0000-0000-0000-000000000000'::uuid)");
                    table.CheckConstraint("CK_PaymentAttempts_Observed", "(\"ObservedPaidTotal\" IS NULL) = (\"ObservedAtUtc\" IS NULL) AND (\"ObservedPaidTotal\" IS NULL OR \"ObservedPaidTotal\" > 0)");
                    table.CheckConstraint("CK_PaymentAttempts_Option", "\"Option\" IN ('Full', 'Deposit30')");
                    table.CheckConstraint("CK_PaymentAttempts_Ownership", "(\"CustomerAccountId\" IS NOT NULL AND \"GuestAccessTokenHash\" IS NULL) OR (\"CustomerAccountId\" IS NULL AND \"GuestAccessTokenHash\" IS NOT NULL)");
                    table.CheckConstraint("CK_PaymentAttempts_Provider", "btrim(\"Provider\") <> '' AND btrim(\"ProviderReference\") <> '' AND (\"ProviderSessionRef\" IS NULL OR btrim(\"ProviderSessionRef\") <> '')");
                    table.CheckConstraint("CK_PaymentAttempts_Reservation", "(\"Status\" = 'Confirmed') = (\"ReservationId\" IS NOT NULL)");
                    table.CheckConstraint("CK_PaymentAttempts_Rules", "\"RulesVersion\" = 1 AND \"PayableAmount\" = CASE \"Option\" WHEN 'Full' THEN \"TotalAmount\" ELSE LEAST(\"TotalAmount\", (\"TotalAmount\" * 30 + 99) / 100) END");
                    table.CheckConstraint("CK_PaymentAttempts_Session", "\"Status\" <> 'AwaitingPayment' OR \"ProviderSessionRef\" IS NOT NULL");
                    table.CheckConstraint("CK_PaymentAttempts_Status", "\"Status\" IN ('Initiated', 'AwaitingPayment', 'Confirmed', 'Expired', 'Cancelled', 'Failed', 'NeedsReview')");
                    table.CheckConstraint("CK_PaymentAttempts_Times", "\"ExpiresAtUtc\" = \"CreatedAtUtc\" + INTERVAL '15 minutes' AND \"UpdatedAtUtc\" >= \"CreatedAtUtc\" AND \"Version\" >= 0");
                    table.ForeignKey(
                        name: "FK_PaymentAttempts_AspNetUsers_CustomerAccountId",
                        column: x => x.CustomerAccountId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentAttempts_InventoryHolds_PropertyId_HoldId",
                        columns: x => new { x.PropertyId, x.HoldId },
                        principalTable: "InventoryHolds",
                        principalColumns: new[] { "PropertyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentAttempts_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentAttempts_Reservations_PropertyId_ReservationId",
                        columns: x => new { x.PropertyId, x.ReservationId },
                        principalTable: "Reservations",
                        principalColumns: new[] { "PropertyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PaymentProviderEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProviderEventId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SignatureValid = table.Column<bool>(type: "boolean", nullable: false),
                    PayloadHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    ProcessingStatus = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentProviderEvents", x => x.Id);
                    table.CheckConstraint("CK_PaymentProviderEvents_Ids", "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND (\"AttemptId\" IS NULL OR \"AttemptId\" <> '00000000-0000-0000-0000-000000000000'::uuid)");
                    table.CheckConstraint("CK_PaymentProviderEvents_Status", "\"ProcessingStatus\" IN ('Received', 'Processed', 'Ignored', 'Rejected') AND (\"SignatureValid\" OR \"ProcessingStatus\" = 'Rejected')");
                    table.CheckConstraint("CK_PaymentProviderEvents_Text", "btrim(\"Provider\") <> '' AND btrim(\"ProviderEventId\") <> '' AND \"PayloadHash\" ~ '^[0-9a-f]{64}$'");
                    table.ForeignKey(
                        name: "FK_PaymentProviderEvents_PaymentAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "PaymentAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PaymentTransactions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProviderReference = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Amount = table.Column<long>(type: "bigint", nullable: false),
                    CurrencyCode = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    ProviderTransactionId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    OriginalTransactionId = table.Column<Guid>(type: "uuid", nullable: true),
                    OriginalKind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    ReviewReason = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    VerifiedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: true),
                    Disposition = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    FolioEntryId = table.Column<Guid>(type: "uuid", nullable: true),
                    RefundReservedTotal = table.Column<long>(type: "bigint", nullable: true),
                    RefundedTotal = table.Column<long>(type: "bigint", nullable: true),
                    RefundStatus = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    RefundRequestKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    RequestFingerprint = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentTransactions", x => x.Id);
                    table.UniqueConstraint("AK_PaymentTransactions_Id_Kind", x => new { x.Id, x.Kind });
                    table.CheckConstraint("CK_PaymentTransactions_Amount", "\"Amount\" > 0 AND \"Amount\" <= 9999999999999999");
                    table.CheckConstraint("CK_PaymentTransactions_Applied", "(\"Disposition\" IS NOT DISTINCT FROM 'Applied') = (\"FolioEntryId\" IS NOT NULL) AND (\"Disposition\" IS DISTINCT FROM 'Applied' OR \"AttemptId\" IS NOT NULL)");
                    table.CheckConstraint("CK_PaymentTransactions_ChargeShape", "\"Kind\" <> 'Charge' OR (\"ProviderTransactionId\" IS NOT NULL AND \"Disposition\" IS NOT NULL AND \"RefundReservedTotal\" IS NOT NULL AND \"RefundedTotal\" IS NOT NULL AND \"RefundStatus\" IS NULL AND \"RefundRequestKey\" IS NULL AND \"RequestFingerprint\" IS NULL AND \"OriginalTransactionId\" IS NULL AND \"OriginalKind\" IS NULL)");
                    table.CheckConstraint("CK_PaymentTransactions_Currency", "\"CurrencyCode\" = 'VND'");
                    table.CheckConstraint("CK_PaymentTransactions_Disposition", "\"Disposition\" IN ('Pending', 'Applicable', 'Applied', 'UnderReview', 'Failed')");
                    table.CheckConstraint("CK_PaymentTransactions_Fingerprint", "\"RequestFingerprint\" IS NULL OR \"RequestFingerprint\" ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("CK_PaymentTransactions_Ids", "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND (\"AttemptId\" IS NULL OR \"AttemptId\" <> '00000000-0000-0000-0000-000000000000'::uuid) AND (\"OriginalTransactionId\" IS NULL OR \"OriginalTransactionId\" <> '00000000-0000-0000-0000-000000000000'::uuid) AND (\"FolioEntryId\" IS NULL OR \"FolioEntryId\" <> '00000000-0000-0000-0000-000000000000'::uuid) AND \"OriginalTransactionId\" IS DISTINCT FROM \"Id\"");
                    table.CheckConstraint("CK_PaymentTransactions_Kind", "\"Kind\" IN ('Charge', 'Refund')");
                    table.CheckConstraint("CK_PaymentTransactions_Provider", "btrim(\"Provider\") <> '' AND btrim(\"ProviderReference\") <> '' AND (\"ProviderTransactionId\" IS NULL OR btrim(\"ProviderTransactionId\") <> '')");
                    table.CheckConstraint("CK_PaymentTransactions_RefundShape", "\"Kind\" <> 'Refund' OR (\"RefundStatus\" IS NOT NULL AND \"RefundRequestKey\" IS NOT NULL AND btrim(\"RefundRequestKey\") <> '' AND \"RequestFingerprint\" IS NOT NULL AND \"OriginalTransactionId\" IS NOT NULL AND \"OriginalKind\" IS NOT NULL AND \"OriginalKind\" = 'Charge' AND \"Disposition\" IS NULL AND \"AttemptId\" IS NULL AND \"FolioEntryId\" IS NULL AND \"RefundReservedTotal\" IS NULL AND \"RefundedTotal\" IS NULL)");
                    table.CheckConstraint("CK_PaymentTransactions_RefundStatus", "\"RefundStatus\" IN ('Requested', 'Submitted', 'Succeeded', 'Failed', 'Cancelled')");
                    table.CheckConstraint("CK_PaymentTransactions_RefundTotals", "\"RefundedTotal\" IS NULL OR (\"RefundedTotal\" >= 0 AND \"RefundedTotal\" <= \"RefundReservedTotal\" AND \"RefundReservedTotal\" <= \"Amount\")");
                    table.CheckConstraint("CK_PaymentTransactions_Review", "(\"Kind\" <> 'Charge' OR ((\"Disposition\" = 'UnderReview') = (\"ReviewReason\" IS NOT NULL) AND \"ReviewReason\" IS DISTINCT FROM 'RefundMismatch')) AND (\"Kind\" <> 'Refund' OR \"ReviewReason\" IS NULL OR (\"ReviewReason\" = 'RefundMismatch' AND \"RefundStatus\" = 'Submitted'))");
                    table.CheckConstraint("CK_PaymentTransactions_ReviewReasonSet", "\"ReviewReason\" IN ('AttemptTerminal', 'SecondCharge', 'Mismatch', 'UnknownReference', 'NoStockLate', 'OutsideWindow', 'RefundMismatch')");
                    table.CheckConstraint("CK_PaymentTransactions_Times", "\"UpdatedAtUtc\" >= \"CreatedAtUtc\" AND \"Version\" >= 0");
                    table.CheckConstraint("CK_PaymentTransactions_Verified", "(\"Disposition\" IS NULL OR \"Disposition\" NOT IN ('Applicable', 'Applied', 'UnderReview') OR \"VerifiedAtUtc\" IS NOT NULL) AND (\"RefundStatus\" IS DISTINCT FROM 'Succeeded' OR \"VerifiedAtUtc\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_PaymentTransactions_FolioEntries_FolioEntryId",
                        column: x => x.FolioEntryId,
                        principalTable: "FolioEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentTransactions_PaymentAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "PaymentAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentTransactions_PaymentTransactions_OriginalTransaction~",
                        columns: x => new { x.OriginalTransactionId, x.OriginalKind },
                        principalTable: "PaymentTransactions",
                        principalColumns: new[] { "Id", "Kind" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_CustomerAccountId",
                table: "PaymentAttempts",
                column: "CustomerAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_HoldId",
                table: "PaymentAttempts",
                column: "HoldId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_PropertyId_HoldId",
                table: "PaymentAttempts",
                columns: new[] { "PropertyId", "HoldId" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_PropertyId_ReservationId",
                table: "PaymentAttempts",
                columns: new[] { "PropertyId", "ReservationId" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_Provider_ProviderReference",
                table: "PaymentAttempts",
                columns: new[] { "Provider", "ProviderReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_ReservationId",
                table: "PaymentAttempts",
                column: "ReservationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_ScopeHash_KeyHash",
                table: "PaymentAttempts",
                columns: new[] { "ScopeHash", "KeyHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentProviderEvents_AttemptId",
                table: "PaymentProviderEvents",
                column: "AttemptId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentProviderEvents_Provider_ProviderEventId",
                table: "PaymentProviderEvents",
                columns: new[] { "Provider", "ProviderEventId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_AttemptId",
                table: "PaymentTransactions",
                column: "AttemptId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_FolioEntryId",
                table: "PaymentTransactions",
                column: "FolioEntryId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_OriginalTransactionId_OriginalKind",
                table: "PaymentTransactions",
                columns: new[] { "OriginalTransactionId", "OriginalKind" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_Provider_ProviderTransactionId_Kind",
                table: "PaymentTransactions",
                columns: new[] { "Provider", "ProviderTransactionId", "Kind" },
                unique: true,
                filter: "\"ProviderTransactionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_RefundRequestKey",
                table: "PaymentTransactions",
                column: "RefundRequestKey",
                unique: true);
        }

        // Down (hand-written; Up and the Designer are generated): the three tables are locked first (ACCESS EXCLUSIVE, NOWAIT, so an open writer makes Down fail at once with 55P03 and the counts see the final state), then Down REFUSES
        // while any of them holds a row: dropping them would erase attempts, money records or gateway notifications. Nothing is deleted to make Down pass; with all three empty it just drops them, events and transactions before attempts.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"PaymentProviderEvents\", \"PaymentTransactions\", \"PaymentAttempts\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    attempt_count bigint;
                    transaction_count bigint;
                    event_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO attempt_count FROM "PaymentAttempts";
                    SELECT COUNT(*) INTO transaction_count FROM "PaymentTransactions";
                    SELECT COUNT(*) INTO event_count FROM "PaymentProviderEvents";
                    IF attempt_count > 0 OR transaction_count > 0 OR event_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddOnlinePaymentFoundation: % payment attempt(s), % payment transaction(s) and % provider event(s) exist; dropping the tables would erase payment records. Nothing is deleted to make this pass.', attempt_count, transaction_count, event_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "PaymentProviderEvents");

            migrationBuilder.DropTable(
                name: "PaymentTransactions");

            migrationBuilder.DropTable(
                name: "PaymentAttempts");
        }
    }
}
