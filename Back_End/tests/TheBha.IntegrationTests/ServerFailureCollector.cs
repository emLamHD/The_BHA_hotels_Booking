using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace TheBha.IntegrationTests;

/// <summary>
/// Diagnostics for the tests that assert the status of requests sent at once (the concurrent payment create, and the two Direct ones): keeps, per logged exception, its trace/request id, the type chain, the SQLSTATE when a database exception is in it and a few frame names, so a failing run says which request met which exception.
/// It keeps no message, SQL, parameter, header, cookie, key or token, and it pairs an exception to a response only by the trace id the response itself carries.
/// </summary>
internal sealed class ServerFailureCollector : ILoggerProvider, ISupportExternalScope
{
    private const int MaxEvents = 8;
    private const int MaxFrames = 6;
    private readonly System.Collections.Concurrent.ConcurrentQueue<Failure> _failures = new();
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    private sealed record Failure(string TraceId, string RequestId, string Category, string Types, string SqlState, string Frames);

    public ILogger CreateLogger(string categoryName) => new Capture(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    /// <summary>
    /// The same summary for responses whose bodies have not been read yet. A body that is not JSON, or is gone, never hides the assertion that called this: the status is still reported, with no trace id to pair by.
    /// </summary>
    public async Task<string> SummarizeAsync(IEnumerable<HttpResponseMessage> responses)
    {
        var parsed = new List<(HttpStatusCode Status, JsonElement Json)>();
        foreach (var response in responses)
        {
            JsonElement json = default; // ValueKind Undefined: Summarize reports "traceId=none" for it
            try
            {
                json = await response.Content.ReadFromJsonAsync<JsonElement>();
            }
            catch (Exception)
            {
                // not JSON, empty or already disposed: keep the status, lose only the correlation
            }

            parsed.Add((response.StatusCode, json));
        }

        return Summarize(parsed);
    }

    public string Summarize(IEnumerable<(HttpStatusCode Status, JsonElement Json)> responses)
    {
        var seen = _failures.ToArray();
        var paired = new HashSet<Failure>();
        var lines = new List<string> { "Server-side diagnostics (filtered; exceptions are paired to a response only by the trace id that response carries):" };
        var number = 0;
        foreach (var (status, json) in responses)
        {
            number++;
            var traceId = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("traceId", out var trace) && trace.ValueKind == JsonValueKind.String ? Clean(trace.GetString(), 80) : "";
            var code = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("code", out var problem) && problem.ValueKind == JsonValueKind.String ? Clean(problem.GetString(), 64) : "";
            var matches = traceId.Length == 0 ? [] : seen.Where(f => (f.TraceId.Length > 0 && traceId.Contains(f.TraceId, StringComparison.Ordinal)) || (f.RequestId.Length > 0 && traceId == f.RequestId)).ToArray();
            lines.Add($"response #{number}: status={(int)status} problemCode={(code.Length == 0 ? "none" : code)} traceId={(traceId.Length == 0 ? "none" : traceId)} pairedExceptions={matches.Length}");
            foreach (var match in matches)
            {
                paired.Add(match);
                lines.Add(Describe(match));
            }
        }

        var rest = seen.Where(f => !paired.Contains(f)).ToArray();
        lines.Add(seen.Length == 0
            ? "no exception was logged by the host (nothing to pair)"
            : $"exceptions logged by the host that no response could be paired with: {rest.Length}");
        lines.AddRange(rest.Take(MaxEvents).Select(Describe));
        return string.Join(Environment.NewLine, lines);
    }

    private static string Describe(Failure f) => $"  exception: types={f.Types} sqlState={(f.SqlState.Length == 0 ? "none" : f.SqlState)} category={f.Category} frames={f.Frames}";

    private static string Clean(string? value, int max) => value is null ? "" : new string(value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':').Take(max).ToArray());

    private void Add(string category, Exception exception)
    {
        if (_failures.Count >= 64)
        {
            return;
        }

        string traceId = "", requestId = "";
        _scopes.ForEachScope(
            (scope, _) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var (key, value) in pairs)
                    {
                        if (key == "TraceId")
                        {
                            traceId = Clean(value?.ToString(), 40);
                        }
                        else if (key == "RequestId")
                        {
                            requestId = Clean(value?.ToString(), 80);
                        }
                    }
                }
            },
            0);

        var chain = new List<Exception>();
        for (var next = exception; next is not null && chain.Count < 5; next = next.InnerException)
        {
            chain.Add(next);
        }

        var sqlState = Clean(chain.OfType<DbException>().Select(db => db.SqlState).FirstOrDefault(state => !string.IsNullOrEmpty(state)), 5);
        var frames = new StackTrace(chain[^1], false).GetFrames()
            .Select(frame => frame.GetMethod())
            .Where(method => method?.DeclaringType is not null && !method.DeclaringType.FullName!.StartsWith("System.Runtime", StringComparison.Ordinal)) // async plumbing says nothing about where it failed
            .Take(MaxFrames)
            .Select(method => $"{method!.DeclaringType!.FullName}.{method.Name}");
        _failures.Enqueue(new Failure(traceId, requestId, category, string.Join(">", chain.Select(e => e.GetType().FullName)), sqlState, string.Join(" <- ", frames)));
    }

    private sealed class Capture(ServerFailureCollector owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null && IsEnabled(logLevel))
            {
                owner.Add(category, exception);
            }
        }
    }
}
