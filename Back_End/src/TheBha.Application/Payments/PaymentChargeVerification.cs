using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>The part of an attempt a charge is compared with: found by the exact <c>(Provider, ProviderReference)</c>, nothing else. The status is deliberately not here: what a verified charge means for an attempt is decided later, under a lock.</summary>
public sealed record PaymentAttemptSnapshot(Guid AttemptId, Guid PropertyId, long PayableAmount);

/// <summary>Reads the attempt that owns one merchant reference, exactly (no case folding, no trimming). A single finished read: no transaction or lock stays open.</summary>
public interface IPaymentAttemptSnapshotReader
{
    Task<PaymentAttemptSnapshot?> FindAsync(string provider, string providerReference, CancellationToken cancellationToken);
}

/// <summary>The merchant id that is right for a provider at a Property, from the server's own data and never from a notification or a lookup answer. Null or blank means the server has no basis to say.</summary>
public interface IPaymentExpectedMerchants
{
    Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken);
}

public enum PaymentChargeVerificationOutcome
{
    /// <summary>The lookup did not end in a provider answer for a stored reference: nothing to compare.</summary>
    NotVerifiable,

    /// <summary>The provider answered about another reference than the one stored on the inbox row. Nothing is compared and no attempt is read.</summary>
    ReferenceMismatch,

    /// <summary>No attempt has this provider and reference. Distinct from an attempt that was found and then differs.</summary>
    NoAttempt,

    /// <summary>An attempt was found but the server has no expected merchant for its Property: no basis to verify, never a match.</summary>
    NoExpectedMerchant,

    /// <summary>An attempt was found and its expected merchant is known; <see cref="PaymentChargeVerification.Verdicts"/> say what each Paid transaction came to.</summary>
    Compared
}

[Flags]
public enum PaymentChargeDivergence
{
    None = 0,
    Amount = 1,
    Currency = 2,
    Merchant = 4
}

public enum PaymentChargeVerdictKind
{
    /// <summary>Amount equals the attempt's PayableAmount, currency is VND and the merchant is the expected one.</summary>
    Matched,

    /// <summary>At least one of amount, currency and merchant differs; <see cref="PaymentChargeVerdict.Divergence"/> lists every one.</summary>
    Diverged,

    /// <summary>The same transaction id appears more than once in the answer with different data; neither copy is believed.</summary>
    Conflicting
}

/// <summary>One Paid transaction, by its own id.</summary>
public sealed record PaymentChargeVerdict(string ProviderTransactionId, PaymentChargeVerdictKind Kind, PaymentChargeDivergence Divergence);

/// <summary>
/// What one lookup came to. <see cref="Verdicts"/> has one entry per Paid transaction that has a storable id, in the order the provider listed them; an id repeated with identical data appears once. <see cref="UnidentifiedPaidCharges"/> counts Paid
/// entries with no storable id: they get no verdict, but they are not dropped silently. A total without transactions gives no verdict either (see <c>Lookup.Status.PaidTotalVnd</c>).
/// </summary>
public sealed record PaymentChargeVerification(
    PaymentReferenceLookup Lookup,
    PaymentChargeVerificationOutcome Outcome,
    Guid? AttemptId = null,
    Guid? PropertyId = null,
    IReadOnlyList<PaymentChargeVerdict>? Verdicts = null,
    int UnidentifiedPaidCharges = 0,
    IReadOnlyList<PaymentObservedCharge>? Observed = null)
{
    public IReadOnlyList<PaymentChargeVerdict> Verdicts { get; } = Verdicts ?? [];

    /// <summary>The Paid transactions that have a storable id, as the provider reported them, whatever became of the attempt and merchant checks (set for <see cref="PaymentChargeVerificationOutcome.Compared"/>, <see cref="PaymentChargeVerificationOutcome.NoExpectedMerchant"/> and <see cref="PaymentChargeVerificationOutcome.NoAttempt"/>).</summary>
    public IReadOnlyList<PaymentObservedCharge> Observed { get; } = Observed ?? [];
}

/// <summary>One Paid transaction with a storable id, by that id. <see cref="Charge"/> is the reported data, or the first listed copy when the id was reported more than once with different data (<see cref="Conflicting"/>), in which case no copy is believed.</summary>
public sealed record PaymentObservedCharge(GatewayCharge Charge, bool Conflicting);

/// <summary>
/// BHA-CHECKOUT-001-PR16C, S2 §4.6 item 2 without any consequence: compares what the provider itself answered about a stored reference (the lookup of <see cref="PaymentInboxRecovery"/>, already finished) with the attempt that owns that reference and
/// with the merchant the server expects. Nothing comes from a notification: state, amount, currency and merchant are the provider's lookup answer, and only a transaction the provider reports Paid under a storable id is considered at all. This class never
/// calls the provider, writes nothing, assigns no first-detection time and does not read the attempt's status: a <see cref="PaymentChargeVerdictKind.Matched"/> is an input that a later slice must check again under its lock before any money is applied.
/// Its two reads each finish before it returns. It has no logger.
/// </summary>
public sealed class PaymentChargeVerifier(IPaymentAttemptSnapshotReader attempts, IPaymentExpectedMerchants merchants)
{
    /// <summary>The webhook path: an inbox row's finished lookup. Only the provider, stored reference and answer of it are read.</summary>
    public Task<PaymentChargeVerification> VerifyAsync(PaymentInboxLookup lookup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        return VerifyAsync(lookup.ToReferenceLookup(), cancellationToken);
    }

