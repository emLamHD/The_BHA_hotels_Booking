using Microsoft.EntityFrameworkCore;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Common;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Identity;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// Request, approve and close a refund request (contract on <see cref="IRefundRequestStore"/>). Deliberately not registered in DI. Each call runs its own transaction, takes <see cref="BookingAdvisoryLockKeys.ForPaymentAttempt"/> then
/// <see cref="BookingAdvisoryLockKeys.ForPaymentTransaction"/> of the Charge, and only then the <c>FOR SHARE</c> row locks on the right being used: a revocation either is seen or waits for the commit.
/// </summary>
public sealed class RefundRequestStore(TheBhaDbContext dbContext, TimeProvider timeProvider) : IRefundRequestStore
{
    private const string RequestKeyIndex = "IX_PaymentTransactions_RefundRequestKey";
    private const string CancellationKeyIndex = "IX_RefundCancellations_CancellationKey";

    private sealed record ChargeTarget(Guid AttemptId, string Provider, string ProviderTransactionId);

    public async Task<CreateRefundRequestResult> CreateRefundRequestAsync(CreateRefundRequest command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireId(command.PropertyId, nameof(command.PropertyId));
        RequireId(command.ChargeId, nameof(command.ChargeId));
        RequireId(command.RequesterStaffId, nameof(command.RequesterStaffId));
        var key = command.RequestKey;
        if (!Guid.TryParseExact(key, "D", out var parsed) || parsed == Guid.Empty || parsed.ToString("D") != key)
        {
            throw new DomainException("requestKey must be a non-empty GUID in lower-case D form.");
        }

        var digest = RefundRequest.Digest(command.ChargeId, command.PropertyId, command.Amount, command.RequesterStaffId, command.Reason);

        // Also before the first read of the Charge, so that someone without the right learns nothing about it.
        if (!await IsManagerAsync(command.PropertyId, command.RequesterStaffId, cancellationToken))
        {
            return new(CreateRefundRequestStatus.Forbidden);
        }

        if (await ResolveAsync(command.PropertyId, command.ChargeId, cancellationToken) is not { } target)
        {
            return new(CreateRefundRequestStatus.NotFound);
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        if (!await LockAsync(target, command.PropertyId, command.ChargeId, cancellationToken))
        {
            return new(CreateRefundRequestStatus.NotFound);
        }

        if (!await IsManagerAsync(command.PropertyId, command.RequesterStaffId, cancellationToken))
        {
            return new(CreateRefundRequestStatus.Forbidden);
        }

        // Replay before any headroom rule: a request for the whole amount must not be refused on its own reserve.
        var existing = await dbContext.PaymentTransactions.AsNoTracking()
            .Where(row => row.RefundRequestKey == key)
            .Select(row => (Guid?)row.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is { } existingId)
        {
            var same = await dbContext.RefundRequests.AsNoTracking()
                .AnyAsync(row => row.RefundId == existingId && row.PropertyId == command.PropertyId && row.ContentDigest == digest, cancellationToken);
            return same ? new(CreateRefundRequestStatus.Replayed, existingId) : new(CreateRefundRequestStatus.KeyConflict);
        }

        var charge = await dbContext.PaymentTransactions.SingleAsync(row => row.Id == command.ChargeId, cancellationToken);
        var now = timeProvider.GetUtcNow().ToUniversalTime(); // after the last lock: never earlier than what those locks protect
        PaymentTransaction refund;
        try
        {
            refund = charge.RequestRefund(Guid.NewGuid(), key, digest, command.Amount, now);
        }
        catch (DomainException)
        {
            return new(CreateRefundRequestStatus.NotRefundable);
        }

        dbContext.PaymentTransactions.Add(refund);
        dbContext.RefundRequests.Add(new RefundRequest(refund, command.PropertyId, command.RequesterStaffId, command.Reason, now));
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            dbContext.ChangeTracker.Clear(); // the tracked Charge still shows the reserve that was not saved
            // The same key on another Charge holds other locks, so it can pass the lookup; the unique index stops the second.
            if (exception is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: RequestKeyIndex } })
            {
                return new(CreateRefundRequestStatus.KeyConflict);
            }

