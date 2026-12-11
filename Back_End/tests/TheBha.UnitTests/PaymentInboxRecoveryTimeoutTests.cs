using TheBha.Application.Payments;

namespace TheBha.UnitTests;

/// <summary>
/// BHA-CHECKOUT-001-PR16M: the optional per-lookup limit of <see cref="PaymentInboxRecovery"/>. A row whose lookup outlives the limit is Unavailable and the batch goes on; the order is decided by the cancellation the limit raises (a gateway that waits for it), and the
/// 30-second wait on each call is only a fail-safe. The caller's own cancellation always wins, and a caller that gives no limit sees no change.
/// </summary>
public sealed class PaymentInboxRecoveryTimeoutTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-09T03:00:00Z");
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);

    private static PaymentInboxEntry Entry(int n) => new(Guid.Parse($"00000000-0000-0000-0000-{n:D12}"), "fake-test", $"evt_{n}", $"ref_{n}", T0.AddSeconds(n));

    private sealed class Reader(params PaymentInboxEntry[] entries) : IPaymentInboxReader
    {
        public Task<PaymentInboxKey?> ReadUpperBoundAsync(CancellationToken cancellationToken) => Task.FromResult<PaymentInboxKey?>(new PaymentInboxKey(entries[^1].ReceivedAtUtc, entries[^1].Id));

        public Task<IReadOnlyList<PaymentInboxEntry>> ReadReceivedAsync(PaymentInboxKey? after, PaymentInboxKey bound, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PaymentInboxEntry>>(entries);
    }

    private sealed class Gateway(Func<string, CancellationToken, Task<GatewayReferenceStatus>> answer) : IPaymentGateway
    {
        public string Provider => "fake-test";
        public List<string> Asked { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public List<string> Exited { get; } = [];

        public Task<PaymentSessionCreated> CreateSessionAsync(CreatePaymentSession request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public GatewayNotification VerifyNotification(GatewayNotificationEnvelope envelope) => throw new NotSupportedException();

        public async Task<GatewayReferenceStatus> QueryByReferenceAsync(string providerReference, CancellationToken cancellationToken)
        {
            Asked.Add(providerReference);
            Tokens.Add(cancellationToken);
            try
            {
                return await answer(providerReference, cancellationToken);
            }
            finally
            {
                Exited.Add(providerReference);
            }
        }
    }

    private static GatewayReferenceStatus Status(string reference) => new(reference, [], null);

    /// <summary>Waits for the cancellation only, so the limit (or the caller) is what ends it.</summary>
    private static Task Hang(CancellationToken token) => Task.Delay(Timeout.InfiniteTimeSpan, token);

    [Fact]
    public async Task Without_a_limit_the_gateway_gets_the_callers_own_token_and_nothing_changes()
    {
        using var caller = new CancellationTokenSource();
        var gateway = new Gateway((reference, _) => Task.FromResult(Status(reference)));

        var batch = await new PaymentInboxRecovery(new Reader(Entry(1)), [gateway]).RecoverAsync(null, 10, caller.Token).WaitAsync(FailSafe);

        Assert.Equal(PaymentInboxLookupOutcome.Looked, Assert.Single(batch.Lookups).Outcome);
        Assert.Equal(caller.Token, Assert.Single(gateway.Tokens));
    }

    [Fact]
    public async Task A_lookup_that_outlives_the_limit_is_Unavailable_is_awaited_to_its_exit_and_the_next_row_gets_a_limit_of_its_own()
    {
        var gateway = new Gateway(async (reference, token) =>
        {
            if (reference == "ref_1")
            {
                await Hang(token); // leaves by cancellation only
            }

            return Status(reference);
        });

        var batch = await new PaymentInboxRecovery(new Reader(Entry(1), Entry(2)), [gateway], TimeSpan.FromMilliseconds(100)).RecoverAsync(null, 10, CancellationToken.None).WaitAsync(FailSafe);

        Assert.Equal([PaymentInboxLookupOutcome.Unavailable, PaymentInboxLookupOutcome.Looked], batch.Lookups.Select(item => item.Outcome));
        Assert.Equal(["ref_1", "ref_2"], gateway.Asked);
        Assert.Equal(["ref_1", "ref_2"], gateway.Exited); // the slow lookup had left before the batch went on: nothing runs on in the background
        Assert.True(gateway.Tokens[0].IsCancellationRequested); // ended by the limit...
        Assert.False(gateway.Tokens[1].IsCancellationRequested); // ...and the second row's limit is its own
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_adapter_that_wraps_the_cancellation_or_answers_after_the_limit_is_still_Unavailable_and_the_batch_goes_on(bool wraps)
    {
        var gateway = new Gateway(async (reference, token) =>
        {
            if (reference == "ref_2")
            {
                return Status(reference);
            }

            try
            {
                await Hang(token);
            }
            catch (OperationCanceledException) when (wraps)
            {
                throw new InvalidOperationException("wrapped by the adapter");
            }
            catch (OperationCanceledException)
            {
            }

            return FakeAnswer(reference); // an answer that arrives after the limit
        });

        var batch = await new PaymentInboxRecovery(new Reader(Entry(1), Entry(2)), [gateway], TimeSpan.FromMilliseconds(100)).RecoverAsync(null, 10, CancellationToken.None).WaitAsync(FailSafe);

        Assert.Equal([PaymentInboxLookupOutcome.Unavailable, PaymentInboxLookupOutcome.Looked], batch.Lookups.Select(item => item.Outcome));
        Assert.Null(batch.Lookups[0].Status); // a late answer is not kept
    }

    private static GatewayReferenceStatus FakeAnswer(string reference) => new(reference, [new GatewayCharge("txn_late", GatewayChargeState.Paid, 1_000_000, "VND", "merchant-synthetic")], null);

    /// <summary>What the adapter does once the caller has cancelled (it learns of it from its token, after the lookup began).</summary>
    public enum AfterCancel
    {
        ThrowsCancellation,
        WrapsIt,
        AnswersAnyway
    }

    /// <summary>The lookup of row 1 is started, the caller then cancels, and only then does the adapter end in the way <paramref name="mode"/> says. The signal is a barrier with a deadline; nothing is ordered by sleeping.</summary>
    private static async Task<(PaymentInboxRecoveryBatch? Batch, Exception? Error, Gateway Gateway)> CancelledDuringLookupAsync(TimeSpan? limit, AfterCancel mode, int rows = 2)
    {
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway(async (reference, token) =>
        {
            if (reference == "ref_2")
            {
                return Status(reference);
            }

            started.SetResult();
            try
            {
                await Hang(token);
            }
            catch (OperationCanceledException) when (mode == AfterCancel.WrapsIt)
            {
                throw new InvalidOperationException("wrapped by the adapter");
            }
            catch (OperationCanceledException) when (mode == AfterCancel.AnswersAnyway)
            {
            }

            return Status(reference);
        });
        var run = new PaymentInboxRecovery(new Reader([.. Enumerable.Range(1, rows).Select(Entry)]), [gateway], limit).RecoverAsync(null, 10, caller.Token);
        await started.Task.WaitAsync(FailSafe);
        await caller.CancelAsync();
        try
        {
            return (await run.WaitAsync(FailSafe), null, gateway);
        }
        catch (Exception exception) when (exception is not TimeoutException)
        {
            return (null, exception, gateway);
        }
    }

    [Theory]
    [InlineData(AfterCancel.ThrowsCancellation)]
    [InlineData(AfterCancel.WrapsIt)]
    [InlineData(AfterCancel.AnswersAnyway)]
    public async Task With_a_limit_the_callers_cancellation_is_raised_whether_the_adapter_throws_wraps_or_answers_and_the_next_row_is_not_asked(AfterCancel mode)
    {
        var (batch, error, gateway) = await CancelledDuringLookupAsync(TimeSpan.FromHours(1), mode);

        Assert.Null(batch);
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(["ref_1"], gateway.Asked);
    }

    [Fact]
    public async Task Without_a_limit_a_cancellation_the_adapter_throws_after_the_caller_cancelled_is_raised_and_the_next_row_is_not_asked()
    {
        var (batch, error, gateway) = await CancelledDuringLookupAsync(null, AfterCancel.ThrowsCancellation);

        Assert.Null(batch);
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(["ref_1"], gateway.Asked);
    }

    [Theory]
    [InlineData(AfterCancel.WrapsIt, PaymentInboxLookupOutcome.Failed)] // as before: only a cancellation is passed on, any other error is Failed
    [InlineData(AfterCancel.AnswersAnyway, PaymentInboxLookupOutcome.Looked)] // as before: no check is added after the await
    public async Task Without_a_limit_the_baseline_classification_is_kept_when_the_caller_cancelled_and_the_adapter_did_not_throw_a_cancellation(AfterCancel mode, PaymentInboxLookupOutcome expected)
    {
        var (batch, error, gateway) = await CancelledDuringLookupAsync(null, mode, rows: 1); // one row: the loop itself checks the caller's token before every row, as it always did

        Assert.Null(error);
        Assert.Equal([expected], batch!.Lookups.Select(item => item.Outcome));
        Assert.Equal(["ref_1"], gateway.Asked);
    }

    /// <summary>What the adapter throws for row 1. An enum, not an Exception, so that every data row has a stable name for the CI list and TRX to match.</summary>
    public enum AdapterError
    {
        Plain,
        GatewayUnavailable,
        Timeout,
        OwnCancellation
    }

    private static Exception Thrown(AdapterError error) => error switch
    {
        AdapterError.Plain => new InvalidOperationException("provider detail"),
        AdapterError.GatewayUnavailable => new PaymentGatewayUnavailableException(),
        AdapterError.Timeout => new TimeoutException(),
        _ => new OperationCanceledException() // the adapter's own cancellation while the caller has not cancelled
    };

    [Theory]
    [InlineData(AdapterError.Plain, PaymentInboxLookupOutcome.Failed)]
    [InlineData(AdapterError.GatewayUnavailable, PaymentInboxLookupOutcome.Unavailable)]
    [InlineData(AdapterError.Timeout, PaymentInboxLookupOutcome.Unavailable)]
    [InlineData(AdapterError.OwnCancellation, PaymentInboxLookupOutcome.Unavailable)]
    public async Task Without_a_limit_an_error_is_classified_as_before_and_the_next_row_is_asked(AdapterError kind, PaymentInboxLookupOutcome expected)
    {
        var error = Thrown(kind);
        var gateway = new Gateway((reference, _) => reference == "ref_1" ? throw error : Task.FromResult(Status(reference)));

        var batch = await new PaymentInboxRecovery(new Reader(Entry(1), Entry(2)), [gateway]).RecoverAsync(null, 10, CancellationToken.None).WaitAsync(FailSafe);

        Assert.Equal([expected, PaymentInboxLookupOutcome.Looked], batch.Lookups.Select(item => item.Outcome));
        Assert.Equal(["ref_1", "ref_2"], gateway.Asked);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_limit_is_positive_or_null(int milliseconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentInboxRecovery(new Reader(Entry(1)), [], TimeSpan.FromMilliseconds(milliseconds)));

    private const long MaxTicks = 4_294_967_294L * TimeSpan.TicksPerMillisecond; // what CancelAfter accepts, in ticks

    [Theory]
    [InlineData(1L, true)] // the smallest positive limit
    [InlineData(MaxTicks, true)] // exactly 4_294_967_294 ms
    [InlineData(MaxTicks + 1, false)] // one tick more
    [InlineData(long.MaxValue, false)] // TimeSpan.MaxValue
    public void A_limit_is_accepted_up_to_what_CancelAfter_takes_and_refused_above_it_at_construction(long ticks, bool accepted)
    {
        var limit = TimeSpan.FromTicks(ticks);

        if (accepted)
        {
            Assert.NotNull(new PaymentInboxRecovery(new Reader(Entry(1)), [], limit));
            return;
        }

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentInboxRecovery(new Reader(Entry(1)), [], limit));
        Assert.Equal("lookupTimeout", error.ParamName);
    }

    [Fact]
    public async Task The_longest_accepted_limit_runs_a_lookup_without_failing_the_batch()
    {
        var gateway = new Gateway((reference, _) => Task.FromResult(Status(reference)));

        var batch = await new PaymentInboxRecovery(new Reader(Entry(1)), [gateway], PaymentInboxRecovery.MaxLookupTimeout).RecoverAsync(null, 10, CancellationToken.None).WaitAsync(FailSafe);

        Assert.Equal(PaymentInboxLookupOutcome.Looked, Assert.Single(batch.Lookups).Outcome);
    }
}
