using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

/// <summary>
/// BHA-CHECKOUT-001-PR15C2: finishes what Tx A started. After the pair is committed (or found, on a replay) this opens the gateway session OUTSIDE every transaction and lock (Tx B), keeps its reference in a short transaction (Tx C1,
/// <see cref="IPaymentAttemptStore.RecordSessionAsync"/>) and only then says "usable". The reference sent to the gateway is always the one stored with the attempt, so a retry never makes a new one, and nothing here waits on another request: two
/// requests that arrive together both ask the gateway for the same reference and the adapter's idempotency (<see cref="IPaymentCheckoutGateway"/>) makes it one logical session. The clock is read just before the gateway call and again before a link is
/// shown; the attempt's own expiry (<c>now &gt;= ExpiresAtUtc</c>) is final here: nothing is reopened or extended. Only the gateway call has a guarded failure (<see cref="PaymentGatewayUnavailableException"/> or a timeout); a database
/// failure before Tx C1 commits simply reaches the caller and the same request can be sent again.
/// </summary>
public sealed class PaymentAttemptSessionCreation(IPaymentAttemptCreation inner, IPaymentAttemptStore store, IPaymentCheckoutGateway? gateway, TimeProvider clock) : IPaymentAttemptCreation
{
    private const string SessionUnavailable = "The payment session is not available right now. Send the same request again.";
    private const string AttemptExpired = "The payment attempt has expired.";

    public async Task<PaymentAttemptCreationResult> CreateAsync(string? idempotencyKey, string? guestAttemptToken, PaymentAttemptRequest request, CancellationToken cancellationToken, System.Net.IPAddress? clientAddress = null)
    {
        // The address is not passed to the wrapped creation: it is no part of what makes two requests the same.
        var made = await inner.CreateAsync(idempotencyKey, guestAttemptToken, request, cancellationToken);
        return made.Status is PaymentAttemptCreationStatus.Created or PaymentAttemptCreationStatus.Replayed && made.Attempt is { } attempt
            ? await CompleteAsync(made.Status == PaymentAttemptCreationStatus.Created, attempt, clientAddress, cancellationToken)
            : made;
    }

