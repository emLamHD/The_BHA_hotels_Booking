using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheBha.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddNoShowReminderDigest : Migration
    {
        // BHA-CHECKOUT-001-PR11F. Additive: one new table, NoShowReminderDigestMembers (a source event of the no-show review reminder belongs to at most one digest event: the source id is the primary key). Nothing existing is
        // altered or backfilled; the composite foreign keys point at the outbox event's existing (PropertyId, Id) alternate key. Down: the tables are locked first, in this order and held to the end of the migration's transaction
        // (the members table, then the outbox events, both NOWAIT, so an open writer makes Down fail at once with 55P03 and the counts see the final state). It then REFUSES while any member row exists or any digest outbox event
        // exists: dropping the table would erase which sources a digest gathered, and a source gathered into a digest could then be gathered again. Nothing is deleted to make Down pass.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NoShowReminderDigestMembers",
                columns: table => new
                {
                    SourceEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    DigestEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReservationId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeadlineUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NoShowReminderDigestMembers", x => x.SourceEventId);
                    table.CheckConstraint("CK_NoShowReminderDigestMembers_Distinct", "\"SourceEventId\" <> \"DigestEventId\"");
                    table.CheckConstraint("CK_NoShowReminderDigestMembers_Ids", "\"SourceEventId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"DigestEventId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"PropertyId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ReservationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.ForeignKey(
                        name: "FK_NoShowReminderDigestMembers_EmailOutboxEvents_PropertyId_Di~",
                        columns: x => new { x.PropertyId, x.DigestEventId },
                        principalTable: "EmailOutboxEvents",
                        principalColumns: new[] { "PropertyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_NoShowReminderDigestMembers_EmailOutboxEvents_PropertyId_So~",
                        columns: x => new { x.PropertyId, x.SourceEventId },
                        principalTable: "EmailOutboxEvents",
                        principalColumns: new[] { "PropertyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NoShowReminderDigestMembers_PropertyId_DigestEventId",
                table: "NoShowReminderDigestMembers",
                columns: new[] { "PropertyId", "DigestEventId" });

            migrationBuilder.CreateIndex(
                name: "IX_NoShowReminderDigestMembers_PropertyId_SourceEventId",
                table: "NoShowReminderDigestMembers",
                columns: new[] { "PropertyId", "SourceEventId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"NoShowReminderDigestMembers\" IN ACCESS EXCLUSIVE MODE NOWAIT;");
            migrationBuilder.Sql("LOCK TABLE \"EmailOutboxEvents\" IN SHARE ROW EXCLUSIVE MODE NOWAIT;");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    member_count bigint;
                    digest_count bigint;
                BEGIN
                    SELECT COUNT(*) INTO member_count FROM "NoShowReminderDigestMembers";
                    SELECT COUNT(*) INTO digest_count FROM "EmailOutboxEvents" WHERE "EventType" = 'ReservationNoShowReviewDigest';
                    IF member_count > 0 OR digest_count > 0 THEN
                        RAISE EXCEPTION 'Cannot downgrade AddNoShowReminderDigest: % digest membership row(s) and % digest outbox event(s) exist; dropping the table would erase which sources each digest gathered and let them be gathered again. Resolve them deliberately before downgrading.', member_count, digest_count;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "NoShowReminderDigestMembers");
        }
    }
}
