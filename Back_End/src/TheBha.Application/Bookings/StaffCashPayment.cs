using TheBha.Domain.Bookings;

namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR13B: the Properties where a Manager may record a cash payment, bound from <c>Booking:Folio:CashPaymentPropertyIds</c> (default empty = off everywhere). It is a second gate: the route also needs the
/// Property in <see cref="FolioPilotOptions"/> (<c>Booking:Folio:PropertyIds</c>). No Property id is committed; the real lists are the Owner's.
/// </summary>
public sealed class FolioCashPaymentPilotOptions
{
    public string[] CashPaymentPropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public FolioCashPaymentPilot Build() => new(PropertyAllowlist.Parse(CashPaymentPropertyIds, $"{FolioPilotOptions.SectionName}:CashPaymentPropertyIds"));
}

/// <summary>The validated, immutable form of <see cref="FolioCashPaymentPilotOptions"/>.</summary>
public sealed class FolioCashPaymentPilot(IReadOnlySet<Guid> propertyIds)
{
    public static FolioCashPaymentPilot Default { get; } = new(new HashSet<Guid>());

    public bool Allows(Guid propertyId) => propertyIds.Contains(propertyId);
}

/// <summary>
/// What a recorded cash payment answers, exactly these members: the Payment entry's id and whole-đồng <see cref="Amount"/> (an invariant integer STRING, as in the balance read), VND, and the server time it was stored. No balance
/// snapshot, posting key, Staff actor or guest data.
/// </summary>
public sealed record StaffCashPaymentReceiptDto(Guid ReservationId, Guid PaymentEntryId, string Amount, string CurrencyCode, DateTimeOffset RecordedAtUtc);

public enum StaffCashPaymentStatus
{
    /// <summary>A new Payment was appended.</summary>
    Recorded,

    /// <summary>The same key, Staff member and amount had already been recorded: the original receipt, nothing written.</summary>
    Replayed,

    /// <summary>A closed scope (inactive Property, no such Reservation here, a Hold-sourced one, a non-VND one): one answer, nothing disclosed.</summary>
    NotFound,

    /// <summary>The key was used for another amount or Staff member, or the booking or its folio does not allow a new payment; nothing was written.</summary>
    Conflict
}

public sealed record StaffCashPaymentResult(StaffCashPaymentStatus Status, StaffCashPaymentReceiptDto? Receipt, string? Error);

/// <summary>
/// The Staff cash-payment write. It runs in ONE READ COMMITTED transaction: the Reservation's transition lock (the one cancel, check-in, no-show and the arrival decision take), the row, then the folio lock as the leaf;
/// scope and booking state are re-read under them, then replay, then the balance, and only then the server clock and one Payment through <see cref="IFolioPosting"/>. Nothing is written for a replay or a refusal.
/// </summary>
public interface IStaffCashPaymentStore
{
    /// <summary>The cheap, lock-free scope test the route runs before the body is read: an active Property and a Direct VND Reservation of exactly that Property.</summary>
    Task<bool> InScopeAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken);

    Task<StaffCashPaymentResult> RecordAsync(Guid propertyId, Guid reservationId, Guid staffId, Guid idempotencyKey, long amount, CancellationToken cancellationToken);
}
