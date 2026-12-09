using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentChargeEvidenceProviderPaidAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ProviderPaidAtUtc",
                table: "PaymentChargeEvidence",
                type: "timestamp with time zone",
                nullable: true);
        }

        // Down (the guard is hand-written; the DropColumn is generated): the table is locked first (ACCESS EXCLUSIVE, NOWAIT, so an open writer makes Down fail at once with 55P03) and held to the end of the migration transaction. A stored ProviderPaidAtUtc is the
        // only trace of the moment the provider said it collected the money (S2 §4.8) and cannot be recovered once dropped, so Down refuses and changes nothing while any row carries one. Nothing is deleted or rewritten to make it pass.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"PaymentChargeEvidence\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    stored_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO stored_count FROM "PaymentChargeEvidence" WHERE "ProviderPaidAtUtc" IS NOT NULL;
                    IF stored_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddPaymentChargeEvidenceProviderPaidAt: % payment charge evidence row(s) hold a provider paid-at that dropping the column would lose. Nothing was changed.', stored_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropColumn(
                name: "ProviderPaidAtUtc",
                table: "PaymentChargeEvidence");
        }
    }
}
