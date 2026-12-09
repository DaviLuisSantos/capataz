using System.Text.RegularExpressions;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// Worker that runs <c>agy</c> (Antigravity CLI) with one model profile. Edit tasks run with <c>--mode=accept-edits</c>,
/// read-only ones with <c>--mode=plan</c>. The prompt goes on stdin and the stream-json output gives the final message
/// and the tokens. The tail of stderr explains a run that produced nothing.
/// </summary>
public sealed class AntigravityWorker(string name, AntigravityOptions options, AntigravityProfileOptions profile)
    : IWorker, IExecutableWorker, IWorkerDefaults
{
    public string? DefaultModel => profile.Model;
    public string? DefaultEffort => profile.Effort;

    private const int FinalMessageLines = 40;
    private const int ErrorTailLines = 5;
    private const int ErrorTailChars = 600;
    private const int ReasonChars = 300;

    public string Name => name;

    public string Executable => options.Executable;

    /// <summary>
    /// The argument list. The prompt is sent on stdin, never as an argument. The model and the effort of the settings win
    /// over the ones of the profile.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        AntigravityOptions options, AntigravityProfileOptions profile, WorkerSettings? settings = null, bool readOnly = false)
    {
        var args = new List<string> { readOnly ? "--mode=plan" : "--mode=accept-edits" };
        var model = string.IsNullOrWhiteSpace(settings?.Model) ? profile.Model : settings.Model;
        if (!string.IsNullOrWhiteSpace(model)) args.Add($"--model={model.Trim()}");
        var effort = string.IsNullOrWhiteSpace(settings?.Effort) ? profile.Effort : settings.Effort;
        if (!string.IsNullOrWhiteSpace(effort)) args.Add($"--effort={effort.Trim()}");
        args.AddRange(["--output-format", "stream-json"]);
        if (!string.IsNullOrWhiteSpace(options.PermissionsJson))
            args.AddRange(["--settings", options.PermissionsJson]);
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
        workingDirectory = RealPath.Resolve(workingDirectory);

        var readOnly = WorkerPrompts.IsReadOnly(prompt);
        if (!readOnly)
            prompt = WorkerPrompts.EnsureEditOnly(prompt);
        if (!string.IsNullOrWhiteSpace(options.Instructions))
            prompt = options.Instructions.Trim() + "\n\n" + prompt;

        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = BuildArguments(options, profile, settings, readOnly),
            WorkingDirectory = workingDirectory,
            StandardInput = prompt,
        };

        var tail = new Queue<string>();
        var errors = new Queue<string>();
        var streamLines = new List<string>();
        var failOn = CompileFailOnOutput();
        string? failure = null;
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                if (failOn is not null && failure is null && MatchReason(failOn, line.Text) is { } matched)
                    failure = matched;
                if (line.Stream == OutputStream.StdOut && AntigravityStream.IsStreamJson(line.Text))
                    streamLines.Add(line.Text);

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

        var run = AntigravityStream.Parse(streamLines);
        return new WorkerResult(
            result.ExitCode,
            // Without the result event (timeout, cancellation) the tokens are the sum of the steps.
            run.Tokens,
            !string.IsNullOrWhiteSpace(run.FinalText) ? run.FinalText.Trim()
                : tail.Count > 0 ? string.Join('\n', tail) : null,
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
}
