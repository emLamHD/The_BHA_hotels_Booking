using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentSettlementWaitReason : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentTransactions_ReviewReasonSet",
                table: "PaymentTransactions");

            migrationBuilder.AddColumn<string>(
                name: "WaitReason",
                table: "PaymentTransactions",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentTransactions_ReviewReasonSet",
                table: "PaymentTransactions",
                sql: "\"ReviewReason\" IN ('AttemptTerminal', 'SecondCharge', 'Mismatch', 'UnknownReference', 'NoStockLate', 'OutsideWindow', 'RefundMismatch', 'StopSell', 'CheckInPassed', 'InconsistentHold', 'SnapshotMismatch', 'PaidAtOutOfRange', 'WaitExpired')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentTransactions_Wait",
                table: "PaymentTransactions",
                sql: "(\"WaitReason\" IS NULL OR (\"Kind\" = 'Charge' AND (\"Disposition\" = 'Pending' OR (\"Disposition\" = 'UnderReview' AND \"ReviewReason\" = 'WaitExpired')))) AND (\"ReviewReason\" IS DISTINCT FROM 'WaitExpired' OR \"WaitReason\" IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentTransactions_WaitReasonSet",
                table: "PaymentTransactions",
                sql: "\"WaitReason\" IN ('GatewayTimeMissing', 'HoldValidStockShort', 'PropertyInactive', 'RoomTypeInactive')");
        }

        // Down (the guard is hand-written; the constraint and column changes are generated): the table is locked first (ACCESS EXCLUSIVE, NOWAIT, so an open writer makes Down fail at once with 55P03) and held to the end of the migration
        // transaction, so no row can gain a wait reason or a new review reason between the check and the change. A wait reason, and a review reason the earlier schema cannot express, is the only durable trace of why Tx D has not applied
        // that money (ADR 0012, PR16J) and cannot be recovered once dropped, so Down refuses and changes nothing while any row carries one. Nothing is deleted or rewritten to make it pass.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"PaymentTransactions\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    kept_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO kept_count FROM "PaymentTransactions"
                    WHERE "WaitReason" IS NOT NULL
                       OR "ReviewReason" IN ('StopSell', 'CheckInPassed', 'InconsistentHold', 'SnapshotMismatch', 'PaidAtOutOfRange', 'WaitExpired');
                    IF kept_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddPaymentSettlementWaitReason: % payment transaction(s) carry a wait reason or a review reason that the earlier schema cannot express and dropping them would lose. Nothing was changed.', kept_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentTransactions_ReviewReasonSet",
                table: "PaymentTransactions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentTransactions_Wait",
                table: "PaymentTransactions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentTransactions_WaitReasonSet",
                table: "PaymentTransactions");

            migrationBuilder.DropColumn(
                name: "WaitReason",
                table: "PaymentTransactions");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentTransactions_ReviewReasonSet",
                table: "PaymentTransactions",
                sql: "\"ReviewReason\" IN ('AttemptTerminal', 'SecondCharge', 'Mismatch', 'UnknownReference', 'NoStockLate', 'OutsideWindow', 'RefundMismatch')");
        }
    }
}
