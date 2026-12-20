using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Cli;

namespace Capataz.Tests;

public class McpRecallToolTests
{
    [Fact]
    public async Task A_worker_can_recall_memory_and_gets_the_results()
    {
        var calls = new List<string>();
        var handler = new StubHandler(req =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.AbsolutePath} {req.Content!.ReadAsStringAsync().Result}");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """[{"source":"memory","id":"m12","text":"use UTC","score":1.5,"kind":"pitfall","at":"2026-01-01T00:00:00+00:00","status":"active","commit":null,"why":"termo"}]""",
                    Encoding.UTF8, "application/json"),
            };
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter(), _ => Task.FromResult(true));
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "capataz_recall", arguments = new { repoPath = "repo", query = "utc", kind = "memory", max = 5 } },
        });

        var response = await server.HandleLineAsync(request, CancellationToken.None);

        using var doc = JsonDocument.Parse(response!);
        var result = doc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Contains("m12", result.GetProperty("content")[0].GetProperty("text").GetString());
        var call = Assert.Single(calls);
        Assert.StartsWith("POST /memory/recall ", call);
        Assert.Contains("\"sources\":[\"memory\"]", call);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
