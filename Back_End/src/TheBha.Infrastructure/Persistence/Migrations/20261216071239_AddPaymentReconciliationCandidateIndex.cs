using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// BHA-CHECKOUT-001 reconciliation candidate index. One partial B-tree on ("ExpiresAtUtc", "Id") over the five statuses the candidate reader selects; additive, no data change. Operations: a plain CREATE INDEX in the migration's own transaction (not CONCURRENTLY, so
    /// no INVALID index can be left behind: a failure rolls the index and the history row back together and the same command can simply be run again). It takes a SHARE lock on "PaymentAttempts", so writers to that table wait while the index is built (about 0.3 s per million
    /// rows on the isolated PostgreSQL 18.3 measured for this change); apply it with the same care as any migration on a table taking live writes. Down drops exactly this index.
    /// </summary>
    public partial class AddPaymentReconciliationCandidateIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_ExpiresAtUtc_Id_Candidates",
                table: "PaymentAttempts",
                columns: new[] { "ExpiresAtUtc", "Id" },
                filter: "\"Status\" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PaymentAttempts_ExpiresAtUtc_Id_Candidates",
                table: "PaymentAttempts");
        }
    }
}
