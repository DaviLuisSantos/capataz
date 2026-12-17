using Capataz.Core.Workers;

namespace Capataz.Core.Completions;

/// <summary>An ACP agent (OpenCode, Antigravity, Copilot...) with the read-only instruction, under the worker's name.</summary>
public sealed class AcpCompletion(IWorker worker) : ITextCompletion
{
    public string Name => worker.Name;

    public bool IsAvailable => true;

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        var prompt = JsonText.WithSchema(
            $"{WorkerPrompts.ReadOnly}{Environment.NewLine}{Environment.NewLine}{request.Prompt}", request.JsonSchema);
        var run = await worker.RunAsync(
            request.WorkingDirectory ?? Path.GetTempPath(), prompt, request.Timeout, _ => ValueTask.CompletedTask, ct).ConfigureAwait(false);

        var error = CliCompletion.Interrupted(run.TimedOut, run.Cancelled, request.Timeout)
            ?? (run.ExitCode != 0 ? run.FailureReason ?? run.ErrorTail ?? $"exit {run.ExitCode}" : null);
        return TextCompletionResult.FromAnswer(error is null ? run.FinalMessage : null, error, run.Tokens, run.EstimatedCostUsd,
            null, (long)run.Duration.TotalMilliseconds);
    }
}
