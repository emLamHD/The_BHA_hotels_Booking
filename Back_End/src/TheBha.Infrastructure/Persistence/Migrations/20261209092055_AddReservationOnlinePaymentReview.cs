using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReservationOnlinePaymentReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OnlinePaymentReviewRequiredAtUtc",
                table: "Reservations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Reservations_OnlinePaymentReview",
                table: "Reservations",
                sql: "\"OnlinePaymentReviewRequiredAtUtc\" IS NULL OR (\"Status\" = 'Cancelled' AND \"CancelledAtUtc\" IS NOT NULL AND \"OnlinePaymentReviewRequiredAtUtc\" = \"CancelledAtUtc\")");
        }

        // Down (the guard is hand-written; the DropCheckConstraint and DropColumn are generated): the table is locked first (ACCESS EXCLUSIVE, NOWAIT, so an open writer makes Down fail at once with 55P03) and held to the end of the
        // migration transaction. The mark is the only durable trace that a Staff cancellation or no-show left an online payment to be decided (ADR 0012 D12) and cannot be recovered once dropped, so Down refuses and changes nothing
        // while any reservation carries one. Nothing is deleted or rewritten to make it pass.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"Reservations\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    marked_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO marked_count FROM "Reservations" WHERE "OnlinePaymentReviewRequiredAtUtc" IS NOT NULL;
                    IF marked_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddReservationOnlinePaymentReview: % reservation(s) are marked as owing an online payment decision that dropping the column would lose. Nothing was changed.', marked_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_Reservations_OnlinePaymentReview",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "OnlinePaymentReviewRequiredAtUtc",
                table: "Reservations");
        }
    }
}
