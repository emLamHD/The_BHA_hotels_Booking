namespace TheBha.Application.Payments;

/// <param name="PropertyId">The Property the caller is acting in. Never stored from here: the store resolves the charge's own Property through its attempt and requires the two to be equal.</param>
/// <param name="RequestKey">A non-empty GUID in lower-case "D" form, kept by the caller across retries: a new key is a new request and reserves again.</param>
public sealed record CreateRefundRequest(Guid PropertyId, Guid ChargeId, Guid RequesterStaffId, string RequestKey, long Amount, string Reason);

public sealed record ApproveRefundRequest(Guid PropertyId, Guid RefundId, Guid ApproverStaffId, string Basis);

public enum CreateRefundRequestStatus
{
    Created,
    Replayed,
    Forbidden,
    NotFound,
    KeyConflict,
    NotRefundable
}

public enum ApproveRefundRequestStatus
{
    Approved,
    AlreadyApproved,
    Forbidden,
    NotFound,
    SelfApproval,
    NotRequested,
    ContentMismatch
}

/// <param name="RefundId">Set only for <see cref="CreateRefundRequestStatus.Created"/> and <see cref="CreateRefundRequestStatus.Replayed"/>: a refusal discloses nothing.</param>
public sealed record CreateRefundRequestResult(CreateRefundRequestStatus Status, Guid? RefundId = null);

/// <summary>
/// The internal refund steps of ADR 0012 Amendment 2 that write no money movement: request (reserves part of the charge) and approve (records a decision). No caller, route or registration exists. Input is trusted to carry the Staff identity
/// of an authenticated session; malformed input throws a <c>DomainException</c> before anything is read.
/// </summary>
public interface IRefundRequestStore
{
    Task<CreateRefundRequestResult> CreateRefundRequestAsync(CreateRefundRequest command, CancellationToken cancellationToken);

    Task<ApproveRefundRequestStatus> ApproveRefundRequestAsync(ApproveRefundRequest command, CancellationToken cancellationToken);
}
