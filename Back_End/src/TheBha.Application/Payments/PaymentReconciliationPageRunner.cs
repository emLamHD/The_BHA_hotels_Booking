namespace TheBha.Application.Payments;

/// <summary>What became of one candidate of a page: the candidate as the page read it and the single lookup's own result.</summary>
public sealed record PaymentReconciliationPageEntry(PaymentReconciliationCandidate Candidate, PaymentReconciliationLookupResult Result);

/// <summary>
/// One finished page. <see cref="Next"/> is the key of the last candidate READ (whatever became of it, a skip and an unavailable provider included) when the page was full, and null when it was short or empty. It says where the next read starts, never that
/// money settled: <c>Processed</c> only says the answer went through the money path, and its processing result says what became of each charge.
/// <para>
/// A page the outage breaker cut short (<see cref="StoppedByOutage"/>) is a PREFIX: <see cref="Entries"/> end with the answer that opened the breaker, and <see cref="Next"/> is the key of the last candidate HANDLED (never null, a short page included), so the next read
/// starts at the first candidate that was read and not asked. It does not end the pass.
/// </para>
/// </summary>
public sealed record PaymentReconciliationPage(IReadOnlyList<PaymentReconciliationPageEntry> Entries, PaymentReconciliationCandidateKey? Next, bool StoppedByOutage = false);

/// <summary>
/// BHA-CHECKOUT-001 active reconciliation, third part (S2 §4.6 item 3 iii, ADR 0012 D5.3): ONE call reads ONE page with <see cref="IPaymentReconciliationCandidateReader"/> and hands its candidates, one after the other in the reader's order, to
/// <see cref="PaymentReconciliationLookup"/>. A candidate that ends in any ordinary outcome (skipped for any reason, no gateway, unavailable, failed, processed) is reported and the next one is taken: no retry here, no second page read to find the end, no
/// transaction around the page (each store commits its own). The result comes back only when every candidate read has been handled. The page size bounds the candidates and the lookups of one call, not the rows PostgreSQL scans, the charges in an answer or the
/// time of the page.
/// <para>
/// A cancellation of the caller, or a failure the lookup does not turn into an outcome, stops the call at once and is raised: no later candidate is started, no cursor comes back (a cancellation seen while the LAST candidate was handled included), and what earlier candidates committed stays. The caller runs the same call
/// again from the same cursor and the existing recheck and idempotency make it safe: an attempt already settled is no longer a candidate, a charge already seen is not written twice and its first observation does not move. Nothing here is a host, a timer or
/// a stored cursor, and nothing calls it but tests.
/// </para>
/// <para>
/// With the outage breaker of a cycle (<see cref="PaymentReconciliationOutageBreaker"/>, optional) the answer that opens it ends the page at once: that candidate is the last one asked, the entries so far are returned as a prefix with
/// <see cref="PaymentReconciliationPage.StoppedByOutage"/> and <see cref="PaymentReconciliationPage.Next"/> is the key of that last candidate HANDLED (a short page included), so the candidates that were read and not asked are read again by the next call at the same cursor rules.
/// A cancellation of the caller seen at that moment still wins and nothing comes back.
/// </para>
/// </summary>
public sealed class PaymentReconciliationPageRunner(IPaymentReconciliationCandidateReader candidates, PaymentReconciliationLookup lookup)
{
    /// <param name="breaker">The outage breaker of the cycle (null: none, and the whole page is handled as before). An answer is taken as soon as it is whole; the one that opens it ends the page there, with a prefix (see <see cref="PaymentReconciliationPage"/>) and no further lookup. A breaker that is open already starts no read and no lookup: the prefix is empty and <see cref="PaymentReconciliationPage.Next"/> is <paramref name="after"/>.</param>
    public async Task<PaymentReconciliationPage> RunAsync(
        DateTimeOffset asOfUtc, PaymentReconciliationCandidateKey? after, int limit, CancellationToken cancellationToken, PaymentReconciliationOutageBreaker? breaker = null)
    {
        if (breaker is { IsOpen: true })
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new PaymentReconciliationPage([], after, true);
        }

        var page = await candidates.ReadAsync(asOfUtc, after, limit, cancellationToken);
        var entries = new List<PaymentReconciliationPageEntry>(page.Count);
        foreach (var candidate in page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await lookup.ReconcileAsync(candidate, cancellationToken);
            entries.Add(new PaymentReconciliationPageEntry(candidate, result));
            if (breaker?.Observe(candidate.Provider, result) == true)
            {
                // The answer that opened the breaker is the last one asked; a cancellation of the caller seen now still wins over the prefix.
                cancellationToken.ThrowIfCancellationRequested();
                return new PaymentReconciliationPage(entries, candidate.Key, true);
            }
        }

        // A cancellation reported while the last candidate was handled, with everything below returning normally, must not come back as a page and a cursor either.
        cancellationToken.ThrowIfCancellationRequested();
        return new PaymentReconciliationPage(entries, page.Count == limit ? page[^1].Key : null);
    }
}
