using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddArrivalRequestDecisions : Migration
    {
        // BHA-CHECKOUT-001-PR12E. Additive: three nullable columns on ReservationArrivalRequests (the deciding Staff member, when, and the no-show deadline an approval set), the Status check widened to Approved/Declined, a shape check
        // that ties them together and an FK to StaffAccounts. Every existing row is Pending, keeps its values and satisfies the new check; the Pending partial unique index is untouched.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ReservationArrivalRequests_Status",
                table: "ReservationArrivalRequests");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ApprovedNoShowDeadlineUtc",
                table: "ReservationArrivalRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DecidedAtUtc",
                table: "ReservationArrivalRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DecidedByStaffId",
                table: "ReservationArrivalRequests",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReservationArrivalRequests_DecidedByStaffId",
                table: "ReservationArrivalRequests",
                column: "DecidedByStaffId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReservationArrivalRequests_Decision",
                table: "ReservationArrivalRequests",
                sql: "(\"Status\" = 'Pending' AND \"DecidedByStaffId\" IS NULL AND \"DecidedAtUtc\" IS NULL AND \"ApprovedNoShowDeadlineUtc\" IS NULL) OR (\"Status\" IN ('Approved', 'Declined') AND \"Kind\" = 'AfterHoursArrival' AND \"DecidedByStaffId\" IS NOT NULL AND \"DecidedByStaffId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"DecidedAtUtc\" IS NOT NULL AND \"DecidedAtUtc\" >= \"SubmittedAtUtc\" AND \"DecidedAtUtc\" < \"ArrivalAtUtc\" AND ((\"Status\" = 'Approved' AND \"ApprovedNoShowDeadlineUtc\" IS NOT NULL AND \"ApprovedNoShowDeadlineUtc\" >= \"ArrivalAtUtc\") OR (\"Status\" = 'Declined' AND \"ApprovedNoShowDeadlineUtc\" IS NULL)))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReservationArrivalRequests_Status",
                table: "ReservationArrivalRequests",
                sql: "\"Status\" IN ('Pending', 'Approved', 'Declined')");

            migrationBuilder.AddForeignKey(
                name: "FK_ReservationArrivalRequests_StaffAccounts_DecidedByStaffId",
                table: "ReservationArrivalRequests",
                column: "DecidedByStaffId",
                principalTable: "StaffAccounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        // Down (hand-written; Up and the Designer are generated): the table is locked first (ACCESS EXCLUSIVE, NOWAIT, so an open writer makes Down fail at once with 55P03 and the count sees the final state), then Down REFUSES
        // while any row is decided or carries a decision column: dropping them would erase who decided, when, and the deadline an approval set. Pending rows are kept as they are. Nothing is deleted to make Down pass.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"ReservationArrivalRequests\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    decided_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO decided_count FROM "ReservationArrivalRequests"
                    WHERE "Status" <> 'Pending' OR "DecidedByStaffId" IS NOT NULL OR "DecidedAtUtc" IS NOT NULL OR "ApprovedNoShowDeadlineUtc" IS NOT NULL;
                    IF decided_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddArrivalRequestDecisions: % arrival request(s) carry a decision; dropping the columns would erase who decided, when, and the no-show deadline an approval set. Nothing is deleted to make this pass.', decided_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_ReservationArrivalRequests_StaffAccounts_DecidedByStaffId",
                table: "ReservationArrivalRequests");

            migrationBuilder.DropIndex(
                name: "IX_ReservationArrivalRequests_DecidedByStaffId",
                table: "ReservationArrivalRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReservationArrivalRequests_Decision",
                table: "ReservationArrivalRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReservationArrivalRequests_Status",
                table: "ReservationArrivalRequests");

            migrationBuilder.DropColumn(
                name: "ApprovedNoShowDeadlineUtc",
                table: "ReservationArrivalRequests");

            migrationBuilder.DropColumn(
                name: "DecidedAtUtc",
                table: "ReservationArrivalRequests");

            migrationBuilder.DropColumn(
                name: "DecidedByStaffId",
                table: "ReservationArrivalRequests");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReservationArrivalRequests_Status",
                table: "ReservationArrivalRequests",
                sql: "\"Status\" IN ('Pending')");
        }
    }
}
