using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReservationCancellationPolicy : Migration
    {
        // BHA-CHECKOUT-001-PR10C. Additive: three nullable Reservations columns and two CHECKs (the per-booking cancellation cutoff, and who cancelled for the guest and why). Every existing row keeps NULLs, which is how a
        // booking with no snapshot and no Staff cancellation reads; nothing is backfilled and Status is untouched. Down: the table is locked first (ACCESS EXCLUSIVE ... NOWAIT, held to the end of the migration's
        // transaction) so the count sees the final state and an open writer makes Down fail at once (55P03). It then REFUSES while any row carries a cutoff or a Staff cancellation: dropping the columns would silently
        // change which cancellation rule a booking follows and destroy who cancelled it and why.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CancellationCutoffUtc",
                table: "Reservations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CancelledByStaffId",
                table: "Reservations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StaffCancellationReason",
                table: "Reservations",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Reservations_CancellationCutoff",
                table: "Reservations",
                sql: "\"CancellationCutoffUtc\" IS NULL OR \"Source\" = 'Direct'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Reservations_StaffCancellation",
                table: "Reservations",
                sql: "(\"CancelledByStaffId\" IS NULL AND \"StaffCancellationReason\" IS NULL) OR (\"CancelledByStaffId\" IS NOT NULL AND \"CancelledByStaffId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"StaffCancellationReason\" IS NOT NULL AND btrim(\"StaffCancellationReason\") <> '' AND \"Status\" = 'Cancelled' AND \"CancelledAtUtc\" IS NOT NULL AND \"NoShowAtUtc\" IS NULL AND \"CheckedInAtUtc\" IS NULL)");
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
                    SELECT COUNT(*) INTO kept_count FROM "Reservations" WHERE "CancellationCutoffUtc" IS NOT NULL OR "CancelledByStaffId" IS NOT NULL;
                    IF kept_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddReservationCancellationPolicy: % Reservation(s) carry a cancellation cutoff or a Staff cancellation; dropping the columns would change the rule they follow and destroy who cancelled and why. Clear them deliberately before downgrading.', kept_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_Reservations_CancellationCutoff",
                table: "Reservations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Reservations_StaffCancellation",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "CancellationCutoffUtc",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "CancelledByStaffId",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "StaffCancellationReason",
                table: "Reservations");
        }
    }
}
