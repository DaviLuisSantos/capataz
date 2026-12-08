using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Cli;

namespace Capataz.Tests;

public class McpServerTests
{
    [Fact]
    public async Task Handles_initialize_tools_list_and_tools_call_over_stdio()
    {
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/ui/workers")
                return JsonResponse("""[{"name":"dsh","healthy":true}]""");
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs/job-1/sync-base")
                return JsonResponse("""{"status":"already_up_to_date","baseCommit":"abc","integrationCommit":"def","repaired":false,"reason":"up to date"}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var requests = string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"capataz_workers","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"capataz_sync_base","arguments":{"jobId":"job-1"}}}""");

        using var input = new StringReader(requests);
        using var output = new StringWriter();
        var server = new McpServer(client, input, output);

        var exit = await server.RunAsync();
        Assert.Equal(0, exit);

        var lines = output.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length); // notification skipped

        using var initDoc = JsonDocument.Parse(lines[0]);
        Assert.Equal("capataz", initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        using var listDoc = JsonDocument.Parse(lines[1]);
        var tools = listDoc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("capataz_create_job", tools);
        Assert.Contains("capataz_sync_base", tools);
        Assert.Contains("capataz_workers", tools);

        using var workersDoc = JsonDocument.Parse(lines[2]);
        Assert.Contains("dsh", workersDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());

        using var syncDoc = JsonDocument.Parse(lines[3]);
        Assert.Contains("already_up_to_date", syncDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
