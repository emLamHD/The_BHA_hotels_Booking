using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>
/// BHA-CHECKOUT-001-PR17: the Properties whose Managers may read the payment exception queue, bound from <c>Booking:PaymentExceptionQueue:PropertyIds</c> (default empty = off everywhere). Its own list, independent of
/// <c>Booking:Folio:*</c> and <c>Booking:OnlinePayment:*</c>; no Property id is committed. The real list is the Owner's.
/// </summary>
public sealed class PaymentExceptionQueuePilotOptions
{
    public const string SectionName = "Booking:PaymentExceptionQueue";

    public string[] PropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens and never opens the route.</summary>
    public PaymentExceptionQueuePilot Build() => new(Bookings.PropertyAllowlist.Parse(PropertyIds, $"{SectionName}:PropertyIds"));
}

/// <summary>The validated, immutable form of <see cref="PaymentExceptionQueuePilotOptions"/>.</summary>
public sealed class PaymentExceptionQueuePilot(IReadOnlySet<Guid> propertyIds)
{
    public bool Allows(Guid propertyId) => propertyIds.Contains(propertyId);
}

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
/// and calls no provider. Its one caller is the Admin GET behind <c>PaymentExceptionQueueRead</c>, which checks the Manager and the Property before it asks.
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
