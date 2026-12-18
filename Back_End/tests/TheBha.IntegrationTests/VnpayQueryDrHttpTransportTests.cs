using System.Net;
using System.Text;
using System.Text.Json;
using TheBha.Infrastructure.Payments.Vnpay;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A7C: offline contract of <see cref="VnpayQueryDrHttpTransport"/>. No network, no database, no DI, no sleep: the HTTP side is a fake <see cref="HttpMessageHandler"/>, the endpoint is a fixture on the reserved <c>.invalid</c> domain, the key is a made-up test key, and the time limit is a
/// hand-fired timer behind a fake <see cref="TimeProvider"/>, so every ordering is made by the test and none by a delay.
/// The response R1 is the literal of <c>VnpayQueryDrResponseVerifierTests</c>: its checksum was computed OUTSIDE the verifier (python3 hmac.new and openssl dgst -sha512 -hmac) over a hand-written string to sign, so the transport is tied to a vector the verifier did not produce.
/// A fake handler proves what this class does with what it is handed; it does NOT prove that the real host turned automatic redirect off or kept TLS validation: <see cref="The_offered_handler_keeps_redirect_and_decompression_off_and_tls_at_the_default"/> checks the handler this class offers, and the host must still be checked at the runtime gate.
/// There is no theory here: a theory row is named after its data and the gate that compares what the build lists with what ran needs the same name on both sides (#253). Everything is a Fact, and most loop over their cases.
/// </summary>
public sealed class VnpayQueryDrHttpTransportTests
{
    private const string Secret = "TEST_ONLY_FAKE_SECRET_QDRRESP_01";
    private const string Endpoint = "https://qdr-fixture.invalid/merchant_webapi/api/transaction";
    private const string Ref1 = "bha_0123456789abcdef0123456789abcdef";
    private const long Amount1 = 1_500_000;

    private const string R1Hash = "da91602beb55bf8845c6cca11475bdc227fc8a2d0d0afe318544d1332144dd02c9578b189a3e85df0520971b3a22a7d402b1fd70303c765a5f7ed5115d3986fa";

    private const string R1Json = "{\"vnp_ResponseId\":\"RESP20261231A001\",\"vnp_Command\":\"querydr\",\"vnp_ResponseCode\":\"00\",\"vnp_Message\":\"Query Success\",\"vnp_TmnCode\":\"TESTTMN1\",\"vnp_TxnRef\":\"bha0123456789abcdef0123456789abcdef\"," +
        "\"vnp_Amount\":\"150000000\",\"vnp_BankCode\":\"NCB\",\"vnp_PayDate\":\"20261231235812\",\"vnp_TransactionNo\":\"14012345\",\"vnp_TransactionType\":\"01\",\"vnp_TransactionStatus\":\"00\"," +
        "\"vnp_OrderInfo\":\"Pay booking bha-0001: deposit, night 2\",\"vnp_PromotionCode\":\"\",\"vnp_PromotionAmount\":\"\",\"vnp_SecureHash\":\"" + R1Hash + "\"}";

    private static VnpayQueryDrRequest Req(string? providerReference = null, string? tmnCode = null) => new(
        providerReference ?? Ref1, "20261231235800", "REQ20270101A001", new DateTimeOffset(2027, 1, 1, 0, 0, 5, TimeSpan.FromHours(7)), tmnCode ?? "TESTTMN1", "192.0.2.10", "Query bha booking");

