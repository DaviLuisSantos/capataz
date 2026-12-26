using System.Text.Json;
using Capataz.Core.Contracts;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public sealed record QualityGateDecision(bool Accepted, bool Passed, int ReviewRound,
    PlanAmendment? Amendment = null, bool Escalated = false, string? Error = null);

/// <summary>Strict review verdicts and bounded repair/review rounds, without invoking a model.</summary>
public sealed class QualityGateEngine(IOptions<CapatazOptions> options)
{
    public static bool IsGate(Subtask subtask) => subtask.Kind is SubtaskKinds.Review or SubtaskKinds.Requirements;

    public static TaskVerdictReport? Parse(string? report)
    {
        if (string.IsNullOrWhiteSpace(report)) return null;
        var text = report.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var newline = text.IndexOf('\n');
            var end = text.LastIndexOf("```", StringComparison.Ordinal);
            if (newline < 0 || end <= newline) return null;
            text = text[(newline + 1)..end].Trim();
        }
        try { return JsonSerializer.Deserialize<TaskVerdictReport>(text, CapatazJson.Options); }
        catch (JsonException) { return null; }
    }

    public QualityGateDecision Evaluate(Plan plan, string subtaskId, TaskVerdictReport? report,
        int reviewRound, int amendmentNumber = 1)
    {
        var task = plan.Subtasks.FirstOrDefault(task => task.Id == subtaskId);
        if (task is null || !IsGate(task))
            return new(false, false, reviewRound, Error: "Task is not a review or requirements gate.");
        if (report is null || report.Findings is null || string.IsNullOrWhiteSpace(report.Summary)
            || report.Verdict is not (TaskVerdicts.Pass or TaskVerdicts.NeedsRevision or TaskVerdicts.Reject))
            return new(false, false, reviewRound, Error: "A structured verdict, summary and findings list are required.");
        if (report.Verdict == TaskVerdicts.Pass) return new(true, true, reviewRound);
        if (report.Findings.Count == 0 || report.Findings.Any(finding => finding is null
            || string.IsNullOrWhiteSpace(finding.Message) || string.IsNullOrWhiteSpace(finding.Severity)
            || string.IsNullOrWhiteSpace(finding.File) || finding.Line is <= 0))
            return new(false, false, reviewRound, Error: "Revision and rejection require at least one valid finding.");
        if (reviewRound >= options.Value.Swarm.MaxReviewRounds)
            return new(true, false, reviewRound, Escalated: true);

        var next = reviewRound + 1;
        var repairId = UniqueId(plan, $"{task.Id}-repair-{next}");
        var reviewId = UniqueId(plan, $"{task.Id}-review-{next}");
        var source = plan.Subtasks.LastOrDefault(candidate => task.DependsOn.Contains(candidate.Id)
            && candidate.Kind is not (SubtaskKinds.Review or SubtaskKinds.Requirements)) ?? task;
        var findings = JsonSerializer.Serialize(report.Findings, CapatazJson.Options);
        var repair = source with
        {
            Id = repairId, Title = $"Repair findings for {task.Title}",
            Description = $"Resolve these review findings: {findings}",
            DependsOn = [.. task.DependsOn.Where(id => id != task.Id)],
            Kind = SubtaskKinds.Repair, Objective = $"Resolve findings from {task.Id}",
            Acceptance = "Each reported finding is resolved and verification passes.",
            InScope = source.InScope ?? task.InScope, Verify = source.Verify ?? task.Verify,
        };
        var review = task with
        {
            Id = reviewId, Title = $"Review repairs for {task.Title}",
            Description = $"Check that the repairs resolve these findings: {findings}. Return a structured verdict.",
            DependsOn = [repairId], Kind = SubtaskKinds.Review,
            Files = [], ContextFiles = task.Files.Concat(task.ContextFiles ?? []).Distinct().ToArray(),
        };
        // Existing successors now wait for the replacement review, never for the failed one.
        var replaced = plan.Subtasks.Where(candidate => candidate.DependsOn.Contains(task.Id))
            .Select(candidate => candidate with { DependsOn = [.. candidate.DependsOn.Select(id => id == task.Id ? reviewId : id)] }).ToArray();
        return new(true, false, next, new PlanAmendment(amendmentNumber, "quality_gate", [repair, review], replaced, [],
            report.Summary, Subtask: task.Id));
    }

    private static string UniqueId(Plan plan, string prefix)
    {
        var id = prefix;
        for (var suffix = 1; plan.Subtasks.Any(task => task.Id == id); suffix++) id = $"{prefix}-{suffix}";
        return id;
    }
}
