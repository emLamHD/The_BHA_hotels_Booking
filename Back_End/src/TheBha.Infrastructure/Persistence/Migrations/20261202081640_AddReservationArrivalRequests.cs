using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReservationArrivalRequests : Migration
    {
        // BHA-CHECKOUT-001-PR12C. Additive: one new table, ReservationArrivalRequests (a guest's early check-in or after-hours arrival request, received and Pending). No existing table, row or column is altered or backfilled;
        // the composite foreign key points at the Reservations (PropertyId, Id) alternate key that already exists, and at most one Pending request of each kind per reservation is the partial unique index.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReservationArrivalRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReservationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ArrivalDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ArrivalTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    TimeZoneId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ArrivalAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SubmittedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReservationArrivalRequests", x => x.Id);
                    table.CheckConstraint("CK_ReservationArrivalRequests_Ids", "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"PropertyId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ReservationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.CheckConstraint("CK_ReservationArrivalRequests_Kind", "\"Kind\" IN ('EarlyCheckIn', 'AfterHoursArrival')");
                    table.CheckConstraint("CK_ReservationArrivalRequests_Status", "\"Status\" IN ('Pending')");
                    table.CheckConstraint("CK_ReservationArrivalRequests_Times", "\"ArrivalAtUtc\" > \"SubmittedAtUtc\"");
                    table.CheckConstraint("CK_ReservationArrivalRequests_TimeZone", "btrim(\"TimeZoneId\") <> ''");
                    table.CheckConstraint("CK_ReservationArrivalRequests_WholeMinute", "date_part('second', \"ArrivalTime\") = 0");
                    table.ForeignKey(
                        name: "FK_ReservationArrivalRequests_Reservations_PropertyId_Reservat~",
                        columns: x => new { x.PropertyId, x.ReservationId },
                        principalTable: "Reservations",
                        principalColumns: new[] { "PropertyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReservationArrivalRequests_PropertyId_ReservationId",
                table: "ReservationArrivalRequests",
                columns: new[] { "PropertyId", "ReservationId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReservationArrivalRequests_ReservationId_Kind",
                table: "ReservationArrivalRequests",
                columns: new[] { "ReservationId", "Kind" },
                unique: true,
                filter: "\"Status\" = 'Pending'");
        }

        // Down (hand-written; Up and the Designer are generated): the table is locked first (ACCESS EXCLUSIVE, NOWAIT, so an open writer makes Down fail at once with 55P03 and the count sees the final state), then Down
        // REFUSES while any request row exists: dropping the table would erase requests guests made and nobody has handled yet. Nothing is deleted to make Down pass; on an empty table it just drops it.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"ReservationArrivalRequests\" IN ACCESS EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    request_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO request_count FROM "ReservationArrivalRequests";
                    IF request_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddReservationArrivalRequests: % arrival request row(s) exist; dropping the table would erase requests guests made. Nothing is deleted to make this pass.', request_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "ReservationArrivalRequests");
        }
    }
}
