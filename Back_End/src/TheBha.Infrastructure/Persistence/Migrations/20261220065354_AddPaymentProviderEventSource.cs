using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// BHA-CHECKOUT-001-PR17A9-5 source of an inbox row. One nullable column on "PaymentProviderEvents" and one CHECK that a set value is one the application grants (today only 'VnpayAuthenticatedIpn'). Additive: no existing row changes and nothing is backfilled from provider, event id, hash or status; no default,
    /// no rewrite (a nullable column without a default is a catalog-only change); (Provider, ProviderEventId) and every other index are untouched. Down drops the check and the column, and with them the source of every row stored since: those rows are then indistinguishable from rows of any other path, and Up again does not give it back.
    /// </summary>
    public partial class AddPaymentProviderEventSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "PaymentProviderEvents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentProviderEvents_Source",
                table: "PaymentProviderEvents",
                sql: "\"Source\" IS NULL OR \"Source\" IN ('VnpayAuthenticatedIpn')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentProviderEvents_Source",
                table: "PaymentProviderEvents");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "PaymentProviderEvents");
        }
    }
}
