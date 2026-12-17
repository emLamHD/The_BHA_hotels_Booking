namespace TheBha.Application.Payments;

/// <summary>
/// BHA-CHECKOUT-001 reconciliation outage breaker: ONE counter, in memory, that belongs to one cycle and is shared by the retry-first phase and the scan. It counts the answers of the lookups in the order they were taken, for each provider apart:
/// <see cref="PaymentReconciliationLookupOutcome.Unavailable"/> adds one, <see cref="PaymentReconciliationLookupOutcome.Processed"/> (the provider answered) clears that provider's count, and everything else (Failed, an outcome that asked nobody) leaves it as it is.
/// When one provider reaches <see cref="Threshold"/> in a row the breaker opens and stays open: the cycle starts no further lookup. A new cycle makes a new breaker, nothing carries over, and the breaker writes and decides nothing else (what to keep, where to resume
/// and how long to wait are the callers'). The worker counts the answers a cycle returned with <see cref="Opens"/>, the same rule, so there is one policy and not two.
/// </summary>
public sealed class PaymentReconciliationOutageBreaker
{
    public const int Threshold = 5;

    private readonly Dictionary<string, int> _runs = new(StringComparer.Ordinal);

    public bool IsOpen { get; private set; }

    /// <summary>Takes one answer; true when the breaker is open after it (an open breaker counts nothing more).</summary>
    public bool Observe(string provider, PaymentReconciliationLookupResult result)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(result);
        if (IsOpen)
        {
            return true;
        }

        switch (result.Outcome)
        {
            case PaymentReconciliationLookupOutcome.Unavailable:
                var run = _runs.GetValueOrDefault(provider) + 1;
                _runs[provider] = run;
                IsOpen = run >= Threshold;
                break;
            case PaymentReconciliationLookupOutcome.Processed:
                _runs[provider] = 0;
                break;
        }

        return IsOpen;
    }

    /// <summary>Whether a breaker that took these answers, in this order, would open.</summary>
    public static bool Opens(IEnumerable<(string Provider, PaymentReconciliationLookupResult Result)> answers)
    {
        ArgumentNullException.ThrowIfNull(answers);
        var breaker = new PaymentReconciliationOutageBreaker();
        foreach (var (provider, result) in answers)
        {
            if (breaker.Observe(provider, result))
            {
                return true;
            }
        }

        return false;
    }
}
