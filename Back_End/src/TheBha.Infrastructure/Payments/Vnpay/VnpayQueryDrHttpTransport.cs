using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>BHA-CHECKOUT-001-PR17A7C: the explicit settings of the QueryDR call. Every value is trusted configuration; none comes from a callback, a reference, a response or a guest. <see cref="object.ToString"/> prints no member, so a logged options object never shows the key or the endpoint.</summary>
public sealed record VnpayQueryDrHttpOptions(string Endpoint, string HashSecret, TimeSpan Timeout)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>BHA-CHECKOUT-001-PR17A8C: the settings of a transport that holds NO key. Only endpoint and timeout (same rules as <see cref="VnpayQueryDrHttpOptions"/>); the merchant, with its key, comes with each call. <see cref="object.ToString"/> prints no member.</summary>
public sealed record VnpayQueryDrEndpointOptions(string Endpoint, TimeSpan Timeout)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>How one QueryDR call ended. Only the category: the caller cancelling is not an outcome (it is the <see cref="OperationCanceledException"/> of the caller's own token).</summary>
public enum VnpayQueryDrCallOutcome
{
    /// <summary>An authentic response about OUR merchant, reference and amount. Still no payment verdict.</summary>
    Verified,
    /// <summary>The request or the expected amount is not acceptable; nothing was sent.</summary>
    InvalidInput,
    /// <summary>The connection, TLS or the body stream failed.</summary>
    TransportFailure,
    /// <summary>The one time limit of the whole call passed (or something other than the caller cancelled it).</summary>
    Timeout,
    /// <summary>A 3xx answer. It is never followed.</summary>
    Redirected,
    /// <summary>Any status outside 2xx and 3xx. The body is not read.</summary>
    HttpStatusNotSuccessful,
    /// <summary>The body is longer than <see cref="VnpayQueryDrHttpTransport.MaxResponseBytes"/>, by its header or by what was read.</summary>
    ResponseTooLarge,
    /// <summary>The body is not strict UTF-8.</summary>
    ResponseNotUtf8,
    /// <summary>The body reached <see cref="VnpayQueryDrResponseVerifier"/> and was refused; see <see cref="VnpayQueryDrCallResult.Rejection"/>.</summary>
    ResponseRejected,
}

/// <summary>The sanitised result of one call. Only <see cref="VnpayQueryDrCallOutcome.Verified"/> carries a transaction; a status code is the only other value kept. <see cref="object.ToString"/> prints no member.</summary>
public sealed record VnpayQueryDrCallResult(
    VnpayQueryDrCallOutcome Outcome,
    VnpayQueryDrTransaction? Transaction = null,
    VnpayQueryDrRejection? Rejection = null,
    int? HttpStatusCode = null)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A7C: the narrow HTTP transport that joins <see cref="VnpayQueryDrRequestBuilder"/> to <see cref="VnpayQueryDrResponseVerifier"/>. It sends AT MOST ONE signed POST (<c>application/json</c>, the builder's JSON as it is) to one configured HTTPS endpoint, reads at most
/// <see cref="MaxResponseBytes"/> of the answer, and hands only a 2xx, well-formed, in-limit body to the verifier, compared with the merchant, reference and amount of THIS call. It never retries, never follows a redirect, never infers Paid or NotFound, and nothing registers it at runtime: no DI, no default host, no real request.
/// Endpoint, method and content type: sandbox.vnpayment.vn/apis/docs/truy-van-hoan-tien/querydr&amp;refund.html (POST, <c>Application/json</c>, <c>/merchant_webapi/api/transaction</c>); the URL itself is configuration.
/// <para>
/// The request ID, the instant of the query, the calling address and the STORED transaction date come in through <see cref="VnpayQueryDrRequest"/>: this class issues no ID and never derives a date. Issuing a unique ID and reading the date from the session belong to the lookup slice.
/// </para>
/// <para>
/// REQUIRED HOST CONFIGURATION (a fake handler in a test proves none of it; the runtime gate must): the <see cref="HttpClient"/> must sit on a handler with automatic redirect OFF (<see cref="CreateHandler"/> is that handler), automatic decompression OFF (the byte limit counts what is on the wire, so a compressed
/// bomb cannot pass it) and the default TLS validation; <see cref="HttpClient.Timeout"/> must be infinite or not shorter than <see cref="VnpayQueryDrHttpOptions.Timeout"/>, because the call's own limit is the one that is reported as <see cref="VnpayQueryDrCallOutcome.Timeout"/>.
/// If the handler follows redirects anyway, a 3xx never reaches this class and the signed body would have been re-sent: that is a host defect, not something this class can see.
/// </para>
/// <para>
/// Time: ONE limit for the whole call (started on entry, covers waiting for headers and reading the body, never restarted). The caller's token and that limit cancel the same send and read; a handler that ignores both is not cut off, but its late answer is still reported as <see cref="VnpayQueryDrCallOutcome.Timeout"/>.
/// The caller's own cancellation is rethrown as <see cref="OperationCanceledException"/>. The response and its stream are disposed on every path.
/// </para>
/// <para>
/// Freshness: TLS and one response per call say nothing about WHEN the signed content was made, and the response echoes neither the request ID nor the date (<see cref="VnpayQueryDrResponseVerifier"/>). One call, one response is all this class offers; it is not replay protection.
/// Not logged and not part of any result: the request or response body, the reference, the address, the signature, the key, a header or the URL.
/// </para>
/// </summary>
public sealed class VnpayQueryDrHttpTransport
{
    /// <summary>Application limit on the answer, in bytes on the wire (a response is about 1 KB); not a VNPAY limit. It equals the verifier's own limit, so what passes here can never be <see cref="VnpayQueryDrRejection.TooLarge"/> there.</summary>
    public const int MaxResponseBytes = VnpayQueryDrResponseVerifier.MaxJsonLength;

    private static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(120);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly string? _hashSecret; // null when built from VnpayQueryDrEndpointOptions: the key then comes with each call
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _clock;

    /// <summary>Checks the whole configuration now, so a bad value stops the host at start-up. The failure names the setting and the rule, never the value.</summary>
    public VnpayQueryDrHttpTransport(HttpClient client, VnpayQueryDrHttpOptions options, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        var uri = CheckEndpoint(options.Endpoint, nameof(options));
        if (string.IsNullOrWhiteSpace(options.HashSecret) || options.HashSecret.Any(char.IsControl))
        {
            throw new ArgumentException("VNPAY QueryDR transport: HashSecret must be a non-blank text without control characters.", nameof(options));
        }

        CheckTimeout(options.Timeout, nameof(options));
        _client = client;
        _endpoint = uri;
        _hashSecret = options.HashSecret;
        _timeout = options.Timeout;
        _clock = clock;
    }

    /// <summary>BHA-CHECKOUT-001-PR17A8C: a transport with endpoint and timeout only. It holds no key and no merchant: every call names the <see cref="VnpayMerchantConfig"/> it is made for (<see cref="QueryAsync(VnpayQueryDrRequest, long, VnpayMerchantConfig, CancellationToken)"/>), and the shared <see cref="HttpClient"/> is neither configured nor given a header for it. A factory, not a second constructor, so no existing call becomes ambiguous.</summary>
    public static VnpayQueryDrHttpTransport CreateKeyless(HttpClient client, VnpayQueryDrEndpointOptions options, TimeProvider clock) => new(client, options, clock, keyless: true);

    private VnpayQueryDrHttpTransport(HttpClient client, VnpayQueryDrEndpointOptions options, TimeProvider clock, bool keyless)
    {
        _ = keyless;
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        var uri = CheckEndpoint(options.Endpoint, nameof(options));
        CheckTimeout(options.Timeout, nameof(options));
        _client = client;
        _endpoint = uri;
        _hashSecret = null;
        _timeout = options.Timeout;
        _clock = clock;
    }

    private static Uri CheckEndpoint(string? endpoint, string parameter)
    {
        if (endpoint is not { Length: > 0 } || endpoint != endpoint.Trim() || endpoint.Contains('#') || endpoint.Any(char.IsControl) ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new ArgumentException("VNPAY QueryDR transport: Endpoint must be an absolute https URL without user information or fragment.", parameter);
        }

        return uri;
    }

    private static void CheckTimeout(TimeSpan timeout, string parameter)
    {
        if (timeout <= TimeSpan.Zero || timeout > MaxTimeout)
        {
            throw new ArgumentException("VNPAY QueryDR transport: Timeout must be greater than zero and at most 120 seconds.", parameter);
        }
    }

    /// <summary>The handler a real host must put under the client: no redirect, no cookies, no decompression, everything else (TLS validation included) left at the platform default. Nothing calls it in this slice.</summary>
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
    };

    /// <summary>Asks VNPAY about ONE transaction. <paramref name="amountVnd"/> is the PayableAmount in whole VND that the answer must carry; merchant and reference are those of <paramref name="request"/>.</summary>
    public async Task<VnpayQueryDrCallResult> QueryAsync(VnpayQueryDrRequest request, long amountVnd, CancellationToken cancellationToken = default) =>
        await SendAsync(request, amountVnd, _hashSecret ?? throw new InvalidOperationException("VNPAY QueryDR transport: this transport holds no key; call the overload that names the merchant."), cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// BHA-CHECKOUT-001-PR17A8C: asks about ONE transaction for ONE merchant, the key of which comes with this call and is used for the request signature AND for the check of the answer: no other key is tried and nothing falls back. The merchant must be declared for
    /// <see cref="VnpayMerchantUse.SignQueryDr"/> and its code must be the request's <c>TmnCode</c>; otherwise nothing is sent (<see cref="VnpayQueryDrCallOutcome.InvalidInput"/>). The caller choosing the merchant (the selector, from the attempt's stored merchant) is not repeated here.
    /// </summary>
    public async Task<VnpayQueryDrCallResult> QueryAsync(VnpayQueryDrRequest request, long amountVnd, VnpayMerchantConfig merchant, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(merchant);
        cancellationToken.ThrowIfCancellationRequested();
        return (merchant.Uses & VnpayMerchantUse.SignQueryDr) == 0 || !string.Equals(request.TmnCode, merchant.TmnCode, StringComparison.Ordinal)
            ? new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.InvalidInput)
            : await SendAsync(request, amountVnd, merchant.HashSecret, cancellationToken).ConfigureAwait(false);
    }

    private async Task<VnpayQueryDrCallResult> SendAsync(VnpayQueryDrRequest request, long amountVnd, string hashSecret, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryPrepare(request, amountVnd, hashSecret, out var body, out var expectation))
        {
            return new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.InvalidInput);
        }

        using var timeout = new CancellationTokenSource(_timeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested(); // a handler that ignored the token must not turn a late answer into a result

            var status = (int)response.StatusCode;
            if (status is >= 300 and <= 399)
            {
                return new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.Redirected, HttpStatusCode: status);
            }

            if (status is < 200 or > 299)
            {
                return new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.HttpStatusNotSuccessful, HttpStatusCode: status);
            }

            if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            {
                return new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.ResponseTooLarge);
            }

            var (buffer, length) = await ReadBoundedAsync(response.Content, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (buffer is null)
            {
                return new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.ResponseTooLarge);
            }

            string json;
            try
            {
                json = StrictUtf8.GetString(buffer, 0, length);
            }
            catch (DecoderFallbackException)
            {
                return new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.ResponseNotUtf8);
            }

            return VnpayQueryDrResponseVerifier.TryVerify(json, expectation, hashSecret, out var transaction, out var rejection)
                ? new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.Verified, Transaction: transaction)
                : new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.ResponseRejected, Rejection: rejection);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.Timeout);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return new VnpayQueryDrCallResult(VnpayQueryDrCallOutcome.TransportFailure);
        }
    }

    /// <summary>Builds the signed body and the expectation BEFORE anything is sent, so a bad input never reaches the handler. The probe call lets the verifier's own checks of the expectation (merchant, reference, amount range) speak, instead of repeating them here.</summary>
    private static bool TryPrepare(VnpayQueryDrRequest request, long amountVnd, string hashSecret, out string body, out VnpayQueryDrExpectation expectation)
    {
        body = string.Empty;
        expectation = new VnpayQueryDrExpectation(request.TmnCode, request.ProviderReference, amountVnd);
        try
        {
            body = VnpayQueryDrRequestBuilder.Build(request, hashSecret);
            _ = VnpayQueryDrResponseVerifier.TryVerify("{}", expectation, hashSecret, out _, out _);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Reads at most <see cref="MaxResponseBytes"/> + 1 bytes: one more than the limit is enough to know the body is too long, and the rest is never requested. A null buffer means too long.</summary>
    private static async Task<(byte[]? Buffer, int Length)> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[MaxResponseBytes + 1];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return (buffer, total);
            }

            total += read;
            if (total > MaxResponseBytes)
            {
                return (null, total);
            }
        }
    }
}
