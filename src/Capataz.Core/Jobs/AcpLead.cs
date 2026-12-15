using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Plans via an ACP worker (such as an Antigravity profile like <c>agy-gemini</c>) in read-only mode.
/// </summary>
public sealed class AcpLead(string name, IWorker worker, IOptions<CapatazOptions> options) : ILead
{
    public string Name => name;

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        var prompt = $"{WorkerPrompts.ReadOnly}\n\n{DshLead.BuildPrompt(request)}";
        var timeout = TimeSpan.FromSeconds(Math.Max(5, options.Value.Lead.TimeoutSeconds));
        var onProgress = request.OnLine is { } onLine
            ? new Func<OutputLine, ValueTask>(line => onLine(line.Text))
            : _ => ValueTask.CompletedTask;

        var res = await worker.RunAsync(request.RepoPath, prompt, timeout, onProgress, ct).ConfigureAwait(false);
        var usage = new LeadUsage(
            res.Tokens,
            res.EstimatedCostUsd ?? 0m,
            (long)res.Duration.TotalMilliseconds,
            null,
            false,
            null,
            Name);

        if (ct.IsCancellationRequested)
            return new LeadResult(null, "Lead was cancelled.", usage);

        if (res.TimedOut)
            return new LeadResult(null, $"Lead timed out after {(int)timeout.TotalSeconds}s.", usage);

        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.FinalMessage))
            return new LeadResult(null, res.FailureReason ?? res.ErrorTail ?? $"{Name} lead wrote no plan.", usage);

        return LeadPlanParser.FromJson(DshLead.ExtractJson(res.FinalMessage), usage);
    }
}
