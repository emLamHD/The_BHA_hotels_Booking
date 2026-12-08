using TheBha.Application.Payments;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR16B P2: the order, the outcomes and the limits of the internal inbox recovery, with a stub reader and stub gateways (the real table and the restart are covered on PostgreSQL by the integration tests).</summary>
public sealed class PaymentInboxRecoveryTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-09T03:00:00Z");

    private static PaymentInboxEntry Entry(int n, string? reference = "ref", string provider = "fake-test") =>
        new(Guid.Parse($"00000000-0000-0000-0000-{n:D12}"), provider, $"evt_{n}", reference, T0.AddSeconds(n));

    private static GatewayReferenceStatus Status(string reference) => new(reference, [], null);

    private static PaymentInboxKey Key(PaymentInboxEntry entry) => new(entry.ReceivedAtUtc, entry.Id);

    /// <summary>The bound the stub reports is the key of the last entry unless told otherwise; a read answers with the entries it was built with, whatever it is asked.</summary>
    private sealed class StubReader(List<string> log, params PaymentInboxEntry[] entries) : IPaymentInboxReader
    {
        public PaymentInboxKey? Bound { get; set; } = entries.Length == 0 ? null : Key(entries[^1]);
        public int BoundReads { get; private set; }
        public (PaymentInboxKey? After, PaymentInboxKey Bound, int Limit)? Asked { get; private set; }

        public Task<PaymentInboxKey?> ReadUpperBoundAsync(CancellationToken cancellationToken)
        {
            log.Add("bound");
            BoundReads++;
            return Task.FromResult(Bound);
        }

        public Task<IReadOnlyList<PaymentInboxEntry>> ReadReceivedAsync(PaymentInboxKey? after, PaymentInboxKey bound, int limit, CancellationToken cancellationToken)
        {
            log.Add("read");
            Asked = (after, bound, limit);
            return Task.FromResult<IReadOnlyList<PaymentInboxEntry>>(entries);
        }
    }

    private sealed class StubGateway(List<string> log, string provider = "fake-test", Func<string, CancellationToken, Task<GatewayReferenceStatus>>? answer = null) : IPaymentGateway
    {
        public string Provider => provider;
        public List<string> Asked { get; } = [];

        public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope) => throw new NotSupportedException();

        public Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken)
        {
            log.Add("lookup");
            Asked.Add(providerReference);
            return answer?.Invoke(providerReference, cancellationToken) ?? Task.FromResult(Status(providerReference));
        }
    }

    [Fact]
    public async Task The_read_is_finished_before_the_first_lookup_and_each_lookup_uses_the_gateway_of_the_rows_provider_and_the_stored_reference_exactly()
    {
        var log = new List<string>();
        var fake = new StubGateway(log);
        var other = new StubGateway(log, "other");
        var reader = new StubReader(log, Entry(1, "MixedCase.Ref-1"), Entry(2, "ref_2", "other"));

        var batch = await new PaymentInboxRecovery(reader, [other, fake]).RecoverAsync(null, 10, CancellationToken.None);

        Assert.Equal(["bound", "read", "lookup", "lookup"], log);
        Assert.Equal(["MixedCase.Ref-1"], fake.Asked);
        Assert.Equal(["ref_2"], other.Asked);
        Assert.Equal([PaymentInboxLookupOutcome.Looked, PaymentInboxLookupOutcome.Looked], batch.Lookups.Select(lookup => lookup.Outcome));
        Assert.Equal(Status("MixedCase.Ref-1"), batch.Lookups[0].Status);
        Assert.True(batch.Finished); // fewer rows than the batch size: this sweep is read to its bound
        Assert.Equal((null, Key(Entry(2)), 10), reader.Asked);
    }

    [Fact]
    public async Task A_row_without_a_reference_or_without_exactly_one_gateway_is_reported_and_the_batch_goes_on()
    {
        var log = new List<string>();
        var fake = new StubGateway(log);
        var reader = new StubReader(log, Entry(1, null), Entry(2, "ref_2", "unknown"), Entry(3, "ref_3"));

        var twin = new StubGateway(log); // two gateways for one provider name: not guessed
        var batch = await new PaymentInboxRecovery(reader, [fake]).RecoverAsync(null, 10, CancellationToken.None);
        var ambiguous = await new PaymentInboxRecovery(new StubReader(log, Entry(4)), [fake, twin]).RecoverAsync(null, 10, CancellationToken.None);

        Assert.Equal([PaymentInboxLookupOutcome.MissingReference, PaymentInboxLookupOutcome.NoGateway, PaymentInboxLookupOutcome.Looked], batch.Lookups.Select(lookup => lookup.Outcome));
        Assert.Equal(PaymentInboxLookupOutcome.NoGateway, Assert.Single(ambiguous.Lookups).Outcome);
        Assert.Equal(["ref_3"], fake.Asked);
        Assert.Empty(twin.Asked);
    }

    [Theory]
    [InlineData(typeof(PaymentGatewayUnavailableException), PaymentInboxLookupOutcome.Unavailable)]
    [InlineData(typeof(TimeoutException), PaymentInboxLookupOutcome.Unavailable)]
    [InlineData(typeof(OperationCanceledException), PaymentInboxLookupOutcome.Unavailable)] // the adapter's own timeout, the caller did not cancel
    [InlineData(typeof(InvalidOperationException), PaymentInboxLookupOutcome.Failed)]
    public async Task A_lookup_that_fails_ends_only_its_own_row_and_the_next_row_is_still_asked(Type failure, PaymentInboxLookupOutcome outcome)
    {
        var log = new List<string>();
        var gateway = new StubGateway(log, answer: (reference, _) => reference == "ref_1" ? throw (Exception)Activator.CreateInstance(failure)! : Task.FromResult(Status(reference)));
        var reader = new StubReader(log, Entry(1, "ref_1"), Entry(2, "ref_2"));

        var batch = await new PaymentInboxRecovery(reader, [gateway]).RecoverAsync(null, 10, CancellationToken.None);

        Assert.Equal([outcome, PaymentInboxLookupOutcome.Looked], batch.Lookups.Select(lookup => lookup.Outcome));
        Assert.Null(batch.Lookups[0].Status);
        Assert.True(batch.Finished);
    }

    [Fact]
    public async Task A_gateway_that_gives_no_answer_is_a_failed_lookup_not_a_crash()
    {
        var gateway = new StubGateway([], answer: (_, _) => Task.FromResult<GatewayReferenceStatus>(null!));

        var batch = await new PaymentInboxRecovery(new StubReader([], Entry(1)), [gateway]).RecoverAsync(null, 10, CancellationToken.None);

        Assert.Equal(PaymentInboxLookupOutcome.Failed, Assert.Single(batch.Lookups).Outcome);
    }

    [Fact]
    public async Task The_callers_cancellation_is_raised_before_a_lookup_and_when_the_gateway_reports_it_and_never_becomes_an_outcome()
    {
        var log = new List<string>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var gateway = new StubGateway(log);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PaymentInboxRecovery(new StubReader(log, Entry(1)), [gateway]).RecoverAsync(null, 10, cancelled.Token));
        Assert.Empty(gateway.Asked);

        using var during = new CancellationTokenSource();
        var reporting = new StubGateway(log, answer: async (_, token) =>
        {
            await during.CancelAsync();
            token.ThrowIfCancellationRequested();
            return Status("unreachable");
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PaymentInboxRecovery(new StubReader(log, Entry(1), Entry(2)), [reporting]).RecoverAsync(null, 10, during.Token));
        Assert.Single(reporting.Asked); // the second row was not asked
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(PaymentInboxRecovery.MaxBatchSize + 1)]
    public async Task A_batch_is_bounded(int size)
    {
        var reader = new StubReader([], Entry(1));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new PaymentInboxRecovery(reader, []).RecoverAsync(null, size, CancellationToken.None));

        Assert.Null(reader.Asked);
        Assert.Equal(0, reader.BoundReads);
    }

    [Fact]
    public async Task An_empty_inbox_finishes_the_sweep_at_once_without_reading_a_page_or_asking_a_gateway()
    {
        var log = new List<string>();
        var gateway = new StubGateway(log);

        var batch = await new PaymentInboxRecovery(new StubReader(log), [gateway]).RecoverAsync(null, 10, CancellationToken.None);

        Assert.True(batch.Finished);
        Assert.Empty(batch.Lookups);
        Assert.Equal(["bound"], log);
    }

    [Fact]
    public async Task A_full_page_short_of_the_bound_gives_a_cursor_that_keeps_the_bound_and_a_later_batch_continues_the_same_sweep_without_a_new_bound()
    {
        var log = new List<string>();
        var bound = Key(Entry(5));
        var first = new StubReader(log, Entry(1), Entry(2)) { Bound = bound };
        var recovery = new PaymentInboxRecovery(first, [new StubGateway(log)]);

        var page = await recovery.RecoverAsync(null, 2, CancellationToken.None);

        Assert.False(page.Finished);
        Assert.Equal(new PaymentInboxCursor(bound, Key(Entry(2))), page.Next);

        var second = new StubReader(log, Entry(3), Entry(4)) { Bound = Key(Entry(9)) }; // a larger key has arrived meanwhile: this sweep must not move to it
        var next = await new PaymentInboxRecovery(second, [new StubGateway(log)]).RecoverAsync(page.Next, 2, CancellationToken.None);

        Assert.Equal(0, second.BoundReads);
        Assert.Equal((Key(Entry(2)), bound, 2), second.Asked);
        Assert.Equal(new PaymentInboxCursor(bound, Key(Entry(4))), next.Next);
    }

    [Fact]
    public async Task A_page_that_ends_on_the_bound_finishes_the_sweep_even_when_it_is_full_and_the_next_call_starts_again_from_the_beginning()
    {
        var log = new List<string>();
        var reader = new StubReader(log, Entry(1), Entry(2));

        var last = await new PaymentInboxRecovery(reader, [new StubGateway(log)]).RecoverAsync(null, 2, CancellationToken.None);

        Assert.True(last.Finished);
        Assert.Null(last.Next);

        var again = await new PaymentInboxRecovery(reader, [new StubGateway(log)]).RecoverAsync(null, 2, CancellationToken.None);

        Assert.Equal(2, reader.BoundReads); // a new sweep takes a new bound
        Assert.Equal((null, Key(Entry(2)), 2), reader.Asked); // and starts from the beginning
        Assert.Equal(2, again.Lookups.Count);
    }
}
