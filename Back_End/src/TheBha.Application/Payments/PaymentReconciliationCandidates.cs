using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>A candidate's place in the read order <c>(ExpiresAtUtc, AttemptId)</c>.</summary>
public sealed record PaymentReconciliationCandidateKey(DateTimeOffset ExpiresAtUtc, Guid AttemptId);

/// <summary>
/// What a later lookup needs to find an attempt and ask its provider about the reference stored on it, and nothing more. <see cref="Status"/> is the status stored when the page was read: a snapshot, never a decision. It carries no money and no claim that the attempt
/// is still in the window or still unsettled.
/// </summary>
public sealed record PaymentReconciliationCandidate(Guid AttemptId, string Provider, string ProviderReference, PaymentAttemptStatus Status, DateTimeOffset ExpiresAtUtc)
{
    public PaymentReconciliationCandidateKey Key => new(ExpiresAtUtc, AttemptId);
}

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation, first part (S2 §4.6 item 3 iii, ADR 0012 D5.3): reads, a page at a time, the attempts whose STORED status is <c>Initiated</c>, <c>AwaitingPayment</c>, <c>Expired</c>, <c>Cancelled</c> or <c>Failed</c> and that are inside the active-lookup window, whether or not a webhook or an inbox
/// row exists. The window is <c>ExpiresAtUtc &lt;= asOfUtc &lt; ExpiresAtUtc + 168 h</c> on the expiry stored on the attempt (an instant at or after the end is out). An <c>Initiated</c> or <c>AwaitingPayment</c> attempt is a candidate only from its expiry on, still stored as it is: nothing marks it <c>Expired</c>, a lookup before the expiry is a later slice. Each call returns only when its read is finished (no connection, transaction or lock stays open). Reading writes nothing, moves no status and calls no provider.
/// </summary>
public interface IPaymentReconciliationCandidateReader
{
    /// <summary>The most candidates one page may hold. A page asks for 1 to this many.</summary>
    const int MaxPageSize = 100;

    /// <summary>
    /// At most <paramref name="limit"/> candidates with a key greater than <paramref name="after"/> (from the start when null), oldest expiry first, ties broken by the attempt id in PostgreSQL's own uuid order. <paramref name="asOfUtc"/> is the caller's: keep the SAME
    /// value for every page of one pass. A pass over data that does not change reaches every candidate exactly once; data that changes between pages is not promised a snapshot, and a later consumer must check the attempt again before it asks a provider.
    /// </summary>
    Task<IReadOnlyList<PaymentReconciliationCandidate>> ReadAsync(DateTimeOffset asOfUtc, PaymentReconciliationCandidateKey? after, int limit, CancellationToken cancellationToken);

    /// <summary>The attempt as it is stored now, whatever its status and expiry, or null when it is gone: what a consumer reads again before it asks a provider about a candidate. One finished read.</summary>
    Task<PaymentReconciliationCandidate?> FindAsync(Guid attemptId, CancellationToken cancellationToken);
}
