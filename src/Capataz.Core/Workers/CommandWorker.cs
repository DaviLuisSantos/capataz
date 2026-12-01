using System.Text.RegularExpressions;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// Runs a CLI configured in <see cref="CommandWorkerOptions"/>. The final message is the tail of its stdout; tokens and
/// cost are unknown. The tail of stderr explains a run that produced nothing.
/// </summary>
public sealed partial class CommandWorker(string name, CommandWorkerOptions options) : IWorker, IExecutableWorker
{
    private const int FinalMessageLines = 40;
    private const int ErrorTailLines = 5;
    private const int ErrorTailChars = 600;
    private const int ReasonChars = 300;

    public string Name => name;

    public string Executable => options.Executable;

    /// <summary>
    /// Replaces {dir} {model} {effort} {prompt} in each argument, in a single pass (placeholders inside a value are kept
    /// as text). An argument with a placeholder that has no value is omitted.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        IEnumerable<string> templates, string workingDirectory, string prompt, WorkerSettings? settings = null)
    {
        var args = new List<string>();
        foreach (var template in templates)
        {
            var missing = false;
            var arg = Placeholder().Replace(template, match =>
            {
                var value = match.Groups[1].Value switch
                {
                    "dir" => workingDirectory,
                    "model" => settings?.Model,
                    "effort" => settings?.Effort,
                    _ => prompt,
                };
                missing |= string.IsNullOrWhiteSpace(value);
                return value ?? "";
            });
            if (!missing) args.Add(arg);
        }

        return args;
    }

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        var exe = ExecutableResolver.Resolve(options.Executable)
            ?? throw new InvalidOperationException($"Executable '{options.Executable}' of worker '{name}' was not found on PATH.");
        // cmd.exe re-parses the command line of a batch file: a prompt there would be cut or executed.
        if (OperatingSystem.IsWindows()
            && Path.GetExtension(exe).ToLowerInvariant() is ".cmd" or ".bat"
            && options.Args.Any(a => a.Contains("{prompt}", StringComparison.Ordinal)))
            throw new InvalidOperationException(
                $"Worker '{name}': {{prompt}} cannot be passed to a batch file; use PromptOnStdin.");
        workingDirectory = RealPath.Resolve(workingDirectory);
        prompt = WorkerPrompts.EnsureEditOnly(prompt);
        if (!string.IsNullOrWhiteSpace(options.Instructions))
            prompt = options.Instructions.Trim() + "\n\n" + prompt;
        if (string.IsNullOrWhiteSpace(settings?.Model) && !string.IsNullOrWhiteSpace(options.Model))
            settings = new WorkerSettings(options.Model.Trim(), settings?.Effort);

        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = BuildArguments(options.Args, workingDirectory, prompt, settings),
            WorkingDirectory = workingDirectory,
            // Empty input closes stdin, so a CLI that reads it does not wait forever.
            StandardInput = options.PromptOnStdin ? prompt : "",
        };

        var tail = new Queue<string>();
        var errors = new Queue<string>();
        var failOn = CompileFailOnOutput();
        string? failure = null;
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                if (failOn is not null && failure is null && MatchReason(failOn, line.Text) is { } matched)
                    failure = matched;
                if (!string.IsNullOrWhiteSpace(line.Text))
                {
                    var (queue, limit) = line.Stream == OutputStream.StdOut
                        ? (tail, FinalMessageLines)
                        : (errors, ErrorTailLines);
                    queue.Enqueue(line.Text);
                    if (queue.Count > limit) queue.Dequeue();
                }

                return onProgress(line);
            },
            timeLimit,
            cancellationToken).ConfigureAwait(false);

        return new WorkerResult(
            result.ExitCode,
            Tokens: null,
            tail.Count > 0 ? string.Join('\n', tail) : null,
            result.TimedOut,
            result.Cancelled,
            result.Duration,
            ErrorTail: errors.Count > 0 ? Truncate(string.Join(' ', errors.Select(e => e.Trim()))) : null,
            FailureReason: failure);
    }

    private Regex? CompileFailOnOutput()
    {
        if (string.IsNullOrWhiteSpace(options.FailOnOutput))
            return null;
        try
        {
            return new Regex(options.FailOnOutput, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException e)
        {
            throw new InvalidOperationException($"Worker '{name}': FailOnOutput is not a valid regular expression: {e.Message}");
        }
    }

    private static string? MatchReason(Regex pattern, string text)
    {
        try
        {
            var match = pattern.Match(text);
            if (!match.Success)
                return null;
            var group = match.Groups["reason"];
            var found = group.Success ? group.Value : match.Value;
            return found.Length <= ReasonChars ? found : found[..ReasonChars] + "…";
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static string Truncate(string text) =>
        text.Length <= ErrorTailChars ? text : text[..ErrorTailChars] + "…";

    [GeneratedRegex(@"\{(dir|model|effort|prompt)\}")]
    private static partial Regex Placeholder();
}
