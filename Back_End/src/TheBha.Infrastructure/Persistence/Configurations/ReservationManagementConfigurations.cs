using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TheBha.Domain.Bookings;
using TheBha.Infrastructure.Identity;

namespace TheBha.Infrastructure.Persistence.Configurations;

/// <summary>
/// BHA-CHECKOUT-001-PR06. A link or session row can only name a Reservation of its own Property (composite FK), carries only a hash, and a session belongs to exactly one consumed link (unique LinkId).
/// Nothing here can be deleted with its Reservation: a Reservation is never deleted, and Restrict keeps it that way.
/// </summary>
internal sealed class ReservationManagementLinkConfiguration : IEntityTypeConfiguration<ReservationManagementLink>
{
    public void Configure(EntityTypeBuilder<ReservationManagementLink> builder)
    {
        builder.ToTable("ReservationManagementLinks", table =>
        {
            table.HasCheckConstraint("CK_ReservationManagementLinks_Hash", "\"TokenHash\" ~ '^[0-9a-f]{64}$'");
            table.HasCheckConstraint(
                "CK_ReservationManagementLinks_Ids",
                "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"PropertyId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ReservationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
            table.HasCheckConstraint("CK_ReservationManagementLinks_Times", "\"ExpiresAtUtc\" > \"CreatedAtUtc\" AND (\"ConsumedAtUtc\" IS NULL OR \"ConsumedAtUtc\" >= \"CreatedAtUtc\")");
        });

        builder.HasKey(link => link.Id);
        builder.Property(link => link.TokenHash).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(link => link.CreatedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(link => link.ExpiresAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(link => link.ConsumedAtUtc).HasColumnType("timestamp with time zone");
        builder.HasIndex(link => link.TokenHash).IsUnique();
        builder.HasIndex(link => new { link.PropertyId, link.ReservationId });

        builder.HasOne<Reservation>()
            .WithMany()
            .HasForeignKey(link => new { link.PropertyId, link.ReservationId })
            .HasPrincipalKey(reservation => new { reservation.PropertyId, reservation.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ReservationManagementSessionConfiguration : IEntityTypeConfiguration<ReservationManagementSession>
{
    public void Configure(EntityTypeBuilder<ReservationManagementSession> builder)
    {
        builder.ToTable("ReservationManagementSessions", table =>
        {
            table.HasCheckConstraint("CK_ReservationManagementSessions_Hash", "\"SessionHash\" ~ '^[0-9a-f]{64}$'");
            table.HasCheckConstraint(
                "CK_ReservationManagementSessions_Ids",
                "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"PropertyId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ReservationId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"LinkId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
            table.HasCheckConstraint("CK_ReservationManagementSessions_Times", "\"ExpiresAtUtc\" > \"CreatedAtUtc\"");
        });

        builder.HasKey(session => session.Id);
        builder.Property(session => session.SessionHash).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(session => session.CreatedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(session => session.ExpiresAtUtc).HasColumnType("timestamp with time zone");
        builder.HasIndex(session => session.SessionHash).IsUnique();
        builder.HasIndex(session => session.LinkId).IsUnique();
        builder.HasIndex(session => new { session.PropertyId, session.ReservationId });

        builder.HasOne<ReservationManagementLink>()
            .WithMany()
            .HasForeignKey(session => session.LinkId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Reservation>()
            .WithMany()
            .HasForeignKey(session => new { session.PropertyId, session.ReservationId })
            .HasPrincipalKey(reservation => new { reservation.PropertyId, reservation.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ReservationArrivalEstimateConfiguration : IEntityTypeConfiguration<ReservationArrivalEstimate>
{
    public void Configure(EntityTypeBuilder<ReservationArrivalEstimate> builder)
    {
        builder.ToTable("ReservationArrivalEstimates", table =>
        {
            table.HasCheckConstraint(
                "CK_ReservationArrivalEstimates_Ids",
                "\"PropertyId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ReservationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
            table.HasCheckConstraint("CK_ReservationArrivalEstimates_TimeZone", "btrim(\"TimeZoneId\") <> ''");
        });

        builder.HasKey(estimate => estimate.ReservationId);
        builder.Property(estimate => estimate.ArrivalDate).HasColumnType("date");
        builder.Property(estimate => estimate.ArrivalTime).HasColumnType("time without time zone");
        builder.Property(estimate => estimate.TimeZoneId).HasMaxLength(100).IsRequired();
        builder.Property(estimate => estimate.UpdatedAtUtc).HasColumnType("timestamp with time zone");
        builder.HasIndex(estimate => new { estimate.PropertyId, estimate.ReservationId });

        builder.HasOne<Reservation>()
            .WithMany()
            .HasForeignKey(estimate => new { estimate.PropertyId, estimate.ReservationId })
            .HasPrincipalKey(reservation => new { reservation.PropertyId, reservation.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR12C: a received (Pending) early check-in or after-hours arrival request. It names a Reservation of its own Property (composite FK, Restrict), carries a known kind and the one status this slice has,
/// a whole-minute wall time with its zone, and an instant after the one it was submitted at. At most one Pending request of each kind per reservation is the database's own rule (partial unique index).
/// PR12E: a terminal row (Approved / Declined) is only ever an after-hours request with its Staff actor (FK, Restrict) and decision time before the requested instant; an Approved one also keeps the deadline it set (never before that instant).
/// </summary>
internal sealed class ReservationArrivalRequestConfiguration : IEntityTypeConfiguration<ReservationArrivalRequest>
{
    public void Configure(EntityTypeBuilder<ReservationArrivalRequest> builder)
    {
        builder.ToTable("ReservationArrivalRequests", table =>
        {
            table.HasCheckConstraint(
                "CK_ReservationArrivalRequests_Ids",
                "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"PropertyId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ReservationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
            table.HasCheckConstraint("CK_ReservationArrivalRequests_Kind", "\"Kind\" IN ('EarlyCheckIn', 'AfterHoursArrival')");
            table.HasCheckConstraint("CK_ReservationArrivalRequests_Status", "\"Status\" IN ('Pending', 'Approved', 'Declined')");
            table.HasCheckConstraint(
                "CK_ReservationArrivalRequests_Decision",
                "(\"Status\" = 'Pending' AND \"DecidedByStaffId\" IS NULL AND \"DecidedAtUtc\" IS NULL AND \"ApprovedNoShowDeadlineUtc\" IS NULL) OR " +
                "(\"Status\" IN ('Approved', 'Declined') AND \"Kind\" = 'AfterHoursArrival' AND \"DecidedByStaffId\" IS NOT NULL AND \"DecidedByStaffId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND " +
                "\"DecidedAtUtc\" IS NOT NULL AND \"DecidedAtUtc\" >= \"SubmittedAtUtc\" AND \"DecidedAtUtc\" < \"ArrivalAtUtc\" AND " +
                "((\"Status\" = 'Approved' AND \"ApprovedNoShowDeadlineUtc\" IS NOT NULL AND \"ApprovedNoShowDeadlineUtc\" >= \"ArrivalAtUtc\") OR " +
                "(\"Status\" = 'Declined' AND \"ApprovedNoShowDeadlineUtc\" IS NULL)))");
            table.HasCheckConstraint("CK_ReservationArrivalRequests_TimeZone", "btrim(\"TimeZoneId\") <> ''");
            table.HasCheckConstraint("CK_ReservationArrivalRequests_WholeMinute", "date_part('second', \"ArrivalTime\") = 0");
            table.HasCheckConstraint("CK_ReservationArrivalRequests_Times", "\"ArrivalAtUtc\" > \"SubmittedAtUtc\"");
        });

        builder.HasKey(request => request.Id);
        builder.Property(request => request.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(request => request.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(request => request.ArrivalDate).HasColumnType("date");
        builder.Property(request => request.ArrivalTime).HasColumnType("time without time zone");
        builder.Property(request => request.TimeZoneId).HasMaxLength(100).IsRequired();
        builder.Property(request => request.ArrivalAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(request => request.SubmittedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(request => request.DecidedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(request => request.ApprovedNoShowDeadlineUtc).HasColumnType("timestamp with time zone");
        builder.HasIndex(request => new { request.ReservationId, request.Kind }).IsUnique().HasFilter("\"Status\" = 'Pending'");
        builder.HasIndex(request => new { request.PropertyId, request.ReservationId });

        builder.HasOne<Reservation>()
            .WithMany()
            .HasForeignKey(request => new { request.PropertyId, request.ReservationId })
            .HasPrincipalKey(reservation => new { reservation.PropertyId, reservation.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<StaffAccount>()
            .WithMany()
            .HasForeignKey(request => request.DecidedByStaffId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
