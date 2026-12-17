using Capataz.Core.Events;
using Capataz.Core.Git;

namespace Capataz.Core.Jobs;

/// <summary>Adds to the subtasks the text of the issues they cite.</summary>
internal sealed class CitedIssues(IssueReader? issueReader)
{
    /// <summary>
    /// The plan with the text of the issues each subtask cites appended to its description. A request may name no issue
    /// ("resolve the issues") and leave the lead to find them; without this the worker only gets the lead's paraphrase.
    /// Issues the request itself cites are already in the job prompt. The saved plan is not changed.
    /// </summary>
    internal async Task<Plan> WithCitedIssuesAsync(JobCreated job, Plan plan, CancellationToken ct)
    {
        if (issueReader is null)
            return plan;

        var known = job.Issues is null ? [] : IssueReader.References(job.Prompt);
        var read = new Dictionary<string, string?>(StringComparer.Ordinal);
        var subtasks = new List<Subtask>(plan.Subtasks.Count);
        foreach (var subtask in plan.Subtasks)
        {
            var cited = IssueReader.References($"{subtask.Title}\n{subtask.Description}").Except(known).ToList();
            var key = string.Join(',', cited);
            if (!read.TryGetValue(key, out var block))
                read[key] = block = await issueReader.ReadAsync(job.RepoPath, cited, ct).ConfigureAwait(false);
            subtasks.Add(block is null ? subtask : subtask with { Description = $"{subtask.Description.Trim()}\n\n{block}" });
        }

        return plan with { Subtasks = subtasks };
    }

    /// <summary>One subtask with the text of the issues it cites, as the plan overload does.</summary>
    internal async Task<Subtask> WithCitedIssuesAsync(JobCreated job, Subtask subtask, CancellationToken ct) =>
        (await WithCitedIssuesAsync(job, new Plan([subtask]), ct).ConfigureAwait(false)).Subtasks[0];
}
