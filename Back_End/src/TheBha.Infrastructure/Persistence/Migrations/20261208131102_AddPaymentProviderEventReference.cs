using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentProviderEventReference : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProviderReference",
                table: "PaymentProviderEvents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentProviderEvents_Reference",
                table: "PaymentProviderEvents",
                sql: "\"ProviderReference\" IS NULL OR (\"ProviderReference\" <> '' AND \"ProviderReference\" = btrim(\"ProviderReference\"))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The lock is taken first and held to the end of the migration transaction, so no notification can be recorded between the check and the DROP COLUMN. A row without a reference loses nothing.
            migrationBuilder.Sql("LOCK TABLE \"PaymentProviderEvents\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    reference_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO reference_count FROM "PaymentProviderEvents" WHERE "ProviderReference" IS NOT NULL;
                    IF reference_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddPaymentProviderEventReference: % provider event(s) hold a recorded provider reference; dropping the column would erase it. Nothing was changed.', reference_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentProviderEvents_Reference",
                table: "PaymentProviderEvents");

            migrationBuilder.DropColumn(
                name: "ProviderReference",
                table: "PaymentProviderEvents");
        }
    }
}
