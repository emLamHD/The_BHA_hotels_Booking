using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReservationCheckIn : Migration
    {
        // BHA-CHECKOUT-001-PR10A. Additive: two nullable columns and one CHECK on Reservations. Every existing row keeps NULL/NULL, which is how a Reservation that predates check-in is marked "not checked in";
        // nothing is backfilled and Status is untouched. Down: the table is locked first (ACCESS EXCLUSIVE ... NOWAIT, held to the end of the migration's transaction) so the count sees the final state and an open
        // writer makes Down fail at once (55P03). It then REFUSES while any row is checked in: the column is the only record of who admitted a guest and when, and dropping it would destroy that history.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CheckedInAtUtc",
                table: "Reservations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CheckedInByStaffId",
                table: "Reservations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Reservations_CheckIn",
                table: "Reservations",
                sql: "(\"CheckedInAtUtc\" IS NULL AND \"CheckedInByStaffId\" IS NULL) OR (\"CheckedInAtUtc\" IS NOT NULL AND \"CheckedInByStaffId\" IS NOT NULL AND \"CheckedInByStaffId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"Status\" = 'Confirmed')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"Reservations\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    checked_in_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO checked_in_count FROM "Reservations" WHERE "CheckedInAtUtc" IS NOT NULL;
                    IF checked_in_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddReservationCheckIn: % checked-in Reservation(s) exist; dropping the columns would destroy who admitted the guest and when. Clear them deliberately before downgrading.', checked_in_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_Reservations_CheckIn",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "CheckedInAtUtc",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "CheckedInByStaffId",
                table: "Reservations");
        }
    }
}
