using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TheBha.Domain.Notifications;
using TheBha.Domain.Properties;

namespace TheBha.Infrastructure.Persistence.Configurations;

/// <summary>
/// BHA-CHECKOUT-001-PR11F: which source event belongs to which digest. The source id is the primary key (one digest per source, enforced by the database); both composite foreign keys point at the outbox event's own
/// (PropertyId, Id) alternate key, so the source, the digest and the row itself are always of one Property. Restrict on both: no outbox event with a member can be deleted.
/// </summary>
internal sealed class NoShowReminderDigestMemberConfiguration : IEntityTypeConfiguration<NoShowReminderDigestMember>
{
    private const string NoUuid = "'00000000-0000-0000-0000-000000000000'::uuid";

    public void Configure(EntityTypeBuilder<NoShowReminderDigestMember> builder)
    {
        builder.ToTable("NoShowReminderDigestMembers", table =>
        {
            table.HasCheckConstraint("CK_NoShowReminderDigestMembers_Ids", $"\"SourceEventId\" <> {NoUuid} AND \"DigestEventId\" <> {NoUuid} AND \"PropertyId\" <> {NoUuid} AND \"ReservationId\" <> {NoUuid}");
            table.HasCheckConstraint("CK_NoShowReminderDigestMembers_Distinct", "\"SourceEventId\" <> \"DigestEventId\"");
        });

        builder.HasKey(row => row.SourceEventId);
        builder.Property(row => row.DeadlineUtc).HasColumnType("timestamp with time zone");
        builder.Property(row => row.CreatedAtUtc).HasColumnType("timestamp with time zone");

        builder.HasOne<EmailOutboxEvent>().WithMany().HasForeignKey(row => new { row.PropertyId, row.SourceEventId }).HasPrincipalKey(row => new { row.PropertyId, row.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<EmailOutboxEvent>().WithMany().HasForeignKey(row => new { row.PropertyId, row.DigestEventId }).HasPrincipalKey(row => new { row.PropertyId, row.Id }).OnDelete(DeleteBehavior.Restrict);
    }
}
