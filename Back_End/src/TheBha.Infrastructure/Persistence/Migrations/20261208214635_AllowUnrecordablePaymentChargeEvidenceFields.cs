using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AllowUnrecordablePaymentChargeEvidenceFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentChargeEvidence_Review",
                table: "PaymentChargeEvidence");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentChargeEvidence_Text",
                table: "PaymentChargeEvidence");

            migrationBuilder.AlterColumn<string>(
                name: "ReportedMerchant",
                table: "PaymentChargeEvidence",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(128)",
                oldMaxLength: 128);

            migrationBuilder.AlterColumn<string>(
                name: "ReportedCurrency",
                table: "PaymentChargeEvidence",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentChargeEvidence_Review",
                table: "PaymentChargeEvidence",
                sql: "\"ReviewReasons\" >= 0 AND \"ReviewReasons\" <= 63");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentChargeEvidence_Text",
                table: "PaymentChargeEvidence",
                sql: "btrim(\"Provider\") <> '' AND btrim(\"ProviderTransactionId\") <> '' AND btrim(\"ProviderReference\") <> '' AND (\"ReportedCurrency\" IS NULL OR char_length(\"ReportedCurrency\") >= 1) AND (\"ReportedMerchant\" IS NULL OR char_length(\"ReportedMerchant\") >= 1)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentChargeEvidence_Unrecordable",
                table: "PaymentChargeEvidence",
                sql: "(\"ReportedCurrency\" IS NULL) = ((\"ReviewReasons\" & 16) <> 0) AND (\"ReportedMerchant\" IS NULL) = ((\"ReviewReasons\" & 32) <> 0)");
        }

        // Down (the guard is hand-written; the rest and the Designer are generated, except that no defaultValue is invented): the table is locked first (ACCESS EXCLUSIVE, NOWAIT, so an open writer makes Down fail at once with 55P03 and the check sees the final
        // state) and held to the end of the migration transaction. The old schema cannot represent a row whose currency or merchant is NULL, or whose review reasons carry the Unrecordable flags (16, 32): restoring NOT NULL would need a made-up value for what the provider
        // reported and dropping the flags would erase the only trace of the dropped value. So Down refuses and changes nothing while any such row exists. Nothing is deleted or rewritten to make it pass.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"PaymentChargeEvidence\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    unrepresentable_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO unrepresentable_count FROM "PaymentChargeEvidence"
                    WHERE "ReportedCurrency" IS NULL OR "ReportedMerchant" IS NULL OR ("ReviewReasons" & 48) <> 0 OR "ReviewReasons" > 15;
                    IF unrepresentable_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AllowUnrecordablePaymentChargeEvidenceFields: % payment charge evidence row(s) hold a dropped currency or merchant that the earlier schema cannot represent. Nothing was changed.', unrepresentable_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentChargeEvidence_Review",
                table: "PaymentChargeEvidence");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentChargeEvidence_Text",
                table: "PaymentChargeEvidence");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentChargeEvidence_Unrecordable",
                table: "PaymentChargeEvidence");

            migrationBuilder.AlterColumn<string>(
                name: "ReportedMerchant",
                table: "PaymentChargeEvidence",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(128)",
                oldMaxLength: 128,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "ReportedCurrency",
                table: "PaymentChargeEvidence",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16,
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentChargeEvidence_Review",
                table: "PaymentChargeEvidence",
                sql: "\"ReviewReasons\" >= 0 AND \"ReviewReasons\" <= 15");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentChargeEvidence_Text",
                table: "PaymentChargeEvidence",
                sql: "btrim(\"Provider\") <> '' AND btrim(\"ProviderTransactionId\") <> '' AND btrim(\"ProviderReference\") <> '' AND char_length(\"ReportedCurrency\") >= 1 AND char_length(\"ReportedMerchant\") >= 1");
        }
    }
}
