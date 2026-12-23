using System.Text.Json;
using Capataz.Cli;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CliKindAndArtifactsTests
{
    [Fact]
    public async Task The_kind_and_the_workspace_reach_the_request()
    {
        var server = new FakeCapatazHandler();
        server.Routes["GET health"] = _ => FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
        server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(FakeCapatazHandler.Job("job-1", JobStatus.Planning, terminal: false));
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), server);
        var mcp = new McpServer(client, new StringReader(""), new StringWriter());

        var parsed = CliArgs.Parse(["run", "x", "--kind", "motion"]);
        Assert.Null(parsed.Error);
        Assert.Equal("motion", parsed.Get("kind"));

        await mcp.HandleLineAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "capataz_create_job", arguments = new { repoPath = "r", prompt = "p", question = false, kind = "motion", workspaceId = "w1" } },
        }), CancellationToken.None);

        using var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
        Assert.Equal("motion", body.RootElement.GetProperty("kind").GetString());
        Assert.Equal("w1", body.RootElement.GetProperty("workspaceId").GetString());
        Assert.False(body.RootElement.GetProperty("chat").GetBoolean());
    }

    [Fact]
    public void The_artifacts_report_lists_name_role_type_and_size()
    {
        var output = new StringWriter();

        Reports.WriteArtifacts(output, [new ArtifactInfo("a1", "out/video.mp4", "final", "video/mp4", 2 * 1024 * 1024, 1)]);

        var text = output.ToString();
        Assert.Contains("out/video.mp4", text);
        Assert.Contains("final", text);
        Assert.Contains("video/mp4", text);
        Assert.Contains("2 MB", text);
    }
}
