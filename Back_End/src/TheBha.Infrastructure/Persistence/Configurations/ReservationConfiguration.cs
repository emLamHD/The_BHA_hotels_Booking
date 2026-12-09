using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TheBha.Domain.Bookings;
using TheBha.Domain.Properties;
using TheBha.Infrastructure.Identity;

namespace TheBha.Infrastructure.Persistence.Configurations;

internal sealed class ReservationConfiguration : IEntityTypeConfiguration<Reservation>
{
    public void Configure(EntityTypeBuilder<Reservation> builder)
    {
        builder.ToTable("Reservations", table =>
        {
            table.HasCheckConstraint(
                "CK_Reservations_Ids",
                "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND " +
                "\"SourceHoldId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND " +
                "\"PropertyId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND " +
                "(\"CustomerAccountId\" IS NULL OR \"CustomerAccountId\" <> " +
                "'00000000-0000-0000-0000-000000000000'::uuid)");
            table.HasCheckConstraint(
                "CK_Reservations_Source",
                "(\"Source\" = 'Hold' AND \"SourceHoldId\" IS NOT NULL) OR " +
                "(\"Source\" = 'Direct' AND \"SourceHoldId\" IS NULL)");
            table.HasCheckConstraint(
                "CK_Reservations_ConfirmationNumber",
                "\"ConfirmationNumber\" ~ '^[A-Z0-9-]+$'");
            table.HasCheckConstraint(
                "CK_Reservations_Contact",
                "btrim(\"FullName\") <> '' AND btrim(\"Email\") <> '' AND btrim(\"Phone\") <> ''");
            table.HasCheckConstraint(
                "CK_Reservations_Stay",
                "\"CheckIn\" < \"CheckOut\"");
            table.HasCheckConstraint(
                "CK_Reservations_Occupancy",
                "\"Adults\" >= 1 AND \"Children\" >= 0");
            table.HasCheckConstraint(
                "CK_Reservations_Currency",
                "\"CurrencyCode\" ~ '^[A-Z]{3}$'");
            table.HasCheckConstraint(
                "CK_Reservations_TotalAmount",
                "\"TotalAmount\" > 0");
            table.HasCheckConstraint(
                "CK_Reservations_Status",
                "\"Status\" IN ('Confirmed', 'Cancelled')");
            table.HasCheckConstraint(
                "CK_Reservations_Hash",
                "\"GuestAccessTokenHash\" IS NULL OR " +
                "\"GuestAccessTokenHash\" ~ '^[0-9a-f]{64}$'");
            table.HasCheckConstraint(
                "CK_Reservations_Ownership",
                "(\"CustomerAccountId\" IS NOT NULL AND \"GuestAccessTokenHash\" IS NULL) OR " +
                "(\"CustomerAccountId\" IS NULL AND \"GuestAccessTokenHash\" IS NOT NULL)");
            table.HasCheckConstraint(
                "CK_Reservations_Cancellation",
                "(\"Status\" = 'Confirmed' AND \"CancelledAtUtc\" IS NULL AND " +
                "\"CancellationReason\" IS NULL) OR " +
                "(\"Status\" = 'Cancelled' AND \"CancelledAtUtc\" IS NOT NULL AND " +
                "\"CancelledAtUtc\" >= \"ConfirmedAtUtc\" AND " +
                "\"CancellationReason\" IS NOT NULL AND btrim(\"CancellationReason\") <> '')");
            // PR10A: check-in is operational data beside the commercial status (which stays Confirmed). Both columns or neither; never on a cancelled row.
            table.HasCheckConstraint(
                "CK_Reservations_CheckIn",
                "(\"CheckedInAtUtc\" IS NULL AND \"CheckedInByStaffId\" IS NULL) OR " +
                "(\"CheckedInAtUtc\" IS NOT NULL AND \"CheckedInByStaffId\" IS NOT NULL AND " +
                "\"CheckedInByStaffId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"Status\" = 'Confirmed')");
            // PR10B: a no-show is a Cancelled row (the commercial status set is unchanged) whose four no-show columns are set together, at or after the deadline that applied, and never on a checked-in row.
            table.HasCheckConstraint(
                "CK_Reservations_NoShow",
                "(\"NoShowAtUtc\" IS NULL AND \"NoShowByStaffId\" IS NULL AND \"NoShowReason\" IS NULL AND \"NoShowDeadlineUtc\" IS NULL) OR " +
                "(\"NoShowAtUtc\" IS NOT NULL AND \"NoShowByStaffId\" IS NOT NULL AND " +
                "\"NoShowByStaffId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND " +
                "\"NoShowReason\" IS NOT NULL AND btrim(\"NoShowReason\") <> '' AND \"NoShowDeadlineUtc\" IS NOT NULL AND " +
                "\"NoShowAtUtc\" >= \"NoShowDeadlineUtc\" AND \"Status\" = 'Cancelled' AND \"CancelledAtUtc\" = \"NoShowAtUtc\" AND \"CheckedInAtUtc\" IS NULL)");
            // PR10C: a cancellation cutoff is only ever saved on a Direct Reservation (a Hold-sourced one keeps the check-in date rule); a booking has no cutoff or a cutoff that was already past when it was booked.
            table.HasCheckConstraint("CK_Reservations_CancellationCutoff", "\"CancellationCutoffUtc\" IS NULL OR \"Source\" = 'Direct'");
            // PR10C: a Staff cancellation is a Cancelled row whose actor and internal reason are set together; it is never a no-show or a check-in.
            table.HasCheckConstraint(
                "CK_Reservations_StaffCancellation",
                "(\"CancelledByStaffId\" IS NULL AND \"StaffCancellationReason\" IS NULL) OR " +
                "(\"CancelledByStaffId\" IS NOT NULL AND \"CancelledByStaffId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND " +
                "\"StaffCancellationReason\" IS NOT NULL AND btrim(\"StaffCancellationReason\") <> '' AND \"Status\" = 'Cancelled' AND \"CancelledAtUtc\" IS NOT NULL AND " +
                "\"NoShowAtUtc\" IS NULL AND \"CheckedInAtUtc\" IS NULL)");
            // PR16I (ADR 0012 D12): the "online payment needs handling" mark exists only on a Cancelled row and is exactly the instant it was cancelled.
            table.HasCheckConstraint(
                "CK_Reservations_OnlinePaymentReview",
                "\"OnlinePaymentReviewRequiredAtUtc\" IS NULL OR " +
                "(\"Status\" = 'Cancelled' AND \"CancelledAtUtc\" IS NOT NULL AND \"OnlinePaymentReviewRequiredAtUtc\" = \"CancelledAtUtc\")");
        });

        builder.HasKey(reservation => reservation.Id);
        builder.HasAlternateKey(reservation => new { reservation.PropertyId, reservation.Id });
        builder.Property(reservation => reservation.ConfirmationNumber)
            .HasMaxLength(BookingFieldLimits.ConfirmationNumber)
            .IsRequired();
        builder.Property(reservation => reservation.FullName)
            .HasMaxLength(BookingFieldLimits.FullName)
            .IsRequired();
        builder.Property(reservation => reservation.Email)
            .HasMaxLength(BookingFieldLimits.Email)
            .IsRequired();
        builder.Property(reservation => reservation.Phone)
            .HasMaxLength(BookingFieldLimits.Phone)
            .IsRequired();
        builder.Property(reservation => reservation.CheckIn).HasColumnType("date");
        builder.Property(reservation => reservation.CheckOut).HasColumnType("date");
        builder.Property(reservation => reservation.CurrencyCode)
            .HasMaxLength(3)
            .IsRequired();
        builder.Property(reservation => reservation.TotalAmount).HasPrecision(18, 2);
        // Every row that predates PR01, and any writer that omits the column, is a Hold row.
        builder.Property(reservation => reservation.Source)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasDefaultValue(ReservationSource.Hold)
            .IsRequired();
        builder.Property(reservation => reservation.Status)
            .HasConversion<string>()
            .HasMaxLength(20)
            .IsRequired();
        builder.Property(reservation => reservation.ConfirmedAtUtc)
            .HasColumnType("timestamp with time zone");
        builder.Property(reservation => reservation.CancelledAtUtc)
            .HasColumnType("timestamp with time zone");
        builder.Property(reservation => reservation.CheckedInAtUtc)
            .HasColumnType("timestamp with time zone");
        builder.Property(reservation => reservation.CancellationReason)
            .HasMaxLength(BookingFieldLimits.CancellationReason);
        builder.Property(reservation => reservation.NoShowAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(reservation => reservation.NoShowDeadlineUtc).HasColumnType("timestamp with time zone");
        builder.Property(reservation => reservation.ArrivalDeadlineExtendedUntilUtc).HasColumnType("timestamp with time zone");
        builder.Property(reservation => reservation.NoShowReason).HasMaxLength(BookingFieldLimits.NoShowReason);
        builder.Property(reservation => reservation.CancellationCutoffUtc).HasColumnType("timestamp with time zone");
        builder.Property(reservation => reservation.StaffCancellationReason).HasMaxLength(BookingFieldLimits.CancellationReason);
        builder.Property(reservation => reservation.OnlinePaymentReviewRequiredAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(reservation => reservation.GuestAccessTokenHash)
            .HasMaxLength(BookingFieldLimits.Sha256Hash)
            .IsFixedLength();

        builder.HasIndex(reservation => reservation.SourceHoldId).IsUnique();
        builder.HasIndex(reservation => reservation.ConfirmationNumber).IsUnique();
        builder.HasIndex(reservation => reservation.CustomerAccountId);

        builder.HasOne<InventoryHold>()
            .WithOne()
            .HasForeignKey<Reservation>(reservation => new
            {
                reservation.PropertyId,
                reservation.SourceHoldId
            })
            .HasPrincipalKey<InventoryHold>(hold => new { hold.PropertyId, hold.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Property>()
            .WithMany()
            .HasForeignKey(reservation => reservation.PropertyId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<CustomerAccount>()
            .WithMany()
            .HasForeignKey(reservation => reservation.CustomerAccountId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(reservation => reservation.Units)
            .WithOne()
            .HasPrincipalKey(reservation => new { reservation.PropertyId, reservation.Id })
            .HasForeignKey(unit => new { unit.PropertyId, unit.ReservationId })
            .OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(reservation => reservation.Units)
            .UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}
