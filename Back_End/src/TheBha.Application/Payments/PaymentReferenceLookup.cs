namespace TheBha.Application.Payments;

/// <summary>
/// One finished lookup of a stored provider reference, as the money path (verify, capture, triage, Tx D) reads it: the provider and reference that were asked about, how the lookup ended and what the provider said. It says nothing about WHY the lookup was made. An
/// inbox row's lookup (<see cref="PaymentInboxLookup.ToReferenceLookup"/>) and an active reconciliation lookup both become one; an inbox row is never invented for the second.
/// </summary>
public sealed record PaymentReferenceLookup(string Provider, string? ProviderReference, PaymentInboxLookupOutcome Outcome, GatewayReferenceStatus? Status = null);

/// <summary>
/// The one way a provider is asked about a stored reference (BHA-CHECKOUT-001-PR16B and PR16M, moved here unchanged so the inbox sweep and the active reconciliation lookup cannot differ): exactly one gateway must answer to the provider name (compared ordinally),
/// else <see cref="PaymentInboxLookupOutcome.NoGateway"/> and no call is made. The provider is asked once; nothing is retried.
/// <para>
/// With no limit the path below is the baseline's. With one (<paramref name="lookupTimeout"/>), W3's order is applied once the adapter has ended, whether it answered or threw: the caller's cancellation, then only the limit having run out
/// (<see cref="PaymentInboxLookupOutcome.Unavailable"/>), then the usual classification. The gateway is given a token that the limit cancels; an answer that came after the limit is not trusted. The caller's cancellation always wins and is raised, even if the adapter
/// wrapped it in another exception. The caller must hold no transaction or lock.
/// </para>
/// </summary>
public static class PaymentGatewayReferenceLookup
{
    public static async Task<(PaymentInboxLookupOutcome Outcome, GatewayReferenceStatus? Status)> QueryAsync(
        IEnumerable<IPaymentGateway> gateways, string provider, string providerReference, TimeSpan? lookupTimeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gateways);
        var matching = gateways.Where(gateway => string.Equals(gateway.Provider, provider, StringComparison.Ordinal)).Take(2).ToList();
        if (matching.Count != 1)
        {
            return (PaymentInboxLookupOutcome.NoGateway, null);
        }

        using var limit = lookupTimeout is { } timeout ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        limit?.CancelAfter(lookupTimeout!.Value);
        try
        {
            var status = await matching[0].QueryByReferenceAsync(providerReference, limit?.Token ?? cancellationToken);
            if (limit is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (limit.IsCancellationRequested)
                {
                    return (PaymentInboxLookupOutcome.Unavailable, null); // an answer that came after the limit is not trusted
                }
            }

            return status is null ? (PaymentInboxLookupOutcome.Failed, null) : (PaymentInboxLookupOutcome.Looked, status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (limit is not null && cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested(); // the caller's cancellation wins, even when the adapter wrapped it
            throw;
        }
        catch (Exception) when (limit is { IsCancellationRequested: true })
        {
            return (PaymentInboxLookupOutcome.Unavailable, null);
        }
        catch (Exception exception) when (exception is PaymentGatewayUnavailableException or TimeoutException or OperationCanceledException)
        {
            return (PaymentInboxLookupOutcome.Unavailable, null);
        }
        catch (Exception)
        {
            return (PaymentInboxLookupOutcome.Failed, null);
        }
    }
}
