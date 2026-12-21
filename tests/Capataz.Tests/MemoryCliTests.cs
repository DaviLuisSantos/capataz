using System.Net;
using System.Text;
using Capataz.Cli;

namespace Capataz.Tests;

public class MemoryCliTests
{
    [Fact]
    public async Task List_sends_the_current_directory_and_the_status_and_prints_the_ids()
    {
        var queries = new List<string>();
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/health")
                return Json("""{"status":"ok"}""");
            queries.Add(req.RequestUri.Query);
            return Json("""[{"repoKey":"r","polarity":"negative","text":"use UTC","files":[],"sourceJobId":"j","createdAt":"2026-01-01T00:00:00+00:00","expiresAt":"2027-01-01T00:00:00+00:00","id":12,"status":"candidate"}]""");
        });
        var stdout = new StringWriter();
        var runner = new CliRunner(stdout, new StringWriter(), handler) { WorkingDirectory = Path.TrimEndingDirectorySeparator(Path.GetTempPath()) };

        var exit = await runner.RunAsync(["memory", "list", "--status", "candidate"], CancellationToken.None);

        Assert.Equal(0, exit);
        var query = Assert.Single(queries);
        Assert.Contains("repoPath=" + Uri.EscapeDataString(runner.WorkingDirectory), query);
        Assert.Contains("status=candidate", query);
        Assert.Contains("m12  [candidate]", stdout.ToString());
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
