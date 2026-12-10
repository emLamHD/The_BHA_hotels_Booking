using Microsoft.EntityFrameworkCore;
using TheBha.Application.Payments;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>What one locked read of a Charge found: the answer and the rows it was made from (tracked only when the caller asked for it).</summary>
/// <param name="LinkChanged">The Charge was linked to an attempt this read did not lock: the caller ends its transaction and starts again; nothing in this record is an answer.</param>
/// <param name="Now">The clock, read once after the last lock; <c>null</c> when the read stopped before the Hold's locks.</param>
/// <param name="HoldIsValid">Tx D only (PR16J): whether the Hold was valid at <paramref name="Now"/>. Not part of any PR16F answer.</param>
/// <param name="CheckInPassed">Tx D only (PR16J): the check-in is before the Property's local date, known only when the Property row and its time zone were read; it is told apart from an inactive Property or RoomType, which PR16F's answer cannot do. Not part of any PR16F answer.</param>
internal sealed record PaymentChargeLockedRead(
    PaymentChargeEligibilityResult Result,
    bool LinkChanged = false,
    PaymentTransaction? Charge = null,
    PaymentChargeEvidence? Evidence = null,
    PaymentAttempt? Attempt = null,
    InventoryHold? Hold = null,
    Guid? RoomTypeId = null,
    string? TimeZoneId = null,
    DateTimeOffset? Now = null,
    bool HoldIsValid = false,
    bool CheckInPassed = false);