    private async Task<PaymentAttemptCreationResult> CompleteAsync(bool createdNow, PaymentAttemptView attempt, System.Net.IPAddress? clientAddress, CancellationToken cancellationToken)
    {
        if (IsAdvanced(attempt.Status))
        {
            return PaymentAttemptCreationResult.Replayed(attempt);
        }

        var now = Now();
        if (attempt.Status == PaymentAttemptStatus.Expired || now >= attempt.ExpiresAtUtc)
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.AttemptExpired, AttemptExpired);
        }

        if (gateway is null || !string.Equals(gateway.Provider, attempt.Provider, StringComparison.Ordinal))
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.ProviderUnavailable, "No payment provider is available.");
        }

        // PR17A8B: a provider that binds a merchant gives no link, new or stored, to an attempt that has none; the merchant is never inferred from a link or from configuration.
        if (gateway.BindsMerchant && attempt.ProviderMerchant is null)
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.SessionUnavailable, SessionUnavailable);
        }

        if (attempt is { Status: PaymentAttemptStatus.AwaitingPayment, ProviderSessionRef: { } stored })
        {
            // A stored-link gateway never falls back to rebuilding: a row without a whole, acceptable stored link shows none.
            return gateway.StoresCheckoutUrl ? PublishStored(createdNow, attempt) : Publish(createdNow, attempt, stored);
        }

        // Tx B: no transaction and no lock is open here.
        PaymentSessionCreated? answer;
        try
        {
            answer = await gateway.CreateSessionAsync(new CreatePaymentSession(attempt.AttemptId, attempt.ProviderReference, attempt.PayableAmount, attempt.ExpiresAtUtc, clientAddress, attempt.ProviderMerchant), cancellationToken);
        }
        catch (Exception exception) when (exception is PaymentGatewayUnavailableException or TimeoutException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.SessionUnavailable, SessionUnavailable);
        }

        string reference;
        StoredCheckoutLink? link = null;
        if (gateway.StoresCheckoutUrl)
        {
            if (!PaymentCheckoutLinks.TryAcceptStored(gateway, answer, out reference, out var accepted))
            {
                return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.SessionUnavailable, SessionUnavailable);
            }

            link = accepted;
        }
        else if (!PaymentCheckoutLinks.TryAccept(gateway, answer, out reference))
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.SessionUnavailable, SessionUnavailable);
        }

        var recorded = await store.RecordSessionAsync(attempt.AttemptId, reference, link, cancellationToken, answer?.ProviderMerchant);
        if (recorded.Status == PaymentSessionRecordStatus.MerchantMismatch || recorded.Attempt is not { } after)
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.SessionUnavailable, SessionUnavailable);
        }

        return after.Status switch
        {
            PaymentAttemptStatus.Expired => PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.AttemptExpired, AttemptExpired),
            // A stored-link gateway: whoever committed first owns the session, and every request (its own or a later one with another answer) is shown what was committed, never what it offered.
            PaymentAttemptStatus.AwaitingPayment when link is not null && recorded.Status is PaymentSessionRecordStatus.Recorded or PaymentSessionRecordStatus.ReferenceConflict => PublishStored(createdNow, after),
            PaymentAttemptStatus.AwaitingPayment when recorded.Status == PaymentSessionRecordStatus.Recorded && after.ProviderSessionRef == reference => Publish(createdNow, after, reference),
            { } status when IsAdvanced(status) => PaymentAttemptCreationResult.Replayed(after),
            _ => PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.SessionUnavailable, SessionUnavailable)
        };
    }

    /// <summary>The last look before a link is shown: still inside the attempt's life, and the link rebuilds from the stored reference.</summary>
    private PaymentAttemptCreationResult Publish(bool createdNow, PaymentAttemptView attempt, string reference)
    {
        if (Now() >= attempt.ExpiresAtUtc)
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.AttemptExpired, AttemptExpired);
        }

        if (!PaymentCheckoutLinks.TryBuild(gateway!, reference, out var url))
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.SessionUnavailable, SessionUnavailable);
        }

        return (createdNow ? PaymentAttemptCreationResult.Created(attempt) : PaymentAttemptCreationResult.Replayed(attempt)) with { CheckoutUrl = url };
    }

    /// <summary>The last look before a stored link is shown: still inside the attempt's life, and the link read back from the store passes the provider's link policy as it is.</summary>
    private PaymentAttemptCreationResult PublishStored(bool createdNow, PaymentAttemptView attempt)
    {
        if (Now() >= attempt.ExpiresAtUtc)
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.AttemptExpired, AttemptExpired);
        }

        if (!PaymentCheckoutLinks.IsValidSessionRef(attempt.ProviderSessionRef) || !PaymentCheckoutLinks.TryPublishStored(gateway!, attempt.StoredLink, out var url))
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.SessionUnavailable, SessionUnavailable);
        }

        return (createdNow ? PaymentAttemptCreationResult.Created(attempt) : PaymentAttemptCreationResult.Replayed(attempt)) with { CheckoutUrl = url };
    }

    private static bool IsAdvanced(PaymentAttemptStatus status) =>
        status is PaymentAttemptStatus.Confirmed or PaymentAttemptStatus.NeedsReview or PaymentAttemptStatus.Cancelled or PaymentAttemptStatus.Failed;

    private DateTimeOffset Now() => clock.GetUtcNow().ToUniversalTime();
}

/// <summary>Adds the checkout link to a read: only for the owner (the wrapped read decides that), only while the attempt is AwaitingPayment and unexpired, only with a stored reference and the capability of the attempt's own provider. Read only: it never calls the gateway.</summary>
public sealed class PaymentAttemptSessionRead(IPaymentAttemptRead inner, IPaymentCheckoutGateway? gateway, TimeProvider clock) : IPaymentAttemptRead
{
    public async Task<PaymentAttemptReadResult> GetAsync(Guid attemptId, string? guestAttemptToken, CancellationToken cancellationToken)
    {
        var read = await inner.GetAsync(attemptId, guestAttemptToken, cancellationToken);
        if (read.Attempt is null)
        {
            return read;
        }

        // One sample judges the expiry and is what the client is told, so the two can never disagree.
        var now = clock.GetUtcNow().ToUniversalTime();
        read = read with { ServerTimeUtc = now };
        if (read.Attempt is not { Status: PaymentAttemptStatus.AwaitingPayment, ProviderSessionRef: { } reference } attempt || gateway is null ||
            !string.Equals(gateway.Provider, attempt.Provider, StringComparison.Ordinal) || now >= attempt.ExpiresAtUtc ||
            (gateway.BindsMerchant && attempt.ProviderMerchant is null))
        {
            return read;
        }

        // A stored-link gateway shows the stored link or nothing; it never rebuilds one.
        var shown = gateway.StoresCheckoutUrl
            ? PaymentCheckoutLinks.IsValidSessionRef(reference) && PaymentCheckoutLinks.TryPublishStored(gateway, attempt.StoredLink, out var stored) ? stored : null
            : PaymentCheckoutLinks.TryBuild(gateway, reference, out var built) ? built : null;
        return shown is null ? read : read with { CheckoutUrl = shown };
    }
}
