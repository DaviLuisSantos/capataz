using Capataz.Cli;

namespace Capataz.Tests;

public class ErrorsFiltersTests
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
    public async Task Request_includes_only_days_when_no_filters_given()
    {
        var (runner, server, _, _) = Setup(new { days = 7, total = 0, categories = Array.Empty<object>() });

        await runner.RunAsync(["errors"], CancellationToken.None);

        Assert.Contains(server.RequestsWithQuery, r => r.Path == "stats/errors?days=7");
    }

    [Fact]
    public async Task Request_includes_worker_filter_when_given()
    {
        var (runner, server, _, _) = Setup(new { days = 7, total = 0, categories = Array.Empty<object>() });

        await runner.RunAsync(["errors", "--worker", "opencode"], CancellationToken.None);

        Assert.Contains(server.RequestsWithQuery, r => r.Path == "stats/errors?days=7&worker=opencode");
    }

    [Fact]
    public async Task Request_includes_origin_filter_when_given()
    {
        var (runner, server, _, _) = Setup(new { days = 7, total = 0, categories = Array.Empty<object>() });

        await runner.RunAsync(["errors", "--origin", "mcp"], CancellationToken.None);

        Assert.Contains(server.RequestsWithQuery, r => r.Path == "stats/errors?days=7&origin=mcp");
    }

    [Fact]
    public async Task Request_includes_both_filters_when_both_given()
    {
        var (runner, server, _, _) = Setup(new { days = 7, total = 0, categories = Array.Empty<object>() });

        await runner.RunAsync(["errors", "--worker", "opencode", "--origin", "mcp"], CancellationToken.None);

        Assert.Contains(server.RequestsWithQuery, r => r.Path == "stats/errors?days=7&worker=opencode&origin=mcp");
    }

    [Fact]
    public async Task Request_includes_days_and_worker_when_since_and_worker_given()
    {
        var (runner, server, _, _) = Setup(new { days = 14, total = 0, categories = Array.Empty<object>() });

        await runner.RunAsync(["errors", "--since", "14d", "--worker", "claude"], CancellationToken.None);

        Assert.Contains(server.RequestsWithQuery, r => r.Path == "stats/errors?days=14&worker=claude");
    }

    [Fact]
    public async Task Request_url_encodes_worker_and_origin_values()
    {
        var (runner, server, _, _) = Setup(new { days = 7, total = 0, categories = Array.Empty<object>() });

        await runner.RunAsync(["errors", "--worker", "my worker", "--origin", "cli & mcp"], CancellationToken.None);

        Assert.Contains(server.RequestsWithQuery, r => r.Path == "stats/errors?days=7&worker=my%20worker&origin=cli%20%26%20mcp");
    }
}
