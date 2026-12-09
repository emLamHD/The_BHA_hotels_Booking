using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentChargeEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentChargeEvidence",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProviderTransactionId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ProviderReference = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReportedAmount = table.Column<long>(type: "bigint", nullable: false),
                    ReportedCurrency = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ReportedMerchant = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ReviewReasons = table.Column<int>(type: "integer", nullable: false),
                    FirstObservedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConflictObservedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentChargeEvidence", x => x.Id);
                    table.CheckConstraint("CK_PaymentChargeEvidence_Ids", "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.CheckConstraint("CK_PaymentChargeEvidence_Review", "\"ReviewReasons\" >= 0 AND \"ReviewReasons\" <= 15");
                    table.CheckConstraint("CK_PaymentChargeEvidence_Text", "btrim(\"Provider\") <> '' AND btrim(\"ProviderTransactionId\") <> '' AND btrim(\"ProviderReference\") <> '' AND char_length(\"ReportedCurrency\") >= 1 AND char_length(\"ReportedMerchant\") >= 1");
                    table.CheckConstraint("CK_PaymentChargeEvidence_Times", "\"ConflictObservedAtUtc\" IS NULL OR \"ConflictObservedAtUtc\" >= \"FirstObservedAtUtc\"");
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentChargeEvidence_Provider_ProviderTransactionId",
                table: "PaymentChargeEvidence",
                columns: new[] { "Provider", "ProviderTransactionId" },
                unique: true);
        }

        // Down (hand-written; Up and the Designer are generated): the table is locked first (ACCESS EXCLUSIVE, NOWAIT, so an open writer makes Down fail at once with 55P03 and the count sees the final state) and held to the end of the migration transaction, so no row
        // can be written between the check and the DROP. While any row exists, dropping the table would erase the first-detection time and what the provider reported about money, so Down refuses and changes nothing. Nothing is deleted to make it pass.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"PaymentChargeEvidence\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    evidence_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO evidence_count FROM "PaymentChargeEvidence";
                    IF evidence_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddPaymentChargeEvidence: % payment charge evidence row(s) exist; dropping the table would erase what the provider reported and when it was first observed. Nothing was changed.', evidence_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "PaymentChargeEvidence");
        }
    }
}