    private static VnpayQueryDrHttpTransport Transport(HttpMessageHandler handler, TimeProvider? clock = null, string secret = Secret) =>
        new(new HttpClient(handler, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan }, new VnpayQueryDrHttpOptions(Endpoint, secret, TimeSpan.FromSeconds(30)), clock ?? TimeProvider.System);

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StreamContent(new FakeStream(Encoding.UTF8.GetBytes(json))) };

    private static HttpResponseMessage Ok(FakeStream stream) => new(HttpStatusCode.OK) { Content = new StreamContent(stream) };

    private static StubHandler Replying(string json) => new((_, _) => Task.FromResult(Ok(json)));

    private sealed class SentRequest(HttpMethod method, Uri? uri, string? contentType, byte[] body, bool hasAuthorization)
    {
        public HttpMethod Method { get; } = method;
        public Uri? Uri { get; } = uri;
        public string? ContentType { get; } = contentType;
        public byte[] Body { get; } = body;
        public bool HasAuthorization { get; } = hasAuthorization;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public List<SentRequest> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Sent.Add(new SentRequest(request.Method, request.RequestUri, request.Content?.Headers.ContentType?.ToString(), body, request.Headers.Authorization is not null));
            return await respond(request, cancellationToken);
        }
    }

    /// <summary>A non-seekable body (so there is no Content-Length of its own) that records how much was asked of it and whether it was disposed.</summary>
    private sealed class FakeStream : Stream
    {
        private readonly byte[]? _data;
        private readonly Func<Memory<byte>, CancellationToken, ValueTask<int>>? _read;
        private int _position;

        public FakeStream(byte[] data) => _data = data;

        public FakeStream(Func<Memory<byte>, CancellationToken, ValueTask<int>> read) => _read = read;

        public bool Disposed { get; private set; }

        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_read is not null)
            {
                var count = await _read(buffer, cancellationToken);
                BytesRead += count;
                return count;
            }

            var take = Math.Min(buffer.Length, _data!.Length - _position);
            _data.AsMemory(_position, take).CopyTo(buffer);
            _position += take;
            BytesRead += take;
            return take;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        /// <summary>An endless body of 'a': a reader that does not stop itself would never come back.</summary>
        public static FakeStream Endless() => new((buffer, _) =>
        {
            buffer.Span.Fill((byte)'a');
            return ValueTask.FromResult(buffer.Length);
        });

        /// <summary>A body that says it was asked to read, then waits until the token is cancelled.</summary>
        public static FakeStream Blocking(TaskCompletionSource entered) => new(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            return 0;
        });
    }

    private sealed class ManualClock : TimeProvider
    {
        public List<ManualTimer> Timers { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        public TimeSpan DueTime { get; private set; } = dueTime;

        public int Changes { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Changes++;
            DueTime = dueTime;
            return true;
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<T> Soon<T>(Task<T> task) => await task.WaitAsync(TimeSpan.FromSeconds(30)); // a safety net against a hung test, never an ordering

    private static async Task Soon(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(30));

    // ---- A1: one POST, built body, verified answer -------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task One_signed_POST_goes_to_the_https_endpoint_and_the_independently_signed_answer_is_verified()
    {
        var handler = Replying(R1Json);
        var result = await Soon(Transport(handler).QueryAsync(Req(), Amount1));

        Assert.Equal(VnpayQueryDrCallOutcome.Verified, result.Outcome);
        var transaction = result.Transaction!;
        Assert.Equal(("TESTTMN1", Ref1, Amount1, "00", "00", "01", "14012345", "20261231235812"),
            (transaction.TmnCode, transaction.ProviderReference, transaction.AmountVnd, transaction.ResponseCode, transaction.TransactionStatus, transaction.TransactionType, transaction.TransactionNo, transaction.PayDate));
        Assert.Null(result.Rejection);
        Assert.Null(result.HttpStatusCode);

        var sent = Assert.Single(handler.Sent);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal(Endpoint, sent.Uri!.ToString());
        Assert.Equal("https", sent.Uri.Scheme);
        Assert.Equal("application/json", sent.ContentType);
        Assert.False(sent.HasAuthorization);
        Assert.Equal(VnpayQueryDrRequestBuilder.Build(Req(), Secret), Encoding.UTF8.GetString(sent.Body));
    }

    [Fact]
    public async Task The_stored_transaction_date_is_sent_as_it_is_even_when_the_query_is_made_on_another_day()
    {
        var handler = Replying(R1Json);
        await Soon(Transport(handler).QueryAsync(Req(), Amount1));

        using var document = JsonDocument.Parse(Assert.Single(handler.Sent).Body);
        var root = document.RootElement;
        Assert.Equal("20261231235800", root.GetProperty("vnp_TransactionDate").GetString());
        Assert.Equal("20270101000005", root.GetProperty("vnp_CreateDate").GetString());
        Assert.Equal("REQ20270101A001", root.GetProperty("vnp_RequestId").GetString());
        Assert.Equal("192.0.2.10", root.GetProperty("vnp_IpAddr").GetString());
        Assert.Equal("bha0123456789abcdef0123456789abcdef", root.GetProperty("vnp_TxnRef").GetString());
    }

    [Fact]
    public void Results_and_options_print_no_member()
    {
        var verified = new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.Verified, new VnpayQueryDrTransaction(Ref1, "TESTTMN1", Amount1, "00", "00", "01", "14012345", "20261231235812"), HttpStatusCode: 200);
        var text = verified + new VnpayQueryDrHttpOptions(Endpoint, Secret, TimeSpan.FromSeconds(30)).ToString();
        foreach (var secretText in new[] { "14012345", "TESTTMN1", Ref1, "qdr-fixture", Secret, "20261231235812", "200" })
        {
            Assert.DoesNotContain(secretText, text);
        }
    }

    // ---- A2: statuses, redirects, authenticity, correlation ----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_3xx_answer_is_a_failure_that_is_not_followed_and_not_repeated()
    {
        foreach (var status in new[] { 301, 302, 303, 307, 308, 304 })
        {
            var handler = new StubHandler((_, _) =>
            {
                var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(new FakeStream(Encoding.UTF8.GetBytes(R1Json))) };
                response.Headers.Location = new Uri("https://other-fixture.invalid/elsewhere");
                return Task.FromResult(response);
            });
            var result = await Soon(Transport(handler).QueryAsync(Req(), Amount1));

            Assert.Equal(VnpayQueryDrCallOutcome.Redirected, result.Outcome);
            Assert.Equal(status, result.HttpStatusCode);
            Assert.Null(result.Transaction);
            Assert.Equal(1, handler.Calls);
            Assert.Equal(Endpoint, Assert.Single(handler.Sent).Uri!.ToString());
        }
    }

    [Fact]
    public async Task A_status_outside_2xx_returns_no_transaction_even_with_a_valid_body()
    {
        foreach (var status in new[] { 400, 401, 403, 404, 408, 429, 500, 502, 503, 504 })
        {
            var stream = new FakeStream(Encoding.UTF8.GetBytes(R1Json));
            var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(stream) }));
            var result = await Soon(Transport(handler).QueryAsync(Req(), Amount1));

            Assert.Equal(VnpayQueryDrCallOutcome.HttpStatusNotSuccessful, result.Outcome);
            Assert.Equal(status, result.HttpStatusCode);
            Assert.Null(result.Transaction);
            Assert.Equal(0, stream.BytesRead);
            Assert.True(stream.Disposed);
            Assert.Equal(1, handler.Calls);
        }
    }

    [Fact]
    public async Task A_wrong_key_or_a_changed_signature_gives_no_transaction()
    {
        var wrongKey = await Soon(Transport(Replying(R1Json), secret: "TEST_ONLY_FAKE_SECRET_QDRRESP_02").QueryAsync(Req(), Amount1));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.SignatureMismatch), (wrongKey.Outcome, wrongKey.Rejection));
        Assert.Null(wrongKey.Transaction);

        var changedHash = R1Json.Replace(R1Hash, "0" + R1Hash[1..]);
        var changed = await Soon(Transport(Replying(changedHash)).QueryAsync(Req(), Amount1));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.SignatureMismatch), (changed.Outcome, changed.Rejection));

        var changedValue = R1Json.Replace("\"vnp_TransactionNo\":\"14012345\"", "\"vnp_TransactionNo\":\"14012346\"");
        var tampered = await Soon(Transport(Replying(changedValue)).QueryAsync(Req(), Amount1));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.SignatureMismatch), (tampered.Outcome, tampered.Rejection));
        Assert.Null(tampered.Transaction);
    }

    [Fact]
    public async Task An_authentic_answer_for_another_merchant_reference_or_amount_gives_no_transaction()
    {
        var merchant = await Soon(Transport(Replying(R1Json)).QueryAsync(Req(tmnCode: "TESTTMN2"), Amount1));
        var reference = await Soon(Transport(Replying(R1Json)).QueryAsync(Req(providerReference: "bha_fedcba9876543210fedcba9876543210"), Amount1));
        var amount = await Soon(Transport(Replying(R1Json)).QueryAsync(Req(), Amount1 + 1));

        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.MerchantMismatch), (merchant.Outcome, merchant.Rejection));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.ReferenceMismatch), (reference.Outcome, reference.Rejection));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.AmountMismatch), (amount.Outcome, amount.Rejection));
        Assert.All(new[] { merchant, reference, amount }, result => Assert.Null(result.Transaction));
    }

    [Fact]
    public async Task A_2xx_with_an_empty_body_or_text_that_is_not_json_goes_to_the_verifier_and_is_refused_there()
    {
        foreach (var body in new[] { string.Empty, "not json", "[]", "{}" })
        {
            var result = await Soon(Transport(Replying(body)).QueryAsync(Req(), Amount1));
            Assert.Equal(VnpayQueryDrCallOutcome.ResponseRejected, result.Outcome);
            Assert.NotNull(result.Rejection);
            Assert.Null(result.Transaction);
        }

        var noContent = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StreamContent(new FakeStream([])) }));
        var empty = await Soon(Transport(noContent).QueryAsync(Req(), Amount1));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.MalformedJson), (empty.Outcome, empty.Rejection));
    }

    [Fact]
    public async Task The_body_limit_is_4096_bytes_on_both_sides_without_a_Content_Length()
    {
        var atLimit = R1Json + new string(' ', MaxBytes - R1Json.Length);
        Assert.Equal(MaxBytes, Encoding.UTF8.GetByteCount(atLimit));
        var accepted = await Soon(Transport(Replying(atLimit)).QueryAsync(Req(), Amount1));
        Assert.Equal(VnpayQueryDrCallOutcome.Verified, accepted.Outcome);

        var overLimit = atLimit + " ";
        var stream = new FakeStream(Encoding.UTF8.GetBytes(overLimit));
        var refused = await Soon(Transport(new StubHandler((_, _) => Task.FromResult(Ok(stream)))).QueryAsync(Req(), Amount1));
        Assert.Equal(VnpayQueryDrCallOutcome.ResponseTooLarge, refused.Outcome);
        Assert.Null(refused.Transaction);
        Assert.True(stream.Disposed);
        Assert.Equal(VnpayQueryDrHttpTransport.MaxResponseBytes, MaxBytes);
    }

    private const int MaxBytes = 4096;

    [Fact]
    public async Task A_declared_length_over_the_limit_is_refused_without_reading_the_body()
    {
        var stream = new FakeStream(Encoding.UTF8.GetBytes(R1Json));
        var handler = new StubHandler((_, _) =>
        {
            var response = Ok(stream);
            response.Content.Headers.ContentLength = MaxBytes + 1;
            return Task.FromResult(response);
        });
        var result = await Soon(Transport(handler).QueryAsync(Req(), Amount1));

        Assert.Equal(VnpayQueryDrCallOutcome.ResponseTooLarge, result.Outcome);
        Assert.Equal(0, stream.BytesRead);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task A_header_that_declares_less_than_the_body_does_not_widen_the_limit_and_an_endless_body_is_cut_after_one_byte_over()
    {
        var stream = FakeStream.Endless();
        var handler = new StubHandler((_, _) =>
        {
            var response = Ok(stream);
            response.Content.Headers.ContentLength = 10;
            return Task.FromResult(response);
        });
        var result = await Soon(Transport(handler).QueryAsync(Req(), Amount1));

        Assert.Equal(VnpayQueryDrCallOutcome.ResponseTooLarge, result.Outcome);
        Assert.Equal(MaxBytes + 1, stream.BytesRead);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task A_body_that_is_not_strict_UTF8_is_refused_and_astral_text_is_left_to_the_verifier()
    {
        List<byte[]> invalidBytes =
        [
            [0xFF, 0xFE, 0x7B, 0x7D],
            [0x7B, 0xC3, 0x7D],
            [0x7B, 0xE2, 0x82],
            [0x7B, 0xED, 0xA0, 0x80, 0x7D],
        ];
        foreach (var bytes in invalidBytes)
        {
            var stream = new FakeStream(bytes);
            var result = await Soon(Transport(new StubHandler((_, _) => Task.FromResult(Ok(stream)))).QueryAsync(Req(), Amount1));
            Assert.Equal(VnpayQueryDrCallOutcome.ResponseNotUtf8, result.Outcome);
            Assert.Null(result.Transaction);
            Assert.True(stream.Disposed);
        }

        var astral = R1Json.Replace("Query Success", "Query \U0001F600 Success");
        var refused = await Soon(Transport(Replying(astral)).QueryAsync(Req(), Amount1));
        Assert.Equal((VnpayQueryDrCallOutcome.ResponseRejected, VnpayQueryDrRejection.MalformedField), (refused.Outcome, refused.Rejection));
    }

    [Fact]
    public async Task A_request_that_cannot_be_built_or_expected_never_reaches_the_handler()
    {
        var good = Req();
        var cases = new List<(VnpayQueryDrRequest Request, long Amount)>
        {
            (good with { ProviderReference = "bha_0123" }, Amount1),
            (good with { ProviderReference = Ref1.ToUpperInvariant() }, Amount1),
            (good with { TransactionDate = "20261331235800" }, Amount1),
            (good with { TransactionDate = "2026123123580" }, Amount1),
            (good with { RequestId = string.Empty }, Amount1),
            (good with { RequestId = "REQ-1" }, Amount1),
            (good with { TmnCode = "TESTTMN" }, Amount1),
            (good with { IpAddress = "not an address" }, Amount1),
            (good with { OrderInfo = "bad|info" }, Amount1),
            (good with { OrderInfo = " padded " }, Amount1),
            (good with { QueriedAt = new DateTimeOffset(1999, 12, 31, 0, 0, 0, TimeSpan.Zero) }, Amount1),
            (good, 0),
            (good, -1),
            (good, 10_000_000_000),
        };
        foreach (var (request, amount) in cases)
        {
            var handler = Replying(R1Json);
            var result = await Soon(Transport(handler).QueryAsync(request, amount));

            Assert.Equal(VnpayQueryDrCallOutcome.InvalidInput, result.Outcome);
            Assert.Null(result.Transaction);
            Assert.Equal(0, handler.Calls);
        }

        await Assert.ThrowsAsync<ArgumentNullException>(() => Transport(Replying(R1Json)).QueryAsync(null!, Amount1));
    }

    [Fact]
    public void The_configuration_is_checked_at_construction_and_the_message_names_no_value()
    {
        using var client = new HttpClient(Replying(R1Json));
        var good = new VnpayQueryDrHttpOptions(Endpoint, Secret, TimeSpan.FromSeconds(30));
        var bad = new List<VnpayQueryDrHttpOptions>
        {
            good with { Endpoint = "http://qdr-fixture.invalid/merchant_webapi/api/transaction" },
            good with { Endpoint = "/merchant_webapi/api/transaction" },
            good with { Endpoint = string.Empty },
            good with { Endpoint = "https://user:pw@qdr-fixture.invalid/x" },
            good with { Endpoint = "https://user@qdr-fixture.invalid/x" },
            good with { Endpoint = Endpoint + "#part" },
            good with { Endpoint = Endpoint + "#" },
            good with { Endpoint = " " + Endpoint },
            good with { Endpoint = "ftp://qdr-fixture.invalid/x" },
            good with { HashSecret = " " },
            good with { HashSecret = "key\nkey" },
            good with { Timeout = TimeSpan.Zero },
            good with { Timeout = TimeSpan.FromSeconds(-1) },
            good with { Timeout = TimeSpan.FromSeconds(121) },
            good with { Timeout = System.Threading.Timeout.InfiniteTimeSpan },
        };
        foreach (var options in bad)
        {
            var exception = Assert.Throws<ArgumentException>(() => new VnpayQueryDrHttpTransport(client, options, TimeProvider.System));
            Assert.DoesNotContain("qdr-fixture", exception.Message);
            Assert.DoesNotContain("user:pw", exception.Message);
            Assert.DoesNotContain("TEST_ONLY", exception.Message);
        }

        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrHttpTransport(null!, good, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrHttpTransport(client, null!, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new VnpayQueryDrHttpTransport(client, good, null!));
        _ = new VnpayQueryDrHttpTransport(client, good with { Timeout = TimeSpan.FromSeconds(120) }, TimeProvider.System);
        _ = new VnpayQueryDrHttpTransport(client, good with { Endpoint = Endpoint + "?x=1" }, TimeProvider.System);
    }

    [Fact]
    public void The_offered_handler_keeps_redirect_and_decompression_off_and_tls_at_the_default()
    {
        using var handler = Assert.IsType<SocketsHttpHandler>(VnpayQueryDrHttpTransport.CreateHandler());
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Equal(System.Security.Authentication.SslProtocols.None, handler.SslOptions.EnabledSslProtocols);
    }

    // ---- resources ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_response_stream_is_released_on_success_refusal_and_failure()
    {
        var bodies = new List<Func<FakeStream>>
        {
            () => new FakeStream(Encoding.UTF8.GetBytes(R1Json)),
            () => new FakeStream(Encoding.UTF8.GetBytes(R1Json.Replace(R1Hash, "0" + R1Hash[1..]))),
            () => new FakeStream([0xFF]),
            FakeStream.Endless,
            () => new FakeStream((_, _) => throw new IOException("broken body")),
        };
        foreach (var make in bodies)
        {
            var stream = make();
            var handler = new StubHandler((_, _) => Task.FromResult(Ok(stream)));
            var result = await Soon(Transport(handler).QueryAsync(Req(), Amount1));

            Assert.NotNull(result);
            Assert.True(stream.Disposed);
            Assert.Equal(1, handler.Calls);
        }
    }

    [Fact]
    public async Task A_broken_connection_or_body_is_a_transport_failure_without_a_retry()
    {
        var refused = new StubHandler((_, _) => throw new HttpRequestException("connection refused at qdr-fixture.invalid"));
        var connection = await Soon(Transport(refused).QueryAsync(Req(), Amount1));
        Assert.Equal(VnpayQueryDrCallOutcome.TransportFailure, connection.Outcome);
        Assert.Equal(1, refused.Calls);

        var stream = new FakeStream((_, _) => throw new IOException("reset"));
        var broken = new StubHandler((_, _) => Task.FromResult(Ok(stream)));
        var body = await Soon(Transport(broken).QueryAsync(Req(), Amount1));
        Assert.Equal(VnpayQueryDrCallOutcome.TransportFailure, body.Outcome);
        Assert.Equal(1, broken.Calls);
        Assert.Null(body.Transaction);
        Assert.DoesNotContain("qdr-fixture", connection.ToString());
    }

    // ---- A3: cancellation and the one time limit ---------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_token_that_is_already_cancelled_stops_before_the_handler()
    {
        var handler = Replying(R1Json);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transport(handler).QueryAsync(Req(), Amount1, cancelled.Token));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task The_caller_cancelling_while_the_headers_are_awaited_is_rethrown_and_nothing_is_repeated()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });
        using var caller = new CancellationTokenSource();
        var clock = new ManualClock();
        var task = Transport(handler, clock).QueryAsync(Req(), Amount1, caller.Token);

        await Soon(entered.Task);
        Assert.False(task.IsCompleted);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Soon(task));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task The_caller_cancelling_while_the_body_is_read_is_rethrown_and_the_stream_is_released()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = FakeStream.Blocking(entered);
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(stream)));
        using var caller = new CancellationTokenSource();
        var task = Transport(handler).QueryAsync(Req(), Amount1, caller.Token);

        await Soon(entered.Task);
        Assert.False(task.IsCompleted);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Soon(task));
        Assert.True(stream.Disposed);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task The_time_limit_while_the_headers_are_awaited_is_a_timeout_and_not_a_caller_cancel()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });
        var clock = new ManualClock();
        var task = Transport(handler, clock).QueryAsync(Req(), Amount1);

        await Soon(entered.Task);
        Assert.False(task.IsCompleted);
        var timer = Assert.Single(clock.Timers);
        timer.Fire();

        var result = await Soon(task);
        Assert.Equal(VnpayQueryDrCallOutcome.Timeout, result.Outcome);
        Assert.Null(result.Transaction);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task The_time_limit_while_the_body_is_read_is_a_timeout_the_stream_is_released_and_the_limit_was_started_once()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = FakeStream.Blocking(entered);
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(stream)));
        var clock = new ManualClock();
        var task = Transport(handler, clock).QueryAsync(Req(), Amount1);

        await Soon(entered.Task);
        Assert.False(task.IsCompleted);
        var timer = Assert.Single(clock.Timers); // the headers have arrived and the body is being read: still the one timer of the whole call
        Assert.Equal(TimeSpan.FromSeconds(30), timer.DueTime);
        Assert.Equal(0, timer.Changes);
        timer.Fire();

        var result = await Soon(task);
        Assert.Equal(VnpayQueryDrCallOutcome.Timeout, result.Outcome);
        Assert.True(stream.Disposed);
        Assert.Equal(1, handler.Calls);
        Assert.Single(clock.Timers);
    }

    [Fact]
    public async Task A_handler_that_ignores_cancellation_and_answers_after_the_time_limit_still_gets_a_timeout()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new FakeStream(Encoding.UTF8.GetBytes(R1Json));
        var handler = new StubHandler(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return Ok(stream);
        });
        var clock = new ManualClock();
        var task = Transport(handler, clock).QueryAsync(Req(), Amount1);

        await Soon(entered.Task);
        Assert.Single(clock.Timers).Fire();
        Assert.False(task.IsCompleted);
        release.SetResult();

        var result = await Soon(task);
        Assert.Equal(VnpayQueryDrCallOutcome.Timeout, result.Outcome);
        Assert.Null(result.Transaction);
        Assert.Equal(0, stream.BytesRead);
        Assert.True(stream.Disposed);
        Assert.Equal(1, handler.Calls);
    }
}
