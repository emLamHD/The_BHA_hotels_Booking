using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Application.Payments;
using TheBha.Application.Properties;
using TheBha.Domain.Bookings;
using TheBha.Domain.Common;
using TheBha.Domain.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR15B2, Tx A: creates one Active internal hold and one Initiated payment attempt in ONE READ COMMITTED transaction, or neither. In order:
/// <list type="number">
/// <item>the attempt idempotency key (scope = Property + owner), then the replay lookup: owner re-checked on the row, the guest 24-hour window, the fingerprint; a replay is answered whatever the gate, price, stock or quota are now;</item>
/// <item>for a NEW attempt only: the global stop, the Property allowlist and the provider, as three distinct answers (nothing is locked or written);</item>
/// <item>the e-mail quota lock (Property + normalized e-mail) and the count of attempts whose hold is still Active and unexpired, at most <see cref="PaymentAttemptLimits.MaxHeldAttemptsPerEmail"/>;</item>
/// <item>the RoomType scope and per-night inventory locks of Holds and Direct, the shared <see cref="BookingOfferEvaluator"/> under them, then whether the price can be charged and equals both amounts the guest confirmed;</item>
/// <item>one InventoryHold (no customer account, random key hash, fingerprint and secret hash) and one PaymentAttempt from the same clock reading, one SaveChanges, COMMIT.</item>
/// </list>
/// Any exception rolls both rows back. Nothing here calls a provider, writes a Reservation, folio, outbox or calendar row, and a unique violation on the attempt tuple is not recovered: the key's advisory lock serializes every request
/// that could produce one, so it would be a defect that must surface as an exception rather than an answer. It is public because the test assembly has no access to internals; nothing registers it (PR15C does).
/// </summary>
public sealed class PaymentAttemptStore(TheBhaDbContext dbContext, TimeProvider timeProvider, OnlinePaymentPolicy? policy = null, IPaymentIssuingMerchants? issuingMerchants = null) : IPaymentAttemptStore
{
    private const string IdempotencyConflictMessage = "The Idempotency-Key was already used for a different payment request.";
    private readonly OnlinePaymentPolicy _policy = policy ?? OnlinePaymentPolicy.Denied;

    public async Task<PaymentAttemptCreationResult> CreateAsync(PreparedPaymentAttempt request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await AdvisoryLockCoordinator.AcquireKeyAsync(
                dbContext, BookingAdvisoryLockKeys.ForPaymentIdempotency(request.ScopeHash, request.KeyHash), cancellationToken);

            var admittedAt = timeProvider.GetUtcNow().ToUniversalTime();
            var existing = await dbContext.PaymentAttempts
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.ScopeHash == request.ScopeHash && row.KeyHash == request.KeyHash, cancellationToken);
            if (existing is not null)
            {
                return await RollbackResultAsync(transaction, Replay(existing, request, admittedAt), cancellationToken);
            }

