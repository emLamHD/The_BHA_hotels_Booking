namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-6: the one place that makes the two per-invocation inputs of <see cref="VnpayInboxQueryDrObserver.ObserveAsync"/> and calls it ONCE. Every invocation that goes on takes a new QueryDR request id (<c>Guid.NewGuid().ToString("N")</c>: 32 ASCII hex digits, the longest <c>vnp_RequestId</c> the builder accepts) and reads the clock once for the instant of the query,
/// which the builder writes as <c>vnp_CreateDate</c>. Neither is kept: this class holds only its two collaborators, so an id or an instant of one invocation can never reach another, and neither comes from the row id, the provider reference or the stored transaction date.
/// <para>
/// A token that is already cancelled stops BEFORE the clock and the id. After that the observer's own answer is returned as it is, and so is its cancellation: nothing is caught, turned into a timeout, retried or logged. The row, the attempt, the merchant and the stored date are the observer's and the lookup's business; this class reads no database and formats no date.
/// It registers nowhere, is routed to by nothing and schedules nothing: a test calls it. The observer stays read-only, so an invocation writes nothing.
/// </para>
/// </summary>
public sealed class VnpayInboxQueryDrInvoker
{
    private readonly VnpayInboxQueryDrObserver _observer;
    private readonly TimeProvider _time;

    public VnpayInboxQueryDrInvoker(VnpayInboxQueryDrObserver observer, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(observer);
        ArgumentNullException.ThrowIfNull(time);
        _observer = observer;
        _time = time;
    }

    public async Task<VnpayInboxQueryDrObservation> InvokeAsync(Guid inboxRowId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); // before the clock and the id: a cancelled caller costs neither
        var requestId = Guid.NewGuid().ToString("N");
        var queriedAt = _time.GetUtcNow();
        return await _observer.ObserveAsync(inboxRowId, requestId, queriedAt, cancellationToken).ConfigureAwait(false);
    }
}
