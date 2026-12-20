using Capataz.Core.Workers;

namespace Capataz.Tests;

file sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class McpReachabilityTests
{
    [Theory]
    [InlineData("davi@100.97.218.37", "100.97.218.37", 22)]
    [InlineData("-p;2222;davi@host.test", "host.test", 2222)]
    [InlineData("-o;Port=2200;host.test", "host.test", 2200)]
    [InlineData("-T;-o;BatchMode=yes;-o;ConnectTimeout=10;davi@100.97.218.37;docker exec x", "100.97.218.37", 22)]
    public void The_ssh_destination_is_read_from_the_arguments(string args, string host, int port)
    {
        var target = McpReachability.SshTarget(args.Split(';'));
        Assert.Equal((host, port), target);
    }

    [Fact]
    public async Task The_result_of_a_host_is_cached_for_30_seconds()
    {
        var time = new FakeTimeProvider();
        var calls = 0;
        var reachability = new McpReachability(time, (_, _, _) => Task.FromResult(++calls > 1));
        var server = new ResolvedMcpServer("m", "http", Url: "https://mcp.test/x");

        Assert.False(await reachability.IsReachableAsync(server, CancellationToken.None));
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.False(await reachability.IsReachableAsync(server, CancellationToken.None));
        Assert.Equal(1, calls);

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await reachability.IsReachableAsync(server, CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_stdio_server_that_is_not_ssh_is_not_checked()
    {
        var reachability = new McpReachability(TimeProvider.System, (_, _, _) => throw new InvalidOperationException("no connect"));
        var server = new ResolvedMcpServer("m", "stdio", Command: "node", Args: ["server.js"]);
        Assert.True(await reachability.IsReachableAsync(server, CancellationToken.None));
    }
}