/// <summary>
/// The locked read both the read-only check (PR16F) and Tx D (PR16H) are built on, so the two can never decide from different rules. It runs INSIDE the transaction the caller has open and never ends it: in this order and never
/// another it takes <see cref="BookingAdvisoryLockKeys.ForPaymentAttempt"/> (when there is an attempt), <see cref="BookingAdvisoryLockKeys.ForPaymentTransaction"/>, and, only when the PR16E gate says "wait for Tx D",
/// <see cref="BookingAdvisoryLockKeys.ForHoldTransition"/> and the RoomType scope and nightly inventory locks of <see cref="BookingOfferEvaluator.BuildLockPlan"/>. Everything decided is read again after the lock that protects it.
/// It writes nothing. With <c>track</c> the Charge, attempt and Hold are tracked, so a caller that writes uses the very rows it decided from.
/// </summary>
internal static class PaymentChargeLockedReader
{
    public static async Task<PaymentChargeLockedRead> ReadAsync(
        TheBhaDbContext dbContext, TimeProvider timeProvider, string provider, string providerTransactionId, Guid? attemptHint, bool track, CancellationToken cancellationToken)
    {
        if (attemptHint is { } hinted)
        {
            await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentAttempt(hinted), cancellationToken);
        }

        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentTransaction(provider, providerTransactionId), cancellationToken);

        IQueryable<PaymentTransaction> charges = dbContext.PaymentTransactions;
        IQueryable<PaymentAttempt> attempts = dbContext.PaymentAttempts;
        IQueryable<InventoryHold> holds = dbContext.InventoryHolds;
        if (!track)
        {
            charges = charges.AsNoTracking();
            attempts = attempts.AsNoTracking();
            holds = holds.AsNoTracking();
        }

        var charge = await charges.SingleOrDefaultAsync(
            row => row.Kind == PaymentTransactionKind.Charge && row.Provider == provider && row.ProviderTransactionId == providerTransactionId, cancellationToken);
        if (charge?.AttemptId != attemptHint)
        {
            // Linked since the unlocked read: the attempt's lock cannot be taken now. The caller ends its transaction, which frees the Charge's lock, and starts again in the right order.
            return new PaymentChargeLockedRead(new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.LinkChanged), LinkChanged: true);
        }

        var evidence = await dbContext.PaymentChargeEvidence.AsNoTracking().SingleOrDefaultAsync(
            row => row.Provider == provider && row.ProviderTransactionId == providerTransactionId, cancellationToken);
        if (charge is null)
        {
            return new PaymentChargeLockedRead(new PaymentChargeEligibilityResult(evidence is null ? PaymentChargeEligibilityStatus.NotFound : PaymentChargeEligibilityStatus.EvidenceOnly));
        }

        var attempt = attemptHint is { } linked ? await attempts.SingleOrDefaultAsync(row => row.Id == linked, cancellationToken) : null;
        var anotherApplied = attempt?.Status == PaymentAttemptStatus.Confirmed
            && await dbContext.PaymentTransactions.AsNoTracking().AnyAsync(
                row => row.Kind == PaymentTransactionKind.Charge && row.AttemptId == attempt.Id && row.Id != charge.Id && row.Disposition == PaymentDisposition.Applied, cancellationToken);
        var referenceOwnerExists = attempt is null && evidence is not null && charge.Disposition == PaymentDisposition.Pending
            && await dbContext.PaymentAttempts.AsNoTracking().AnyAsync(
                row => row.Provider == evidence.Provider && row.ProviderReference == evidence.ProviderReference, cancellationToken);

        var gate = PaymentChargeEligibilityRules.Gate(PaymentChargeTriageRules.Decide(charge, evidence, attempt, anotherApplied, referenceOwnerExists));
        if (gate is not null)
        {
            return new PaymentChargeLockedRead(gate, Charge: charge, Evidence: evidence, Attempt: attempt);
        }

        // "Wait for Tx D" means a linked attempt and consistent evidence: both are there. Next in the fixed order: the attempt's Hold.
        var linkedAttempt = attempt!;
        var linkedEvidence = evidence!;
        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForHoldTransition(linkedAttempt.HoldId), cancellationToken);
        var hold = await holds
            .Include(item => item.Items)
            .ThenInclude(item => item.Nights)
            .SingleOrDefaultAsync(item => item.Id == linkedAttempt.HoldId, cancellationToken);
        if (PaymentChargeEligibilityRules.CheckHold(linkedAttempt, hold) is { } issue)
        {
            return new PaymentChargeLockedRead(
                new PaymentChargeEligibilityResult(PaymentChargeEligibilityStatus.InconsistentData, HoldIssue: issue), Charge: charge, Evidence: evidence, Attempt: attempt, Hold: hold);
        }

        var stay = hold!;
        var roomTypeId = stay.Items[0].RoomTypeId;
        await AdvisoryLockCoordinator.AcquireAsync(dbContext, BookingOfferEvaluator.BuildLockPlan(stay.PropertyId, roomTypeId, stay.CheckIn, stay.CheckOut), cancellationToken);

        // Read once, after the last lock: every row below is protected by a lock this call holds, and the instant is never earlier than a row those locks protect.
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var holdIsValid = PaymentChargeEligibilityRules.HoldIsValid(stay, now);
        var outsideWindow = PaymentChargeEligibilityRules.Window(holdIsValid, linkedAttempt, linkedEvidence);
        PaymentChargeLockedRead Answer(PaymentChargeEligibilityResult result, string? timeZoneId = null, bool checkInPassed = false) =>
            new(result, Charge: charge, Evidence: evidence, Attempt: attempt, Hold: stay, RoomTypeId: roomTypeId, TimeZoneId: timeZoneId, Now: now, HoldIsValid: holdIsValid, CheckInPassed: checkInPassed);
        if (outsideWindow is not null)
        {
            return Answer(outsideWindow);
        }

        var property = await dbContext.Properties.AsNoTracking()
            .Where(item => item.Id == stay.PropertyId)
            .Select(item => new { item.IsActive, item.TimeZone })
            .SingleOrDefaultAsync(cancellationToken);
        var roomTypeActive = await dbContext.RoomTypes.AsNoTracking()
            .AnyAsync(item => item.Id == roomTypeId && item.PropertyId == stay.PropertyId && item.IsActive, cancellationToken);
        var localToday = property is null ? default : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(property.TimeZone)).DateTime);
        var notQualifying = PaymentChargeEligibilityRules.Stay(property?.IsActive == true, roomTypeActive, stay.CheckIn, localToday);
        var checkInPassed = property is not null && stay.CheckIn < localToday; // never guessed without the Property's own time zone
        if (notQualifying is not null)
        {
            return Answer(notQualifying, property?.TimeZone, checkInPassed);
        }

        var inventory = await BookingOfferEvaluator.CheckInventoryAsync(
            dbContext, stay.PropertyId, roomTypeId, stay.CheckIn, stay.CheckOut, stay.Items.Count, now, stay.Id, cancellationToken);
        return Answer(PaymentChargeEligibilityRules.Stock(holdIsValid, inventory.StopSellNights, inventory.ShortNights), property?.TimeZone, checkInPassed);
    }
}
