using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>
/// One Charge of a Property that needs a person (BHA-CHECKOUT-001 PR17 P1A). Internal ids and what tells the two kinds apart, nothing else: <see cref="Disposition"/> is <c>UnderReview</c> with the stored
/// <see cref="ReviewReason"/>, or <c>Pending</c> with <see cref="EvidenceConflictMarked"/> true (the Charge itself was not changed: the mark is on its evidence). Not a classification and not a decision.
/// </summary>
public sealed record PaymentExceptionItem(Guid ChargeId, Guid AttemptId, PaymentDisposition Disposition, PaymentReviewReason? ReviewReason, bool EvidenceConflictMarked);

/// <summary><see cref="HasMore"/> is about the Charges of the same Property only.</summary>
public sealed record PaymentExceptionPage(IReadOnlyList<PaymentExceptionItem> Items, bool HasMore);

/// <summary>
/// A read of the Charges of ONE Property that wait for a person: those under review, and those still Pending whose evidence carries a conflict mark. A Charge reaches its Property only through its attempt
/// (<c>AttemptId</c> to <c>PropertyId</c>); a Charge with no attempt, a Charge of another Property and a transaction that has evidence but no Charge are never returned, counted or hinted at. It writes nothing
/// and calls no provider. Nothing registers it and no route calls it: a test is its only caller.
/// </summary>
public interface IPaymentExceptionQueueReader
{
    /// <summary>The most items one page may hold.</summary>
    const int MaxPageSize = 100;

    /// <summary>
    /// The first <paramref name="limit"/> items of the Property, oldest Charge first (creation time never changes, ties broken by the Charge id in PostgreSQL's own uuid order). Refuses an empty
    /// <paramref name="propertyId"/> and a <paramref name="limit"/> outside 1 to <see cref="MaxPageSize"/> before any query is made.
    /// </summary>
    Task<PaymentExceptionPage> ReadFirstPageAsync(Guid propertyId, int limit, CancellationToken cancellationToken);
}
