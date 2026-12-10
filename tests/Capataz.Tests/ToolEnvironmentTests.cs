using Capataz.Core.Processes;

namespace Capataz.Tests;

[Collection(InterruptGraceCollection.Name)]
public sealed class ToolEnvironmentTests
{
    [Fact]
    public void Clean_removes_NODE_ENV_and_keeps_the_dotnet_settings()
    {
        Assert.True(ToolEnvironment.Clean.ContainsKey("NODE_ENV"));
        Assert.Null(ToolEnvironment.Clean["NODE_ENV"]);
        Assert.Equal("1", ToolEnvironment.Clean["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("1", ToolEnvironment.Clean["DOTNET_CLI_TELEMETRY_OPTOUT"]);
    }

    [Fact]
    public async Task Shell_command_with_Clean_does_not_see_the_inherited_NODE_ENV()
    {
        var previous = Environment.GetEnvironmentVariable("NODE_ENV");
        Environment.SetEnvironmentVariable("NODE_ENV", "production");
        try
        {
            var print = OperatingSystem.IsWindows() ? "echo [%NODE_ENV%]" : "echo \"[$NODE_ENV]\"";
            var inherited = await RunAsync(Shell.Command(print, Path.GetTempPath()));
            var cleaned = await RunAsync(Shell.Command(print, Path.GetTempPath(), ToolEnvironment.Clean));

            Assert.Contains("production", inherited);
            Assert.DoesNotContain("production", cleaned);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NODE_ENV", previous);
        }
    }

    private static async Task<string> RunAsync(ProcessSpec spec)
    {
        var text = new System.Text.StringBuilder();
        var result = await ProcessRunner.RunAsync(spec, line =>
        {
            text.AppendLine(line.Text);
            return ValueTask.CompletedTask;
        }, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        return text.ToString();
    }
}
