using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRefundCancellation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RefundCancellations",
                columns: table => new
                {
                    RefundId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChargeId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequesterStaffId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContentDigest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    Action = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    ActorStaffId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantId = table.Column<Guid>(type: "uuid", nullable: true),
                    GrantAction = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    CancellationKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CancelledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefundCancellations", x => x.RefundId);
                    table.CheckConstraint("CK_RefundCancellations_Action", "\"Action\" IN ('Withdraw', 'Reject', 'Cancel')");
                    table.CheckConstraint("CK_RefundCancellations_Actor", "(\"Action\" = 'Withdraw') = (\"ActorStaffId\" = \"RequesterStaffId\")");
                    table.CheckConstraint("CK_RefundCancellations_Grant", "(\"Action\" = 'Withdraw') = (\"GrantId\" IS NULL) AND (\"GrantId\" IS NULL) = (\"GrantAction\" IS NULL) AND (\"GrantAction\" IS NULL OR \"GrantAction\" = 'Approve')");
                    table.CheckConstraint("CK_RefundCancellations_Note", "btrim(\"Note\") <> ''");
                    table.CheckConstraint("CK_RefundCancellations_ReasonCode", "\"ReasonCode\" ~ '^[A-Z][A-Z0-9_]{0,39}$'");
                    table.ForeignKey(
                        name: "FK_RefundCancellations_RefundRequests_RefundId_PropertyId_Requ~",
                        columns: x => new { x.RefundId, x.PropertyId, x.RequesterStaffId, x.ContentDigest },
                        principalTable: "RefundRequests",
                        principalColumns: new[] { "RefundId", "PropertyId", "RequesterStaffId", "ContentDigest" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RefundCancellations_StaffAccounts_ActorStaffId",
                        column: x => x.ActorStaffId,
                        principalTable: "StaffAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RefundCancellations_StaffRefundGrants_GrantId_ActorStaffId_~",
                        columns: x => new { x.GrantId, x.ActorStaffId, x.PropertyId, x.GrantAction },
                        principalTable: "StaffRefundGrants",
                        principalColumns: new[] { "Id", "StaffAccountId", "PropertyId", "Action" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RefundCancellations_ActorStaffId",
                table: "RefundCancellations",
                column: "ActorStaffId");

            migrationBuilder.CreateIndex(
                name: "IX_RefundCancellations_CancellationKey",
                table: "RefundCancellations",
                column: "CancellationKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RefundCancellations_GrantId_ActorStaffId_PropertyId_GrantAc~",
                table: "RefundCancellations",
                columns: new[] { "GrantId", "ActorStaffId", "PropertyId", "GrantAction" });

            migrationBuilder.CreateIndex(
                name: "IX_RefundCancellations_RefundId_PropertyId_RequesterStaffId_Co~",
                table: "RefundCancellations",
                columns: new[] { "RefundId", "PropertyId", "RequesterStaffId", "ContentDigest" });

            // What no foreign key can state without altering a payment table: the refund row is this Charge's and already Cancelled, and Cancel is the one action on an approved request. Checked at insert only.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION thebha_refund_cancellation_insert_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM "PaymentTransactions" refund WHERE refund."Id" = NEW."RefundId" AND refund."RefundStatus" = 'Cancelled' AND refund."OriginalTransactionId" = NEW."ChargeId")
                        OR (NEW."Action" = 'Cancel') <> EXISTS (SELECT 1 FROM "RefundApprovals" WHERE "RefundId" = NEW."RefundId") THEN
                        RAISE EXCEPTION 'thebha_refund_cancellation_violation: outcome of request % does not match its refund row, charge and approval', NEW."RefundId" USING ERRCODE = '23514';
                    END IF;
                    RETURN NEW;
                END $$;
                """);
            migrationBuilder.Sql("CREATE TRIGGER trg_refund_cancellations_insert_guard BEFORE INSERT ON \"RefundCancellations\" FOR EACH ROW EXECUTE FUNCTION thebha_refund_cancellation_insert_guard();");
            migrationBuilder.Sql("CREATE TRIGGER trg_refund_cancellations_append_only BEFORE UPDATE OR DELETE ON \"RefundCancellations\" FOR EACH ROW EXECUTE FUNCTION thebha_refund_append_only();");
        }

        /// <summary>Refuses, before anything is dropped, while an outcome exists: it is the only record of why a reserve was released. Locked first (NOWAIT), because the check sees only committed rows.</summary>
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"RefundCancellations\" IN ACCESS EXCLUSIVE MODE NOWAIT;");
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "RefundCancellations") THEN
                        RAISE EXCEPTION 'Cannot downgrade AddRefundCancellation: refund cancellation outcomes exist and the previous schema has no place for them. Remove or archive this data before downgrading.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "RefundCancellations");

            migrationBuilder.Sql("DROP FUNCTION thebha_refund_cancellation_insert_guard();"); // the append-only function belongs to AddRefundRequestApproval
        }
    }
}
