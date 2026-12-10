using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TheBha.Application.Activity;
using TheBha.Application.Bookings;
using TheBha.Application.Notifications;
using TheBha.Application.Payments;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence.Activity;
using TheBha.Infrastructure.Persistence.Notifications;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR16H, Tx D (S2 §4.5 row D, ADR 0012 D5): settles ONE Pending Charge into exactly one Direct reservation and its ledger in ONE READ COMMITTED transaction, or nothing. No provider call, no repricing, no read of a
/// current price: the Hold is the snapshot. The Charge's attempt is read WITHOUT a lock to know which locks to take; then <see cref="PaymentChargeLockedReader"/> (the very read the PR16F check uses) takes, in this order and never another,
/// the attempt, the Charge, the Hold transition, the RoomType scope and the nightly inventory locks and reads every row again from the latest committed data. A Charge linked to an attempt this call did not lock ends the transaction (which
/// frees every lock) and starts again, up to <see cref="MaxRounds"/> times.
/// <list type="number">
/// <item>A Charge that is already Applied is a replay: its stored links are checked and the same reservation is returned without a write; links that do not prove one settlement are reported, never repaired.</item>
/// <item>Late money first seen at or after <c>ExpiresAtUtc</c> + 168 h writes <c>UnderReview(OutsideWindow)</c> on the Charge only; late money inside the window with no stock writes <c>UnderReview(NoStockLate)</c> and moves the attempt to
/// NeedsReview, both or neither.</item>
/// <item>BHA-CHECKOUT-001-PR16J: what is not settled is written down, in the same transaction and under the same locks, so a caller never has to guess. Written at once as <c>UnderReview</c> (and the attempt to NeedsReview when the existing edge allows
/// it): an inconsistent Hold or snapshot, stop-sell, a check-in that has passed, a paid-at moment outside the attempt's life. A Pending Charge that can still be settled stores what it waits for (<see cref="PaymentWaitReason"/>: no paid-at yet, a valid Hold
/// with no stock, an inactive Property or RoomType) until <see cref="PaymentSettlementRules.WaitDeadline"/>; at that moment (<c>now &gt;= deadline</c>) it becomes <c>UnderReview(WaitExpired)</c>, and a Charge that already stored a wait gets that before anything
/// is decided again. A clock behind a stored row, and a replay over a damaged chain, write NOTHING. No review branch makes a reservation, folio entry, refund, outbox event or Calendar event.</item>
/// <item>Otherwise: the Hold is cancelled when still Active (a Hold needs no valid expiry for that), one Direct reservation is built from the Hold's snapshot (owner account from the attempt, a fresh internal hash for a guest), the folio
/// gets <c>charge:initial</c> and exactly one gateway Payment (<see cref="PaymentSettlementRules.PostingKey"/>, occurred at the provider's paid-at moment), the Charge goes Pending → Applicable → Applied with that folio entry, the attempt is
/// Confirmed with the reservation, one <c>ReservationConfirmed</c> event is queued and one Calendar event per unit is recorded as the last statement before COMMIT. Only after COMMIT is the Calendar hint sent.</item>
/// </list>
/// The folio writer, the outbox and the Calendar recorder are built here from THIS call's <see cref="TheBhaDbContext"/>, so they join its transaction by construction; any exception, or a status other than the success one, rolls everything
/// back and leaves the evidence and the Charge exactly as they were. Public because the test assembly has no access to internals; nothing registers it.
/// </summary>
public sealed class PaymentChargeSettlementStore(
    TheBhaDbContext dbContext,
    TimeProvider timeProvider,
    IReservationIdGenerator reservationIdGenerator,
    CancellationPilot cancellationPilot,
    IAdminActivityHint hint) : IPaymentChargeSettlementStore
{
    private const int MaxRounds = 3;
    private const string InitialChargeKey = "charge:initial";

    private sealed record Outcome(PaymentChargeSettlementResult Result, bool Written = false, Guid? HintPropertyId = null);

    public async Task<PaymentChargeSettlementResult> SettleAsync(string provider, string providerTransactionId, CancellationToken cancellationToken)
    {
        // An identity that cannot be stored cannot belong to a row: no query and no lock for it.
        if (!PaymentChargeEvidence.CanStore(provider, PaymentFieldLimits.Provider) || !PaymentChargeEvidence.CanStore(providerTransactionId, PaymentFieldLimits.ProviderTransactionId))
        {
            return new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.NotFound);
        }

        for (var round = 0; round < MaxRounds; round++)
        {
            // Forget anything the scoped context kept: what is decided below must be the latest committed row.
            dbContext.ChangeTracker.Clear();
            var attemptHint = await dbContext.PaymentTransactions.AsNoTracking()
                .Where(row => row.Kind == PaymentTransactionKind.Charge && row.Provider == provider && row.ProviderTransactionId == providerTransactionId)
                .Select(row => row.AttemptId)
                .SingleOrDefaultAsync(cancellationToken);
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var read = await PaymentChargeLockedReader.ReadAsync(dbContext, timeProvider, provider, providerTransactionId, attemptHint, track: true, cancellationToken);
                if (read.LinkChanged)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    continue;
                }

                var outcome = await DecideAsync(read, provider, providerTransactionId, cancellationToken);
                if (!outcome.Written)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    dbContext.ChangeTracker.Clear();
                    return outcome.Result;
                }

                await transaction.CommitAsync(cancellationToken);
                if (outcome.HintPropertyId is { } propertyId)
                {
                    await HintAfterCommitAsync(propertyId);
                }

                return outcome.Result;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                dbContext.ChangeTracker.Clear();
                throw;
            }
        }

        return new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.LinkChanged);
    }

    private async Task<Outcome> DecideAsync(PaymentChargeLockedRead read, string provider, string providerTransactionId, CancellationToken cancellationToken)
    {
        var eligibility = read.Result;
        if (read.Charge is not { } charge)
        {
            return new Outcome(new PaymentChargeSettlementResult(
                eligibility.Status == PaymentChargeEligibilityStatus.EvidenceOnly ? PaymentChargeSettlementStatus.EvidenceOnly : PaymentChargeSettlementStatus.NotFound));
        }

        if (charge.Disposition == PaymentDisposition.Applied)
        {
            return new Outcome(await ReplayAsync(read, provider, providerTransactionId, cancellationToken));
        }

        switch (eligibility.Status)
        {
            case PaymentChargeEligibilityStatus.OutsideWindow:
                return await WriteOutsideWindowAsync(read, cancellationToken);
            case PaymentChargeEligibilityStatus.InconsistentData:
                // PR16J-C1: the read stops before the clock here, so take it once now (after the Attempt, Charge and Hold locks): the same value decides the deadline and is written. A stored wait that has reached its deadline keeps its cause as WaitExpired instead of being replaced by InconsistentHold.
                var damaged = read with { Now = NowOf(read) };
                return charge.WaitReason is { } stored && PaymentSettlementRules.WaitReached(Deadline(damaged), damaged.Now!.Value)
                    ? await WriteWaitExpiredAsync(damaged, stored, cancellationToken)
                    : await WriteReviewAsync(damaged, PaymentSettlementReview.InconsistentHold, cancellationToken);
            case PaymentChargeEligibilityStatus.NoStockLate or PaymentChargeEligibilityStatus.StopSell or PaymentChargeEligibilityStatus.HoldValidStockShort or PaymentChargeEligibilityStatus.StayNotQualifying
                or PaymentChargeEligibilityStatus.EligibleHoldValid or PaymentChargeEligibilityStatus.EligibleLateMoney:
                return await DecideStayAsync(read, provider, providerTransactionId, cancellationToken);
            default:
                // The PR16E gate did not say "wait for Tx D": classifying, linking and the other decisions are not Tx D's, and nothing is written here.
                return new Outcome(new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.NotEligible, Eligibility: eligibility));
        }
    }

    /// <summary>What is decided once the Hold, the 168-hour window and the stay's rows are read (PR16J, V1 to V5): the stored wait first, then each answer of the check in its own way.</summary>
    private async Task<Outcome> DecideStayAsync(PaymentChargeLockedRead read, string provider, string providerTransactionId, CancellationToken cancellationToken)
    {
        var charge = read.Charge!;
        var eligibility = read.Result;

        // V1: a Charge that already waits and has reached its deadline is held for WaitExpired before anything is decided again, whatever has recovered since. The deadline is a function of stored facts: a retry cannot move it.
        if (charge.WaitReason is { } stored && PaymentSettlementRules.WaitReached(Deadline(read), read.Now!.Value))
        {
            return await WriteWaitExpiredAsync(read, stored, cancellationToken);
        }

        // D3: a Charge that waited for its Hold to run out keeps waiting for exactly that while the Hold is valid, even when the stock is back or another waiting reason shows up.
        var holdWait = charge.WaitReason == PaymentWaitReason.HoldValidStockShort && read.HoldIsValid;
        switch (eligibility.Status)
        {
            case PaymentChargeEligibilityStatus.NoStockLate:
                return await WriteNoStockLateAsync(read, cancellationToken);
            case PaymentChargeEligibilityStatus.StopSell:
                return await WriteReviewAsync(read, PaymentSettlementReview.StopSell, cancellationToken);
            case PaymentChargeEligibilityStatus.HoldValidStockShort:
                return await WaitUnlessFixedFactAsync(read, PaymentWaitReason.HoldValidStockShort, cancellationToken);
            case PaymentChargeEligibilityStatus.StayNotQualifying:
                var review = PaymentSettlementRules.ReviewOf(eligibility, read.CheckInPassed);
                if (review == PaymentSettlementReview.CheckInPassed)
                {
                    return await WriteReviewAsync(read, review, cancellationToken);
                }

                return await WaitUnlessFixedFactAsync(read, holdWait ? PaymentWaitReason.HoldValidStockShort : PaymentSettlementRules.WaitOf(review)!.Value, cancellationToken);
            default:
                return holdWait
                    ? await WaitUnlessFixedFactAsync(read, PaymentWaitReason.HoldValidStockShort, cancellationToken)
                    : await SettleLockedAsync(read, provider, providerTransactionId, cancellationToken);
        }
    }

    private static DateTimeOffset Deadline(PaymentChargeLockedRead read) => PaymentSettlementRules.WaitDeadline(read.Evidence!.FirstObservedAtUtc, read.Attempt!.ExpiresAtUtc);

    /// <summary>The clock after the locks (read once with them, or here when the read stopped before the stay's rows), never behind a row this call would update. Both rows are the ones the locks protect.</summary>
    private DateTimeOffset NowOf(PaymentChargeLockedRead read) => read.Now ?? timeProvider.GetUtcNow().ToUniversalTime();

    private static bool AttemptCanReview(PaymentAttempt attempt) => PaymentAttemptStatusRules.CanTransition(attempt.Status, PaymentAttemptStatus.NeedsReview);

    private static bool ClockBehind(DateTimeOffset now, PaymentTransaction charge, PaymentAttempt attempt, bool movesAttempt) =>
        now < charge.UpdatedAtUtc || (movesAttempt && now < attempt.UpdatedAtUtc);

    /// <summary>A reason written at once: the Charge goes UnderReview and the linked attempt NeedsReview when the existing edge allows it (an attempt that has ended is left as it is), in one SaveChanges.</summary>
    private async Task<Outcome> WriteReviewAsync(PaymentChargeLockedRead read, PaymentSettlementReview review, CancellationToken cancellationToken)
    {
        var charge = read.Charge!;
        var attempt = read.Attempt!;
        var now = NowOf(read);
        var moves = AttemptCanReview(attempt);
        if (ClockBehind(now, charge, attempt, moves))
        {
            return Review(PaymentSettlementReview.ClockBehindStoredRow, read.Result);
        }

        charge.MarkUnderReview(PaymentSettlementRules.ReasonOf(review)!.Value, now);
        if (moves)
        {
            attempt.MarkNeedsReview(now);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return new Outcome(new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.ReviewRecorded, Review: review, Eligibility: read.Result), Written: true);
    }

    private async Task<Outcome> WriteWaitExpiredAsync(PaymentChargeLockedRead read, PaymentWaitReason observed, CancellationToken cancellationToken)
    {
        var charge = read.Charge!;
        var attempt = read.Attempt!;
        var now = NowOf(read);
        var moves = AttemptCanReview(attempt);
        if (ClockBehind(now, charge, attempt, moves))
        {
            return Review(PaymentSettlementReview.ClockBehindStoredRow, read.Result);
        }

        charge.MarkWaitExpired(observed, now);
        if (moves)
        {
            attempt.MarkNeedsReview(now);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return new Outcome(
            new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.ReviewRecorded, Review: PaymentSettlementReview.WaitExpired, Eligibility: read.Result, Wait: charge.WaitReason, WaitDeadlineUtc: Deadline(read)), Written: true);
    }

    /// <summary>A Pending Charge that can still be settled: at or after the deadline it is held for WaitExpired (the Charge never stored a wait before); before it, the reason is stored only when it is new, and a replay writes nothing.</summary>
    /// <summary>PR16J-C2: before any branch that would write a wait or keep waiting, the facts that can never recover (the price snapshot, then a paid-at outside the attempt's life) are checked with the rules the settle path uses, under the same locks. A defect is written at once with its own reason, over a wait and over a wait that would expire on this very call. A missing paid-at is not one: it stays a wait (D9). A stored wait that already reached its deadline never gets here (V1).</summary>
    private async Task<Outcome> WaitUnlessFixedFactAsync(PaymentChargeLockedRead read, PaymentWaitReason wait, CancellationToken cancellationToken)
    {
        // The promotion row belongs to the Hold and is not part of the locked read; it is read here, under the same locks.
        await dbContext.Entry(read.Hold!).Reference(item => item.PromotionApplication).LoadAsync(cancellationToken);
        var fixedFact = PaymentSettlementRules.Snapshot(read.Attempt!, read.Charge!, read.Hold!);
        if (fixedFact == PaymentSettlementReview.None)
        {
            fixedFact = PaymentSettlementRules.GatewayTime(read.Evidence!.ProviderPaidAtUtc, read.Attempt!.CreatedAtUtc, read.Evidence.FirstObservedAtUtc);
        }

        return fixedFact is PaymentSettlementReview.None or PaymentSettlementReview.GatewayTimeMissing
            ? await WaitAsync(read, wait, cancellationToken)
            : await WriteReviewAsync(read, fixedFact, cancellationToken);
    }

    private async Task<Outcome> WaitAsync(PaymentChargeLockedRead read, PaymentWaitReason wait, CancellationToken cancellationToken)
    {
        var deadline = Deadline(read);
        var now = NowOf(read);
        if (PaymentSettlementRules.WaitReached(deadline, now))
        {
            return await WriteWaitExpiredAsync(read, wait, cancellationToken);
        }

        var charge = read.Charge!;
        var written = false;
        if (charge.WaitReason != wait)
        {
            if (ClockBehind(now, charge, read.Attempt!, movesAttempt: false))
            {
                return Review(PaymentSettlementReview.ClockBehindStoredRow, read.Result);
            }

            written = charge.RecordWait(wait, now);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return new Outcome(new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.Waiting, Eligibility: read.Result, Wait: wait, WaitDeadlineUtc: deadline), Written: written);
    }

    private async Task<Outcome> WriteOutsideWindowAsync(PaymentChargeLockedRead read, CancellationToken cancellationToken)
    {
        var charge = read.Charge!;
        var now = read.Now ?? timeProvider.GetUtcNow().ToUniversalTime();
        if (now < charge.UpdatedAtUtc)
        {
            return Review(PaymentSettlementReview.ClockBehindStoredRow, read.Result);
        }

        // The attempt is left as it is (D5.3: nothing marks it Expired here) and no reservation exists.
        charge.MarkUnderReview(PaymentReviewReason.OutsideWindow, now);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new Outcome(new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.OutsideWindow, Eligibility: read.Result), Written: true);
    }

    private async Task<Outcome> WriteNoStockLateAsync(PaymentChargeLockedRead read, CancellationToken cancellationToken)
    {
        var charge = read.Charge!;
        var attempt = read.Attempt!;
        var now = read.Now!.Value;
        if (now < charge.UpdatedAtUtc || now < attempt.UpdatedAtUtc)
        {
            return Review(PaymentSettlementReview.ClockBehindStoredRow, read.Result);
        }

        // One SaveChanges: the Charge and the attempt both move, or neither does.
        charge.MarkUnderReview(PaymentReviewReason.NoStockLate, now);
        attempt.MarkNeedsReview(now);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new Outcome(new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.NoStockLate, Eligibility: read.Result), Written: true);
    }

    private async Task<Outcome> SettleLockedAsync(PaymentChargeLockedRead read, string provider, string providerTransactionId, CancellationToken cancellationToken)
    {
        var charge = read.Charge!;
        var evidence = read.Evidence!;
        var attempt = read.Attempt!;
        var hold = read.Hold!;
        var now = read.Now!.Value;

        // The promotion row belongs to the Hold and is not part of the locked read; it is read here, under the same locks.
        await dbContext.Entry(hold).Reference(item => item.PromotionApplication).LoadAsync(cancellationToken);

        var snapshot = PaymentSettlementRules.Snapshot(attempt, charge, hold);
        if (snapshot != PaymentSettlementReview.None)
        {
            return await WriteReviewAsync(read, snapshot, cancellationToken);
        }

        var gatewayTime = PaymentSettlementRules.GatewayTime(evidence.ProviderPaidAtUtc, attempt.CreatedAtUtc, evidence.FirstObservedAtUtc);
        if (gatewayTime == PaymentSettlementReview.GatewayTimeMissing)
        {
            return await WaitAsync(read, PaymentWaitReason.GatewayTimeMissing, cancellationToken);
        }

        if (gatewayTime != PaymentSettlementReview.None)
        {
            return await WriteReviewAsync(read, gatewayTime, cancellationToken);
        }

        if (now < charge.UpdatedAtUtc || now < attempt.UpdatedAtUtc || now < evidence.FirstObservedAtUtc)
        {
            return Review(PaymentSettlementReview.ClockBehindStoredRow, read.Result);
        }

        var reservationId = reservationIdGenerator.Generate();
        Reservation reservation;
        try
        {
            reservation = Reservation.CreateDirect(
                reservationId,
                ConfirmationNumberGenerator.Generate(reservationId),
                hold.PropertyId,
                attempt.CustomerAccountId,
                hold.FullName,
                hold.Email,
                hold.Phone,
                hold.CheckIn,
                hold.CheckOut,
                hold.Adults,
                hold.Children,
                hold.CurrencyCode,
                now,
                // An account owner reads the reservation through the account; a guest gets a hash made here, never the Hold's or the attempt's (issuing the guest a credential is a later slice).
                attempt.CustomerAccountId is null ? RandomHash() : null,
                hold.Items.Select(item => new ReservationUnitPlan(
                        null,
                        item.RoomTypeId,
                        item.Nights.Select(night => new NightlyCommitmentSnapshot(night.StayDate, night.RatePlanId, night.UnitAmount, night.ListUnitAmount))))
                    .ToList(),
                hold.PromotionApplication is { } promotion
                    ? new AppliedPromotionSnapshot(promotion.PromotionId, promotion.PromotionVersion, promotion.Slug, promotion.Title, promotion.Kind, promotion.Value, promotion.CurrencyCode)
                    : null);
        }
        catch (DomainException)
        {
            return await WriteReviewAsync(read, PaymentSettlementReview.SnapshotMismatch, cancellationToken);
        }

        if (reservation.TotalAmount != hold.TotalAmount)
        {
            return await WriteReviewAsync(read, PaymentSettlementReview.SnapshotMismatch, cancellationToken);
        }

        if (cancellationPilot.Allows(hold.PropertyId))
        {
            // The same snapshot Direct takes, from the Property's time zone read by the locked read; never recalculated.
            reservation.SnapshotCancellationCutoff(ReservationCancellationRules.CutoffUtc(hold.CheckIn, TimeZoneInfo.FindSystemTimeZoneById(read.TimeZoneId!)));
        }

        // The demand moves from the Hold to the reservation in this one transaction. Cancelling does not look at expiry: late money meets an expired Hold.
        hold.Cancel();
        dbContext.Reservations.Add(reservation);
        await dbContext.SaveChangesAsync(cancellationToken);

        // The folio writer, the outbox and the recorder share THIS context and therefore this transaction. The folio lock is a leaf, taken after every booking lock above.
        var folio = new FolioPostingStore(dbContext, timeProvider);
        var roomCharge = await folio.PostAsync(
            new FolioPostingRequest(
                reservation.PropertyId, reservation.Id, FolioEntryKind.RoomCharge, reservation.TotalAmount, reservation.CurrencyCode, InitialChargeKey, null, FolioActor.System, null, reservation.ConfirmedAtUtc),
            cancellationToken);
        if (roomCharge.Status != FolioPostingStatus.Posted)
        {
            throw new InvalidOperationException($"The initial room charge was not posted ({roomCharge.Status}).");
        }

        var payment = await folio.PostAsync(
            new FolioPostingRequest(
                reservation.PropertyId, reservation.Id, FolioEntryKind.Payment, charge.Amount, reservation.CurrencyCode, PaymentSettlementRules.PostingKey(provider, providerTransactionId), null, FolioActor.Gateway, null,
                evidence.ProviderPaidAtUtc!.Value),
            cancellationToken);
        if (payment.Status != FolioPostingStatus.Posted || payment.Entry is null)
        {
            throw new InvalidOperationException($"The payment was not posted ({payment.Status}).");
        }

        charge.MarkApplicable(now);
        charge.Apply(payment.Entry.Id, now);
        attempt.Confirm(reservation.Id, now);
        await dbContext.SaveChangesAsync(cancellationToken);

        var enqueued = await new EmailOutboxStore(dbContext, timeProvider).EnqueueAsync(
            BookingEmailEvents.ReservationConfirmedEvent(reservation.PropertyId, reservation.Id), cancellationToken);
        if (enqueued != EmailOutboxEnqueueStatus.Enqueued)
        {
            throw new InvalidOperationException($"The reservation-confirmed event was not queued ({enqueued}).");
        }

        // Last statement before COMMIT: the recorder takes the Calendar stream's counter row and holds it to the end. Dates only: never the guest, the confirmation number or the price.
        var recorder = new AdminActivityRecorder(dbContext, timeProvider);
        foreach (var unit in reservation.Units.OrderBy(unit => unit.Id))
        {
            await CalendarActivity.RecordPublicAsync(
                recorder, reservation.PropertyId, AdminActivityActions.Created, CalendarEntityKinds.ReservationUnit, unit.Id,
                CalendarActivity.Title("Reservation", reservation.CheckIn, reservation.CheckOut), cancellationToken);
        }

        return new Outcome(
            new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.Settled, reservation.Id, payment.Entry.Id, Eligibility: read.Result), Written: true, HintPropertyId: reservation.PropertyId);
    }

    /// <summary>A Charge that is already Applied: the stored links must prove ONE settlement (attempt Confirmed with a reservation, a Payment on it with this Charge's key, amount and the provider's paid-at moment, and its initial RoomCharge).</summary>
    private async Task<PaymentChargeSettlementResult> ReplayAsync(PaymentChargeLockedRead read, string provider, string providerTransactionId, CancellationToken cancellationToken)
    {
        var charge = read.Charge!;
        var inconsistent = new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.ReviewRequired, Review: PaymentSettlementReview.ReplayInconsistent, Eligibility: read.Result);
        if (read.Attempt is not { Status: PaymentAttemptStatus.Confirmed, ReservationId: { } reservationId } attempt || charge.FolioEntryId is not { } entryId)
        {
            return inconsistent;
        }

        var reservation = await dbContext.Reservations.AsNoTracking()
            .Where(item => item.Id == reservationId && item.PropertyId == attempt.PropertyId && item.Source == ReservationSource.Direct)
            .Select(item => new { item.TotalAmount, item.CurrencyCode })
            .SingleOrDefaultAsync(cancellationToken);
        if (reservation is null || reservation.CurrencyCode != FolioEntry.Vnd)
        {
            return inconsistent;
        }

        var entries = await dbContext.FolioEntries.AsNoTracking().Where(entry => entry.ReservationId == reservationId).ToListAsync(cancellationToken);
        var payment = entries.SingleOrDefault(entry => entry.Id == entryId);
        var roomCharges = entries.Where(entry => entry.Kind == FolioEntryKind.RoomCharge && entry.PostingKey == InitialChargeKey).ToList();
        var paidAt = read.Evidence?.ProviderPaidAtUtc;
        var coherent = payment is not null
            && payment.Kind == FolioEntryKind.Payment
            && payment.PostingKey == PaymentSettlementRules.PostingKey(provider, providerTransactionId)
            && payment.Amount == charge.Amount
            && payment.CurrencyCode == charge.CurrencyCode
            && payment.ActorKind == FolioActorKind.Gateway
            && paidAt is not null && payment.OccurredAtUtc == paidAt
            && roomCharges.Count == 1
            && roomCharges[0].Amount == FolioEntry.ToVnd(reservation.TotalAmount);
        return coherent
            ? new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.AlreadySettled, reservationId, entryId, Eligibility: read.Result)
            : inconsistent;
    }

    private static Outcome Review(PaymentSettlementReview reason, PaymentChargeEligibilityResult eligibility) =>
        new(new PaymentChargeSettlementResult(PaymentChargeSettlementStatus.ReviewRequired, Review: reason, Eligibility: eligibility));

    // Best effort and after COMMIT: the settlement is durable whatever happens here, so a failing hint must never make a caller think it was not.
    private async Task HintAfterCommitAsync(Guid propertyId)
    {
        try
        {
            await CalendarActivity.HintAsync(hint, propertyId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Nothing to undo and nobody to tell: the next Calendar read sees the events.
        }
    }

    private static string RandomHash() => Convert.ToHexString(SHA256.HashData(RandomNumberGenerator.GetBytes(32))).ToLowerInvariant();
}
