using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;
using TheBha.Domain.Properties;
using TheBha.Infrastructure.Identity;

namespace TheBha.Infrastructure.Persistence.Configurations;

internal sealed class StaffRefundGrantConfiguration : IEntityTypeConfiguration<StaffRefundGrant>
{
    public void Configure(EntityTypeBuilder<StaffRefundGrant> builder)
    {
        builder.ToTable("StaffRefundGrants", table =>
        {
            table.HasCheckConstraint("CK_StaffRefundGrants_Action", "\"Action\" IN ('Approve', 'Execute')");
            table.HasCheckConstraint("CK_StaffRefundGrants_Revoked", "\"RevokedAtUtc\" IS NULL OR \"RevokedAtUtc\" >= \"GrantedAtUtc\"");
        });
        builder.HasKey(grant => grant.Id);
        builder.HasAlternateKey(grant => new { grant.Id, grant.StaffAccountId, grant.PropertyId, grant.Action });
        builder.Property(grant => grant.Action).HasMaxLength(10).IsRequired();
        builder.Property(grant => grant.GrantedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(grant => grant.RevokedAtUtc).HasColumnType("timestamp with time zone");
        builder.HasIndex(grant => new { grant.StaffAccountId, grant.PropertyId, grant.Action }).IsUnique().HasFilter("\"RevokedAtUtc\" IS NULL");
        builder.HasOne<StaffAccount>().WithMany().HasForeignKey(grant => grant.StaffAccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Property>().WithMany().HasForeignKey(grant => grant.PropertyId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>The binding of a request to its refund row and its Charge's attempt Property is checked by an insert trigger of the migration: no payment table is altered.</summary>
internal sealed class RefundRequestConfiguration : IEntityTypeConfiguration<RefundRequest>
{
    public void Configure(EntityTypeBuilder<RefundRequest> builder)
    {
        builder.ToTable("RefundRequests", table =>
        {
            table.HasCheckConstraint("CK_RefundRequests_Kinds", "\"RefundKind\" = 'Refund' AND \"ChargeKind\" = 'Charge'");
            table.HasCheckConstraint("CK_RefundRequests_Amount", "\"Amount\" > 0");
            table.HasCheckConstraint("CK_RefundRequests_Currency", "\"CurrencyCode\" = 'VND'");
            table.HasCheckConstraint("CK_RefundRequests_Reason", "btrim(\"Reason\") <> ''");
            table.HasCheckConstraint("CK_RefundRequests_Digest", $"\"ContentDigest\" ~ {PaymentSql.Hash}");
        });
        builder.HasKey(request => request.RefundId);
        builder.HasAlternateKey(request => new { request.RefundId, request.PropertyId, request.RequesterStaffId, request.ContentDigest });
        builder.Property(request => request.RefundKind).HasConversion<string>().HasMaxLength(10).IsRequired();
        builder.Property(request => request.ChargeKind).HasConversion<string>().HasMaxLength(10).IsRequired();
        builder.Property(request => request.Amount).HasColumnType("bigint");
        builder.Property(request => request.CurrencyCode).HasMaxLength(3).IsFixedLength().IsRequired();
        builder.Property(request => request.Reason).HasMaxLength(BookingFieldLimits.FolioReason).IsRequired();
        builder.Property(request => request.ContentDigest).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(request => request.CreatedAtUtc).HasColumnType("timestamp with time zone");
        builder.HasOne<PaymentTransaction>().WithMany()
            .HasForeignKey(request => new { request.RefundId, request.RefundKind })
            .HasPrincipalKey(transaction => new { transaction.Id, transaction.Kind })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PaymentTransaction>().WithMany()
            .HasForeignKey(request => new { request.ChargeId, request.ChargeKind })
            .HasPrincipalKey(transaction => new { transaction.Id, transaction.Kind })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Property>().WithMany().HasForeignKey(request => request.PropertyId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<StaffAccount>().WithMany().HasForeignKey(request => request.RequesterStaffId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class RefundApprovalConfiguration : IEntityTypeConfiguration<RefundApproval>
{
    public void Configure(EntityTypeBuilder<RefundApproval> builder)
    {
        builder.ToTable("RefundApprovals", table =>
        {
            table.HasCheckConstraint("CK_RefundApprovals_Approver", "\"ApproverStaffId\" <> \"RequesterStaffId\"");
            table.HasCheckConstraint("CK_RefundApprovals_Action", $"\"GrantAction\" = '{RefundApproval.ApproveAction}'");
            table.HasCheckConstraint("CK_RefundApprovals_Basis", "btrim(\"Basis\") <> ''");
        });
        builder.HasKey(approval => approval.RefundId); // at most one approval per request
        builder.Property(approval => approval.ContentDigest).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(approval => approval.GrantAction).HasMaxLength(10).IsRequired();
        builder.Property(approval => approval.Basis).HasMaxLength(BookingFieldLimits.FolioReason).IsRequired();
        builder.Property(approval => approval.ApprovedAtUtc).HasColumnType("timestamp with time zone");
        // Same request, Property, requester and exact digest; and a grant of this approver, Property and action. That the grant is still unrevoked is the store's check, under a row lock.
        builder.HasOne<RefundRequest>().WithMany()
            .HasForeignKey(approval => new { approval.RefundId, approval.PropertyId, approval.RequesterStaffId, approval.ContentDigest })
            .HasPrincipalKey(request => new { request.RefundId, request.PropertyId, request.RequesterStaffId, request.ContentDigest })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<StaffRefundGrant>().WithMany()
            .HasForeignKey(approval => new { approval.GrantId, approval.ApproverStaffId, approval.PropertyId, approval.GrantAction })
            .HasPrincipalKey(grant => new { grant.Id, grant.StaffAccountId, grant.PropertyId, grant.Action })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<StaffAccount>().WithMany().HasForeignKey(approval => approval.ApproverStaffId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>That the refund row is this Charge's Cancelled one, and that only <c>Cancel</c> closes an approved request, is checked by an insert trigger of the migration.</summary>
internal sealed class RefundCancellationConfiguration : IEntityTypeConfiguration<RefundCancellation>
{
    public void Configure(EntityTypeBuilder<RefundCancellation> builder)
    {
        builder.ToTable("RefundCancellations", table =>
        {
            table.HasCheckConstraint("CK_RefundCancellations_Action", "\"Action\" IN ('Withdraw', 'Reject', 'Cancel')");
            table.HasCheckConstraint("CK_RefundCancellations_Actor", "(\"Action\" = 'Withdraw') = (\"ActorStaffId\" = \"RequesterStaffId\")");
            table.HasCheckConstraint("CK_RefundCancellations_Grant",
                $"(\"Action\" = 'Withdraw') = (\"GrantId\" IS NULL) AND (\"GrantId\" IS NULL) = (\"GrantAction\" IS NULL) AND (\"GrantAction\" IS NULL OR \"GrantAction\" = '{RefundApproval.ApproveAction}')");
            table.HasCheckConstraint("CK_RefundCancellations_ReasonCode", $"\"ReasonCode\" ~ '{RefundCancellation.ReasonCodePattern}'");
            table.HasCheckConstraint("CK_RefundCancellations_Note", "btrim(\"Note\") <> ''");
        });
        builder.HasKey(cancellation => cancellation.RefundId); // at most one outcome per request
        builder.Property(cancellation => cancellation.ContentDigest).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(cancellation => cancellation.Action).HasConversion<string>().HasMaxLength(10).IsRequired();
        builder.Property(cancellation => cancellation.GrantAction).HasMaxLength(10);
        builder.Property(cancellation => cancellation.CancellationKey).HasMaxLength(PaymentFieldLimits.RefundRequestKey).IsRequired();
        builder.Property(cancellation => cancellation.ReasonCode).HasMaxLength(40).IsRequired();
        builder.Property(cancellation => cancellation.Note).HasMaxLength(BookingFieldLimits.FolioReason).IsRequired();
        builder.Property(cancellation => cancellation.CancelledAtUtc).HasColumnType("timestamp with time zone");
        builder.HasIndex(cancellation => cancellation.CancellationKey).IsUnique();
        builder.HasOne<RefundRequest>().WithMany()
            .HasForeignKey(cancellation => new { cancellation.RefundId, cancellation.PropertyId, cancellation.RequesterStaffId, cancellation.ContentDigest })
            .HasPrincipalKey(request => new { request.RefundId, request.PropertyId, request.RequesterStaffId, request.ContentDigest })
            .OnDelete(DeleteBehavior.Restrict);
        // A withdrawal has no grant; a rejection or cancellation names one of this actor, Property and action.
        builder.HasOne<StaffRefundGrant>().WithMany()
            .HasForeignKey(cancellation => new { cancellation.GrantId, cancellation.ActorStaffId, cancellation.PropertyId, cancellation.GrantAction })
            .HasPrincipalKey(grant => new { grant.Id, grant.StaffAccountId, grant.PropertyId, grant.Action })
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<StaffAccount>().WithMany().HasForeignKey(cancellation => cancellation.ActorStaffId).OnDelete(DeleteBehavior.Restrict);
    }
}
