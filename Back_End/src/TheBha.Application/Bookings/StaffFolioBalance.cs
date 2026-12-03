using System.ComponentModel.DataAnnotations;
using TheBha.Domain.Bookings;

namespace TheBha.Application.Bookings;

/// <summary>
/// BHA-CHECKOUT-001-PR13A: the Properties whose Staff (Managers) may read a Reservation's folio balance, bound from <c>Booking:Folio:PropertyIds</c> (default empty = off everywhere). Plain configuration, like
/// <see cref="ArrivalsPilotOptions"/>; no Property id is committed. The real list is the Owner's.
/// </summary>
public sealed class FolioPilotOptions
{
    public const string SectionName = "Booking:Folio";

    public string[] PropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public FolioPilot Build() => new(PropertyAllowlist.Parse(PropertyIds, $"{SectionName}:PropertyIds"));
}

/// <summary>The validated, immutable form of <see cref="FolioPilotOptions"/>.</summary>
public sealed class FolioPilot(IReadOnlySet<Guid> propertyIds)
{
    public static FolioPilot Default { get; } = new(new HashSet<Guid>());

    public bool Allows(Guid propertyId) => propertyIds.Contains(propertyId);
}

/// <summary>
/// The Staff answer for <c>GET …/reservations/{id}/folio/balance</c>: exactly these members. The three amounts are whole-đồng integers as invariant decimal STRINGS (a JSON number would lose precision above 2^53 in
/// JavaScript), keeping a zero and a negative sign as the ledger has them; all three are <c>null</c> when <see cref="LedgerState"/> is <c>NotRecorded</c> (no RoomCharge: nothing is known about what is owed or paid).
/// No entries, gateway fee, posting key, actor, guest data or payment method is part of it.
/// </summary>
public sealed record StaffFolioBalanceDto(
    Guid ReservationId,
    [property: Required] string CurrencyCode,
    LedgerState LedgerState,
    string? ReceivableAmount,
    string? CollectedAmount,
    string? BalanceDueAmount);

/// <summary>Only <c>Found</c> and <c>NotFound</c>: a closed scope (inactive Property, no such Reservation here, a Hold-sourced one, a non-VND one) is one and the same answer.</summary>
public enum StaffFolioBalanceStatus
{
    Found,
    NotFound
}

public sealed record StaffFolioBalanceResult(StaffFolioBalanceStatus Status, StaffFolioBalanceDto? Balance);

/// <summary>Read only: it writes nothing, takes no lock and sends no hint. The balance is whatever <see cref="IFolioReader"/> derives from the ledger; the booking's status or price never decides it.</summary>
public interface IStaffFolioBalanceQuery
{
    Task<StaffFolioBalanceResult> GetAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken);
}
