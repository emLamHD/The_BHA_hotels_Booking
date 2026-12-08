using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentProviderEventSweepIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_PaymentProviderEvents_ReceivedAtUtc_Id_Received",
                table: "PaymentProviderEvents",
                columns: new[] { "ReceivedAtUtc", "Id" },
                filter: "\"ProcessingStatus\" = 'Received' AND \"SignatureValid\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PaymentProviderEvents_ReceivedAtUtc_Id_Received",
                table: "PaymentProviderEvents");
        }
    }
}