            if (!_policy.AcceptingNewReservations)
            {
                return await RollbackResultAsync(
                    transaction, PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.NotAccepting, "New reservations are not being accepted right now."), cancellationToken);
            }

            if (!_policy.AllowedPropertyIds.Contains(request.Request.PropertyId))
            {
                return await RollbackResultAsync(
                    transaction, PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.PropertyNotAllowed, "Online payment is not available for this property."), cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(_policy.Provider))
            {
                return await RollbackResultAsync(
                    transaction, PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.ProviderUnavailable, "No payment provider is available."), cancellationToken);
            }

            // PR17A8B: only when the chosen gateway binds a merchant (the policy says so, nothing is inferred from what else is registered) a NEW attempt is bound to the merchant that may issue its link now, read here after the replay lookup so a replay never asks. A missing source or
            // merchant means no attempt and no hold; the same answer is written below in the same transaction. A gateway that binds none never reaches the source and leaves the merchant null.
            string? merchant = null;
            if (_policy.BindsMerchant)
            {
                merchant = issuingMerchants is null ? null : await issuingMerchants.FindAsync(_policy.Provider!, request.Request.PropertyId, cancellationToken);
                if (!PaymentChargeEvidence.CanStore(merchant, PaymentChargeEvidence.MaxMerchantLength))
                {
                    return await RollbackResultAsync(
                        transaction, PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.ProviderUnavailable, "No payment provider is available."), cancellationToken);
                }
            }

            await AdvisoryLockCoordinator.AcquireKeyAsync(
                dbContext, BookingAdvisoryLockKeys.ForPaymentEmailQuota(request.Request.PropertyId, request.EmailKey), cancellationToken);
            // Read AFTER the quota lock: waiting for it can outlast a hold, and a hold that expired during the wait must not count (admittedAt above serves the replay window only).
            var countedAt = timeProvider.GetUtcNow().ToUniversalTime();
            // The bucket is the very key the lock above was taken on (C# lower-casing), not SQL lower(): the two can disagree on non-ASCII e-mails, and a count that matched more than the lock would let a fourth attempt through.
            var heldEmails = await dbContext.PaymentAttempts
                .Where(attempt => attempt.PropertyId == request.Request.PropertyId)
                .Join(
                    dbContext.InventoryHolds.Where(hold => hold.Status == BookingHoldStatus.Active && hold.ExpiresAtUtc > countedAt),
                    attempt => attempt.HoldId,
                    hold => hold.Id,
                    (_, hold) => hold.Email)
                .ToListAsync(cancellationToken);
            var held = heldEmails.Count(email => email.ToLowerInvariant() == request.EmailKey);
            if (held >= PaymentAttemptLimits.MaxHeldAttemptsPerEmail)
            {
                return await RollbackResultAsync(
                    transaction, PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.QuotaExceeded, "Too many payment attempts are holding stock for this e-mail."), cancellationToken);
            }

            var booking = request.Request;
            await AdvisoryLockCoordinator.AcquireAsync(
                dbContext, BookingOfferEvaluator.BuildLockPlan(booking.PropertyId, booking.RoomTypeId, booking.CheckIn, booking.CheckOut), cancellationToken);

            var utcNow = timeProvider.GetUtcNow().ToUniversalTime();
            var evaluation = await BookingOfferEvaluator.EvaluateAsync(
                dbContext,
                new BookingOfferRequest(
                    booking.PropertyId, booking.RoomTypeId, booking.RatePlanId, booking.CheckIn, booking.CheckOut, booking.Adults, booking.Children, booking.Rooms, request.CustomerAccountId),
                utcNow,
                cancellationToken);
            if (evaluation.Offer is not { } offer)
            {
                // A conflict says why as a value from the evaluator; nothing is read back out of its message.
                return await RollbackResultAsync(
                    transaction,
                    evaluation.Failure switch
                    {
                        BookingOfferFailure.Unauthorized => PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.Unauthorized, evaluation.Error!),
                        BookingOfferFailure.NotFound => PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.NotFound, evaluation.Error!),
                        BookingOfferFailure.Invalid => PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.Invalid, evaluation.Error!),
                        _ => PaymentAttemptCreationResult.Conflict(
                            evaluation.Conflict switch
                            {
                                BookingOfferConflict.PricingUnavailable => PaymentAttemptConflictReason.PricingUnavailable,
                                BookingOfferConflict.RoomsUnavailable => PaymentAttemptConflictReason.RoomsUnavailable,
                                BookingOfferConflict.PricingOutOfRange => PaymentAttemptConflictReason.PricingOutOfRange,
                                _ => PaymentAttemptConflictReason.OfferNotBookable
                            },
                            evaluation.Error!)
                    },
                    cancellationToken);
            }

            PaymentQuote quote;
            try
            {
                quote = PaymentAmountRules.Quote(booking.Option, offer.Priced.FinalTotal, offer.CurrencyCode);
            }
            catch (DomainException exception)
            {
                return await RollbackResultAsync(
                    transaction, PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.AmountUnsupported, $"The current price cannot be charged online: {exception.Message}"), cancellationToken);
            }

            if (quote.TotalAmount != booking.ExpectedTotalAmount || quote.PayableAmount != booking.ExpectedPayableAmount)
            {
                return await RollbackResultAsync(transaction, PaymentAttemptCreationResult.PriceChanged(offer.ToQuote(), quote), cancellationToken);
            }

            PaymentAttempt attempt;
            try
            {
                // The hold's key hash, fingerprint and secret hash are three independent random values: none derives from the client's key or body, the attempt's token or the attempt id, and nobody holds the secret.
                var hold = new InventoryHold(
                    Guid.NewGuid(),
                    booking.PropertyId,
                    booking.RoomTypeId,
                    booking.Rooms,
                    null,
                    booking.FullName!,
                    booking.Email!,
                    booking.Phone!,
                    booking.CheckIn,
                    booking.CheckOut,
                    booking.Adults,
                    booking.Children,
                    offer.CurrencyCode,
                    utcNow,
                    RandomHash(),
                    RandomHash(),
                    RandomHash(),
                    offer.NightPlan,
                    offer.Priced.Promotion is { } applied
                        ? new AppliedPromotionSnapshot(applied.Id, applied.Version, applied.Slug, applied.Title, applied.Kind, applied.Value, applied.CurrencyCode)
                        : null);
                attempt = new PaymentAttempt(
                    Guid.NewGuid(),
                    hold,
                    booking.Option,
                    request.CustomerAccountId,
                    request.GuestAccessTokenHash,
                    request.ScopeHash,
                    request.KeyHash,
                    request.RequestFingerprint,
                    _policy.Provider!,
                    "bha_" + Guid.NewGuid().ToString("N"),
                    utcNow,
                    merchant);
                if (attempt.TotalAmount != quote.TotalAmount || attempt.PayableAmount != quote.PayableAmount)
                {
                    throw new InvalidOperationException("The attempt amounts differ from the amounts that were confirmed.");
                }

                dbContext.InventoryHolds.Add(hold);
            }
            catch (DomainException exception)
            {
                return await RollbackResultAsync(
                    transaction, PaymentAttemptCreationResult.Conflict(PaymentAttemptConflictReason.OfferNotBookable, $"The current offer cannot be held: {exception.Message}"), cancellationToken);
            }

            dbContext.PaymentAttempts.Add(attempt);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return PaymentAttemptCreationResult.Created(Map(attempt));
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<PaymentSessionRecordResult> RecordSessionAsync(Guid attemptId, string providerSessionRef, StoredCheckoutLink? link, CancellationToken cancellationToken, string? providerMerchant = null)
    {
        // The scoped context still tracks the rows Tx A wrote. Forget them: the row read under the lock below must be the latest committed one, not a copy kept from before another request changed it.
        dbContext.ChangeTracker.Clear();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentAttempt(attemptId), cancellationToken);
            var attempt = await dbContext.PaymentAttempts.SingleOrDefaultAsync(row => row.Id == attemptId, cancellationToken);
            if (attempt is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new PaymentSessionRecordResult(PaymentSessionRecordStatus.NotFound, null);
            }

            // PR17A8B: an attempt bound to a merchant keeps a session only for that merchant (exact, ordinal); a missing or other one stores nothing. This step only checks: it never binds, and a row with no merchant is not judged.
            if (attempt.ProviderMerchant is not null && !string.Equals(attempt.ProviderMerchant, providerMerchant, StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new PaymentSessionRecordResult(PaymentSessionRecordStatus.MerchantMismatch, Map(attempt));
            }

            // The clock is read after the lock: waiting for it can outlast the attempt's life.
            var utcNow = timeProvider.GetUtcNow().ToUniversalTime();
            // The first valid commit owns the session: another reference, another link or another date than the stored ones changes nothing, and the answer carries what is stored.
            if (attempt.ProviderSessionRef is not null && !attempt.HoldsSession(providerSessionRef, link?.Url, link?.TransactionDate))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new PaymentSessionRecordResult(PaymentSessionRecordStatus.ReferenceConflict, Map(attempt));
            }

            // A late answer for an attempt that is still Initiated at its expiry expires it first (the hold is not touched); RecordSession then only keeps the reference. Any other status keeps its own.
            if (attempt.Status == PaymentAttemptStatus.Initiated && utcNow >= attempt.ExpiresAtUtc)
            {
                attempt.Expire(utcNow);
            }

            attempt.RecordSession(providerSessionRef, utcNow, link?.Url, link?.TransactionDate);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new PaymentSessionRecordResult(PaymentSessionRecordStatus.Recorded, Map(attempt));
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<PaymentAttemptReadResult> ReadAsync(Guid attemptId, Guid? customerAccountId, string? guestAccessTokenHash, CancellationToken cancellationToken)
    {
        if (attemptId == Guid.Empty || (customerAccountId is null) == (guestAccessTokenHash is null))
        {
            return PaymentAttemptReadResult.NotFound;
        }

        var attempt = await dbContext.PaymentAttempts
            .AsNoTracking()
            .Where(row => row.Id == attemptId)
            .Where(row => customerAccountId != null ? row.CustomerAccountId == customerAccountId : row.GuestAccessTokenHash == guestAccessTokenHash)
            .SingleOrDefaultAsync(cancellationToken);
        return attempt is null || (customerAccountId is null && GuestWindowClosed(attempt, timeProvider.GetUtcNow().ToUniversalTime()))
            ? PaymentAttemptReadResult.NotFound
            : new PaymentAttemptReadResult(PaymentAttemptReadStatus.Found, Map(attempt));
    }

    public async Task<PaymentAttemptReadResult> ReadGuestBoundAsync(Guid attemptId, long readDeadlineUnixSeconds, CancellationToken cancellationToken)
    {
        var attempt = await dbContext.PaymentAttempts
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == attemptId && row.CustomerAccountId == null && row.GuestAccessTokenHash != null, cancellationToken);
        return attempt is null || GuestWindowClosed(attempt, timeProvider.GetUtcNow().ToUniversalTime()) ||
               (attempt.CreatedAtUtc + PaymentAttemptLimits.GuestAccessWindow).ToUnixTimeSeconds() != readDeadlineUnixSeconds
            ? PaymentAttemptReadResult.NotFound
            : new PaymentAttemptReadResult(PaymentAttemptReadStatus.Found, Map(attempt));
    }

    /// <summary>Owner on the row itself, then the guest window, then the fingerprint: an expired guest gets the same answer whatever they send, and the identified tuple is never created again.</summary>
    private static PaymentAttemptCreationResult Replay(PaymentAttempt existing, PreparedPaymentAttempt request, DateTimeOffset now)
    {
        var owned = request.CustomerAccountId is { } accountId
            ? existing.CustomerAccountId == accountId
            : request.GuestAccessTokenHash is not null && existing.GuestAccessTokenHash == request.GuestAccessTokenHash;
        if (!owned || (request.CustomerAccountId is null && GuestWindowClosed(existing, now)))
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.AttemptNotFound, "The payment attempt was not found.");
        }

        return existing.PropertyId == request.Request.PropertyId && string.Equals(existing.RequestFingerprint, request.RequestFingerprint, StringComparison.Ordinal)
            ? PaymentAttemptCreationResult.Replayed(Map(existing))
            : PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.IdempotencyConflict, IdempotencyConflictMessage);
    }

    private static bool GuestWindowClosed(PaymentAttempt attempt, DateTimeOffset now) => now >= attempt.CreatedAtUtc + PaymentAttemptLimits.GuestAccessWindow;

    private static string RandomHash() => Convert.ToHexString(SHA256.HashData(RandomNumberGenerator.GetBytes(32))).ToLowerInvariant();

    private static PaymentAttemptView Map(PaymentAttempt attempt) => new(
        attempt.Id, attempt.Status, attempt.CurrencyCode, attempt.TotalAmount, attempt.PayableAmount, attempt.CreatedAtUtc, attempt.ExpiresAtUtc,
        attempt.Provider, attempt.ProviderReference, attempt.ProviderSessionRef,
        attempt.CheckoutUrl is { } url && attempt.CheckoutTransactionDate is { } date ? new StoredCheckoutLink(url, date) : null, attempt.ProviderMerchant);

    private static async Task<PaymentAttemptCreationResult> RollbackResultAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, PaymentAttemptCreationResult result, CancellationToken cancellationToken)
    {
        await transaction.RollbackAsync(cancellationToken);
        return result;
    }
}
