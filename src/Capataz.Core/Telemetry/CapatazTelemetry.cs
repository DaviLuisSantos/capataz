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
/// Agent runs (task, repair, lead, critic, scout) also carry the OpenTelemetry GenAI attributes (<c>gen_ai.*</c>); no
/// prompt or answer is ever put on those.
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
        Agent(activity, "worker", state.JobId, state.Worker, state.Model);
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
        Agent(activity, "repair", jobId, worker, null);
        return activity;
    }

    /// <summary>A span of an agent that is neither a task nor a repair: <c>capataz.{role}</c> (lead, critic, scout).</summary>
    public static Activity? StartAgent(string role, string jobId, string? subtaskId, string worker, string? model)
    {
        var activity = Source.StartActivity($"capataz.{role}", ActivityKind.Internal);
        if (activity is null)
            return null;
        activity.SetTag("capataz.job.id", jobId);
        activity.SetTag("capataz.subtask.id", subtaskId);
        activity.SetTag("capataz.worker", worker);
        activity.SetTag("capataz.model", model);
        Agent(activity, role, jobId, worker, model);
        return activity;
    }

    /// <summary>Puts usage and outcome on a span of <see cref="StartAgent"/>; the caller still disposes it.</summary>
    /// <param name="error">Why the run failed; only its class goes on the span, never the text.</param>
    public static void FinishAgent(Activity? activity, TokenUsage? tokens, decimal? cost, string? model, string? error)
    {
        if (activity is null)
            return;
        Usage(activity, tokens, cost);
        if (model is not null)
        {
            activity.SetTag("capataz.model", model);
            activity.SetTag("gen_ai.request.model", model);
        }
        if (error is null)
        {
            activity.SetTag("capataz.outcome", "completed");
            activity.SetStatus(ActivityStatusCode.Ok);
            return;
        }
        activity.SetTag("capataz.outcome", error == CancelledError ? CancelledError : "failed");
        activity.SetTag("error.type", ErrorType(error, false));
        activity.SetStatus(ActivityStatusCode.Error);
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
                if (!r.Succeeded)
                    span.SetTag("error.type", ErrorType(r.Reason, false));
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
        if (terminalType == EventTypes.TaskFailed)
            activity.SetTag("error.type", ErrorType(reason, activity.GetTagItem("capataz.timed_out") is true));
    }

    private const string CancelledError = "cancelled";

    private static void Agent(Activity span, string role, string? jobId, string worker, string? model)
    {
        var provider = worker.ToLowerInvariant() switch
        {
            "claude" or "anthropic" => "anthropic",
            "codex" => "openai",
            "gemini" or "agy" or "antigravity" => "gcp.gemini",
            "dsh" => "deepseek",
            _ => worker,
        };
        span.SetTag("gen_ai.operation.name", "invoke_agent");
        span.SetTag("gen_ai.agent.name", role);
        span.SetTag("gen_ai.conversation.id", jobId);
        span.SetTag("gen_ai.provider.name", provider);
        span.SetTag("gen_ai.system", provider);
        span.SetTag("gen_ai.request.model", model);
    }

    private static string ErrorType(string? reason, bool timedOut)
    {
        if (reason == CancelledError)
            return CancelledError;
        var failure = FailureClassifier.Classify(reason, timedOut).Class;
        return failure == FailureClass.None ? "error" : failure.ToString();
    }

    private static void Usage(Activity span, TokenUsage? tokens, decimal? costUsd)
    {
        if (tokens is not null)
        {
            span.SetTag("capataz.tokens.input", tokens.InputTokens);
            span.SetTag("capataz.tokens.cached_input", tokens.CachedInputTokens);
            span.SetTag("capataz.tokens.output", tokens.OutputTokens);
            span.SetTag("capataz.tokens.total", tokens.TotalTokens);
            // InputTokens already counts the cached ones, as gen_ai.usage.input_tokens expects.
            span.SetTag("gen_ai.usage.input_tokens", tokens.InputTokens);
            span.SetTag("gen_ai.usage.output_tokens", tokens.OutputTokens);
            span.SetTag("gen_ai.usage.cache_read.input_tokens", tokens.CachedInputTokens);
            span.SetTag("gen_ai.usage.cache_creation.input_tokens", tokens.CacheWriteInputTokens);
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
