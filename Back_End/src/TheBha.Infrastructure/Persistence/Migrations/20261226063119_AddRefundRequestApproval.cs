using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRefundRequestApproval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RefundRequests",
                columns: table => new
                {
                    RefundId = table.Column<Guid>(type: "uuid", nullable: false),
                    RefundKind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    ChargeId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChargeKind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<long>(type: "bigint", nullable: false),
                    CurrencyCode = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    RequesterStaffId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContentDigest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefundRequests", x => x.RefundId);
                    table.UniqueConstraint("AK_RefundRequests_RefundId_PropertyId_RequesterStaffId_Content~", x => new { x.RefundId, x.PropertyId, x.RequesterStaffId, x.ContentDigest });
                    table.CheckConstraint("CK_RefundRequests_Amount", "\"Amount\" > 0");
                    table.CheckConstraint("CK_RefundRequests_Currency", "\"CurrencyCode\" = 'VND'");
                    table.CheckConstraint("CK_RefundRequests_Digest", "\"ContentDigest\" ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("CK_RefundRequests_Kinds", "\"RefundKind\" = 'Refund' AND \"ChargeKind\" = 'Charge'");
                    table.CheckConstraint("CK_RefundRequests_Reason", "btrim(\"Reason\") <> ''");
                    table.ForeignKey(
                        name: "FK_RefundRequests_PaymentTransactions_ChargeId_ChargeKind",
                        columns: x => new { x.ChargeId, x.ChargeKind },
                        principalTable: "PaymentTransactions",
                        principalColumns: new[] { "Id", "Kind" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RefundRequests_PaymentTransactions_RefundId_RefundKind",
                        columns: x => new { x.RefundId, x.RefundKind },
                        principalTable: "PaymentTransactions",
                        principalColumns: new[] { "Id", "Kind" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RefundRequests_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RefundRequests_StaffAccounts_RequesterStaffId",
                        column: x => x.RequesterStaffId,
                        principalTable: "StaffAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StaffRefundGrants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StaffAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Action = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    GrantedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StaffRefundGrants", x => x.Id);
                    table.UniqueConstraint("AK_StaffRefundGrants_Id_StaffAccountId_PropertyId_Action", x => new { x.Id, x.StaffAccountId, x.PropertyId, x.Action });
                    table.CheckConstraint("CK_StaffRefundGrants_Action", "\"Action\" IN ('Approve', 'Execute')");
                    table.CheckConstraint("CK_StaffRefundGrants_Revoked", "\"RevokedAtUtc\" IS NULL OR \"RevokedAtUtc\" >= \"GrantedAtUtc\"");
                    table.ForeignKey(
                        name: "FK_StaffRefundGrants_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StaffRefundGrants_StaffAccounts_StaffAccountId",
                        column: x => x.StaffAccountId,
                        principalTable: "StaffAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RefundApprovals",
                columns: table => new
                {
                    RefundId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequesterStaffId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContentDigest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    ApproverStaffId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantAction = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Basis = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ApprovedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefundApprovals", x => x.RefundId);
                    table.CheckConstraint("CK_RefundApprovals_Action", "\"GrantAction\" = 'Approve'");
                    table.CheckConstraint("CK_RefundApprovals_Approver", "\"ApproverStaffId\" <> \"RequesterStaffId\"");
                    table.CheckConstraint("CK_RefundApprovals_Basis", "btrim(\"Basis\") <> ''");
                    table.ForeignKey(
                        name: "FK_RefundApprovals_RefundRequests_RefundId_PropertyId_Requeste~",
                        columns: x => new { x.RefundId, x.PropertyId, x.RequesterStaffId, x.ContentDigest },
                        principalTable: "RefundRequests",
                        principalColumns: new[] { "RefundId", "PropertyId", "RequesterStaffId", "ContentDigest" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RefundApprovals_StaffAccounts_ApproverStaffId",
                        column: x => x.ApproverStaffId,
                        principalTable: "StaffAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RefundApprovals_StaffRefundGrants_GrantId_ApproverStaffId_P~",
                        columns: x => new { x.GrantId, x.ApproverStaffId, x.PropertyId, x.GrantAction },
                        principalTable: "StaffRefundGrants",
                        principalColumns: new[] { "Id", "StaffAccountId", "PropertyId", "Action" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RefundApprovals_ApproverStaffId",
                table: "RefundApprovals",
                column: "ApproverStaffId");

            migrationBuilder.CreateIndex(
                name: "IX_RefundApprovals_GrantId_ApproverStaffId_PropertyId_GrantAct~",
                table: "RefundApprovals",
                columns: new[] { "GrantId", "ApproverStaffId", "PropertyId", "GrantAction" });

            migrationBuilder.CreateIndex(
                name: "IX_RefundApprovals_RefundId_PropertyId_RequesterStaffId_Conten~",
                table: "RefundApprovals",
                columns: new[] { "RefundId", "PropertyId", "RequesterStaffId", "ContentDigest" });

            migrationBuilder.CreateIndex(
                name: "IX_RefundRequests_ChargeId_ChargeKind",
                table: "RefundRequests",
                columns: new[] { "ChargeId", "ChargeKind" });

            migrationBuilder.CreateIndex(
                name: "IX_RefundRequests_PropertyId",
                table: "RefundRequests",
                column: "PropertyId");

            migrationBuilder.CreateIndex(
                name: "IX_RefundRequests_RefundId_RefundKind",
                table: "RefundRequests",
                columns: new[] { "RefundId", "RefundKind" });

            migrationBuilder.CreateIndex(
                name: "IX_RefundRequests_RequesterStaffId",
                table: "RefundRequests",
                column: "RequesterStaffId");

            migrationBuilder.CreateIndex(
                name: "IX_StaffRefundGrants_PropertyId",
                table: "StaffRefundGrants",
                column: "PropertyId");

            migrationBuilder.CreateIndex(
                name: "IX_StaffRefundGrants_StaffAccountId_PropertyId_Action",
                table: "StaffRefundGrants",
                columns: new[] { "StaffAccountId", "PropertyId", "Action" },
                unique: true,
                filter: "\"RevokedAtUtc\" IS NULL");

            // The binding no foreign key can state without altering a payment table: the refund row is this Charge's Requested one with the same amount, currency and fingerprint, and the Charge's attempt is at this Property. Checked at insert only.
            migrationBuilder.Sql(
                """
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
                """);
            migrationBuilder.Sql(
                """
                CREATE FUNCTION thebha_refund_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'thebha_refund_append_only: % rows are never updated or deleted', TG_TABLE_NAME USING ERRCODE = '23514';
                END $$;
                """);
            migrationBuilder.Sql(
                """
                CREATE FUNCTION thebha_refund_grant_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF OLD."RevokedAtUtc" IS NULL AND NEW."RevokedAtUtc" IS NOT NULL AND (to_jsonb(NEW) - 'RevokedAtUtc') = (to_jsonb(OLD) - 'RevokedAtUtc') THEN
                            RETURN NEW;
                        END IF;
                    END IF;
                    RAISE EXCEPTION 'thebha_refund_grant_guard: a grant is only ever revoked, once' USING ERRCODE = '23514';
                END $$;
                """);
            migrationBuilder.Sql("CREATE TRIGGER trg_refund_requests_insert_guard BEFORE INSERT ON \"RefundRequests\" FOR EACH ROW EXECUTE FUNCTION thebha_refund_request_insert_guard();");
            migrationBuilder.Sql("CREATE TRIGGER trg_refund_requests_append_only BEFORE UPDATE OR DELETE ON \"RefundRequests\" FOR EACH ROW EXECUTE FUNCTION thebha_refund_append_only();");
            migrationBuilder.Sql("CREATE TRIGGER trg_refund_approvals_append_only BEFORE UPDATE OR DELETE ON \"RefundApprovals\" FOR EACH ROW EXECUTE FUNCTION thebha_refund_append_only();");
            migrationBuilder.Sql("CREATE TRIGGER trg_staff_refund_grants_guard BEFORE UPDATE OR DELETE ON \"StaffRefundGrants\" FOR EACH ROW EXECUTE FUNCTION thebha_refund_grant_guard();");
        }

        /// <summary>Refuses, before anything is dropped, while any of the three tables holds a row: they are money authority and history. Locked first (NOWAIT), because the count sees only committed rows.</summary>
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"RefundApprovals\", \"RefundRequests\", \"StaffRefundGrants\" IN ACCESS EXCLUSIVE MODE NOWAIT;");
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "RefundApprovals") OR EXISTS (SELECT 1 FROM "RefundRequests") OR EXISTS (SELECT 1 FROM "StaffRefundGrants") THEN
                        RAISE EXCEPTION 'Cannot downgrade AddRefundRequestApproval: refund grants, requests or approvals exist and the previous schema has no place for them. Remove or archive this data before downgrading.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "RefundApprovals");

            migrationBuilder.DropTable(
                name: "RefundRequests");

            migrationBuilder.DropTable(
                name: "StaffRefundGrants");

            migrationBuilder.Sql("DROP FUNCTION thebha_refund_request_insert_guard(), thebha_refund_append_only(), thebha_refund_grant_guard();");
        }
    }
}
