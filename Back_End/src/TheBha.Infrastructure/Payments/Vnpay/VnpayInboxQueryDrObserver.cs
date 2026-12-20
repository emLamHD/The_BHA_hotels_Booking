using System.Text;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>Why a row was not taken to the lookup. Every value leaves BEFORE the lookup, so nothing was asked of the attempt table or of VNPAY. The order of this list is the order of the checks.</summary>
public enum VnpayInboxRowRefusal
{
    /// <summary>No committed inbox row has the id (a triage row of another table is not one).</summary>
    RowMissing,

    /// <summary>The row names another provider than the lookup's own <see cref="VnpayQueryDrBoundMerchantLookup.Provider"/>, the one it asks the attempt table about. The comparison is ordinal; the row's provider never chooses where the lookup goes.</summary>
    ProviderMismatch,

    /// <summary>The row is not an authenticated <see cref="PaymentEventProcessingStatus.Received"/> row: it is Processed, Ignored or Rejected, or its signature is not valid.</summary>
    NotReceived,

    /// <summary>The event id is not <c>ipn1:</c> and the row's own payload hash. That is a shape filter, NOT proof of where the row came from; the stored source is (see <see cref="SourceNotAuthenticatedIpn"/>).</summary>
    EventIdOutsideNamespace,

    /// <summary>The row carries no reference (written before it was kept). Nothing is guessed.</summary>
    ReferenceMissing,

    /// <summary>The reference is not <c>bha_</c> and 32 lower-case hex digits.</summary>
    ReferenceMalformed,

    /// <summary>BHA-CHECKOUT-001-PR17A9-5: the row's stored source is not <see cref="PaymentProviderEventSource.VnpayAuthenticatedIpn"/>: it has none (written by another path, or before the column existed) or another one. Nothing about the provider, the event id, the hash or the status makes up for it.</summary>
    SourceNotAuthenticatedIpn,
}

/// <summary>
/// How an observation ended. After <see cref="RowRefused"/> there are three families of failure, kept apart on purpose: nothing was asked or the request cannot be signed (<see cref="LookupRefused"/>, <see cref="InputInvalid"/>), the call did not bring a usable body
/// (<see cref="TransportFailed"/>), and a body arrived and was refused (<see cref="ResponseRejected"/>). None of them is "not found", "no collection reported" or a payment state. Only <see cref="Observed"/> carries what the mapper concluded.
/// </summary>
public enum VnpayInboxObservationStage
{
    /// <summary>The row stopped before the lookup; see <see cref="VnpayInboxQueryDrObservation.RowRefusal"/>.</summary>
    RowRefused,

    /// <summary>The lookup stopped before sending (no attempt, no bound merchant, no configuration, no QueryDR use, no stored date); see <see cref="VnpayInboxQueryDrObservation.Lookup"/>.</summary>
    LookupRefused,

    /// <summary>The transport refused data that cannot be signed. Nothing was sent.</summary>
    InputInvalid,

    /// <summary>Connection, TLS, time limit, redirect, HTTP status, size or encoding: the call brought no body for the verifier.</summary>
    TransportFailed,

    /// <summary>The verifier refused the body (signature, field, merchant, reference, amount ...).</summary>
    ResponseRejected,

    /// <summary>An authentic response about OUR merchant, reference and amount was mapped; see <see cref="VnpayInboxQueryDrObservation.Outcome"/>.</summary>
    Observed,
}

/// <summary>
/// What one observation came to, as a value for the caller. <see cref="Outcome"/> is set for <see cref="VnpayInboxObservationStage.Observed"/> only, <see cref="RowRefusal"/> for <see cref="VnpayInboxObservationStage.RowRefused"/> only, and <see cref="Lookup"/> for every stage after the row. It is not a payment state:
/// <see cref="VnpayQueryDrOutcomeKind.PaymentReported"/> and <see cref="VnpayQueryDrOutcomeKind.NoCollectionReported"/> are internal observations. <see cref="object.ToString"/> prints no member.
/// </summary>
public sealed record VnpayInboxQueryDrObservation
{
    private VnpayInboxQueryDrObservation(VnpayInboxObservationStage stage, VnpayInboxRowRefusal? rowRefusal = null, VnpayQueryDrLookupResult? lookup = null, VnpayQueryDrOutcome? outcome = null)
    {
        Stage = stage;
        RowRefusal = rowRefusal;
        Lookup = lookup;
        Outcome = outcome;
    }

    public VnpayInboxObservationStage Stage { get; }

    public VnpayInboxRowRefusal? RowRefusal { get; }

    public VnpayQueryDrLookupResult? Lookup { get; }

    public VnpayQueryDrOutcome? Outcome { get; }

    internal static VnpayInboxQueryDrObservation Refused(VnpayInboxRowRefusal refusal) => new(VnpayInboxObservationStage.RowRefused, rowRefusal: refusal);

    internal static VnpayInboxQueryDrObservation After(VnpayInboxObservationStage stage, VnpayQueryDrLookupResult lookup) => new(stage, lookup: lookup);

