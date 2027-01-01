using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Completions;

/// <summary>`dsh --profile headless` in the read-only permission preset.</summary>
public sealed class DshCompletion(string configured, ModelPrice? price, TimeProvider time) : ITextCompletion
{
    public string Name => "dsh";

    public bool IsAvailable => Unavailable(null) is null;

    public string? Unavailable(string? executable) => CliCompletion.Missing(executable, configured);

    /// <summary>The read-only call; <paramref name="patchPath"/> is a `--patch` overlay (the model of the lead).</summary>
    public static IReadOnlyList<string> Arguments(string? patchPath = null)
    {
        List<string> args = ["--profile", "headless"];
        if (!string.IsNullOrWhiteSpace(patchPath)) args.AddRange(["--patch", patchPath]);
        args.AddRange(["--json", "--permission-mode", "read-only", "--approval-policy", "never", "-"]);
        return args;
    }

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        var exe = CliCompletion.Resolve(request, configured, out var missing);
        if (exe is null)
            return TextCompletionResult.Skipped(missing);

        var acc = new DshRunAccumulator(price);
        var folder = CliCompletion.Folder(request);
        var run = await CliCompletion.RunAsync(
            exe, Arguments(), folder, JsonText.WithSchema(request.Prompt, request.JsonSchema),
            line => acc.Add(line, time.GetUtcNow()), request.Timeout, ct, DshWorker.ProcessEnvironment(folder))
            .ConfigureAwait(false);

        // An answer already given counts even if dsh then exits with an error.
        var error = CliCompletion.Interrupted(run.TimedOut, run.Cancelled, request.Timeout)
            ?? (run.ExitCode != 0 && !acc.FinalSeen ? $"exit {run.ExitCode}" : null);
        return TextCompletionResult.FromAnswer(error is null ? acc.FinalMessage : null, error, acc.Usage, acc.EstimatedCostUsd,
            null, (long)run.Duration.TotalMilliseconds, acc.Steps);
    }
}
