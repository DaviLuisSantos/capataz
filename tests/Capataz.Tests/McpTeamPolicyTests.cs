using System.Net;
using System.Text.Json;
using Capataz.Cli;

namespace Capataz.Tests;

public class McpTeamPolicyTests
{
    private sealed class ContextHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"author","role":"developer","allowedTools":["capataz_get_job","capataz_send_message"],"deniedTools":["capataz_send_message"],"maxDepth":0}""") });
    }

    [Fact]
    public async Task Role_policy_filters_listing_and_refuses_denied_calls()
    {
        var client = new CapatazClient(new Uri("http://localhost/"), new ContextHandler());
        var server = new McpServer(client, new StringReader(""), new StringWriter(), _ => Task.FromResult(true),
            environment: key => key switch { "CAPATAZ_MEMBER_ID" => "author", "CAPATAZ_MEMBER_TOKEN" => "credential", "CAPATAZ_JOB_ID" => "job", _ => null });
        using var list = JsonDocument.Parse((await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", CancellationToken.None))!);
        var names = list.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();
        Assert.Equal(new[] { "capataz_get_job" }, names);
        using var call = JsonDocument.Parse((await server.HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"capataz_send_message","arguments":{"jobId":"job","to":"captain","body":"text"}}}""", CancellationToken.None))!);
        Assert.True(call.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
    }
}
