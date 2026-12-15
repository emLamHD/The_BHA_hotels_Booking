namespace TheBha.Application.Payments;

/// <summary>What became of one candidate of a page: the candidate as the page read it and the single lookup's own result.</summary>
public sealed record PaymentReconciliationPageEntry(PaymentReconciliationCandidate Candidate, PaymentReconciliationLookupResult Result);

/// <summary>
/// One finished page. <see cref="Next"/> is the key of the last candidate READ (whatever became of it, a skip and an unavailable provider included) when the page was full, and null when it was short or empty. It says where the next read starts, never that
/// money settled: <c>Processed</c> only says the answer went through the money path, and its processing result says what became of each charge.
/// </summary>
public sealed record PaymentReconciliationPage(IReadOnlyList<PaymentReconciliationPageEntry> Entries, PaymentReconciliationCandidateKey? Next);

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
/// </summary>
public sealed class PaymentReconciliationPageRunner(IPaymentReconciliationCandidateReader candidates, PaymentReconciliationLookup lookup)
{
    public async Task<PaymentReconciliationPage> RunAsync(DateTimeOffset asOfUtc, PaymentReconciliationCandidateKey? after, int limit, CancellationToken cancellationToken)
    {
        var page = await candidates.ReadAsync(asOfUtc, after, limit, cancellationToken);
        var entries = new List<PaymentReconciliationPageEntry>(page.Count);
        foreach (var candidate in page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(new PaymentReconciliationPageEntry(candidate, await lookup.ReconcileAsync(candidate, cancellationToken)));
        }

        // A cancellation reported while the last candidate was handled, with everything below returning normally, must not come back as a page and a cursor either.
        cancellationToken.ThrowIfCancellationRequested();
        return new PaymentReconciliationPage(entries, page.Count == limit ? page[^1].Key : null);
    }
}
