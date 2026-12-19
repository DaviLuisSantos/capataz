using Capataz.Core.Api;
using Capataz.Core.Jobs;

namespace Capataz.Cli;

/// <summary>
/// What an AI client needs to decide its next step on a job: the outcome, why it failed and what to do now. The full state
/// also carries the prompt, the plan and the routing data, which cost the client context it does not use. Flags are left
/// out when false, except the two that must never be missed (<c>isTerminal</c> and <c>unverified</c>).
/// </summary>
public static class McpJobView
{
    private const int MaxListPrompt = 120;
    private const int MaxReason = 1000;
    private const int MaxTestLines = 30;

    public const string UnverifiedNotice =
        "NOT VERIFIED: no testCommand was given, so no tests were run on this result. Read the diff (capataz_diff_job) and run the tests yourself before relying on it.";

    public static object Job(JobState job) => new
    {
        job.Id,
        job.Status,
        job.IsTerminal,
        job.Unverified,
        NextStep = NextStep(job),
        Reason = Cut(job.Reason, MaxReason),
        job.FailureKind,
        FailureCategory = job.FailureCategory ?? job.Subtasks.Select(s => s.FailureCategory).FirstOrDefault(c => c is not null),
        job.EscalatedTo,
        job.Answer,
        job.Warning,
        job.Partial,
        job.Duplicate,
        Question = True(job.Question),
        NoChanges = True(job.NoChanges),
        Deferred = True(job.Deferred),
        ContextCut = True(job.ContextCut),
        Syncing = True(job.Syncing),
        Merged = True(job.Merged),
        Discarded = True(job.Discarded),
        PendingApprovals = job.WaitingApproval ? job.PendingApprovals : null,
        job.TestCommand,
        LastTestOutput = job.Status == JobStatus.Failed && job.LastTestOutput.Count > 0
            ? job.LastTestOutput.TakeLast(MaxTestLines).ToList() : null,
        job.IntegrationBranch,
        job.IntegrationCommit,
        job.AutoMerge,
        job.LastSync,
        job.Behind,
        Review = job.ReviewResult is { } review ? new { review.Approved, review.Summary, review.Findings } : null,
        job.ReviewSkipped,
        // The plan is the product of a planOnly job; afterwards the subtasks below say the same.
        Plan = job.Status == JobStatus.Planned ? job.Plan : null,
        Subtasks = job.Status == JobStatus.Planned || job.Subtasks.Count == 0 ? null : job.Subtasks.Select(s => new
        {
            s.Id,
            Title = Cut(s.Title, MaxListPrompt),
            s.Worker,
            s.Status,
            Reason = Cut(s.Reason, MaxReason),
            s.Warning,
            s.Partial,
            Files = s.Files.Count > 0 ? s.Files : null,
        }).ToList(),
        job.EstimatedCostUsd,
        job.DurationMs,
    };

    public static object Summary(JobSummary job) => new
    {
        job.Id,
        job.Status,
        job.IsTerminal,
        job.Unverified,
        Prompt = Cut(job.Prompt, MaxListPrompt),
        job.RepoPath,
        job.CreatedAt,
        job.DurationMs,
        job.Decision?.Worker,
        Reason = Cut(job.Reason, MaxListPrompt),
        job.FailureKind,
        job.EscalatedTo,
        job.ContinuesFrom,
        job.IntegrationBranch,
        Question = True(job.Question),
        NoChanges = True(job.NoChanges),
        Merged = True(job.Merged),
        Discarded = True(job.Discarded),
        WaitingApproval = True(job.WaitingApproval),
    };

    /// <summary>What the client should do now, or null when there is nothing left to do.</summary>
    public static string? NextStep(JobState job) =>
        job.Duplicate == true
            ? "No new job was created: this one already has exactly this request. To run it again on purpose, reword the prompt. " + StepOf(job)
            : StepOf(job);

    private static string? StepOf(JobState job)
    {
        if (job.WaitingApproval)
            return "Waiting for the user to approve a tool call in the Capataz UI. Tell the user; you cannot approve it.";
        if (!job.IsTerminal)
        {
            // While preparing it is not known yet whether a continuation inherits a test command or the job is a question.
            var untested = string.IsNullOrWhiteSpace(job.TestCommand) && !job.Question && job.ContinuesFrom is null;
            return "Still running: call capataz_wait_job."
                + (untested ? " It has no testCommand: if it changes files, the result will NOT be verified." : "");
        }

        return job.Status switch
        {
            JobStatus.Planned => "Review the plan, then run it with capataz_execute_plan.",
            JobStatus.Failed when job.EscalatedTo is { } next => $"Retried automatically as job {next}: follow that one with capataz_wait_job.",
            JobStatus.Failed => "Read reason and the reason of each subtask before trying again; repeating the same request usually fails the same way.",
            JobStatus.Completed when job.Merged || job.Discarded => job.Merged && job.Unverified ? UnverifiedNotice : null,
            JobStatus.Completed when job.Question =>
                "Handled as a read-only question: no file was changed. If you wanted a change, create the job again with question=false.",
            JobStatus.Completed when job.NoChanges => "The worker changed no file: there is nothing to merge.",
            JobStatus.Completed when job.Unverified => UnverifiedNotice,
            JobStatus.Completed => "Review it with capataz_diff_job, then capataz_merge_job or capataz_discard_job.",
            _ => null,
        };
    }

    private static bool? True(bool value) => value ? true : null;

    private static string? Cut(string? text, int max) =>
        text is null || text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "…");
}
