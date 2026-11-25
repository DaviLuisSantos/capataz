using Capataz.Core.Workers;

namespace Capataz.Tests;

public class CodexWorkerArgsTests
{
    [Fact]
    public void Change_without_settings_writes_in_the_workspace()
    {
        Assert.Equal(
            ["exec", "--json", "--sandbox", "workspace-write", "-C", "/w", "-"],
            CodexWorker.BuildArguments("/w"));
    }

    [Fact]
    public void Read_only_without_settings_uses_the_read_only_sandbox()
    {
        Assert.Equal(
            ["exec", "--json", "--sandbox", "read-only", "-C", "/w", "-"],
            CodexWorker.BuildArguments("/w", readOnly: true));
    }

    [Theory]
    [InlineData(false, "workspace-write")]
    [InlineData(true, "read-only")]
    public void Settings_add_model_and_effort_before_the_stdin_marker(bool readOnly, string sandbox)
    {
        Assert.Equal(
            ["exec", "--json", "--sandbox", sandbox, "-C", "/w", "-m", "some-model", "-c", "model_reasoning_effort=high", "-"],
            CodexWorker.BuildArguments("/w", new WorkerSettings("some-model", "high"), readOnly));
    }

    [Fact]
    public void Effort_alone_omits_the_model()
    {
        var args = CodexWorker.BuildArguments("/w", new WorkerSettings(Effort: "low"));

        Assert.DoesNotContain("-m", args);
        Assert.Contains("model_reasoning_effort=low", args);
    }
}
