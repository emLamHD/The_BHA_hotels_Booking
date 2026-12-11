using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>
/// What a trusted caller has decided for one attempt (S2 §4.5 row C2). A raw web notification, a failed child transaction, a timeout, a missing answer or the attempt's own TTL never decides this: the caller does, and its authority and the mapping from a gateway
/// result are the integration work item's, not this contract's.
/// </summary>
public enum PaymentAttemptTerminationIntent
{
    /// <summary>The attempt ends as <see cref="PaymentAttemptStatus.Failed"/> (edges <c>Initiated → Failed</c> and <c>AwaitingPayment → Failed</c>).</summary>
    Failure,

    /// <summary>The attempt ends as <see cref="PaymentAttemptStatus.Cancelled"/> (edge <c>AwaitingPayment → Cancelled</c> only).</summary>
    Cancellation
}

public enum PaymentAttemptTerminationStatus
{
    NotFound,

    /// <summary>The attempt is now Failed or Cancelled and its Hold, if it was still Active, is Cancelled: one save, one commit.</summary>
    Applied,

    /// <summary>The attempt already had this terminal status: nothing was written.</summary>
    Replayed,

    /// <summary>The persisted status has no edge to the requested terminal: a different terminal, <c>Initiated → Cancelled</c>, Expired, Confirmed, NeedsReview. Nothing was written and an earlier decision is never changed. <see cref="PaymentAttemptTerminationResult.AttemptStatus"/> has the stored status.</summary>
    StatusNotAllowed,

    /// <summary>Money is already recorded for the attempt (a mark on the attempt, a Charge, or stored Paid evidence, evidence-only included): the attempt is left as it is, for Capture, Triage and Tx D to settle. Nothing was written and nothing was judged.</summary>
    PaidEvidencePresent,

    /// <summary>The Hold is missing, Confirmed or does not match the attempt: <see cref="PaymentAttemptTerminationResult.HoldIssue"/> says which. Nothing was written.</summary>
    InconsistentHold,

    /// <summary>The clock, read after the last lock, is earlier than the attempt's last update: nothing was written.</summary>
    ClockBehindStoredRow
}

/// <param name="AttemptStatus">The status the attempt has after the call (the stored one when nothing was written); null only for <see cref="PaymentAttemptTerminationStatus.NotFound"/>.</param>
/// <param name="HoldReleased">This call cancelled an Active Hold. False for a Hold that was already Cancelled and left as it was.</param>
public sealed record PaymentAttemptTerminationResult(
    PaymentAttemptTerminationStatus Status,
    PaymentAttemptStatus? AttemptStatus = null,
    PaymentHoldDataIssue? HoldIssue = null,
    bool HoldReleased = false);

/// <summary>
/// BHA-CHECKOUT-001-PR16L, Tx C2: ends an attempt as Failed or Cancelled and releases its internal Hold in ONE READ COMMITTED transaction (S2 §4.5 row C2; ADR 0012 D5.4). Nothing registers it at runtime; only tests call it.
/// Edges: <c>Initiated → Failed</c>, <c>AwaitingPayment → Failed</c>, <c>AwaitingPayment → Cancelled</c>, read from the persisted status under the lock and never from the clock: the TTL alone ends nothing, and a valid command still applies after <c>ExpiresAtUtc</c>.
/// Money that arrives afterwards is <c>AttemptTerminal</c> (refund-only), outside the 168-hour window too. No order, folio, Charge, refund, outbox row or Calendar event is written.
/// </summary>
public interface IPaymentAttemptTerminationStore
{
    Task<PaymentAttemptTerminationResult> TerminateAsync(Guid attemptId, PaymentAttemptTerminationIntent intent, CancellationToken cancellationToken);
}
