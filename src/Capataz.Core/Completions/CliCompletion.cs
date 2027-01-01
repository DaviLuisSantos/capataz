using Capataz.Core.Processes;

namespace Capataz.Core.Completions;

/// <summary>What the CLI providers share: the executable, the folder and how a run ends.</summary>
internal static class CliCompletion
{
    public static string? Resolve(TextCompletionRequest request, string configured, out string error) =>
        Resolve(request.Executable, configured, out error);

    /// <summary>Why the CLI cannot be called: its executable is missing. Null when it is there.</summary>
    public static string? Missing(string? executable, string configured) =>
        Resolve(executable, configured, out var error) is null ? error : null;

    private static string? Resolve(string? executable, string configured, out string error)
    {
        var name = string.IsNullOrWhiteSpace(executable) ? configured : executable;
        error = $"executable '{name}' was not found on PATH";
        return ExecutableResolver.Resolve(name);
    }

    public static string Folder(TextCompletionRequest request) =>
        RealPath.Resolve(request.WorkingDirectory ?? Path.GetTempPath());

    /// <summary>Runs the CLI with the prompt on stdin and feeds each stdout line.</summary>
    public static Task<ProcessResult> RunAsync(
        string exe, IReadOnlyList<string> arguments, string folder, string input, Action<string> onLine, TimeSpan timeout,
        CancellationToken ct, IReadOnlyDictionary<string, string?>? environment = null) =>
        ProcessRunner.RunAsync(
            new ProcessSpec
            {
                FileName = exe,
                Arguments = arguments,
                WorkingDirectory = folder,
                StandardInput = input,
                Environment = environment ?? new Dictionary<string, string?>(),
            },
            line =>
            {
                if (line.Stream == OutputStream.StdOut) onLine(line.Text);
                return ValueTask.CompletedTask;
            },
            timeout, ct);

    /// <summary>Why a run that did not finish has no answer; null when it finished.</summary>
    public static string? Interrupted(bool timedOut, bool cancelled, TimeSpan timeout) =>
        timedOut ? $"timed out after {timeout.TotalSeconds:0}s" : cancelled ? "cancelled" : null;
}
