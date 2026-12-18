using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// BHA-CHECKOUT-001-PR17A4 durable checkout session. Two nullable columns on "PaymentAttempts" (the signed checkout link, 2048, and the 14-digit transaction date it was signed with) and one CHECK that they are both set or both null, with a session reference. Additive: no existing row
    /// changes and nothing is backfilled; no default, no rewrite (a nullable column without a default is a catalog-only change). Down drops the check and both columns, and with them any link and date stored since: a stored-link session loses what only it held.
    /// </summary>
    public partial class AddPaymentAttemptStoredCheckoutLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CheckoutTransactionDate",
                table: "PaymentAttempts",
                type: "character(14)",
                fixedLength: true,
                maxLength: 14,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CheckoutUrl",
                table: "PaymentAttempts",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentAttempts_StoredLink",
                table: "PaymentAttempts",
                sql: "(\"CheckoutUrl\" IS NULL) = (\"CheckoutTransactionDate\" IS NULL) AND (\"CheckoutUrl\" IS NULL OR (\"ProviderSessionRef\" IS NOT NULL AND btrim(\"CheckoutUrl\") <> '' AND \"CheckoutTransactionDate\" ~ '^[0-9]{4}(0[1-9]|1[0-2])(0[1-9]|[12][0-9]|3[01])([01][0-9]|2[0-3])[0-5][0-9][0-5][0-9]$'))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentAttempts_StoredLink",
                table: "PaymentAttempts");

            migrationBuilder.DropColumn(
                name: "CheckoutTransactionDate",
                table: "PaymentAttempts");

            migrationBuilder.DropColumn(
                name: "CheckoutUrl",
                table: "PaymentAttempts");
        }
    }
}
