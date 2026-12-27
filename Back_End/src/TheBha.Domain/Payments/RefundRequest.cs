using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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

public enum RefundCancellationAction
{
    Withdraw,
    Reject,
    Cancel
}

/// <summary>
/// How one <see cref="RefundRequest"/> was closed before anything was started for it: withdrawn by its requester, or rejected (unapproved) or cancelled (approved) by someone else under the Approve grant it names.
/// At most one per request, written with the refund row's move to Cancelled and never changed. The request and any approval stay as they were.
/// </summary>
public sealed class RefundCancellation
{
    public const string ReasonCodePattern = "^[A-Z][A-Z0-9_]{0,39}$";

    private RefundCancellation()
    {
    }

    public RefundCancellation(RefundRequest request, RefundCancellationAction action, Guid actorStaffId, Guid? grantId, string cancellationKey, string reasonCode, string note, DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(request);
        ActorStaffId = DomainGuard.RequiredId(actorStaffId, nameof(actorStaffId));
        var withdraw = action == RefundCancellationAction.Withdraw;
        if (!Enum.IsDefined(action) || withdraw != (actorStaffId == request.RequesterStaffId))
        {
            throw new DomainException("Only the requester withdraws a refund request, and only someone else rejects or cancels it.");
        }

        if (withdraw == grantId.HasValue)
        {
            throw new DomainException("A rejection or cancellation names its Approve grant; a withdrawal names none.");
        }

        RefundId = request.RefundId;
        ChargeId = request.ChargeId;
        PropertyId = request.PropertyId;
        RequesterStaffId = request.RequesterStaffId;
        ContentDigest = request.ContentDigest;
        Action = action;
        GrantId = grantId is { } grant ? DomainGuard.RequiredId(grant, nameof(grantId)) : null;
        GrantAction = withdraw ? null : RefundApproval.ApproveAction;
        CancellationKey = DomainGuard.Required(cancellationKey, nameof(cancellationKey), PaymentFieldLimits.RefundRequestKey);
        ReasonCode = RequireReasonCode(reasonCode);
        Note = NormalizeNote(note);
        CancelledAtUtc = BookingGuard.RequireUtc(utcNow, nameof(utcNow));
    }

    public Guid RefundId { get; private set; }
    public Guid ChargeId { get; private set; }
    public Guid PropertyId { get; private set; }
    public Guid RequesterStaffId { get; private set; }
    public string ContentDigest { get; private set; } = string.Empty;
    public RefundCancellationAction Action { get; private set; }
    public Guid ActorStaffId { get; private set; }
    public Guid? GrantId { get; private set; }
    public string? GrantAction { get; private set; }
    public string CancellationKey { get; private set; } = string.Empty;
    public string ReasonCode { get; private set; } = string.Empty;
    public string Note { get; private set; } = string.Empty;
    public DateTimeOffset CancelledAtUtc { get; private set; }

    /// <summary>Taken exactly as given. <c>\z</c>, not <c>$</c>: in .NET <c>$</c> also matches before a final line break.</summary>
    public static string RequireReasonCode(string reasonCode) =>
        reasonCode is not null && Regex.IsMatch(reasonCode, @"\A[A-Z][A-Z0-9_]{0,39}\z")
            ? reasonCode
            : throw new DomainException("reasonCode must be 1 to 40 of A-Z, 0-9 and _, starting with a letter.");

    public static string NormalizeNote(string note) => DomainGuard.Required(note, nameof(note), BookingFieldLimits.FolioReason);
}
