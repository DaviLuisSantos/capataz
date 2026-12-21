using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Cli;

namespace Capataz.Tests;

public class McpErrorsToolTests
{
    [Fact]
    public async Task Errors_tool_calls_the_stats_endpoint_and_returns_its_json()
    {
        var queries = new List<string>();
        var handler = new StubHandler(req =>
        {
            queries.Add(req.RequestUri!.PathAndQuery);
            return JsonResponse("""{"causes":[{"cause":"test_failed","count":2,"examples":["job-1"]}]}""");
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var withDefault = await CallAsync(server, "capataz_errors", new { });
        var withDays = await CallAsync(server, "capataz_errors", new { days = 30 });

        Assert.Equal(["/stats/errors?days=7", "/stats/errors?days=30"], queries);
        Assert.False(withDefault.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("test_failed", TextOf(withDefault));
        Assert.Contains("job-1", TextOf(withDays));
    }

    private static async Task<JsonElement> CallAsync(McpServer server, string tool, object arguments)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments },
        });
        var response = await server.HandleLineAsync(request, CancellationToken.None);
        using var doc = JsonDocument.Parse(response!);
        return doc.RootElement.Clone();
    }

    private static string TextOf(JsonElement response) =>
        response.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
