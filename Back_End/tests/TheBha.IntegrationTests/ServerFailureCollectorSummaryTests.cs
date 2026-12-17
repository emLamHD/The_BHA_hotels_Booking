using System.Net;
using System.Net.Http.Json;

namespace TheBha.IntegrationTests;

/// <summary>The collector's async summary on responses that cannot give it a trace id: no host, no database. It checks that the diagnostic keeps the status, loses only the correlation, and never prints a body.</summary>
public sealed class ServerFailureCollectorSummaryTests
{
    [Fact]
    public async Task A_response_with_no_readable_trace_id_is_reported_by_its_status_alone_and_no_body_text_reaches_the_summary()
    {
        using var notJson = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("SECRET-BODY <html>not json</html>") };
        using var gone = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"traceId":"SECRET-GONE"}""") };
        gone.Dispose(); // the body can no longer be read
        using var noTrace = new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = JsonContent.Create(new { code = "x.y", detail = "SECRET-DETAIL" }) };
        using var withTrace = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = JsonContent.Create(new { code = "a.b", traceId = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-00" }) };

        var summary = await new ServerFailureCollector().SummarizeAsync([notJson, gone, noTrace, withTrace]);

        var lines = summary.Split(Environment.NewLine);
        Assert.StartsWith("Server-side diagnostics", lines[0]);
        Assert.Equal(
            [
                "response #1: status=500 problemCode=none traceId=none pairedExceptions=0",
                "response #2: status=500 problemCode=none traceId=none pairedExceptions=0",
                "response #3: status=502 problemCode=x.y traceId=none pairedExceptions=0",
                "response #4: status=500 problemCode=a.b traceId=00-0123456789abcdef0123456789abcdef-0123456789abcdef-00 pairedExceptions=0",
                "no exception was logged by the host (nothing to pair)"
            ],
            lines[1..]);
        Assert.DoesNotContain("SECRET", summary, StringComparison.Ordinal);
    }
}
