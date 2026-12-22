using System.Text;

namespace Capataz.Core.Processes;

public sealed record CommandResult(int ExitCode, bool TimedOut, bool Cancelled, TimeSpan Duration, string StdOut, string StdErr);

/// <summary>Runs a program to its end and returns what it wrote: the seam for tests of the code that calls tools.</summary>
public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken ct);
}

public sealed class ProcessCommandRunner : ICommandRunner
{
    public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout,
        CancellationToken ct)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var spec = new ProcessSpec
        {
            FileName = ExecutableResolver.Resolve(fileName) ?? fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
        };
        var result = await ProcessRunner.RunAsync(spec, line =>
        {
            var into = line.Stream == OutputStream.StdOut ? stdout : stderr;
            lock (into)
                into.Append(line.Text).Append('\n');
            return ValueTask.CompletedTask;
        }, timeout, ct).ConfigureAwait(false);

        return new CommandResult(result.ExitCode, result.TimedOut, result.Cancelled, result.Duration, Read(stdout), Read(stderr));
    }

    // A pipe left open by a grandchild can still be written after the drain timeout.
    private static string Read(StringBuilder from)
    {
        lock (from)
            return from.ToString();
    }
}
