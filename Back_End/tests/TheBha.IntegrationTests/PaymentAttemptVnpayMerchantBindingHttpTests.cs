using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using Xunit.Sdk;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8B: the merchant of a payment attempt is chosen once, in Tx A, and the PAY link is issued for that merchant only. Through the real checkout route on PostgreSQL, with two synthetic merchants (and one that may not issue) behind the A8A selector. The merchant source
/// stands in for the server's configuration and is changed from inside the gateway call (after Tx A, before signing) or from a hook that fires once the winner has read it: never a sleep. Nothing here is registered by the product; every code, key, host and address is made up.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    private const string MerchantA = "TESTMRC1";
    private const string MerchantB = "TESTMRC2";
    private const string MerchantVerifyOnly = "TESTMRC3";
    private const string KeyA = "TEST_ONLY_FAKE_SECRET_A8B1";
    private const string KeyB = "TEST_ONLY_FAKE_SECRET_A8B2";
    private const string KeyVerifyOnly = "TEST_ONLY_FAKE_SECRET_A8B3";
    private static readonly VnpayPayEndpointOptions BoundEndpoint = new("https://pay.example.test/paymentv2/vpcpay.html", "https://shop.example.test/vnpay/return", "other", "vn");

    private static VnpayMerchantConfigSelector BoundMerchants(bool aIssues = true) => new(
    [
        new VnpayMerchantConfig(MerchantA, KeyA, (aIssues ? VnpayMerchantUse.IssuePay : VnpayMerchantUse.None) | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr),
        new VnpayMerchantConfig(MerchantB, KeyB, VnpayMerchantUse.IssuePay | VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr),
        new VnpayMerchantConfig(MerchantVerifyOnly, KeyVerifyOnly, VnpayMerchantUse.AuthenticateIpn | VnpayMerchantUse.SignQueryDr)
    ]);

    /// <summary>The server's own answer to "which merchant is this property's", counted and changeable. <see cref="AfterAnswer"/> runs right after the answer is given (call ordinal from 1).</summary>
    private sealed class PropertyMerchantFixture(string? current) : IPaymentExpectedMerchants
    {
        private int _calls;

        public string? Current { get; set; } = current;

        public Action<int>? AfterAnswer { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public System.Collections.Concurrent.ConcurrentQueue<(string Provider, Guid PropertyId)> Asked { get; } = new();

        public Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken)
        {
            Asked.Enqueue((provider, propertyId));
            var ordinal = Interlocked.Increment(ref _calls);
            var answer = Current;
            AfterAnswer?.Invoke(ordinal);
            return Task.FromResult(answer);
        }
    }

    private sealed record BoundHosted(WebApplicationFactory<Program> Host, VnpayAdapterTestGateway Gateway, PropertyMerchantFixture Property) : IDisposable
    {
        public void Dispose() => Host.Dispose();
    }

    /// <summary>
    /// A host composed the way a binding provider's would be, except for what the test varies: <paramref name="binds"/> is the gateway's own capability (with false the one-merchant adapter stands in, as for a provider that binds none) and <paramref name="withResolver"/>
    /// whether the merchant source is registered at all.
    /// </summary>
    private BoundHosted BoundHost(PropertyMerchantFixture property, VnpayMerchantConfigSelector? selector = null, bool binds = true, bool withResolver = true, ServerFailureCollector? failures = null, R16ValidationFault? validation = null)
    {
        selector ??= BoundMerchants();
        var adapter = binds ? new VnpayPayOutboundAdapter(BoundEndpoint, selector, Factory.Clock) : new VnpayPayOutboundAdapter(VnpayOptions, Factory.Clock);
        var gateway = new VnpayAdapterTestGateway(adapter, Factory.Clock) { BindsMerchant = binds };
        var seam = new ClientAddressSeam { Address = IPAddress.Parse(EdgeAddress) };
        var host = PayHost(
            builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IPaymentCheckoutGateway>(gateway);
                services.AddSingleton<IStartupFilter>(new ClientAddressFilter(seam));
                if (withResolver)
                {
                    services.AddSingleton<IPaymentIssuingMerchants>(new VnpayIssuingMerchants(property, selector));
                }

                if (failures is not null)
                {
                    services.AddSingleton<ILoggerProvider>(failures); // diagnostics only: what logging.AddProvider registers
                }

                if (validation is not null)
                {
                    services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(mvc => mvc.ModelValidatorProviders.Add(validation)); // the R16 pre-action control alone
                }
            }),
            settings: [.. Allowed]);
        return new BoundHosted(host, gateway, property);
    }

    private static void AssertSignedFor(string url, string key)
    {
        var split = url.IndexOf("&vnp_SecureHash=", StringComparison.Ordinal);
        var expected = Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(url[(url.IndexOf('?') + 1)..split]))).ToLowerInvariant();
        Assert.Equal(expected, url[(split + "&vnp_SecureHash=".Length)..]);
    }

    /// <summary>Status, bound merchant, session reference and stored link of the one attempt in the database, as text.</summary>
    private Task<string> BoundRowAsync() =>
        ScalarAsync<string>("""SELECT "Status" || '|' || coalesce("ProviderMerchant", '-') || '|' || coalesce("ProviderSessionRef", '') || '|' || coalesce("CheckoutUrl", '') AS "Value" FROM "PaymentAttempts" """);

    /// <summary>The merchant stored on one attempt, found by its id (two attempts made at one fixed clock reading have no order of their own).</summary>
    private Task<string> MerchantOfAsync(JsonElement attempt) =>
        ScalarAsync<string>($"""SELECT coalesce("ProviderMerchant", '-') AS "Value" FROM "PaymentAttempts" WHERE "Id" = '{attempt.GetProperty("attemptId").GetGuid()}' """);

    [Fact]
    public async Task A_new_attempt_is_bound_to_the_property_merchant_in_Tx_A_its_url_is_signed_for_that_merchant_and_it_reads_back_from_a_new_scope_and_a_new_host()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        using var client = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (created, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(PublicFields, json.EnumerateObject().Select(member => member.Name).Order().ToArray()); // the merchant is not a public field
        var url = Url(json);
        Assert.Equal(("vnpay", MerchantA, "AwaitingPayment"), (await AttemptAsync("Provider"), await AttemptAsync("ProviderMerchant"), await AttemptAsync("Status")));
        Assert.Equal(MerchantA, PayQuery(url)["vnp_TmnCode"]);
        AssertSignedFor(url, KeyA);
        Assert.Equal(MerchantA, Assert.Single(bound.Gateway.Requests).ProviderMerchant);
        Assert.Equal(("vnpay", PropertyId), Assert.Single(property.Asked));
        Assert.EndsWith(url, await BoundRowAsync(), StringComparison.Ordinal);
        await AssertOnePairOnlyAsync();

        // A new request scope reads the merchant with the attempt.
        using (var scope = bound.Host.Services.CreateScope())
        {
            Assert.True(PaymentAttemptSecurity.TryHashToken(token, out var tokenHash));
            var read = await scope.ServiceProvider.GetRequiredService<IPaymentAttemptStore>().ReadAsync(json.GetProperty("attemptId").GetGuid(), null, tokenHash, CancellationToken.None);
            Assert.Equal(MerchantA, read.Attempt!.ProviderMerchant);
        }

        // A new host that now names another merchant and has its own gateway: the stored link, no call, no question about the property.
        var written = await WrittenAsync();
        var moved = new PropertyMerchantFixture(MerchantB);
        using var other = BoundHost(moved, BoundMerchants(aIssues: false));
        using var otherClient = other.Host.CreateClient();
        var (replayed, replay) = await PostJsonAsync(otherClient, key, token);
        Assert.Equal((HttpStatusCode.OK, url, 0, 0), (replayed.StatusCode, Url(replay), other.Gateway.Calls, moved.Calls));
        Assert.Equal(url, Url(await JsonAsync(await GetAsync(otherClient, json.GetProperty("attemptId").GetGuid().ToString(), token))));
        Assert.Equal((written, MerchantA), (await WrittenAsync(), await AttemptAsync("ProviderMerchant")));
    }

    [Fact]
    public async Task A_property_with_no_merchant_or_one_that_may_not_issue_or_does_not_exist_gets_no_attempt_no_hold_and_no_gateway_call_and_the_default_host_has_no_merchant_source()
    {
        await SeedAsync();
        var written = await WrittenAsync();

        foreach (var merchant in new string?[] { null, MerchantVerifyOnly, "TESTMRC9", "testmrc1" })
        {
            using var bound = BoundHost(new PropertyMerchantFixture(merchant));
            using var client = bound.Host.CreateClient();

            var (refused, _) = await PostJsonAsync(client, NewKey(), NewToken());

            await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.provider-unavailable");
            Assert.Equal((written, 0), (await WrittenAsync(), bound.Gateway.Calls));
        }

        using var plain = PayHost();
        Assert.Null(plain.Services.GetService<IPaymentIssuingMerchants>());
        Assert.Null(plain.Services.GetService<IPaymentCheckoutGateway>());
    }

    [Fact]
    public async Task A_gateway_that_binds_no_merchant_is_served_the_old_way_even_with_a_merchant_source_registered_in_the_same_host_and_the_source_is_never_asked()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var plain = BoundHost(property, binds: false);
        using var client = plain.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (created, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var url = Url(json);
        Assert.Equal(VnpayOptions.TmnCode, PayQuery(url)["vnp_TmnCode"]); // the one merchant of the old adapter, not the property's
        AssertSigned(url);
        Assert.Equal("AwaitingPayment", await AttemptAsync("Status"));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL"""));
        Assert.Null(Assert.Single(plain.Gateway.Requests).ProviderMerchant);
        await AssertOnePairOnlyAsync();
        var written = await WrittenAsync();

        var (replayed, replay) = await PostJsonAsync(client, key, token);

        Assert.Equal((HttpStatusCode.OK, url, 1, 0), (replayed.StatusCode, Url(replay), plain.Gateway.Calls, property.Calls)); // the stored link, no second signing, the source never asked
        Assert.Equal(written, await WrittenAsync());
    }

    [Fact]
    public async Task A_gateway_that_binds_a_merchant_with_no_merchant_source_registered_is_refused_before_any_hold_or_attempt_and_signs_nothing()
    {
        await SeedAsync();
        var written = await WrittenAsync();
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA), withResolver: false);
        using var client = bound.Host.CreateClient();

        var (refused, _) = await PostJsonAsync(client, NewKey(), NewToken());

        await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.provider-unavailable");
        Assert.Equal((written, 0), (await WrittenAsync(), bound.Gateway.Calls)); // no hold, no attempt, no PAY signing
        Assert.Null(bound.Host.Services.GetService<IPaymentIssuingMerchants>());
    }

    [Fact]
    public async Task A_property_that_changes_merchant_after_Tx_A_does_not_move_the_old_attempt_and_the_next_new_attempt_takes_the_new_merchant_and_a_replay_never_asks()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        bound.Gateway.BeforeCreate = _ =>
        {
            property.Current = MerchantB; // after Tx A committed, before the URL is signed
            return Task.CompletedTask;
        };
        using var client = bound.Host.CreateClient();
        var firstToken = NewToken();
        var firstKey = NewKey();

        var (first, firstJson) = await PostJsonAsync(client, firstKey, firstToken);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(MerchantA, PayQuery(Url(firstJson))["vnp_TmnCode"]); // signed for the merchant on the attempt, not the one the property names now
        AssertSignedFor(Url(firstJson), KeyA);
        bound.Gateway.BeforeCreate = null;

        var (second, secondJson) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 6));

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(MerchantB, PayQuery(Url(secondJson))["vnp_TmnCode"]);
        AssertSignedFor(Url(secondJson), KeyB);
        Assert.Equal((MerchantA, MerchantB), (await MerchantOfAsync(firstJson), await MerchantOfAsync(secondJson)));
        var (asked, signed, written) = (property.Calls, bound.Gateway.Calls, await WrittenAsync());

        var (replayed, replay) = await PostJsonAsync(client, firstKey, firstToken);

        Assert.Equal((HttpStatusCode.OK, Url(firstJson)), (replayed.StatusCode, Url(replay)));
        Assert.Equal((asked, signed, written), (property.Calls, bound.Gateway.Calls, await WrittenAsync())); // no question, no signing, no write
    }

    [Fact]
    public async Task An_attempt_whose_merchant_lost_the_right_to_issue_before_signing_gets_no_url_from_another_merchant_and_is_served_again_when_the_right_is_back()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        bound.Gateway.BeforeCreate = _ =>
        {
            property.Current = MerchantB;
            bound.Gateway.UseAdapter(new VnpayPayOutboundAdapter(BoundEndpoint, BoundMerchants(aIssues: false), Factory.Clock)); // A no longer issues; B does
            return Task.CompletedTask;
        };
        using var client = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var (refused, _) = await PostJsonAsync(client, key, token);
        await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        var (again, _) = await PostJsonAsync(client, key, token);
        await AssertProblemAsync(again, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");

        Assert.Equal($"Initiated|{MerchantA}||", await BoundRowAsync()); // still A, no session, no link of B
        Assert.Equal(2, bound.Gateway.Calls);
        Assert.All(bound.Gateway.Requests, request => Assert.Equal(MerchantA, request.ProviderMerchant));
        Assert.Equal(1, property.Calls); // only Tx A of the first request asked

        bound.Gateway.BeforeCreate = null;
        bound.Gateway.UseAdapter(new VnpayPayOutboundAdapter(BoundEndpoint, BoundMerchants(), Factory.Clock)); // the right is back

        var (served, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(MerchantA, PayQuery(Url(json))["vnp_TmnCode"]);
        AssertSignedFor(Url(json), KeyA);
        Assert.Equal(($"AwaitingPayment|{MerchantA}|", 1), ((await BoundRowAsync())[..("AwaitingPayment|" + MerchantA + "|").Length], property.Calls));
    }

    private static readonly string[] R16Types =
    [
        "System.InvalidOperationException", "System.ArgumentException", "System.ArgumentNullException", "System.ArgumentOutOfRangeException", "System.NullReferenceException",
        "System.ObjectDisposedException", "System.TimeoutException", "System.OperationCanceledException", "System.Threading.Tasks.TaskCanceledException",
        "System.Collections.Generic.KeyNotFoundException", "System.IndexOutOfRangeException", "System.NotSupportedException", "System.FormatException", "System.IO.IOException",
        "System.Security.Cryptography.CryptographicException", "System.InvalidCastException", "System.AggregateException", "System.TypeInitializationException",
        "System.Reflection.TargetInvocationException", "Npgsql.PostgresException", "Npgsql.NpgsqlException", "Microsoft.EntityFrameworkCore.DbUpdateException",
        "Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException", "Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException",
        "Microsoft.AspNetCore.Http.BadHttpRequestException", "TheBha.Application.Payments.PaymentGatewayUnavailableException"
    ];

    private static readonly string[] R16SqlStates =
        ["23505", "23503", "23514", "23502", "23P01", "22001", "22003", "25P02", "40001", "40P01", "42P01", "42703", "53300", "55P03", "57014", "57P01", "08000", "08003", "08006", "XX000", "P0001"];

    // A frame prints from these two lists alone: Type.Method for a listed type and method, Type.? for a listed type only, "unlisted" for anything else. The collector keeps six frames and no source line.
    private static readonly string[] R16FrameTypes =
    [
        "DefaultComplexObjectValidationStrategy", "DefaultCollectionValidationStrategy", "ValidationVisitor", "DefaultObjectValidator", "ObjectModelValidator", "ParameterBinder",
        "DefaultModelMetadata", "ModelMetadata", "ValidationStack", "ModelStateDictionary", "ControllerBinderDelegateProvider", "ControllerActionInvoker", "PaymentAttemptsController",
        "PaymentAttemptSessionCreation", "PaymentAttemptCreation", "PaymentAttemptStore", "PaymentAttemptGuestReadCookie", "VnpayAdapterTestGateway", "VnpayPayOutboundAdapter",
        "VnpayIssuingMerchants", "PropertyMerchantFixture", "ClientAddressFilter", "PaymentAttemptHttpTests", "Dictionary`2", "List`1", "HashSet`1", "ThrowHelper", "KeyRingProvider", "DefaultAntiforgery"
    ];

    private static readonly string[] R16FrameMethods =
    [
        "MoveNext", "MoveNextRare", "Visit", "VisitImplementation", "VisitComplexType", "VisitChildren", "VisitSimpleType", "Validate", "ValidateNode", "BindModelAsync",
        "EnforceBindingRequiredValidation", "get_Properties", "get_BoundProperties", "get_BoundConstructor", "get_BoundConstructorParameterMapping", "get_BoundConstructorPropertyMapping",
        "get_HasValidators", "CalculateHasValidators", "TryInsert", "FindValue", "TryAdd", "Add", "ThrowInvalidOperationException", "ThrowInvalidOperationException_ConcurrentOperationsNotSupported",
        "ThrowInvalidOperationException_InvalidOperation_EnumFailedVersion", "Create", "CreateAsync", "CompleteAsync", "Publish", "PublishStored", "RecordSessionAsync", "IssueAsync",
        "FindAsync", "CreateSession", "CreateSessionAsync", "R16SyntheticFaultA", "R16SyntheticFaultB"
    ];

    /// <summary>R16 diagnostic. The collector's summary is read here, in memory, and never leaves: what does is rebuilt per response ordinal from allowlisted fields. Trace ids, problem codes, categories, unpaired blocks and unmatched lines are dropped.</summary>
    private static string R16Projection(ServerFailureCollector failures, (HttpStatusCode Status, JsonElement Json)[] responses, int gatewayCalls, int propertyCalls)
    {
        var ids = responses.Select(response => response.Json.ValueKind == JsonValueKind.Object && response.Json.TryGetProperty("traceId", out var id) ? id.ToString() : "").ToArray();
        var calls = $"R16DIAG calls gateway={gatewayCalls} property={propertyCalls} distinct_trace_ids={ids.All(id => id.Length > 0) && ids.Distinct().Count() == ids.Length}";
        return calls + Environment.NewLine + R16Rebuild(failures.Summarize(responses));
    }

    /// <summary>Only a well-formed response line opens a block and an unreadable one closes it, so no exception is given to a response by its position alone.</summary>
    private static string R16Rebuild(string summary)
    {
        var lines = new List<string>();
        string? ordinal = null;
        var exception = 0;
        foreach (var line in summary.Split(Environment.NewLine))
        {
            if (line.StartsWith("response #", StringComparison.Ordinal))
            {
                var response = Regex.Match(line, @"^response #([1-9]): status=([0-9]{3}) .* pairedExceptions=([0-9]{1,2})$");
                ordinal = response.Success ? response.Groups[1].Value : null;
                exception = 0;
                if (response.Success)
                {
                    lines.Add($"R16DIAG response={ordinal} status={response.Groups[2].Value} paired={response.Groups[3].Value}");
                }
            }
            else if (line.StartsWith("exceptions logged by the host that no response", StringComparison.Ordinal))
            {
                if (Regex.Match(line, @": ([0-9]{1,3})$") is { Success: true } unpaired)
                {
                    lines.Add($"R16DIAG unpaired={unpaired.Groups[1].Value}");
                }

                break; // what follows belongs to no response
            }
            else if (line == "no exception was logged by the host (nothing to pair)")
            {
                lines.Add("R16DIAG no_exception_logged");
            }
            else if (ordinal is not null && Regex.Match(line, @"^  exception: types=(.*?) sqlState=(\S+) category=\S* frames=(.*)$") is { Success: true } paired)
            {
                exception++;
                var types = paired.Groups[1].Value.Split('>').Select(type => R16Types.Contains(type) ? type : "other");
                var state = paired.Groups[2].Value;
                lines.Add($"R16DIAG response={ordinal} exception={exception} types={string.Join('>', types)} sqlstate={(state == "none" || R16SqlStates.Contains(state) ? state : "other")}");
                lines.AddRange(paired.Groups[3].Value.Split(" <- ").Select((frame, index) => $"R16DIAG response={ordinal} exception={exception} frame={index + 1} {R16Frame(frame)}"));
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string R16Frame(string frame)
    {
        var name = Regex.Replace(frame, @"\[\[.*\]\]", "");
        name = Regex.Replace(name, @"\+<(\w+)>d__[0-9]+\.MoveNext$", ".$1"); // an async method is logged as its state machine
        var dot = name.LastIndexOf('.');
        if (dot < 0)
        {
            return "unlisted";
        }

        var type = name[..dot].Split('.', '+').LastOrDefault(segment => R16FrameTypes.Contains(segment));
        var method = R16FrameMethods.FirstOrDefault(known => known == name[(dot + 1)..]);
        return type is null ? "unlisted" : $"{type}.{method ?? "?"}";
    }

    /// <summary>The status assertion rethrown with the diagnostic after its own message. A projection that throws adds a constant and nothing of its own.</summary>
    private static XunitException R16Failure(XunitException unexpected, Func<string> diagnostic)
    {
        string projection;
        try
        {
            projection = diagnostic();
        }
        catch (Exception)
        {
            projection = "R16DIAG projection_error";
        }

        return new XunitException(unexpected.Message + Environment.NewLine + projection, unexpected);
    }

    [Fact]
    public async Task Two_requests_with_one_key_both_use_the_merchant_of_the_attempt_that_won_while_the_property_already_names_another_one()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        property.AfterAnswer = _ => property.Current = MerchantB; // the winner has read A; anyone who asks later is told B
        var failures = new ServerFailureCollector(); // diagnostics only: it records, it never changes what the host does
        using var bound = BoundHost(property, failures: failures);
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bound.Gateway.BeforeCreate = _ =>
        {
            if (bound.Gateway.Calls >= 2)
            {
                bothArrived.TrySetResult();
            }

            return bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(60));
        };
        using var client = bound.Host.CreateClient();
        using var rival = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var results = await Task.WhenAll(PostJsonAsync(client, key, token), PostJsonAsync(rival, key, token));

        try
        {
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Created], results.Select(result => result.Response.StatusCode).Order().ToArray());
        }
        catch (XunitException unexpected)
        {
            throw R16Failure(unexpected, () => R16Projection(failures, results.Select(result => (result.Response.StatusCode, result.Json)).ToArray(), bound.Gateway.Calls, property.Calls));
        }

        Assert.Equal(1, property.Calls); // the other request was a replay: it never asked the property
        Assert.All(bound.Gateway.Requests, request => Assert.Equal(MerchantA, request.ProviderMerchant));
        Assert.Equal(2, bound.Gateway.Calls);
        var winner = Url(results[0].Json);
        Assert.All(results, result => Assert.Equal(winner, Url(result.Json)));
        Assert.Equal(MerchantA, PayQuery(winner)["vnp_TmnCode"]);
        AssertSignedFor(winner, KeyA);
        Assert.Equal(MerchantA, await AttemptAsync("ProviderMerchant"));
        await AssertOnePairOnlyAsync();

        var (next, nextJson) = await PostJsonAsync(client, NewKey(), NewToken(), Body(offset: 6)); // the property does name B now
        Assert.Equal(HttpStatusCode.Created, next.StatusCode);
        Assert.Equal(MerchantB, PayQuery(Url(nextJson))["vnp_TmnCode"]);
    }

    [Fact]
    public async Task A_gateway_answer_that_names_no_merchant_or_another_one_is_stopped_in_Tx_C1_before_any_session_is_written_and_the_honest_answer_is_stored_afterwards()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        using var client = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        var answers = new Func<PaymentSessionCreated, PaymentSessionCreated>[]
        {
            made => made with { ProviderMerchant = null },
            made => made with { ProviderMerchant = MerchantB },
            made => made with { ProviderMerchant = "testmrc1" }
        };
        string? written = null;

        foreach (var answer in answers)
        {
            bound.Gateway.Answer = answer;

            var (refused, _) = await PostJsonAsync(client, key, token);

            await AssertProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
            Assert.Equal($"Initiated|{MerchantA}||", await BoundRowAsync());
            if (written is not null)
            {
                Assert.Equal(written, await WrittenAsync()); // not even a version moved
            }

            written = await WrittenAsync();
        }

        Assert.Equal(3, bound.Gateway.Calls);
        bound.Gateway.Answer = null;

        var (stored, json) = await PostJsonAsync(client, key, token);

        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        AssertSignedFor(Url(json), KeyA);
        Assert.Equal(MerchantA, PayQuery(Url(json))["vnp_TmnCode"]);
        Assert.StartsWith($"AwaitingPayment|{MerchantA}|", await BoundRowAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_legacy_attempt_with_no_merchant_gets_no_link_new_or_stored_from_a_provider_that_binds_a_merchant_and_is_not_given_one_from_the_property_or_the_link()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var legacy = VnpayHost(); // one merchant, no merchant source: its rows carry no merchant
        using var legacyClient = legacy.Host.CreateClient();
        var firstToken = NewToken();
        var firstKey = NewKey();
        var (stored, storedJson) = await PostJsonAsync(legacyClient, firstKey, firstToken);
        Assert.Equal(HttpStatusCode.Created, stored.StatusCode);
        legacy.Gateway.BeforeCreate = _ => throw new PaymentGatewayUnavailableException();
        var secondToken = NewToken();
        var secondKey = NewKey();
        var (pending, _) = await PostJsonAsync(legacyClient, secondKey, secondToken, Body(offset: 6));
        await AssertProblemAsync(pending, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        Assert.Equal(2, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL"""));
        var written = await WrittenAsync();

        var property = new PropertyMerchantFixture(MerchantA);
        using var bound = BoundHost(property);
        using var client = bound.Host.CreateClient();

        var (storedReplay, _) = await PostJsonAsync(client, firstKey, firstToken);
        await AssertProblemAsync(storedReplay, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        var (pendingReplay, _) = await PostJsonAsync(client, secondKey, secondToken, Body(offset: 6));
        await AssertProblemAsync(pendingReplay, HttpStatusCode.ServiceUnavailable, "payment.session-unavailable");
        var read = await JsonAsync(await GetAsync(client, storedJson.GetProperty("attemptId").GetGuid().ToString(), firstToken));
        Assert.True(!read.TryGetProperty("checkoutUrl", out var shown) || shown.ValueKind == JsonValueKind.Null); // the stored link is not shown either

        Assert.Equal((0, 0), (bound.Gateway.Calls, property.Calls));
        Assert.Equal(written, await WrittenAsync());
        Assert.Equal(2, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentAttempts" WHERE "ProviderMerchant" IS NULL"""));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task R16SyntheticFaultA(string marker) => throw new InvalidOperationException(marker);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task R16SyntheticFaultB(string marker) => throw new NotSupportedException(marker);

    /// <summary>R16 diagnostic control, not a product test: the host registration, response pairing and projection of the two-request merchant case, on failures made here. Every assertion is a boolean with constant text, so a failing run prints no value.</summary>
    [Fact]
    public async Task R16_control_the_collector_pairs_each_synthetic_failure_with_its_own_response_and_leaks_nothing()
    {
        const string marker = "R16LEAKMARKER";
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        var failures = new ServerFailureCollector();
        using var bound = BoundHost(property, failures: failures);
        var arrived = 0;
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bound.Gateway.BeforeCreate = async _ =>
        {
            var arrival = Interlocked.Increment(ref arrived);
            if (arrival == 2)
            {
                bothArrived.TrySetResult();
            }

            await bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await (arrival == 1 ? R16SyntheticFaultA(marker) : R16SyntheticFaultB(marker));
        };
        using var client = bound.Host.CreateClient();
        using var rival = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();

        var failed = await Task.WhenAll(PostJsonAsync(client, key, token), PostJsonAsync(rival, key, token));
        bound.Gateway.BeforeCreate = _ => throw new PaymentGatewayUnavailableException(); // handled: a 503 with a trace id of its own and no logged exception
        var unmatched = await PostJsonAsync(client, key, token);

        (HttpStatusCode Status, JsonElement Json)[] responses =
            [(failed[0].Response.StatusCode, failed[0].Json), (failed[1].Response.StatusCode, failed[1].Json), (unmatched.Response.StatusCode, unmatched.Json)];
        var projection = R16Projection(failures, responses, bound.Gateway.Calls, property.Calls);

        Assert.True(responses.All(response => response.Json.TryGetProperty("traceId", out _)), "R16CTRL_no_trace_id");
        var secrets = new List<string> { marker, token, key, "ExceptionHandlerMiddleware" };
        foreach (var (_, json) in responses)
        {
            foreach (var name in new[] { "traceId", "code" })
            {
                if (json.TryGetProperty(name, out var value))
                {
                    secrets.Add(value.GetString()!);
                }
            }
        }

        Assert.False(secrets.Any(secret => projection.Contains(secret, StringComparison.Ordinal)), "R16CTRL_leak");
        Console.WriteLine(projection); // the control's sanitized evidence, printed only after the leak check

        var lines = projection.Split(Environment.NewLine);
        bool Has(int number, string type, string fault) =>
            lines.Contains($"R16DIAG response={number} exception=1 types={type} sqlstate=none") && lines.Contains($"R16DIAG response={number} exception=1 frame=1 PaymentAttemptHttpTests.{fault}");
        bool HasA(int number) => Has(number, "System.InvalidOperationException", "R16SyntheticFaultA");
        bool HasB(int number) => Has(number, "System.NotSupportedException", "R16SyntheticFaultB");
        Assert.True(lines.Contains("R16DIAG calls gateway=3 property=1 distinct_trace_ids=True"), "R16CTRL_calls");
        Assert.True(lines.Contains("R16DIAG response=1 status=500 paired=1") && lines.Contains("R16DIAG response=2 status=500 paired=1"), "R16CTRL_paired");
        Assert.True((HasA(1) && HasB(2)) || (HasB(1) && HasA(2)), "R16CTRL_own_evidence");
        Assert.True(lines.Count(line => line.Contains(" types=", StringComparison.Ordinal)) == 2, "R16CTRL_extra_evidence");
        Assert.True(lines.Contains("R16DIAG response=3 status=503 paired=0") && lines.Contains("R16DIAG unpaired=0"), "R16CTRL_nonmatch");
        Assert.True(lines.Count(line => line.StartsWith("R16DIAG response=3 ", StringComparison.Ordinal)) == 1, "R16CTRL_nonmatch_has_evidence");

        var nl = Environment.NewLine;
        var hostile = string.Join(nl,
            marker,
            $"  exception: types=System.InvalidOperationException sqlState=none category={marker} frames={marker}.{marker}",
            $"response #1: status=500 problemCode={marker} traceId={marker} pairedExceptions=1",
            $"  exception: types={marker}.{marker}Exception>System.InvalidOperationException sqlState={marker} category={marker} frames={marker}.{marker} <- TheBha.{marker}.PaymentAttemptStore.{marker}",
            $"  exception: {marker}",
            $"response #{marker}: status=500 problemCode=none traceId=none pairedExceptions=1",
            "  exception: types=System.InvalidOperationException sqlState=none category=c frames=f",
            $"exceptions logged by the host that no response could be paired with: {marker}",
            "  exception: types=System.InvalidOperationException sqlState=none category=c frames=f");
        var rebuilt = string.Join(nl,
            "R16DIAG response=1 status=500 paired=1",
            "R16DIAG response=1 exception=1 types=other>System.InvalidOperationException sqlstate=other",
            "R16DIAG response=1 exception=1 frame=1 unlisted",
            "R16DIAG response=1 exception=1 frame=2 PaymentAttemptStore.?");
        Assert.True(R16Rebuild(hostile) == rebuilt, "R16CTRL_malformed");

        var original = new XunitException("R16CTRL_original");
        var failure = R16Failure(original, () => throw new FormatException(marker));
        Assert.True(failure.Message == "R16CTRL_original" + nl + "R16DIAG projection_error" && ReferenceEquals(failure.InnerException, original), "R16CTRL_fallback");
    }

    /// <summary>R16 diagnostic. A validator for the POST body's type alone that throws inside MVC validation, before the action. A constant request header picks the fault, and both requests must be inside before either one throws.</summary>
    private sealed class R16ValidationFault(Barrier inside, string marker) :
        Microsoft.AspNetCore.Mvc.ModelBinding.Validation.IModelValidatorProvider, Microsoft.AspNetCore.Mvc.ModelBinding.Validation.IModelValidator
    {
        public int Arrivals;
        public int Missed;

        public void CreateValidators(Microsoft.AspNetCore.Mvc.ModelBinding.Validation.ModelValidatorProviderContext context)
        {
            if (context.ModelMetadata.ModelType == typeof(TheBha.Api.Bookings.CreatePaymentAttemptApiRequest))
            {
                context.Results.Add(new Microsoft.AspNetCore.Mvc.ModelBinding.Validation.ValidatorItem { Validator = this, IsReusable = true });
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public IEnumerable<Microsoft.AspNetCore.Mvc.ModelBinding.Validation.ModelValidationResult> Validate(Microsoft.AspNetCore.Mvc.ModelBinding.Validation.ModelValidationContext context)
        {
            Interlocked.Increment(ref Arrivals);
            if (!inside.SignalAndWait(TimeSpan.FromSeconds(30)))
            {
                Interlocked.Increment(ref Missed);
            }

            _ = context.ActionContext.HttpContext.Request.Headers["X-R16-Fault"] == "A" ? R16SyntheticFaultA(marker) : R16SyntheticFaultB(marker);
            return [];
        }
    }

    /// <summary>R16 diagnostic control, not a product test: two concurrent POSTs on one key fail in MVC validation of the body, before the action, on a cold host wired like the two-request merchant case. Every assertion is a boolean with constant text.</summary>
    [Fact]
    public async Task R16_control_a_failure_before_the_action_is_paired_with_its_own_response()
    {
        const string marker = "R16LEAKMARKER";
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        var property = new PropertyMerchantFixture(MerchantA);
        var failures = new ServerFailureCollector();
        using var inside = new Barrier(2);
        var fault = new R16ValidationFault(inside, marker);
        using var bound = BoundHost(property, failures: failures, validation: fault);
        using var client = bound.Host.CreateClient();
        using var rival = bound.Host.CreateClient();
        var token = NewToken();
        var key = NewKey();
        var written = await WrittenAsync();

        var failed = await Task.WhenAll(
            PostJsonAsync(client, key, token, tweak: request => request.Headers.Add("X-R16-Fault", "A")),
            PostJsonAsync(rival, key, token, tweak: request => request.Headers.Add("X-R16-Fault", "B")));

        var responses = failed.Select(result => (result.Response.StatusCode, result.Json)).ToArray();
        var projection = R16Projection(failures, responses, bound.Gateway.Calls, property.Calls);

        Assert.True(responses.All(response => response.Json.TryGetProperty("traceId", out _)), "R16CTRL_no_trace_id");
        var secrets = new List<string> { marker, token, key, "ExceptionHandlerMiddleware" };
        foreach (var (_, json) in responses)
        {
            foreach (var name in new[] { "traceId", "code" })
            {
                if (json.TryGetProperty(name, out var value))
                {
                    secrets.Add(value.GetString()!);
                }
            }
        }

        Assert.False(secrets.Any(secret => projection.Contains(secret, StringComparison.Ordinal)), "R16CTRL_leak");
        Console.WriteLine(projection); // the control's sanitized evidence, printed only after the leak check

        var lines = projection.Split(Environment.NewLine);
        var after = await WrittenAsync();
        Assert.True(fault.Arrivals == 2 && fault.Missed == 0, "R16CTRL_not_both_inside_validation");
        Assert.True(lines.Contains("R16DIAG calls gateway=0 property=0 distinct_trace_ids=True"), "R16CTRL_calls");
        Assert.True(after == written, "R16CTRL_wrote");

        // Response 1 asked for fault A and response 2 for fault B, whichever arrived first.
        foreach (var (number, type, thrown) in new[] { (1, "System.InvalidOperationException", "R16SyntheticFaultA"), (2, "System.NotSupportedException", "R16SyntheticFaultB") })
        {
            var mine = $"R16DIAG response={number} exception=1 ";
            Assert.True(lines.Contains($"R16DIAG response={number} status=500 paired=1"), "R16CTRL_paired");
            Assert.True(lines.Contains($"{mine}types={type} sqlstate=none") && lines.Contains($"{mine}frame=1 PaymentAttemptHttpTests.{thrown}"), "R16CTRL_own_evidence");
            Assert.True(lines.Contains($"{mine}frame=2 PaymentAttemptHttpTests.Validate") &&
                lines.Any(line => line.StartsWith(mine, StringComparison.Ordinal) && line.EndsWith(" ValidationVisitor.ValidateNode", StringComparison.Ordinal)), "R16CTRL_injection_point");
        }

        Assert.True(lines.Count(line => line.Contains(" types=", StringComparison.Ordinal)) == 2, "R16CTRL_extra_evidence");
        Assert.True(lines.Contains("R16DIAG unpaired=0") && !lines.Any(line => line.Contains("PaymentAttemptsController", StringComparison.Ordinal)), "R16CTRL_unpaired_or_in_action");
    }
}
