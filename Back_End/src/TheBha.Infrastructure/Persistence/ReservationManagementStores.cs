using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001-PR06: issues a guest management link inside the CALLER's transaction (contract on <see cref="IReservationManagementLinkIssuer"/>). It stores only the hash; the secret leaves only as the return value.
/// No transaction of its own on purpose: a link committed on its own, with no delivery stored beside it, would be a secret nobody holds.
/// </summary>
internal sealed class ReservationManagementLinkIssuer(
    TheBhaDbContext dbContext,
    TimeProvider timeProvider,
    IGuestAccessTokenGenerator generator) : IReservationManagementLinkIssuer
{
    public async Task<ReservationManagementLinkIssue> IssueAsync(Guid propertyId, Guid reservationId, TimeSpan? ttl, CancellationToken cancellationToken)
    {
        var lifetime = ttl ?? ReservationManagementRules.DefaultLinkTtl;
        if (lifetime <= TimeSpan.Zero || lifetime > ReservationManagementRules.MaxLinkTtl)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "The link lifetime must be positive and at most 30 days.");
        }

        var joined = dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException("A management link is issued inside the caller's transaction, so that it commits with the delivery that carries it.");
        if (joined.GetDbTransaction().IsolationLevel is not (IsolationLevel.ReadCommitted or IsolationLevel.Unspecified))
        {
            throw new InvalidOperationException("Issuing a management link needs a READ COMMITTED transaction.");
        }

        var eligible = await dbContext.Reservations
            .AsNoTracking()
            .AnyAsync(
                reservation => reservation.PropertyId == propertyId && reservation.Id == reservationId &&
                               reservation.Source == ReservationSource.Direct && reservation.CustomerAccountId == null,
                cancellationToken);
        if (!eligible)
        {
            return ReservationManagementLinkIssue.NotEligible();
        }

        var secret = generator.Generate();
        if (!ReservationManagementSecrets.TryHashLink(secret, out var hash))
        {
            throw new InvalidOperationException("The generated link secret is malformed.");
        }

        var now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        var expiresAt = ReservationManagementRules.TruncateToMicroseconds(now + lifetime);
        dbContext.ReservationManagementLinks.Add(new ReservationManagementLink(Guid.NewGuid(), propertyId, reservationId, hash, now, expiresAt));
        await dbContext.SaveChangesAsync(cancellationToken);
        return ReservationManagementLinkIssue.Issued(secret, expiresAt);
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR06: exchanges a link for a session in ONE READ COMMITTED transaction. The winner is decided by a single conditional UPDATE (unused, unexpired, this reservation): a second concurrent request waits
/// for the first row lock, re-evaluates, finds the link used and gets nothing. The session row is added in the same transaction, so a failure after the UPDATE rolls the consumption back too: the link stays usable and
/// no session exists. If the answer is lost after COMMIT the link is spent and the secret is not recoverable (by design: nothing stores it).
/// </summary>
internal sealed class ReservationManagementExchangeStore(TheBhaDbContext dbContext, TimeProvider timeProvider) : IReservationManagementExchangeStore
{
    public async Task<DateTimeOffset?> ExchangeAsync(Guid reservationId, string linkHash, string sessionHash, CancellationToken cancellationToken)
    {
        var now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var consumed = await dbContext.ReservationManagementLinks
            .Where(link => link.TokenHash == linkHash && link.ReservationId == reservationId && link.ConsumedAtUtc == null && link.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(set => set.SetProperty(link => link.ConsumedAtUtc, now), cancellationToken);
        if (consumed != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var link = await dbContext.ReservationManagementLinks
            .AsNoTracking()
            .Where(item => item.TokenHash == linkHash)
            .Select(item => new { item.Id, item.PropertyId })
            .SingleAsync(cancellationToken);
        var expiresAt = ReservationManagementRules.TruncateToMicroseconds(now + ReservationManagementRules.SessionTtl);
        dbContext.ReservationManagementSessions.Add(
            new ReservationManagementSession(Guid.NewGuid(), link.PropertyId, reservationId, link.Id, sessionHash, now, expiresAt));
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return expiresAt;
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR06: the private management read and the estimated-arrival update, for Direct reservations only. A caller sees a reservation only if it is exactly the signed-in customer's own, or a guest session
/// of that very reservation and Property is still live; nothing falls back from one to the other. The update takes the Reservation transition lock (the one a Direct cancellation takes), so it and a cancellation never
/// interleave; under that lock it re-reads authorization and status. It writes the arrival row and nothing else: no hold, status, inventory, price, folio, Calendar or outbox.
/// </summary>
internal sealed class ReservationManagementStore(
    TheBhaDbContext dbContext,
    TimeProvider timeProvider,
    IFolioReader folioReader,
    ReservationCancellationStore cancellation,
    SelfCancelPilot selfCancelPilot,
    ArrivalRequestPilot arrivalRequestPilot) : IReservationManagementStore
{
    private const string NotFound = "The requested Reservation does not exist.";

    /// <summary>The fixed server text kept on a reservation the customer cancels here (never request data).</summary>
    internal const string CustomerCancellationReason = "The booking was cancelled by the customer.";

    public async Task<ReservationManagementResult> GetAsync(Guid reservationId, ReservationManagementCaller caller, CancellationToken cancellationToken)
    {
        var now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        var reservation = await Accessible(reservationId, caller, now)
            .AsNoTracking()
            .Include(item => item.Units)
            .ThenInclude(unit => unit.Nights)
            .Include(item => item.PromotionApplication)
            .SingleOrDefaultAsync(cancellationToken);
        return reservation is null
            ? ReservationManagementResult.NotFound(NotFound)
            : await BuildAsync(reservation, caller, cancellationToken) is { } body
                ? ReservationManagementResult.Found(body)
                : ReservationManagementResult.NotFound(NotFound);
    }

    public async Task<ReservationManagementResult> UpdateEstimatedArrivalAsync(
        Guid reservationId,
        ReservationManagementCaller caller,
        DateOnly arrivalDate,
        TimeOnly arrivalTime,
        CancellationToken cancellationToken)
    {
        var now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Authorized before the lock, so only a caller who may manage this reservation can make anyone wait on it.
        if (!await Accessible(reservationId, caller, now).AnyAsync(cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationManagementResult.NotFound(NotFound);
        }

        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForReservationTransition(reservationId), cancellationToken);

        // Same bounded predicate again under the lock, with the time read NOW (not when the request began): a cancellation, or a session that expired while this request waited, is seen here.
        now = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        var reservation = await Accessible(reservationId, caller, now)
            .AsNoTracking()
            .Select(item => new { item.PropertyId, item.CheckIn, item.Status, item.CheckedInAtUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (reservation is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationManagementResult.NotFound(NotFound);
        }

        if (reservation.Status != ReservationStatus.Confirmed)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationManagementResult.Conflict("The arrival of a cancelled Reservation cannot be changed.");
        }

        // PR10A.2: the guest has arrived, so an estimate is moot. Same lock as the check-in, so the answer is the latest committed state.
        if (reservation.CheckedInAtUtc is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationManagementResult.Conflict("The arrival of a Reservation that has checked in cannot be changed.");
        }

        var timeZoneId = await dbContext.Properties
            .AsNoTracking()
            .Where(property => property.Id == reservation.PropertyId)
            .Select(property => property.TimeZone)
            .SingleAsync(cancellationToken);
        if (!EstimatedArrivalRules.TryCheckWindow(reservation.CheckIn, timeZoneId, arrivalDate, arrivalTime, out var error))
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationManagementResult.Invalid(error);
        }

        var estimate = await dbContext.ReservationArrivalEstimates.SingleOrDefaultAsync(item => item.ReservationId == reservationId, cancellationToken);
        if (estimate is null)
        {
            dbContext.ReservationArrivalEstimates.Add(
                new ReservationArrivalEstimate(reservation.PropertyId, reservationId, arrivalDate, arrivalTime, timeZoneId, now));
        }
        else
        {
            estimate.Replace(arrivalDate, arrivalTime, timeZoneId, now);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        var full = await dbContext.Reservations
            .AsNoTracking()
            .Include(item => item.Units)
            .ThenInclude(unit => unit.Nights)
            .Include(item => item.PromotionApplication)
            .SingleAsync(item => item.Id == reservationId, cancellationToken);
        var body = await BuildAsync(full, caller, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return body is null ? ReservationManagementResult.NotFound(NotFound) : ReservationManagementResult.Updated(body);
    }

    /// <summary>
    /// PR12A. Order: authorize (before any lock) → pilot and active Property → the reservation's transition lock (the one check-in, no-show, Staff and public cancel take) → authorize and judge again on what the lock
    /// shows → the shared cancellation. A guest's session expiry and the cutoff are judged at the one clock read made after every wait. Access that fails is a guest's 401 and an account's 404; access proven but a
    /// booking outside the pilot or at an inactive Property is a 404 for both, and nothing about the booking is said before access is proven.
    /// </summary>
    public async Task<ReservationManagementResult> CancelAsync(Guid reservationId, ReservationManagementCaller caller, CancellationToken cancellationToken)
    {
        // A write never mixes credentials: a signed-in account acts as that account only, so a guest cookie in the same request can not reach another reservation (the read keeps its either-credential rule).
        if (caller.CustomerAccountId is not null)
        {
            caller = caller with { SessionHash = null };
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var owned = await Accessible(reservationId, caller, ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow()))
            .AsNoTracking()
            .Select(item => new { item.PropertyId })
            .SingleOrDefaultAsync(cancellationToken);
        if (owned is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return NoAccess(caller);
        }

        if (!await EligibleAsync(owned.PropertyId, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationManagementResult.NotFound(NotFound);
        }

        // Source Direct (CK_Reservations_Source: no Hold), so this is the Direct transition lock.
        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForReservationTransition(reservationId), cancellationToken);

        // The same ownership again on what the lock shows, with no time in the predicate: the session's expiry is read as data and judged at the clock read below.
        var reservation = await OwnedBy(reservationId, caller)
            .Include(item => item.Units)
            .ThenInclude(unit => unit.Nights)
            .Include(item => item.PromotionApplication)
            .SingleOrDefaultAsync(cancellationToken);
        if (reservation is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return NoAccess(caller);
        }

        DateTimeOffset? sessionExpiresAt = null;
        if (caller.CustomerAccountId is null)
        {
            sessionExpiresAt = await dbContext.ReservationManagementSessions
                .AsNoTracking()
                .Where(session => session.SessionHash == caller.SessionHash && session.ReservationId == reservationId && session.PropertyId == reservation.PropertyId)
                .Select(session => (DateTimeOffset?)session.ExpiresAtUtc)
                .SingleOrDefaultAsync(cancellationToken);
        }

        if (!await EligibleAsync(reservation.PropertyId, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReservationManagementResult.NotFound(NotFound);
        }

        // D12 (PR16I): access proven and the lock held, before the replay and before any unit, assignment or inventory lock. A guest whose session has ended is refused as unauthorized first (a separate read of the clock; the
        // one the window uses is still read after every wait), so the payment type is never named to someone who is not a valid caller.
        if (await OnlinePaidReservation.IsAsync(dbContext, reservation.PropertyId, reservation.Id, cancellationToken))
        {
            var checkedAt = timeProvider.GetUtcNow();
            await transaction.RollbackAsync(cancellationToken);
            return sessionExpiresAt is { } ends && checkedAt >= ends
                ? ReservationManagementResult.Unauthorized("A valid reservation management session is required.")
                : ReservationManagementResult.OnlineSelfCancelUnavailable();
        }

        // A no-show is stored as Status Cancelled too: it is never answered as a replay and never overwritten.
        if (reservation.Status == ReservationStatus.Cancelled)
        {
            var at = timeProvider.GetUtcNow();
            var result = sessionExpiresAt is { } expires && at >= expires
                ? ReservationManagementResult.Unauthorized("A valid reservation management session is required.")
                : reservation.NoShowAtUtc is not null
                    ? ReservationManagementResult.Conflict("The Reservation was ended as a no-show and cannot be cancelled.")
                    : ReservationManagementResult.Cancelled();
            await transaction.RollbackAsync(cancellationToken);
            return result;
        }

        var outcome = await cancellation.CompleteAsync(transaction, reservation, CustomerCancellationReason, sessionExpiresAt, cancellationToken);
        return outcome.Status switch
        {
            ReservationCancellationStatus.Cancelled or ReservationCancellationStatus.Replayed => ReservationManagementResult.Cancelled(),
            ReservationCancellationStatus.Unauthorized => ReservationManagementResult.Unauthorized(outcome.Error!),
            ReservationCancellationStatus.Conflict => ReservationManagementResult.Conflict(outcome.Error!),
            _ => ReservationManagementResult.NotFound(NotFound)
        };
    }

    /// <summary>
    /// PR12C. Same skeleton as <see cref="CancelAsync"/>: an account acts alone, access is proven before the lock, the gate and an active Property decide a 404, the reservation's transition lock is taken, access and the gate
    /// are judged again on what the lock shows, and the guest's session expiry and the proposed instant are judged at the one clock read made after every wait. The existing Pending row of this kind is read only after the
    /// lock (read before it, two identical requests would both see none). A row is written only when the request is new, and only this table.
    /// </summary>
    public async Task<ArrivalRequestResult> RequestArrivalAsync(
        Guid reservationId,
        ReservationManagementCaller caller,
        ArrivalRequestKind kind,
        DateOnly arrivalDate,
        TimeOnly arrivalTime,
        CancellationToken cancellationToken)
    {
        if (caller.CustomerAccountId is not null)
        {
            caller = caller with { SessionHash = null };
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var owned = await Accessible(reservationId, caller, ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow()))
            .AsNoTracking()
            .Select(item => new { item.PropertyId })
            .SingleOrDefaultAsync(cancellationToken);
        if (owned is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return NoArrivalAccess(caller);
        }

        if (!arrivalRequestPilot.Allows(owned.PropertyId) || !await ActiveAsync(owned.PropertyId, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return ArrivalRequestResult.Of(ArrivalRequestOutcome.NotFound, NotFound);
        }

        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForReservationTransition(reservationId), cancellationToken);

        var reservation = await OwnedBy(reservationId, caller)
            .AsNoTracking()
            .Select(item => new { item.PropertyId, item.CheckIn, item.CheckOut, item.Status, item.CheckedInAtUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (reservation is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return NoArrivalAccess(caller);
        }

        DateTimeOffset? sessionExpiresAt = null;
        if (caller.CustomerAccountId is null)
        {
            sessionExpiresAt = await dbContext.ReservationManagementSessions
                .AsNoTracking()
                .Where(session => session.SessionHash == caller.SessionHash && session.ReservationId == reservationId && session.PropertyId == reservation.PropertyId)
                .Select(session => (DateTimeOffset?)session.ExpiresAtUtc)
                .SingleOrDefaultAsync(cancellationToken);
        }

        var allowed = arrivalRequestPilot.Allows(reservation.PropertyId) && await ActiveAsync(reservation.PropertyId, cancellationToken);
        var property = await dbContext.Properties
            .AsNoTracking()
            .Where(item => item.Id == reservation.PropertyId)
            .Select(item => new { item.TimeZone, item.CheckInTime, item.CheckOutTime })
            .SingleAsync(cancellationToken);
        var existing = await dbContext.ReservationArrivalRequests
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.ReservationId == reservationId && item.Kind == kind && item.Status == ArrivalRequestState.Pending, cancellationToken);

        // The one clock read, after every query that could have waited.
        var decidedAt = ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow());
        var result = Decide();
        if (result.Outcome != ArrivalRequestOutcome.Created)
        {
            await transaction.RollbackAsync(cancellationToken);
            return result;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;

        ArrivalRequestResult Decide()
        {
            // A guest proceeds only on a session of this reservation and Property that is still found here and ends strictly after this clock read: one that vanished since the access check above is no session (never a pass).
            if (caller.CustomerAccountId is null && (sessionExpiresAt is not { } expires || decidedAt >= expires))
            {
                return ArrivalRequestResult.Of(ArrivalRequestOutcome.Unauthorized, "A valid reservation management session is required.");
            }

            if (!allowed)
            {
                return ArrivalRequestResult.Of(ArrivalRequestOutcome.NotFound, NotFound);
            }

            // Access is proven by now, so the booking's state may be named. A no-show is stored as Cancelled too.
            if (reservation.Status != ReservationStatus.Confirmed || reservation.CheckedInAtUtc is not null)
            {
                return ArrivalRequestResult.Of(ArrivalRequestOutcome.NotAllowed, "An arrival request cannot be made for a Reservation that is cancelled, ended as a no-show or has checked in.");
            }

            // A replay of what is already Pending answers with the stored row, even if its time has passed since.
            if (existing is not null && existing.ArrivalDate == arrivalDate && existing.ArrivalTime == arrivalTime)
            {
                return ArrivalRequestResult.Replayed(ToDto(existing));
            }

            if (!TimeZoneInfo.TryFindSystemTimeZoneById(property.TimeZone, out var zone))
            {
                return ArrivalRequestResult.Of(ArrivalRequestOutcome.Unavailable, "Arrival requests are not available for this property right now.");
            }

            var refusal = ReservationArrivalRequestRules.Resolve(
                kind, reservation.CheckIn, reservation.CheckOut, property.CheckInTime, property.CheckOutTime, zone, arrivalDate, arrivalTime, out var arrivalAtUtc);
            if (refusal != ArrivalRequestRefusal.None)
            {
                return ArrivalRequestResult.Of(ArrivalRequestOutcome.Invalid, ArrivalRequestKinds.Describe(refusal, kind));
            }

            if (!ReservationArrivalRequestRules.IsAhead(arrivalAtUtc, decidedAt))
            {
                return ArrivalRequestResult.Of(ArrivalRequestOutcome.Invalid, "The requested arrival is no longer in the future.");
            }

            if (existing is not null)
            {
                return ArrivalRequestResult.Of(ArrivalRequestOutcome.Exists, "A request of this kind is already waiting with a different time; it cannot be changed or replaced here.");
            }

            var created = new ReservationArrivalRequest(
                Guid.NewGuid(), reservation.PropertyId, reservationId, kind, arrivalDate, arrivalTime, property.TimeZone, arrivalAtUtc, decidedAt);
            dbContext.ReservationArrivalRequests.Add(created);
            return ArrivalRequestResult.Created(ToDto(created));
        }
    }

    /// <summary>
    /// PR12G. Read-only: no transaction, lock, write, hint or outbox. Principal and order are the intake's: an account acts alone (a guest cookie beside it grants nothing), access is proven FIRST (a guest's 401, an account's 404),
    /// then the pilot and an active Property decide a 404, and only then is anything about the booking said. The state of the booking (checked in, cancelled, no-show) never hides the stored request: it only closes the
    /// <c>canStartAfterHoursRequest</c> hint. The request is the Pending one, else the latest decided one (<c>SubmittedAtUtc</c> then <c>Id</c>, both descending), cut to one row at PostgreSQL and scoped by Property and
    /// reservation. <c>approvedNoShowDeadlineUtc</c> is the stored decision-time value, never the booking's current deadline.
    /// </summary>
    public async Task<AfterHoursRequestReadResult> GetAfterHoursRequestAsync(Guid reservationId, ReservationManagementCaller caller, CancellationToken cancellationToken)
    {
        if (caller.CustomerAccountId is not null)
        {
            caller = caller with { SessionHash = null };
        }

        var booking = await Accessible(reservationId, caller, ReservationManagementRules.TruncateToMicroseconds(timeProvider.GetUtcNow()))
            .AsNoTracking()
            .Select(item => new { item.PropertyId, item.Status, item.CheckedInAtUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (booking is null)
        {
            return caller.CustomerAccountId is null
                ? AfterHoursRequestReadResult.Unauthorized("A valid reservation management session is required.")
                : AfterHoursRequestReadResult.NotFound(NotFound);
        }

        if (!arrivalRequestPilot.Allows(booking.PropertyId) || !await ActiveAsync(booking.PropertyId, cancellationToken))
        {
            return AfterHoursRequestReadResult.NotFound(NotFound);
        }

        var request = await dbContext.ReservationArrivalRequests
            .AsNoTracking()
            .Where(item => item.PropertyId == booking.PropertyId && item.ReservationId == reservationId && item.Kind == ArrivalRequestKind.AfterHoursArrival)
            .OrderByDescending(item => item.Status == ArrivalRequestState.Pending)
            .ThenByDescending(item => item.SubmittedAtUtc)
            .ThenByDescending(item => item.Id)
            .Select(item => new { item.Id, item.Status, item.ArrivalDate, item.ArrivalTime, item.TimeZoneId, item.SubmittedAtUtc, item.DecidedAtUtc, item.ApprovedNoShowDeadlineUtc })
            .FirstOrDefaultAsync(cancellationToken);
        var canStart = booking.Status == ReservationStatus.Confirmed && booking.CheckedInAtUtc is null && request?.Status != ArrivalRequestState.Pending;
        var dto = request is null
            ? null
            : new AfterHoursRequestDto(
                request.Id, request.Status, request.ArrivalDate, request.ArrivalTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), request.TimeZoneId, request.SubmittedAtUtc, request.DecidedAtUtc, request.ApprovedNoShowDeadlineUtc);
        return AfterHoursRequestReadResult.Found(new AfterHoursRequestStateDto(reservationId, canStart, dto));
    }

    private static ArrivalRequestDto ToDto(ReservationArrivalRequest request) => new(
        request.Id, request.Kind, request.ArrivalDate, request.ArrivalTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), request.TimeZoneId, request.SubmittedAtUtc, ArrivalRequestStatus.Pending); // only a Pending request is ever created or replayed here

    private static ArrivalRequestResult NoArrivalAccess(ReservationManagementCaller caller) =>
        caller.CustomerAccountId is null
            ? ArrivalRequestResult.Of(ArrivalRequestOutcome.Unauthorized, "A valid reservation management session is required.")
            : ArrivalRequestResult.Of(ArrivalRequestOutcome.NotFound, NotFound);

    private static ReservationManagementResult NoAccess(ReservationManagementCaller caller) =>
        caller.CustomerAccountId is null
            ? ReservationManagementResult.Unauthorized("A valid reservation management session is required.")
            : ReservationManagementResult.NotFound(NotFound);

    private async Task<bool> EligibleAsync(Guid propertyId, CancellationToken cancellationToken) =>
        selfCancelPilot.Allows(propertyId) && await ActiveAsync(propertyId, cancellationToken);

    private Task<bool> ActiveAsync(Guid propertyId, CancellationToken cancellationToken) =>
        dbContext.Properties.AsNoTracking().AnyAsync(property => property.Id == propertyId && property.IsActive, cancellationToken);

    /// <summary>The Direct reservation this caller owns, with no time condition (see <see cref="CancelAsync"/>): an account by its id, a guest by a session of this very reservation and Property.</summary>
    private IQueryable<Reservation> OwnedBy(Guid reservationId, ReservationManagementCaller caller)
    {
        var direct = dbContext.Reservations.Where(item => item.Id == reservationId && item.Source == ReservationSource.Direct);
        var sessionHash = caller.SessionHash ?? string.Empty;
        return caller.CustomerAccountId is { } accountId
            ? direct.Where(item => item.CustomerAccountId == accountId)
            : direct.Where(item =>
                dbContext.ReservationManagementSessions.Any(session =>
                    session.SessionHash == sessionHash && session.ReservationId == item.Id && session.PropertyId == item.PropertyId));
    }

    private IQueryable<Reservation> Accessible(Guid reservationId, ReservationManagementCaller caller, DateTimeOffset now)
    {
        var customerAccountId = caller.CustomerAccountId;
        var sessionHash = caller.SessionHash;
        return dbContext.Reservations
            .Where(item => item.Id == reservationId && item.Source == ReservationSource.Direct)
            .Where(item =>
                (customerAccountId != null && item.CustomerAccountId == customerAccountId) ||
                (sessionHash != null &&
                 dbContext.ReservationManagementSessions.Any(session =>
                     session.SessionHash == sessionHash && session.ReservationId == item.Id && session.PropertyId == item.PropertyId && session.ExpiresAtUtc > now)));
    }

    /// <summary>
    /// PR12B: the display hint of <see cref="ReservationManagementDto.CanSelfCancel"/>, from the same rules the POST applies, on one clock read and with no write, lock or hint: the write principal (an account acts alone,
    /// so a guest cookie beside another account's sign-in grants nothing), a guest session still valid, the pilot and an active Property, a Confirmed booking that has not checked in, and the shared window rule.
    /// </summary>
    private async Task<bool> CanSelfCancelAsync(Reservation reservation, ReservationManagementCaller caller, bool propertyActive, string timeZoneId, CancellationToken cancellationToken)
    {
        if (!propertyActive || !selfCancelPilot.Allows(reservation.PropertyId) ||
            reservation.Status != ReservationStatus.Confirmed || reservation.CheckedInAtUtc is not null ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var timeZone))
        {
            return false;
        }

        // D12 (PR16I): an order paid online is handled by the property, whatever the cutoff or the pilot would allow.
        if (await OnlinePaidReservation.IsAsync(dbContext, reservation.PropertyId, reservation.Id, cancellationToken))
        {
            return false;
        }

        var utcNow = timeProvider.GetUtcNow().ToUniversalTime();
        var principal = caller.CustomerAccountId is { } accountId
            ? reservation.CustomerAccountId == accountId
            : caller.SessionHash is { } hash &&
              await dbContext.ReservationManagementSessions.AsNoTracking().AnyAsync(
                  session => session.SessionHash == hash && session.ReservationId == reservation.Id && session.PropertyId == reservation.PropertyId && session.ExpiresAtUtc > utcNow,
                  cancellationToken);
        return principal && reservation.IsWithinCancellationWindow(utcNow, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, timeZone).DateTime));
    }

    private async Task<ReservationManagementDto?> BuildAsync(Reservation reservation, ReservationManagementCaller caller, CancellationToken cancellationToken)
    {
        var balance = await folioReader.GetBalanceAsync(reservation.PropertyId, reservation.Id, cancellationToken);
        if (balance.Balance is not { } folio)
        {
            return null;
        }

        var property = await dbContext.Properties
            .AsNoTracking()
            .Where(item => item.Id == reservation.PropertyId)
            .Select(item => new { item.TimeZone, item.IsActive })
            .SingleAsync(cancellationToken);
        var timeZoneId = property.TimeZone;
        var estimate = await dbContext.ReservationArrivalEstimates
            .AsNoTracking()
            .Where(item => item.ReservationId == reservation.Id)
            .SingleOrDefaultAsync(cancellationToken);
        var mapped = BookingHoldConfirmationStore.Map(reservation);
        return new ReservationManagementDto(
            mapped.ReservationId, mapped.ConfirmationNumber, mapped.Status, mapped.PropertyId, mapped.RoomTypeId, mapped.RatePlanId, mapped.FullName, mapped.CheckIn, mapped.CheckOut,
            mapped.Adults, mapped.Children, mapped.Rooms, mapped.CurrencyCode, mapped.TotalAmount, mapped.ConfirmedAtUtc, mapped.CancelledAtUtc, mapped.CancellationReason, mapped.Nights,
            mapped.ListTotalAmount, mapped.DiscountTotalAmount, mapped.AppliedPromotion, DirectReservationPaymentMethods.PayAtProperty,
            folio.State, folio.ReceivableAmount, folio.CollectedAmount, folio.BalanceDueAmount, timeZoneId,
            estimate is null
                ? null
                : new EstimatedArrivalDto(estimate.ArrivalDate, estimate.ArrivalTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), estimate.TimeZoneId, estimate.UpdatedAtUtc),
            await CanSelfCancelAsync(reservation, caller, property.IsActive, timeZoneId, cancellationToken));
    }
}
