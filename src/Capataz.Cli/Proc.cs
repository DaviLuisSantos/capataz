using System.Text;
using Capataz.Core.Processes;

namespace Capataz.Cli;

public sealed record ProcOutput(int ExitCode, bool TimedOut, string StdOut, string StdErr)
{
    public bool Success => ExitCode == 0 && !TimedOut;
}

/// <summary>Runs a short-lived child process and captures its output (line based).</summary>
public static class Proc
{
    public static async Task<ProcOutput> RunAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string?>? environment = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var spec = new ProcessSpec
        {
            FileName = fileName,
            Arguments = args,
            WorkingDirectory = workingDirectory,
            Environment = environment ?? new Dictionary<string, string?>(),
        };
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                (line.Stream == OutputStream.StdOut ? stdout : stderr).Append(line.Text).Append('\n');
                return ValueTask.CompletedTask;
            },
            timeout ?? TimeSpan.FromSeconds(60),
            ct).ConfigureAwait(false);
        return new ProcOutput(result.ExitCode, result.TimedOut, stdout.ToString(), stderr.ToString());
    }

    public static Task<ProcOutput> GitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken ct = default)
    {
        var env = new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_ALL"] = "C" };
        if (environment is not null)
            foreach (var (k, v) in environment)
                env[k] = v;
        return RunAsync("git", args, workingDirectory, env, TimeSpan.FromMinutes(2), ct);
    }
}