    internal static VnpayInboxQueryDrObservation Mapped(VnpayQueryDrLookupResult lookup, VnpayQueryDrOutcome outcome) => new(VnpayInboxObservationStage.Observed, lookup: lookup, outcome: outcome);

    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-4: the read-only join of one committed inbox row to ONE bound-merchant QueryDR lookup (<see cref="VnpayQueryDrBoundMerchantLookup"/>) and to <see cref="VnpayQueryDrOutcomeMapper"/>. It re-reads the row by its id (<see cref="IPaymentInboxRowReader"/>), requires the provider of the
/// injected lookup (<see cref="VnpayQueryDrBoundMerchantLookup.Provider"/>, ordinal), status <see cref="PaymentEventProcessingStatus.Received"/>, a well-formed reference and the stored source <see cref="PaymentProviderEventSource.VnpayAuthenticatedIpn"/>, and only then hands the row's reference to the lookup. Merchant, amount and stored transaction date come from the committed attempt inside the lookup, never from the row, the callback, its hash or the property's configuration.
/// The row read is finished before the lookup starts, and the lookup finishes its own database read before it waits for HTTP.
/// <para>
/// The mapper runs only for an authentic answer that the transport compared with that attempt's merchant, reference and amount; every other ending is kept in its own <see cref="VnpayInboxObservationStage"/>. NOTHING is written: the row stays <c>Received</c>, no inbox status changes, no charge, evidence, mismatch record, folio, booking or outbox row is made, no time of first observation is taken
/// and the vendor's <c>PayDate</c> is not read. It scans no inbox, claims no row, schedules nothing, retries nothing, logs nothing, and nothing registers it or routes to it: a test calls it, with a row the internal IPN intake wrote. The source is what says the row came from an authenticated IPN: only the dedicated write of the inbox store sets it, in the INSERT, and a row from any other path (or from before the column existed) has none and is refused here, whatever its provider, event id, hash or status. The <c>ipn1:</c> check stays a shape filter and proves nothing by itself.
/// </para>
/// </summary>
public sealed class VnpayInboxQueryDrObserver
{
    private const string EventIdPrefix = "ipn1:";
    private const string ReferencePrefix = "bha_";
    private const int ReferenceLength = 36; // "bha_" and 32 lower-case hex

    private readonly IPaymentInboxRowReader _rows;
    private readonly VnpayQueryDrBoundMerchantLookup _lookup;

    public VnpayInboxQueryDrObserver(IPaymentInboxRowReader rows, VnpayQueryDrBoundMerchantLookup lookup)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(lookup);
        _rows = rows;
        _lookup = lookup;
    }

    /// <summary>The request ID and the instant of the query are the caller's; so is the token, which reaches the row read, the attempt read and the transport.</summary>
    public async Task<VnpayInboxQueryDrObservation> ObserveAsync(Guid inboxRowId, string requestId, DateTimeOffset queriedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestId);
        var row = await _rows.FindAsync(inboxRowId, cancellationToken).ConfigureAwait(false); // finished before the lookup: nothing is held across it
        if (Refusal(row) is { } refusal)
        {
            return VnpayInboxQueryDrObservation.Refused(refusal);
        }

        var lookup = await _lookup.QueryAsync(row!.ProviderReference!, requestId, queriedAt, cancellationToken).ConfigureAwait(false);
        if (lookup.Outcome != VnpayQueryDrLookupOutcome.Called || lookup.Call is not { } call)
        {
            return VnpayInboxQueryDrObservation.After(VnpayInboxObservationStage.LookupRefused, lookup);
        }

        return call.Outcome switch
        {
            VnpayQueryDrCallOutcome.Verified when call.Transaction is { } transaction => VnpayInboxQueryDrObservation.Mapped(lookup, VnpayQueryDrOutcomeMapper.Map(transaction)),
            VnpayQueryDrCallOutcome.InvalidInput => VnpayInboxQueryDrObservation.After(VnpayInboxObservationStage.InputInvalid, lookup),
            VnpayQueryDrCallOutcome.ResponseRejected => VnpayInboxQueryDrObservation.After(VnpayInboxObservationStage.ResponseRejected, lookup),
            VnpayQueryDrCallOutcome.TransportFailure or VnpayQueryDrCallOutcome.Timeout or VnpayQueryDrCallOutcome.Redirected or VnpayQueryDrCallOutcome.HttpStatusNotSuccessful
                or VnpayQueryDrCallOutcome.ResponseTooLarge or VnpayQueryDrCallOutcome.ResponseNotUtf8 => VnpayInboxQueryDrObservation.After(VnpayInboxObservationStage.TransportFailed, lookup),
            _ => throw new InvalidOperationException("VNPAY inbox observation: the transport ended in a way this observer does not know."), // never mapped to a payment meaning
        };
    }

    private VnpayInboxRowRefusal? Refusal(PaymentInboxRow? row)
    {
        if (row is null)
        {
            return VnpayInboxRowRefusal.RowMissing;
        }

        if (!string.Equals(row.Provider, _lookup.Provider, StringComparison.Ordinal)) // the provider the lookup itself asks the attempt table about: one value, no second copy
        {
            return VnpayInboxRowRefusal.ProviderMismatch;
        }

        if (row.ProcessingStatus != PaymentEventProcessingStatus.Received || !row.SignatureValid)
        {
            return VnpayInboxRowRefusal.NotReceived;
        }

        if (!string.Equals(row.ProviderEventId, EventIdPrefix + row.PayloadHash, StringComparison.Ordinal))
        {
            return VnpayInboxRowRefusal.EventIdOutsideNamespace;
        }

        if (row.ProviderReference is null)
        {
            return VnpayInboxRowRefusal.ReferenceMissing;
        }

        if (!(row.ProviderReference is { Length: ReferenceLength } reference && reference.StartsWith(ReferencePrefix, StringComparison.Ordinal) && reference[ReferencePrefix.Length..].All(char.IsAsciiHexDigitLower)))
        {
            return VnpayInboxRowRefusal.ReferenceMalformed;
        }

        return row.Source == PaymentProviderEventSource.VnpayAuthenticatedIpn ? null : VnpayInboxRowRefusal.SourceNotAuthenticatedIpn;
    }
}
