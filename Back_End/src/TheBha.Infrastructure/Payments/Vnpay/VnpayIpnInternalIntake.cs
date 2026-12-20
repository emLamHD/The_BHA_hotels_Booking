using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>
/// What <see cref="VnpayIpnInternalIntake"/> did with one callback, said inside the system only. It is not a response to the sender: no value is an <c>RspCode</c>, an acknowledgement, "paid", "failed" or "processed", and nothing here says anything about money.
/// The first three are refusals (nothing was written in either store). The next three name the TRIAGE table (<c>PaymentIpnObservations</c>), the last three name the INBOX (<c>PaymentProviderEvents</c>): the prefix is the only way the two destinations are told apart.
/// </summary>
public enum VnpayIpnIntakeOutcome
{
    /// <summary>The raw query is not a usable query: it is malformed, or its <c>vnp_TmnCode</c> is missing, repeated or ambiguous.</summary>
    QueryRefused,

    /// <summary>No configuration could be chosen to authenticate the callback: the merchant code is unknown, or not declared for IPN use.</summary>
    ConfigurationNotSelected,

    /// <summary>The selected configuration refused the callback (signature or field). No attempt was read.</summary>
    NotAuthentic,

    /// <summary>The callback is authentic, matched no attempt's merchant, and this call committed its triage row.</summary>
    ObservationRecorded,

    /// <summary>The triage table already holds this same content. It says nothing about the inbox, and the first row, with its time, is untouched.</summary>
    ObservationDuplicate,

    /// <summary>The triage table holds the same key with different content. Nothing was written or changed.</summary>
    ObservationConflict,

    /// <summary>The callback is authentic for the merchant bound to the attempt, and this call committed one <c>Received</c> inbox row: a prompt to look the payment up later, not a proof of money.</summary>
    InboxReceived,

    /// <summary>The inbox already holds this key, written by an authenticated IPN (source <see cref="PaymentProviderEventSource.VnpayAuthenticatedIpn"/>), with the same hash and the same reference. The first row is untouched. A row in the triage table never makes this answer.</summary>
    InboxDuplicate,

    /// <summary>The inbox holds this key with another hash, another reference, or no source or another source (a row some other path wrote). Nothing was written or changed, no source is given to the old row, and it is never reported as an ordinary duplicate.</summary>
    InboxConflict,
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-3: the one internal entry that takes a raw VNPAY IPN query and the provider name from a trusted context, has <see cref="VnpayIpnBoundMerchantAuthenticator"/> authenticate it (the callback is never rebuilt, and never goes through the generic POST webhook path),
/// and keeps it in at most ONE place: an authentic callback that did not match an attempt's merchant goes to <see cref="PaymentIpnObservationStore"/> (triage, for a person), and one that did goes to the inbox as exactly one <see cref="TheBha.Domain.Payments.PaymentEventProcessingStatus.Received"/> row
/// (<see cref="IPaymentAuthenticatedIpnInbox"/>, the one write that also stores the source <see cref="PaymentProviderEventSource.VnpayAuthenticatedIpn"/>, in the same INSERT) with the event id, hash and reference of the authenticated evidence. That row only says "look this payment up": the amount and the status code of the IPN are never a ground to write money, and the row is never marked processed, ignored or rejected here.
/// <para>
/// Each destination dedupes by its own key. A callback seen in triage before and matched now is a NEW inbox row; the triage row and its time stay. A replay of an inbox row is <see cref="VnpayIpnIntakeOutcome.InboxDuplicate"/> only when the committed row has the same hash and reference (read back by the store after its commit),
/// otherwise <see cref="VnpayIpnIntakeOutcome.InboxConflict"/>. A database failure, or a commit whose outcome is not known, is thrown by the store and is not turned into an answer here; the token goes down to the stores.
/// </para>
/// <para>
/// Nothing is registered, routed or logged (no logger: no query, signature, key or payload leaves it). It makes no QueryDR call, no recovery, no reconciliation and no money write, and it is public only because the test assembly has no access to internals.
/// </para>
/// </summary>
public sealed class VnpayIpnInternalIntake(
    VnpayIpnBoundMerchantAuthenticator authenticator,
    PaymentIpnObservationStore observations,
    IPaymentAuthenticatedIpnInbox inbox,
    TimeProvider clock)
{
    public async Task<VnpayIpnIntakeOutcome> ReceiveAsync(string provider, string? rawQuery, CancellationToken cancellationToken)
    {
        var result = await authenticator.AuthenticateAsync(provider, rawQuery, cancellationToken).ConfigureAwait(false);
        if (result.Evidence is not { } evidence)
        {
            return result.Outcome switch
            {
                VnpayIpnBoundOutcome.QueryRefused or VnpayIpnBoundOutcome.MerchantFieldMissing or VnpayIpnBoundOutcome.MerchantFieldDuplicate or VnpayIpnBoundOutcome.MerchantFieldAmbiguous => VnpayIpnIntakeOutcome.QueryRefused,
                VnpayIpnBoundOutcome.NoMerchantConfiguration or VnpayIpnBoundOutcome.MerchantNotPermitted => VnpayIpnIntakeOutcome.ConfigurationNotSelected,
                VnpayIpnBoundOutcome.NotAuthentic => VnpayIpnIntakeOutcome.NotAuthentic,
                _ => throw new InvalidOperationException("VNPAY IPN intake: the authenticator ended without evidence in a way this intake does not know."),
            };
        }

        if (evidence.Relation != VnpayIpnRelation.BoundMerchantMatched)
        {
            return await observations.RecordAsync(provider, evidence, cancellationToken).ConfigureAwait(false) switch
            {
                PaymentIpnObservationOutcome.Recorded => VnpayIpnIntakeOutcome.ObservationRecorded,
                PaymentIpnObservationOutcome.Duplicate => VnpayIpnIntakeOutcome.ObservationDuplicate,
                PaymentIpnObservationOutcome.Conflict => VnpayIpnIntakeOutcome.ObservationConflict,
                _ => throw new InvalidOperationException("VNPAY IPN intake: the triage store ended in a way this intake does not know."),
            };
        }

        var committed = await inbox.TryRecordAuthenticatedIpnAsync(provider, evidence, clock.GetUtcNow().ToUniversalTime(), cancellationToken).ConfigureAwait(false);
        if (committed is null)
        {
            return VnpayIpnIntakeOutcome.InboxReceived;
        }

        // A row of the same key that no authenticated IPN wrote (no source, or another one) is never a duplicate, whatever its hash and reference: it is not given a source and not overwritten.
        return string.Equals(committed.PayloadHash, evidence.PayloadHash, StringComparison.Ordinal) && string.Equals(committed.ProviderReference, evidence.ProviderReference, StringComparison.Ordinal)
            && committed.Source == PaymentProviderEventSource.VnpayAuthenticatedIpn
            ? VnpayIpnIntakeOutcome.InboxDuplicate
            : VnpayIpnIntakeOutcome.InboxConflict;
    }
}
