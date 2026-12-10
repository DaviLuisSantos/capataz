using System.Diagnostics;
using Capataz.Core.Events;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;

namespace Capataz.Core.Telemetry;

/// <summary>
/// OpenTelemetry spans for jobs, subtask/task runs and repair attempts, built on <see cref="ActivitySource"/> only
/// (no OpenTelemetry package in Core). Nothing is recorded unless something listens to <see cref="SourceName"/>
/// (the server registers an OTLP exporter only when an endpoint is configured), so with no listener every
/// <c>Start*</c> returns null and the cost is one check.
/// Tags come from the data the events already carry (WorkerFinished, RepairFinished, JobCompleted/JobFailed/JobCancelled).
/// </summary>
public static class CapatazTelemetry
{
    public const string SourceName = "Capataz";

    public const string JobSpan = "capataz.job";
    public const string TaskSpan = "capataz.task";
    public const string RepairSpan = "capataz.repair";

    public static readonly ActivitySource Source = new(SourceName, "1.0.0");

    public static Activity? StartJob(string jobId, JobCreated job)
    {
        var activity = Source.StartActivity(JobSpan, ActivityKind.Internal);
        if (activity is null)
            return null;
        activity.SetTag("capataz.job.id", jobId);
        activity.SetTag("capataz.job.question", job.Question);
        activity.SetTag("capataz.job.plan_only", job.PlanOnly);
        activity.SetTag("capataz.job.race", job.Race);
        activity.SetTag("capataz.job.escalated", job.EscalatedFrom is not null);
        return activity;
    }

    public static Activity? StartTask(TaskState state)
    {
        var activity = Source.StartActivity(TaskSpan, ActivityKind.Internal);
        if (activity is null)
            return null;
        activity.SetTag("capataz.task.id", state.Id);
        activity.SetTag("capataz.job.id", state.JobId);
        activity.SetTag("capataz.subtask.id", state.SubtaskId);
        activity.SetTag("capataz.worker", state.Worker);
        activity.SetTag("capataz.model", state.Model);
        activity.SetTag("capataz.effort", state.Effort);
        return activity;
    }

    public static Activity? StartRepair(string jobId, string? subtaskId, string target, int rung, int attempt, string worker)
    {
        var activity = Source.StartActivity(RepairSpan, ActivityKind.Internal);
        if (activity is null)
            return null;
        activity.SetTag("capataz.job.id", jobId);
        activity.SetTag("capataz.subtask.id", subtaskId);
        activity.SetTag("capataz.repair.target", target);
        activity.SetTag("capataz.repair.rung", rung);
        activity.SetTag("capataz.repair.attempt", attempt);
        activity.SetTag("capataz.worker", worker);
        return activity;
    }

    /// <summary>Copies what an event already says onto the enclosing span of its kind (a no-op when none is active).</summary>
    public static void Record(string type, object? payload)
    {
        if (payload is null || Activity.Current is null)
            return;
        switch (payload)
        {
            case WorkerFinished w when Find(TaskSpan) is { } span:
                Usage(span, w.Tokens, w.EstimatedCostUsd);
                span.SetTag("capataz.exit_code", w.ExitCode);
                span.SetTag("capataz.timed_out", w.TimedOut);
                span.SetTag("capataz.duration_ms", w.DurationMs);
                break;
            case RepairFinished r when Find(RepairSpan) is { } span:
                Usage(span, r.Tokens, r.CostUsd);
                span.SetTag("capataz.duration_ms", r.DurationMs);
                Finish(span, r.Succeeded ? "succeeded" : "failed", r.Succeeded, r.Reason);
                break;
            case JobCompleted c when Find(JobSpan) is { } span:
                Finish(span, "completed", true, null);
                span.SetTag("capataz.job.subtasks_completed", c.CompletedSubtasks.Count);
                break;
            case JobFailed f when Find(JobSpan) is { } span:
                Finish(span, "failed", false, f.Reason);
                span.SetTag("capataz.failure_kind", f.FailureKind);
                span.SetTag("capataz.job.subtasks_completed", f.CompletedSubtasks.Count);
                break;
            case JobCancelled x when Find(JobSpan) is { } span:
                Finish(span, "cancelled", true, x.Reason);
                break;
        }
    }

    /// <summary>Marks a task span's outcome from its terminal event type (task.completed, task.failed, task.cancelled).</summary>
    public static void FinishTask(Activity? activity, string terminalType, string? reason)
    {
        if (activity is null)
            return;
        var outcome = terminalType switch
        {
            EventTypes.TaskCompleted => "completed",
            EventTypes.TaskCancelled => "cancelled",
            _ => "failed",
        };
        Finish(activity, outcome, terminalType != EventTypes.TaskFailed, reason);
    }

    private static void Usage(Activity span, TokenUsage? tokens, decimal? costUsd)
    {
        if (tokens is not null)
        {
            span.SetTag("capataz.tokens.input", tokens.InputTokens);
            span.SetTag("capataz.tokens.cached_input", tokens.CachedInputTokens);
            span.SetTag("capataz.tokens.output", tokens.OutputTokens);
            span.SetTag("capataz.tokens.total", tokens.TotalTokens);
        }
        if (costUsd is { } cost)
            span.SetTag("capataz.cost_usd", (double)cost);
    }

    private static void Finish(Activity span, string outcome, bool ok, string? reason)
    {
        span.SetTag("capataz.outcome", outcome);
        if (reason is not null)
            span.SetTag("capataz.reason", reason.Length > 300 ? reason[..300] : reason);
        span.SetStatus(ok ? ActivityStatusCode.Ok : ActivityStatusCode.Error, ok ? null : reason);
    }

    private static Activity? Find(string name)
    {
        for (var a = Activity.Current; a is not null; a = a.Parent)
            if (ReferenceEquals(a.Source, Source) && a.OperationName == name)
                return a;
        return null;
    }
}
