using Capataz.Cli;

namespace Capataz.Tests;

public class ErrorsCommandTests
{
    private static (CliRunner Runner, FakeCapatazHandler Server, StringWriter Out, StringWriter Err) Setup(object response)
    {
        var server = new FakeCapatazHandler();
        server.Routes["GET stats/errors"] = _ => FakeCapatazHandler.Json(response);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliRunner(stdout, stderr, server);
        return (runner, server, stdout, stderr);
    }

    [Fact]
    public async Task Prints_the_categories_and_their_examples()
    {
        var (runner, server, stdout, _) = Setup(new
        {
            days = 7,
            total = 5,
            categories = new[]
            {
                new
                {
                    category = "permission",
                    count = 3,
                    examples = new[]
                    {
                        new { jobId = "abc", at = "2026-12-16T10:00:00+00:00", reason = "worker_denied: ..." },
                    },
                },
            },
        });

        var code = await runner.RunAsync(["errors"], CancellationToken.None);

        Assert.Equal(0, code);
        var text = stdout.ToString();
        Assert.Contains("5 falhas nos ultimos 7 dias", text);
        Assert.Contains("permission  3", text);
        Assert.Contains("  abc  worker_denied: ...", text);
        Assert.Contains(server.Requests, r => r.Path == "stats/errors");
    }

    [Fact]
    public async Task Prints_the_empty_message_when_there_are_no_failures()
    {
        var (runner, _, stdout, _) = Setup(new { days = 7, total = 0, categories = Array.Empty<object>() });

        var code = await runner.RunAsync(["errors", "--since", "7d"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("Nenhuma falha nos ultimos 7 dias", stdout.ToString());
    }
}
