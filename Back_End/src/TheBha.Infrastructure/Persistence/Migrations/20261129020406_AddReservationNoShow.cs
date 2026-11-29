using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReservationNoShow : Migration
    {
        // BHA-CHECKOUT-001-PR10B. Additive: five nullable columns and one CHECK on Reservations (the no-show audit and the approved arrival deadline PR12 will write). Every existing row keeps NULLs, which is how a
        // Reservation that was never a no-show reads; nothing is backfilled and Status is untouched. Down: the table is locked first (ACCESS EXCLUSIVE ... NOWAIT, held to the end of the migration's transaction) so
        // the count sees the final state and an open writer makes Down fail at once (55P03). It then REFUSES while any row carries a no-show or an approved deadline: those columns are the only record of who ended
        // the booking, why and by which deadline.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ArrivalDeadlineExtendedUntilUtc",
                table: "Reservations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NoShowAtUtc",
                table: "Reservations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "NoShowByStaffId",
                table: "Reservations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NoShowDeadlineUtc",
                table: "Reservations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NoShowReason",
                table: "Reservations",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Reservations_NoShow",
                table: "Reservations",
                sql: "(\"NoShowAtUtc\" IS NULL AND \"NoShowByStaffId\" IS NULL AND \"NoShowReason\" IS NULL AND \"NoShowDeadlineUtc\" IS NULL) OR (\"NoShowAtUtc\" IS NOT NULL AND \"NoShowByStaffId\" IS NOT NULL AND \"NoShowByStaffId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"NoShowReason\" IS NOT NULL AND btrim(\"NoShowReason\") <> '' AND \"NoShowDeadlineUtc\" IS NOT NULL AND \"NoShowAtUtc\" >= \"NoShowDeadlineUtc\" AND \"Status\" = 'Cancelled' AND \"CancelledAtUtc\" = \"NoShowAtUtc\" AND \"CheckedInAtUtc\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"Reservations\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    kept_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO kept_count FROM "Reservations" WHERE "NoShowAtUtc" IS NOT NULL OR "ArrivalDeadlineExtendedUntilUtc" IS NOT NULL;
                    IF kept_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddReservationNoShow: % Reservation(s) carry a no-show or an approved arrival deadline; dropping the columns would destroy who ended the booking, why, and the deadline that applied. Clear them deliberately before downgrading.', kept_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_Reservations_NoShow",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "ArrivalDeadlineExtendedUntilUtc",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "NoShowAtUtc",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "NoShowByStaffId",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "NoShowDeadlineUtc",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "NoShowReason",
                table: "Reservations");
        }
    }
}
