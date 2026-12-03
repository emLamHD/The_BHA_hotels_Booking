using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR13B (contract on <see cref="IStaffCashPaymentStore"/>). Lock order, as every Direct transition and the folio writer have it: the Reservation's transition lock, the Reservation row, then
/// <see cref="BookingAdvisoryLockKeys.ForReservationFolio"/> as the leaf; no booking lock is taken after it and no unit, room or inventory lock at all. Under them, in this order: scope and booking state, an entry with this
/// key (replay or conflict, before any condition for a NEW payment), the folio balance, the server clock, one append. <see cref="IFolioPosting"/> joins this transaction and re-takes the (re-entrant) folio lock.
/// </summary>
internal sealed class StaffCashPaymentStore(TheBhaDbContext dbContext, TimeProvider timeProvider, IFolioReader reader, IFolioPosting posting) : IStaffCashPaymentStore
{
    private const string Locked =
        """
        SELECT "Status", "NoShowAtUtc", "Source", "SourceHoldId", "CurrencyCode"
        FROM "Reservations" WHERE "Id" = {0} AND "PropertyId" = {1} FOR NO KEY UPDATE
        """;

    public async Task<bool> InScopeAsync(Guid propertyId, Guid reservationId, CancellationToken cancellationToken) =>
        await dbContext.Properties.AsNoTracking().AnyAsync(property => property.Id == propertyId && property.IsActive, cancellationToken) &&
        await dbContext.Reservations.AsNoTracking().AnyAsync(
            reservation => reservation.PropertyId == propertyId && reservation.Id == reservationId && reservation.Source == ReservationSource.Direct &&
                           reservation.SourceHoldId == null && reservation.CurrencyCode == FolioEntry.Vnd,
            cancellationToken);

    public async Task<StaffCashPaymentResult> RecordAsync(Guid propertyId, Guid reservationId, Guid staffId, Guid idempotencyKey, long amount, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Only to know that the transition lock is the Direct one; every decision is re-made under the locks. Scoped by Property, so nobody waits on another Property's Reservation.
        if (!await InScopeAsync(propertyId, reservationId, cancellationToken))
        {
            return await EndAsync(transaction, StaffCashPaymentStatus.NotFound, null, null, cancellationToken);
        }

        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForReservationTransition(reservationId), cancellationToken);
        var row = await dbContext.Database.SqlQueryRaw<StateRow>(Locked, reservationId, propertyId).SingleOrDefaultAsync(cancellationToken);
        if (row is not { Source: nameof(ReservationSource.Direct), SourceHoldId: null, CurrencyCode: FolioEntry.Vnd } ||
            !await dbContext.Properties.AsNoTracking().AnyAsync(property => property.Id == propertyId && property.IsActive, cancellationToken))
        {
            return await EndAsync(transaction, StaffCashPaymentStatus.NotFound, null, null, cancellationToken);
        }

        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForReservationFolio(reservationId), cancellationToken);

        // Before every condition for a new payment: a retry after a lost answer must get its receipt, whatever the balance or the booking has become since.
        var postingKey = $"staff:cash:{idempotencyKey:D}";
        var existing = await dbContext.FolioEntries.AsNoTracking().SingleOrDefaultAsync(entry => entry.ReservationId == reservationId && entry.PostingKey == postingKey, cancellationToken);
        if (existing is not null)
        {
            return existing.Kind == FolioEntryKind.Payment && existing.ActorKind == FolioActorKind.Staff && existing.ActorStaffId == staffId && existing.Amount == amount
                ? await EndAsync(transaction, StaffCashPaymentStatus.Replayed, Receipt(existing), null, cancellationToken)
                : await EndAsync(transaction, StaffCashPaymentStatus.Conflict, null, "The Idempotency-Key was already used for a different payment.", cancellationToken);
        }

        if (row.Status != nameof(ReservationStatus.Confirmed) || row.NoShowAtUtc is not null)
        {
            return await EndAsync(transaction, StaffCashPaymentStatus.Conflict, null, "The booking is cancelled or ended as a no-show, so it takes no new payment.", cancellationToken);
        }

        var balance = (await reader.GetBalanceAsync(propertyId, reservationId, cancellationToken)).Balance;
        if (balance is not { State: LedgerState.Recorded, BalanceDueAmount: { } due })
        {
            return await EndAsync(transaction, StaffCashPaymentStatus.Conflict, null, "The folio has no recorded charge, so nothing is known to be due.", cancellationToken);
        }

        if (due <= 0 || amount > due)
        {
            return await EndAsync(transaction, StaffCashPaymentStatus.Conflict, null, due <= 0 ? "Nothing is due on this booking." : "The amount is more than the balance due.", cancellationToken);
        }

        // After every lock and read that can wait: the clock of the write is read here.
        var now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        var posted = await posting.PostAsync(
            new FolioPostingRequest(propertyId, reservationId, FolioEntryKind.Payment, amount, FolioEntry.Vnd, postingKey, null, FolioActor.Staff(staffId), null, now), cancellationToken);
        if (posted.Status != FolioPostingStatus.Posted)
        {
            // Under these locks the writer can only agree; anything else is a state the checks above did not allow, so it writes nothing and says so.
            return await EndAsync(transaction, StaffCashPaymentStatus.Conflict, null, "The payment could not be recorded.", cancellationToken);
        }

        return await EndAsync(transaction, StaffCashPaymentStatus.Recorded, Receipt(posted.Entry!), null, cancellationToken, commit: true);
    }

    private static async Task<StaffCashPaymentResult> EndAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, StaffCashPaymentStatus status, StaffCashPaymentReceiptDto? receipt, string? error, CancellationToken cancellationToken, bool commit = false)
    {
        if (commit)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        else
        {
            await transaction.RollbackAsync(cancellationToken);
        }

        return new StaffCashPaymentResult(status, receipt, error);
    }

    private static StaffCashPaymentReceiptDto Receipt(FolioEntry entry) =>
        new(entry.ReservationId, entry.Id, entry.Amount.ToString(CultureInfo.InvariantCulture), entry.CurrencyCode, entry.RecordedAtUtc);

    private sealed class StateRow
    {
        public string Status { get; set; } = string.Empty;
        public DateTimeOffset? NoShowAtUtc { get; set; }
        public string Source { get; set; } = string.Empty;
        public Guid? SourceHoldId { get; set; }
        public string CurrencyCode { get; set; } = string.Empty;
    }
}
