using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// BHA-CHECKOUT-001-PR17A9-2 triage store of authentic IPN callbacks that did not match an attempt's merchant. Additive: one new table with its own primary key and one unique index (Provider, ProviderEventId); no foreign key, no existing table, row, index or constraint changes, and nothing is backfilled.
    /// Down drops the table, and with it EVERY observation kept since: the only trace of those callbacks is deleted, and it cannot be rebuilt (the raw query is never stored). Do not run Down on a database whose observations are still needed for triage.
    /// </summary>
    public partial class AddPaymentIpnObservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentIpnObservations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProviderEventId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PayloadHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    ProviderReference = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TmnCode = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AmountVnd = table.Column<long>(type: "bigint", nullable: false),
                    ResponseCode = table.Column<string>(type: "character(2)", fixedLength: true, maxLength: 2, nullable: false),
                    TransactionStatus = table.Column<string>(type: "character(2)", fixedLength: true, maxLength: 2, nullable: false),
                    TransactionNo = table.Column<string>(type: "character varying(15)", maxLength: 15, nullable: false),
                    PayDate = table.Column<string>(type: "character(14)", fixedLength: true, maxLength: 14, nullable: true),
                    Relation = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentIpnObservations", x => x.Id);
                    table.CheckConstraint("CK_PaymentIpnObservations_Fields", "\"AmountVnd\" > 0 AND \"ResponseCode\" ~ '^[0-9]{2}$' AND \"TransactionStatus\" ~ '^[0-9]{2}$' AND \"TransactionNo\" ~ '^[0-9]{1,15}$' AND (\"PayDate\" IS NULL OR \"PayDate\" ~ '^[0-9]{14}$')");
                    table.CheckConstraint("CK_PaymentIpnObservations_Ids", "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.CheckConstraint("CK_PaymentIpnObservations_Relation", "\"Relation\" IN ('NoAttempt', 'MerchantNotBound', 'MerchantMismatch')");
                    table.CheckConstraint("CK_PaymentIpnObservations_Text", "btrim(\"Provider\") <> '' AND \"PayloadHash\" ~ '^[0-9a-f]{64}$' AND \"ProviderEventId\" = 'ipn1:' || \"PayloadHash\" AND \"ProviderReference\" <> '' AND \"ProviderReference\" = btrim(\"ProviderReference\") AND \"TmnCode\" ~ '^[A-Za-z0-9]+$'");
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentIpnObservations_Provider_ProviderEventId",
                table: "PaymentIpnObservations",
                columns: new[] { "Provider", "ProviderEventId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaymentIpnObservations");
        }
    }
}
