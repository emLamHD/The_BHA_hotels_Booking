using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <param name="PropertyId">The Property the caller is acting in. Never stored from here: the store resolves the charge's own Property through its attempt and requires the two to be equal.</param>
/// <param name="RequestKey">A non-empty GUID in lower-case "D" form, kept by the caller across retries: a new key is a new request and reserves again.</param>
public sealed record CreateRefundRequest(Guid PropertyId, Guid ChargeId, Guid RequesterStaffId, string RequestKey, long Amount, string Reason);

public sealed record ApproveRefundRequest(Guid PropertyId, Guid RefundId, Guid ApproverStaffId, string Basis);

/// <param name="PropertyId">As for <see cref="CreateRefundRequest"/>.</param>
/// <param name="CancellationKey">A non-empty GUID in lower-case "D" form, kept by the caller across retries.</param>
/// <param name="ReasonCode">Must match <see cref="RefundCancellation.ReasonCodePattern"/> exactly; there is no reason catalog yet.</param>
/// <param name="Note">Required, at most 500 characters once trimmed.</param>
public sealed record CancelRefundRequest(Guid PropertyId, Guid RefundId, Guid ActorStaffId, RefundCancellationAction Action, string CancellationKey, string ReasonCode, string Note);

public enum CancelRefundRequestStatus
{
    Cancelled,
    Replayed,
    Forbidden,
    NotFound,
    KeyConflict,
    SelfDisposition,
    AlreadyCancelled,
    NotCancellable,
    AlreadyApproved,
    NotApproved,
    ContentMismatch,
    ReserveMismatch
}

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

    /// <summary>
    /// Closes a request nothing has been started for and releases its reserve, once: <c>Withdraw</c> (unapproved) by its requester while an active Manager; <c>Reject</c> (unapproved) or <c>Cancel</c> (approved) by someone else under an Approve grant.
    /// The identical command, with the right still held, returns <c>Replayed</c> and writes nothing. If the outcome of a commit is unknown, send the identical command again: it reads the stored outcome under the same locks before it writes anything.
    /// A refusal writes nothing. A future step that starts a refund must take these locks, require <c>Requested</c> and commit before it dispatches; any start record it adds must be checked here too.
    /// </summary>
    Task<CancelRefundRequestStatus> CancelRefundRequestAsync(CancelRefundRequest command, CancellationToken cancellationToken);
}
