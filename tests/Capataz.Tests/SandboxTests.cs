using System.Diagnostics;
using System.Runtime.InteropServices;
using Capataz.Core;
using Capataz.Core.Processes;

namespace Capataz.Tests;

public class SandboxTests
{
    [Fact]
    public void Bubblewrap_confines_writes_to_the_worktree_and_hides_the_secret_folders()
    {
        var policy = new SandboxPolicy
        {
            WritablePaths = ["~/.dsh"],
            HiddenPaths = ["~/.ssh", "~/.aws"],
            ReadablePaths = ["/tmp/patch.yml"],
        };
        List<string> Arguments(SandboxPolicy p) => OsSandbox.BubblewrapArguments(
            p, "/work/tree", "/usr/bin/dsh", ["--json"], "/home/dev",
            isDirectory: path => path == "/home/dev/.ssh", isFile: path => path == "/tmp/patch.yml");

        var change = Arguments(policy);

        Assert.Equal(
            [
                "--die-with-parent", "--unshare-pid", "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--tmpfs", "/tmp",
                "--bind", "/work/tree", "/work/tree",
                "--bind-try", "/home/dev/.dsh", "/home/dev/.dsh",
                "--tmpfs", "/home/dev/.ssh",
                "--ro-bind", "/tmp/patch.yml", "/tmp/patch.yml",
                "--chdir", "/work/tree", "--", "/usr/bin/dsh", "--json",
            ],
            change);
        Assert.Equal("--ro-bind", Arguments(policy with { ReadOnly = true })[11]);
        Assert.DoesNotContain("--unshare-net", change);
        Assert.Contains("--unshare-net", Arguments(policy with { Network = false }));
        Assert.Throws<InvalidOperationException>(
            () => OsSandbox.Command(new SandboxPolicy { Network = false }, "dsh", [], "/work", OSPlatform.Windows));
    }

    [Fact]
    public void Without_bwrap_or_on_macos_the_run_fails_instead_of_running_open()
    {
        var missing = Assert.Throws<InvalidOperationException>(
            () => OsSandbox.Command(new SandboxPolicy(), "dsh", [], "/work", OSPlatform.Linux, _ => null));
        Assert.Contains("bwrap", missing.Message);
        Assert.Throws<InvalidOperationException>(
            () => OsSandbox.Command(new SandboxPolicy(), "dsh", [], "/work", OSPlatform.OSX, _ => "/usr/bin/bwrap"));
    }

    [Fact]
    public void Secret_variables_are_removed_except_the_ones_the_worker_needs()
    {
        Assert.Null(OsSandbox.Policy(new SandboxOptions()));

        var removed = OsSandbox.SecretVariables(
            [
                "PATH", "AWS_ACCESS_KEY_ID", "AZURE_CLIENT_ID", "GH_TOKEN", "GITHUB_TOKEN", "NPM_TOKEN", "APP_SECRET",
                "DB_PASSWORD", "DEEPSEEK_API_KEY", "COPILOT_GITHUB_TOKEN", "AGENT_SECRET", "SLACK_TOKEN", "TOKENIZER",
            ],
            keep: ["AGENT_SECRET"]);

        Assert.Equal(
            ["AWS_ACCESS_KEY_ID", "AZURE_CLIENT_ID", "GH_TOKEN", "GITHUB_TOKEN", "NPM_TOKEN", "APP_SECRET", "DB_PASSWORD", "DEEPSEEK_API_KEY", "SLACK_TOKEN"],
            removed);
    }

    [Fact]
    public async Task A_child_dies_when_its_job_object_is_closed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var child = Process.Start(new ProcessStartInfo("ping", "-n 30 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        try
        {
            var job = WindowsJob.TryAssign(child, out var warning);
            Assert.Null(warning);
            Assert.NotNull(job);
            Assert.False(child.HasExited);

            job.Dispose();

            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await child.WaitForExitAsync(limit.Token);
        }
        finally
        {
            ProcessRunner.KillTree(child);
        }
    }
}