    public async Task<PaymentChargeVerification> VerifyAsync(PaymentReferenceLookup lookup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        if (lookup is not { Outcome: PaymentInboxLookupOutcome.Looked, Status: { } status, ProviderReference: { } reference })
        {
            return new PaymentChargeVerification(lookup, PaymentChargeVerificationOutcome.NotVerifiable);
        }

        if (!string.Equals(status.ProviderReference, reference, StringComparison.Ordinal))
        {
            return new PaymentChargeVerification(lookup, PaymentChargeVerificationOutcome.ReferenceMismatch);
        }

        var unidentified = (status.Charges ?? []).Count(charge => charge is { State: GatewayChargeState.Paid }
            && !PaymentNotificationIntake.IsStorable(charge.ProviderTransactionId, PaymentFieldLimits.ProviderTransactionId));
        var observed = new List<PaymentObservedCharge>();
        foreach (var transaction in (status.Charges ?? []).Where(charge => charge is not null && PaymentNotificationIntake.IsStorable(charge.ProviderTransactionId, PaymentFieldLimits.ProviderTransactionId))
                     .GroupBy(charge => charge.ProviderTransactionId, StringComparer.Ordinal))
        {
            var copies = transaction.ToList();
            if (copies.All(charge => charge.State != GatewayChargeState.Paid))
            {
                continue; // Pending, Failed or Cancelled: not a collected charge
            }

            // GatewayCharge is a record: equality over the other five fields, so any difference between copies of one id is a conflict. The provider's paid-at (PR16G) is judged on its own, only from the Paid copies and as the instant it names (UTC, to the
            // microsecond PostgreSQL keeps): the same instant is the same, a copy that gives none adds nothing, and two different known instants contradict each other. The first one listed is what is kept.
            var paidAts = copies.Where(charge => charge.State == GatewayChargeState.Paid && charge.ProviderPaidAtUtc is not null)
                .Select(charge => PaymentChargeEvidence.NormalizeInstant(charge.ProviderPaidAtUtc!.Value)).Distinct().ToList();
            var conflicting = copies.Any(charge => WithoutPaidAt(charge) != WithoutPaidAt(copies[0])) || paidAts.Count > 1;
            observed.Add(new PaymentObservedCharge(copies[0] with { ProviderPaidAtUtc = paidAts.Count > 0 ? paidAts[0] : null }, conflicting));
        }

        if (await attempts.FindAsync(lookup.Provider, reference, cancellationToken) is not { } attempt)
        {
            return new PaymentChargeVerification(lookup, PaymentChargeVerificationOutcome.NoAttempt, UnidentifiedPaidCharges: unidentified, Observed: observed);
        }

        var expectedMerchant = await merchants.FindAsync(lookup.Provider, attempt.PropertyId, cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedMerchant))
        {
            return new PaymentChargeVerification(lookup, PaymentChargeVerificationOutcome.NoExpectedMerchant, attempt.AttemptId, attempt.PropertyId, UnidentifiedPaidCharges: unidentified, Observed: observed);
        }

        var verdicts = new List<PaymentChargeVerdict>();
        foreach (var item in observed)
        {
            var charge = item.Charge;
            if (item.Conflicting)
            {
                verdicts.Add(new PaymentChargeVerdict(charge.ProviderTransactionId, PaymentChargeVerdictKind.Conflicting, PaymentChargeDivergence.None));
                continue;
            }

            var divergence = PaymentChargeDivergence.None;
            divergence |= charge.AmountVnd == attempt.PayableAmount ? PaymentChargeDivergence.None : PaymentChargeDivergence.Amount;
            divergence |= string.Equals(charge.CurrencyCode, FolioEntry.Vnd, StringComparison.Ordinal) ? PaymentChargeDivergence.None : PaymentChargeDivergence.Currency;
            divergence |= string.Equals(charge.MerchantId, expectedMerchant, StringComparison.Ordinal) ? PaymentChargeDivergence.None : PaymentChargeDivergence.Merchant;
            verdicts.Add(new PaymentChargeVerdict(charge.ProviderTransactionId, divergence == PaymentChargeDivergence.None ? PaymentChargeVerdictKind.Matched : PaymentChargeVerdictKind.Diverged, divergence));
        }

        return new PaymentChargeVerification(lookup, PaymentChargeVerificationOutcome.Compared, attempt.AttemptId, attempt.PropertyId, verdicts, unidentified, observed);
    }

    private static GatewayCharge WithoutPaidAt(GatewayCharge charge) => charge with { ProviderPaidAtUtc = null };
}
