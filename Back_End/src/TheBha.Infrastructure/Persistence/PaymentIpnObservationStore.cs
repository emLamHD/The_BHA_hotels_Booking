using Microsoft.EntityFrameworkCore;
using Npgsql;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.Infrastructure.Persistence;

/// <summary>What <see cref="PaymentIpnObservationStore.RecordAsync"/> found. It says nothing about money and carries no provider response code.</summary>
public enum PaymentIpnObservationOutcome
{
    /// <summary>This call committed the row.</summary>
    Recorded,

    /// <summary>A committed row already holds this same authenticated content (read back, not assumed). It says that THIS content is stored, not what the callback relates to now: the relation and the time kept are the first ones.</summary>
    Duplicate,

    /// <summary>A committed row holds the same key and DIFFERENT authenticated content. Nothing was written or changed; no content is reported.</summary>
    Conflict,
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-2: keeps an authentic VNPAY IPN that did NOT match an attempt's merchant (<see cref="VnpayIpnRelation.NoAttempt"/>, <see cref="VnpayIpnRelation.MerchantNotBound"/>, <see cref="VnpayIpnRelation.MerchantMismatch"/>) in its own table. Its only input is the
/// evidence the authenticator returned (nothing else can make one) and the provider name the caller knows; a null evidence and a <see cref="VnpayIpnRelation.BoundMerchantMatched"/> one are refused before anything is written.
/// <para>
/// TRANSACTION: one <c>Add</c> and one <c>SaveChanges</c>, which commits before this returns; no advisory lock and no read before the write. The unique <c>(Provider, ProviderEventId)</c> index is the only guard. A unique violation of exactly that index is recognised as
/// <see cref="PaymentIpnObservationOutcome.Duplicate"/> only after the committed row is read back (PostgreSQL raises it once the other writer has committed) and found to hold the same authenticated content; different content under the same key is
/// <see cref="PaymentIpnObservationOutcome.Conflict"/>. Any other failure, including a unique violation of another constraint, a unique violation whose row cannot be read, or an outcome the caller could not see, propagates: it is never reported as stored.
/// </para>
/// <para>
/// It reads and writes no other table: not the inbox, not charge evidence, not a charge, a booking, a folio or the outbox. It is public because the test assembly has no access to internals; nothing registers it, and the only caller is <see cref="VnpayIpnInternalIntake"/>, which only a test host builds.
/// </para>
/// </summary>
public sealed class PaymentIpnObservationStore(TheBhaDbContext dbContext, TimeProvider timeProvider)
{
    private const string UniqueKeyIndex = "IX_PaymentIpnObservations_Provider_ProviderEventId";

    public async Task<PaymentIpnObservationOutcome> RecordAsync(string provider, VnpayIpnAuthenticEvidence evidence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var relation = evidence.Relation switch
        {
            VnpayIpnRelation.NoAttempt => PaymentIpnRelation.NoAttempt,
            VnpayIpnRelation.MerchantNotBound => PaymentIpnRelation.MerchantNotBound,
            VnpayIpnRelation.MerchantMismatch => PaymentIpnRelation.MerchantMismatch,
            _ => throw new ArgumentException("Only a callback that did not match an attempt's merchant is kept here.", nameof(evidence)),
        };

        dbContext.PaymentIpnObservations.Add(new PaymentIpnObservation(
            Guid.NewGuid(), provider, evidence.ProviderEventId, evidence.PayloadHash, evidence.ProviderReference, evidence.TmnCode, evidence.AmountVnd,
            evidence.ResponseCode, evidence.TransactionStatus, evidence.TransactionNo, evidence.PayDate, relation, timeProvider.GetUtcNow().ToUniversalTime()));
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return PaymentIpnObservationOutcome.Recorded;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: UniqueKeyIndex })
        {
            dbContext.ChangeTracker.Clear();
            var key = evidence.ProviderEventId;
            var committed = await dbContext.PaymentIpnObservations.AsNoTracking().Where(row => row.Provider == provider && row.ProviderEventId == key)
                .FirstOrDefaultAsync(cancellationToken);
            if (committed is null)
            {
                throw; // the row that made the index refuse is not visible: nothing is known to be stored
            }

            return committed.PayloadHash == evidence.PayloadHash && committed.ProviderReference == evidence.ProviderReference && committed.TmnCode == evidence.TmnCode
                && committed.AmountVnd == evidence.AmountVnd && committed.ResponseCode == evidence.ResponseCode && committed.TransactionStatus == evidence.TransactionStatus
                && committed.TransactionNo == evidence.TransactionNo && committed.PayDate == evidence.PayDate
                ? PaymentIpnObservationOutcome.Duplicate
                : PaymentIpnObservationOutcome.Conflict;
        }
    }
}