            throw;
        }

        await transaction.CommitAsync(cancellationToken);
        return new(CreateRefundRequestStatus.Created, refund.Id);
    }

    public async Task<ApproveRefundRequestStatus> ApproveRefundRequestAsync(ApproveRefundRequest command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireId(command.PropertyId, nameof(command.PropertyId));
        RequireId(command.RefundId, nameof(command.RefundId));
        RequireId(command.ApproverStaffId, nameof(command.ApproverStaffId));
        var basis = RefundApproval.NormalizeBasis(command.Basis);
        if (await ApproveGrantAsync(command.PropertyId, command.ApproverStaffId, cancellationToken) is null)
        {
            return ApproveRefundRequestStatus.Forbidden;
        }

        var chargeId = await dbContext.RefundRequests.AsNoTracking()
            .Where(row => row.RefundId == command.RefundId && row.PropertyId == command.PropertyId)
            .Select(row => (Guid?)row.ChargeId)
            .SingleOrDefaultAsync(cancellationToken);
        if (chargeId is not { } charge || await ResolveAsync(command.PropertyId, charge, cancellationToken) is not { } target)
        {
            return ApproveRefundRequestStatus.NotFound;
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        if (!await LockAsync(target, command.PropertyId, charge, cancellationToken))
        {
            return ApproveRefundRequestStatus.NotFound;
        }

        var request = await dbContext.RefundRequests.AsNoTracking().SingleAsync(row => row.RefundId == command.RefundId, cancellationToken);
        var refund = await dbContext.PaymentTransactions.AsNoTracking().SingleAsync(row => row.Id == command.RefundId, cancellationToken);
        if (await ApproveGrantAsync(command.PropertyId, command.ApproverStaffId, cancellationToken) is not { } grantId)
        {
            return ApproveRefundRequestStatus.Forbidden;
        }

        var now = timeProvider.GetUtcNow().ToUniversalTime();
        if (command.ApproverStaffId == request.RequesterStaffId)
        {
            return ApproveRefundRequestStatus.SelfApproval;
        }

        if (await dbContext.RefundApprovals.AnyAsync(row => row.RefundId == command.RefundId, cancellationToken))
        {
            return ApproveRefundRequestStatus.AlreadyApproved;
        }

        if (refund.RefundStatus != PaymentRefundStatus.Requested)
        {
            return ApproveRefundRequestStatus.NotRequested;
        }

        // An integrity check, not an authority: what is about to be approved must still be what was asked.
        var digest = RefundRequest.Digest(refund.OriginalTransactionId!.Value, command.PropertyId, refund.Amount, request.RequesterStaffId, request.Reason);
        if (digest != request.ContentDigest || digest != refund.RequestFingerprint)
        {
            return ApproveRefundRequestStatus.ContentMismatch;
        }

        dbContext.RefundApprovals.Add(new RefundApproval(request, command.ApproverStaffId, grantId, basis, now));
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            dbContext.ChangeTracker.Clear();
            throw;
        }

        await transaction.CommitAsync(cancellationToken);
        return ApproveRefundRequestStatus.Approved;
    }

    public async Task<CancelRefundRequestStatus> CancelRefundRequestAsync(CancelRefundRequest command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireId(command.PropertyId, nameof(command.PropertyId));
        RequireId(command.RefundId, nameof(command.RefundId));
        RequireId(command.ActorStaffId, nameof(command.ActorStaffId));
        if (!Enum.IsDefined(command.Action))
        {
            throw new DomainException("action is not a refund cancellation action.");
        }

        var key = command.CancellationKey;
        if (!Guid.TryParseExact(key, "D", out var parsed) || parsed == Guid.Empty || parsed.ToString("D") != key)
        {
            throw new DomainException("cancellationKey must be a non-empty GUID in lower-case D form.");
        }

        var reasonCode = RefundCancellation.RequireReasonCode(command.ReasonCode);
        var note = RefundCancellation.NormalizeNote(command.Note);
        if (!(await CancellationRightAsync(command, cancellationToken)).Held)
        {
            return CancelRefundRequestStatus.Forbidden;
        }

        var found = await dbContext.RefundRequests.AsNoTracking()
            .Where(row => row.RefundId == command.RefundId && row.PropertyId == command.PropertyId)
            .Select(row => (Guid?)row.ChargeId)
            .SingleOrDefaultAsync(cancellationToken);
        if (found is not { } chargeId || await ResolveAsync(command.PropertyId, chargeId, cancellationToken) is not { } target)
        {
            return CancelRefundRequestStatus.NotFound;
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        if (!await LockAsync(target, command.PropertyId, chargeId, cancellationToken))
        {
            return CancelRefundRequestStatus.NotFound;
        }

        var right = await CancellationRightAsync(command, cancellationToken);
        if (!right.Held)
        {
            return CancelRefundRequestStatus.Forbidden;
        }

        // Replay before any state rule: the outcome being replayed is what changed the state.
        var stored = await dbContext.RefundCancellations.AsNoTracking().SingleOrDefaultAsync(row => row.CancellationKey == key, cancellationToken);
        if (stored is not null)
        {
            return (stored.RefundId, stored.PropertyId, stored.ActorStaffId, stored.Action, stored.ReasonCode, stored.Note)
                == (command.RefundId, command.PropertyId, command.ActorStaffId, command.Action, reasonCode, note)
                ? CancelRefundRequestStatus.Replayed
                : CancelRefundRequestStatus.KeyConflict;
        }

        var request = await dbContext.RefundRequests.AsNoTracking().SingleAsync(row => row.RefundId == command.RefundId, cancellationToken);
        var withdraw = command.Action == RefundCancellationAction.Withdraw;
        if (withdraw != (command.ActorStaffId == request.RequesterStaffId))
        {
            return withdraw ? CancelRefundRequestStatus.Forbidden : CancelRefundRequestStatus.SelfDisposition;
        }

        var refund = await dbContext.PaymentTransactions.SingleAsync(row => row.Id == command.RefundId, cancellationToken);
        if (refund.RefundStatus == PaymentRefundStatus.Cancelled)
        {
            return CancelRefundRequestStatus.AlreadyCancelled;
        }

        // Nothing begins or dispatches a refund yet. Whatever does must move the row off Requested, or record its start, under these same locks, and be checked here.
        if (refund.RefundStatus != PaymentRefundStatus.Requested || refund.ProviderTransactionId is not null)
        {
            return CancelRefundRequestStatus.NotCancellable;
        }

        var approved = await dbContext.RefundApprovals.AnyAsync(row => row.RefundId == command.RefundId, cancellationToken);
        if (approved != (command.Action == RefundCancellationAction.Cancel))
        {
            return approved ? CancelRefundRequestStatus.AlreadyApproved : CancelRefundRequestStatus.NotApproved;
        }

        // The same integrity check as Approve: the refund row must still be what was asked.
        var digest = RefundRequest.Digest(refund.OriginalTransactionId!.Value, command.PropertyId, refund.Amount, request.RequesterStaffId, request.Reason);
        if (digest != request.ContentDigest || digest != refund.RequestFingerprint)
        {
            return CancelRefundRequestStatus.ContentMismatch;
        }

        var charge = await dbContext.PaymentTransactions.SingleAsync(row => row.Id == chargeId, cancellationToken);
        var reserved = await dbContext.PaymentTransactions
            .Where(row => row.OriginalTransactionId == chargeId
                && (row.RefundStatus == PaymentRefundStatus.Requested || row.RefundStatus == PaymentRefundStatus.Submitted || row.RefundStatus == PaymentRefundStatus.Succeeded))
            .SumAsync(row => row.Amount, cancellationToken);
        if (charge.RefundReservedTotal != reserved)
        {
            return CancelRefundRequestStatus.ReserveMismatch;
        }

        var now = timeProvider.GetUtcNow().ToUniversalTime(); // after the last lock
        refund.Cancel(charge, now);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken); // the payment rows first: the insert guard requires the refund to be Cancelled
            dbContext.RefundCancellations.Add(new RefundCancellation(request, command.Action, command.ActorStaffId, right.GrantId, key, reasonCode, note, now));
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            dbContext.ChangeTracker.Clear();
            // The same key on another Charge holds other locks, so it can pass the lookup; the unique index stops the second.
            if (exception is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: CancellationKeyIndex } })
            {
                return CancelRefundRequestStatus.KeyConflict;
            }

            throw;
        }

        await transaction.CommitAsync(cancellationToken);
        return CancelRefundRequestStatus.Cancelled;
    }

    /// <summary>The right the action needs, locked <c>FOR SHARE</c> when a transaction is open: Manager membership to withdraw, an Approve grant to reject or cancel.</summary>
    private async Task<(bool Held, Guid? GrantId)> CancellationRightAsync(CancelRefundRequest command, CancellationToken cancellationToken)
    {
        if (command.Action == RefundCancellationAction.Withdraw)
        {
            return (await IsManagerAsync(command.PropertyId, command.ActorStaffId, cancellationToken), null);
        }

        var grantId = await ApproveGrantAsync(command.PropertyId, command.ActorStaffId, cancellationToken);
        return (grantId is not null, grantId);
    }

    // DomainGuard.RequiredId is internal to the Domain project.
    private static void RequireId(Guid value, string name)
    {
        if (value == Guid.Empty)
        {
            throw new DomainException($"{name} is required.");
        }
    }

    /// <summary>The Charge's attempt and provider identity, only when the Charge's own Property (through that attempt) is <paramref name="propertyId"/>.</summary>
    private Task<ChargeTarget?> ResolveAsync(Guid propertyId, Guid chargeId, CancellationToken cancellationToken) =>
        (from charge in dbContext.PaymentTransactions.AsNoTracking()
         join attempt in dbContext.PaymentAttempts.AsNoTracking() on charge.AttemptId equals (Guid?)attempt.Id
         where charge.Id == chargeId && charge.Kind == PaymentTransactionKind.Charge && attempt.PropertyId == propertyId
         select new ChargeTarget(attempt.Id, charge.Provider, charge.ProviderTransactionId!)).SingleOrDefaultAsync(cancellationToken);

    private async Task<bool> LockAsync(ChargeTarget target, Guid propertyId, Guid chargeId, CancellationToken cancellationToken)
    {
        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentAttempt(target.AttemptId), cancellationToken);
        await AdvisoryLockCoordinator.AcquireKeyAsync(dbContext, BookingAdvisoryLockKeys.ForPaymentTransaction(target.Provider, target.ProviderTransactionId), cancellationToken);
        dbContext.ChangeTracker.Clear(); // a row tracked before the lock wait would be handed back as it was then
        // A link only ever goes from null to a value, so a difference here is refused rather than retried.
        return await ResolveAsync(propertyId, chargeId, cancellationToken) == target;
    }

    private async Task<bool> IsManagerAsync(Guid propertyId, Guid staffId, CancellationToken cancellationToken) =>
        (await dbContext.Database.SqlQuery<Guid>(
            $"""
            SELECT m."StaffAccountId" AS "Value" FROM "StaffPropertyMemberships" m JOIN "StaffAccounts" s ON s."Id" = m."StaffAccountId"
            WHERE m."StaffAccountId" = {staffId} AND m."PropertyId" = {propertyId} AND m."Role" = {StaffRole.Manager} AND s."IsActive"
            FOR SHARE
            """).ToListAsync(cancellationToken)).Count == 1;

    // The predicates stay in the locking statement: after waiting for a revocation, PostgreSQL re-checks them on the new row.
    private async Task<Guid?> ApproveGrantAsync(Guid propertyId, Guid staffId, CancellationToken cancellationToken) =>
        (await dbContext.Database.SqlQuery<Guid>(
            $"""
            SELECT g."Id" AS "Value" FROM "StaffRefundGrants" g JOIN "StaffAccounts" s ON s."Id" = g."StaffAccountId"
            WHERE g."StaffAccountId" = {staffId} AND g."PropertyId" = {propertyId} AND g."Action" = {RefundApproval.ApproveAction} AND g."RevokedAtUtc" IS NULL AND s."IsActive"
            FOR SHARE
            """).ToListAsync(cancellationToken)).Select(id => (Guid?)id).SingleOrDefault();
}
