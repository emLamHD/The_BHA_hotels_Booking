using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Domain.Payments;

/// <summary>
/// What was asked for one refund row and by whom. Written once with that row and never changed: a different amount, reason, Charge or Property is a new request (ADR 0012 A2.5 item 6).
/// <see cref="ContentDigest"/> identifies this content; it is never an approval, and <see cref="PaymentTransaction.Version"/> (which counts state changes) says nothing about it.
/// </summary>
public sealed class RefundRequest
{
    private RefundRequest()
    {
    }

    public RefundRequest(PaymentTransaction refund, Guid propertyId, Guid requesterStaffId, string reason, DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(refund);
        if (refund.Kind != PaymentTransactionKind.Refund)
        {
            throw new DomainException("A refund request belongs to a refund row.");
        }

        RefundId = refund.Id;
        RefundKind = PaymentTransactionKind.Refund;
        ChargeId = refund.OriginalTransactionId!.Value;
        ChargeKind = PaymentTransactionKind.Charge;
        PropertyId = DomainGuard.RequiredId(propertyId, nameof(propertyId));
        Amount = refund.Amount;
        CurrencyCode = refund.CurrencyCode;
        RequesterStaffId = DomainGuard.RequiredId(requesterStaffId, nameof(requesterStaffId));
        Reason = DomainGuard.Required(reason, nameof(reason), BookingFieldLimits.FolioReason);
        ContentDigest = Digest(ChargeId, PropertyId, Amount, RequesterStaffId, Reason);
        CreatedAtUtc = BookingGuard.RequireUtc(utcNow, nameof(utcNow));
    }

    public Guid RefundId { get; private set; }
    public PaymentTransactionKind RefundKind { get; private set; }
    public Guid ChargeId { get; private set; }
    public PaymentTransactionKind ChargeKind { get; private set; }
    public Guid PropertyId { get; private set; }
    public long Amount { get; private set; }
    public string CurrencyCode { get; private set; } = string.Empty;
    public string Reason { get; private set; } = string.Empty;
    public Guid RequesterStaffId { get; private set; }
    public string ContentDigest { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; private set; }

    /// <summary>SHA-256 (lower-case hex) of the versioned content, each field written as its UTF-8 byte count, ':' and the field, so no two field lists spell the same text.</summary>
    public static string Digest(Guid chargeId, Guid propertyId, long amount, Guid requesterStaffId, string reason)
    {
        var content = new StringBuilder();
        foreach (var field in new[]
                 {
                     "refund-request:v1", chargeId.ToString("D"), propertyId.ToString("D"), amount.ToString(CultureInfo.InvariantCulture), FolioEntry.Vnd,
                     requesterStaffId.ToString("D"), DomainGuard.Required(reason, nameof(reason), BookingFieldLimits.FolioReason)
                 })
        {
            content.Append(CultureInfo.InvariantCulture, $"{Encoding.UTF8.GetByteCount(field)}:{field}");
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content.ToString()))).ToLowerInvariant();
    }
}

/// <summary>The one approval of one <see cref="RefundRequest"/>, by someone other than its requester, under the Approve grant it names. Never changed; a later revocation of the grant leaves it as history.</summary>
public sealed class RefundApproval
{
    public const string ApproveAction = "Approve";

    private RefundApproval()
    {
    }

    public RefundApproval(RefundRequest request, Guid approverStaffId, Guid grantId, string basis, DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(request);
        ApproverStaffId = DomainGuard.RequiredId(approverStaffId, nameof(approverStaffId));
        if (approverStaffId == request.RequesterStaffId)
        {
            throw new DomainException("The requester of a refund cannot approve it.");
        }

        RefundId = request.RefundId;
        PropertyId = request.PropertyId;
        RequesterStaffId = request.RequesterStaffId;
        ContentDigest = request.ContentDigest;
        GrantId = DomainGuard.RequiredId(grantId, nameof(grantId));
        GrantAction = ApproveAction;
        Basis = NormalizeBasis(basis);
        ApprovedAtUtc = BookingGuard.RequireUtc(utcNow, nameof(utcNow));
    }

    public Guid RefundId { get; private set; }
    public Guid PropertyId { get; private set; }
    public Guid RequesterStaffId { get; private set; }
    public string ContentDigest { get; private set; } = string.Empty;
    public Guid ApproverStaffId { get; private set; }
    public Guid GrantId { get; private set; }
    public string GrantAction { get; private set; } = string.Empty;
    public string Basis { get; private set; } = string.Empty;
    public DateTimeOffset ApprovedAtUtc { get; private set; }

    public static string NormalizeBasis(string basis) => DomainGuard.Required(basis, nameof(basis), BookingFieldLimits.FolioReason);
}
