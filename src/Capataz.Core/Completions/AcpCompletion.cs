using Capataz.Core.Workers;

namespace Capataz.Core.Completions;

/// <summary>An ACP agent (OpenCode, Antigravity, Copilot...) with the read-only instruction, under the worker's name.</summary>
/// <param name="vision">The model of the agent takes images (<c>AcpWorkers:&lt;name&gt;:Vision</c>).</param>
public sealed class AcpCompletion(IWorker worker, bool vision = false) : ITextCompletion
{
    public string Name => worker.Name;

    public bool IsAvailable => true;

    public bool AcceptsImages => vision;

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        var prompt = JsonText.WithSchema(
            $"{WorkerPrompts.ReadOnly}{Environment.NewLine}{Environment.NewLine}{request.Prompt}", request.JsonSchema);
        var settings = vision && request.Images is { Count: > 0 } images
            ? new WorkerSettings(Images: [.. images.Select(i => new PromptImage(i.Path, i.Mime))])
            : null;
        // The agent's own limit is for its subtasks and replaces the one it is given: a short call keeps its own.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(request.Timeout);
        var run = await worker.RunAsync(
            request.WorkingDirectory ?? Path.GetTempPath(), prompt, request.Timeout, _ => ValueTask.CompletedTask, limit.Token, settings).ConfigureAwait(false);
        var late = run.TimedOut || run.Cancelled && !ct.IsCancellationRequested;

        var error = CliCompletion.Interrupted(late, run.Cancelled, request.Timeout)
            ?? (run.ExitCode != 0 ? run.FailureReason ?? run.ErrorTail ?? $"exit {run.ExitCode}" : null);
        return TextCompletionResult.FromAnswer(error is null ? run.FinalMessage : null, error, run.Tokens, run.EstimatedCostUsd,
            null, (long)run.Duration.TotalMilliseconds);
    }
}
