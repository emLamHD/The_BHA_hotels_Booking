using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// BHA-CHECKOUT-001-PR17A8B merchant bound to an attempt. One nullable column on "PaymentAttempts" (an identifier, not a secret; 128 like the merchant on charge evidence) and one CHECK that a set value is not blank. Additive: no existing row changes and nothing is backfilled; no default, no
    /// rewrite (a nullable column without a default is a catalog-only change); Provider and every unique key are untouched. Down drops the check and the column, and with them every merchant bound since: an attempt then no longer says which merchant its link was issued for.
    /// </summary>
    public partial class AddPaymentAttemptProviderMerchant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProviderMerchant",
                table: "PaymentAttempts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentAttempts_ProviderMerchant",
                table: "PaymentAttempts",
                sql: "\"ProviderMerchant\" IS NULL OR btrim(\"ProviderMerchant\") <> ''");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentAttempts_ProviderMerchant",
                table: "PaymentAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderMerchant",
                table: "PaymentAttempts");
        }
    }
}
