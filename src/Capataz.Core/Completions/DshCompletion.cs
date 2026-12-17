using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Completions;

/// <summary>`dsh --profile headless` in the read-only permission preset.</summary>
public sealed class DshCompletion(string executable, ModelPrice? price, TimeProvider time) : ITextCompletion
{
    public string Name => "dsh";

    public bool IsAvailable => ExecutableResolver.Resolve(executable) is not null;

    public static IReadOnlyList<string> Arguments { get; } =
        ["--profile", "headless", "--json", "--permission-mode", "read-only", "--approval-policy", "never", "-"];

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        var exe = CliCompletion.Resolve(request, executable, out var missing);
        if (exe is null)
            return TextCompletionResult.Skipped(missing);

        var acc = new DshRunAccumulator(price);
        var run = await CliCompletion.RunAsync(
            exe, Arguments, CliCompletion.Folder(request), JsonText.WithSchema(request.Prompt, request.JsonSchema),
            line => acc.Add(line, time.GetUtcNow()), request.Timeout, ct).ConfigureAwait(false);

        // An answer already given counts even if dsh then exits with an error.
        var error = CliCompletion.Interrupted(run.TimedOut, run.Cancelled, request.Timeout)
            ?? (run.ExitCode != 0 && !acc.FinalSeen ? $"exit {run.ExitCode}" : null);
        return TextCompletionResult.FromAnswer(error is null ? acc.FinalMessage : null, error, acc.Usage, acc.EstimatedCostUsd,
            null, (long)run.Duration.TotalMilliseconds, acc.Steps);
    }
}
