using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Contracts;
using Capataz.Core.Events;

namespace Capataz.Core.Fleet;

/// <summary>
/// What of an event leaves the installation: what the statistics need, and no text anyone wrote. Every payload is built
/// again field by field, so a field added to an event later stays home until it is written here. Never use <c>with</c>.
/// </summary>
/// <param name="repoKey">Identifies a repository without telling its path (see <see cref="RepoFingerprint"/>).</param>
public sealed partial class FleetReducer(Func<string, string> repoKey)
{
    /// <summary>The types that are sent; the others stay.</summary>
    public static readonly IReadOnlyList<string> Types =
    [
        JobEventTypes.JobCreated, JobEventTypes.PlanRequested, JobEventTypes.PlanCreated, JobEventTypes.PlanRejected,
        JobEventTypes.PlanEdited, JobEventTypes.PlanAmended, JobEventTypes.PlanApproved, JobEventTypes.SubtaskBlocked,
        JobEventTypes.SubtaskScheduled, JobEventTypes.SubtaskSkipped, JobEventTypes.RepairStarted, JobEventTypes.RepairFinished,
        JobEventTypes.AdvisorAnswered, JobEventTypes.VisualFinished, JobEventTypes.TextFinished, JobEventTypes.JobCompleted,
        JobEventTypes.JobFailed, JobEventTypes.JobCancelled, JobEventTypes.JobResumed, JobEventTypes.JobMerged,
        JobEventTypes.JobDiscarded, JobEventTypes.JobReviewed,
        EventTypes.WorkerStarted, EventTypes.WorkerFinished, EventTypes.TaskCompleted, EventTypes.TaskFailed, EventTypes.TaskCancelled,
    ];

    /// <summary>Null when the type is not sent.</summary>
    public FleetEvent? Reduce(TaskEvent e)
    {
        var scope = e.JobId ?? e.TaskId;
        return Payload(e, scope) is { } payload
            ? new FleetEvent(e.Id, e.TaskId, e.Seq, e.Type, e.OccurredAt,
                JsonSerializer.SerializeToElement(payload, payload.GetType(), CapatazJson.Options), e.JobId, Subtask(scope, e.SubtaskId))
            : null;
    }

    /// <summary>Whether the statistics can read the event: one that they cannot would break them for every installation.</summary>
    public static bool IsReadable(FleetEvent e)
    {
        try
        {
            return new FleetReducer(path => path).Reduce(
                new TaskEvent(e.Id, e.TaskId, e.Seq, e.Type, e.OccurredAt, e.Payload, e.JobId, e.SubtaskId)) is not null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private object? Payload(TaskEvent e, string job) => e.Type switch
    {
        JobEventTypes.JobCreated => Created(e.GetPayload<JobCreated>()),
        JobEventTypes.PlanRequested => Requested(e.GetPayload<PlanRequested>()),
        JobEventTypes.PlanCreated => Planned(job, e.GetPayload<PlanCreated>()),
        JobEventTypes.PlanRejected => new PlanRejected("", Leads(e.GetPayload<PlanRejected>().Attempts)),
        JobEventTypes.PlanEdited => new PlanEdited(Plan(job, e.GetPayload<PlanEdited>().Plan), ""),
        JobEventTypes.PlanAmended => Amended(job, e.GetPayload<PlanAmendment>()),
        JobEventTypes.PlanApproved => new PlanApproved(e.GetPayload<PlanApproved>().Workers?
            .ToDictionary(w => Subtask(job, w.Key)!, w => Name(w.Value)!)),
        JobEventTypes.SubtaskBlocked => Blocked(job, e.GetPayload<SubtaskBlocked>()),
        JobEventTypes.SubtaskScheduled => Scheduled(job, e.GetPayload<SubtaskScheduled>()),
        JobEventTypes.SubtaskSkipped => new SubtaskSkipped(Subtask(job, e.GetPayload<SubtaskSkipped>().SubtaskId)!, ""),
        JobEventTypes.RepairStarted => RepairBegan(job, e.GetPayload<RepairStarted>()),
        JobEventTypes.RepairFinished => RepairEnded(job, e.GetPayload<RepairFinished>()),
        JobEventTypes.AdvisorAnswered => Advised(job, e.GetPayload<AdvisorAnswered>()),
        JobEventTypes.VisualFinished => new VisualFinished(Review(e.GetPayload<VisualFinished>().Review)),
        JobEventTypes.TextFinished => TextRead(e.GetPayload<TextFinished>()),
        JobEventTypes.JobCompleted => Completed(job, e.GetPayload<JobCompleted>()),
        JobEventTypes.JobFailed => Failed(job, e.GetPayload<JobFailed>()),
        JobEventTypes.JobCancelled => new JobCancelled("", Subtasks(job, e.GetPayload<JobCancelled>().CompletedSubtasks)),
        JobEventTypes.JobResumed => new JobResumed(Subtasks(job, e.GetPayload<JobResumed>().ReusedSubtasks)),
        JobEventTypes.JobMerged => new JobMerged(null, Code(e.GetPayload<JobMerged>().Source) ?? ""),
        JobEventTypes.JobDiscarded => new JobDiscarded([]),
        JobEventTypes.JobReviewed => new JobReviewed(Code(e.GetPayload<JobReviewed>().Verdict) ?? ""),
        EventTypes.WorkerStarted => Started(e.GetPayload<WorkerStarted>()),
        EventTypes.WorkerFinished => Finished(e.GetPayload<WorkerFinished>()),
        EventTypes.TaskCompleted => TaskDone(e.GetPayload<TaskCompleted>()),
        EventTypes.TaskFailed => new TaskFailed("", e.GetPayload<TaskFailed>().Category),
        EventTypes.TaskCancelled => new TaskCancelled(""),
        _ => null,
    };

    private JobCreated Created(JobCreated c) => new(
        RepoPath: repoKey(c.RepoPath), Prompt: "", TestCommand: null, BuildCommand: null, AllowedWorkers: [], BaseRef: "", BaseCommit: "",
        PlanOnly: c.PlanOnly, SkipPlan: c.SkipPlan, EscalatedFrom: Id(c.EscalatedFrom), ContinuesFrom: Id(c.ContinuesFrom),
        Question: c.Question,
        Decision: c.Decision is { } d
            ? new RouteDecision(d.Question, Name(d.Worker) ?? "", Name(d.Model), Code(d.Effort), d.Plan, "", Code(d.Source) ?? "",
                d.AutoWorkers, Lead(d.Usage), Code(d.Exit))
            : null,
        // Only that it was one matters: the request names a branch.
        GitSync: c.GitSync is null ? null : "sync",
        Race: c.Race,
        // The names of a set are written by the user.
        Paired: c.Paired is null ? null : new PairedRun("", "", ""),
        Chat: c.Chat, Kind: Code(c.Kind));

    private static PlanRequested Requested(PlanRequested p) =>
        new(p.Attempt, Name(p.Lead) ?? "", p.Lean, null, Route(p.Route), Name(p.Model));

    private static PlanCreated Planned(string job, PlanCreated p) => new(p.Attempt, Plan(job, p.Plan), [], Leads(p.Attempts));

    private static Plan Plan(string job, Plan plan) => new([.. plan.Subtasks.Select(s => Planned(job, s))]);

    private static Subtask Planned(string job, Subtask s) => new(
        Subtask(job, s.Id)!, "", "", [], Subtasks(job, s.DependsOn), "", Name(s.Worker) ?? "", s.VerifyAlone,
        Model: Name(s.Model), Effort: Code(s.Effort));

    private static PlanAmendment Amended(string job, PlanAmendment a) => new(
        a.Number, Code(a.Trigger) ?? "", [.. a.Added.Select(s => Planned(job, s))], [.. a.Replaced.Select(s => Planned(job, s))],
        Subtasks(job, a.Dropped), "", Lead(a.Usage), Subtask(job, a.Subtask));

    private static SubtaskBlocked Blocked(string job, SubtaskBlocked b) =>
        new(Subtask(job, b.SubtaskId)!, Code(b.Reason) ?? "", "", b.Kept, Lead(b.Usage));

    private static SubtaskScheduled Scheduled(string job, SubtaskScheduled s) =>
        new(Subtask(job, s.SubtaskId)!, Id(s.TaskId) ?? "", Name(s.Worker) ?? "", "", [], Route(s.Route));

    private static RepairStarted RepairBegan(string job, RepairStarted r) =>
        new(Target(job, r.Target), r.Rung, r.Attempt, Name(r.Worker) ?? "", Code(r.Trigger) ?? "", Route(r.Route));

    private static RepairFinished RepairEnded(string job, RepairFinished r) =>
        new(Target(job, r.Target), r.Rung, r.Attempt, r.Succeeded, Name(r.Worker) ?? "", Tokens(r.Tokens), r.CostUsd, r.DurationMs, null);

    private static AdvisorAnswered Advised(string job, AdvisorAnswered a) =>
        new(Subtask(job, a.SubtaskId) ?? "", "", null, null, Name(a.Model), Tokens(a.Tokens), a.CostUsd, a.DurationMs);

    private static TextFinished TextRead(TextFinished t) => new(Review(t.Review), null, t.Unverified, "",
        Unused: t.Unused?.Select(u => new CriticCall(Name(u.Provider) ?? "", Name(u.Model), u.DurationMs, Tokens(u.Tokens), u.CostUsd)).ToList());

    private static JobCompleted Completed(string job, JobCompleted c) =>
        new(c.PlanOnly, Subtasks(job, c.CompletedSubtasks), [], Missing: c.Missing is null ? null : Subtasks(job, c.Missing));

    private static JobFailed Failed(string job, JobFailed f) =>
        new("", Subtasks(job, f.CompletedSubtasks), Code(f.FailureKind), Category: f.Category);

    private static WorkerStarted Started(WorkerStarted w) => new(Name(w.Worker) ?? "", Name(w.Model), Code(w.Effort));

    private static WorkerFinished Finished(WorkerFinished w) => new(
        w.ExitCode, Tokens(w.Tokens), w.DurationMs, w.TimedOut, w.Cancelled, null, w.EstimatedCostUsd, w.StepLimitHit,
        ApiCalls: w.ApiCalls is { } calls ? new ApiCallMetrics(calls.Requests, calls.Retries, calls.RateLimitHits, calls.Errors, calls.Stalls) : null);

    private static TaskCompleted TaskDone(TaskCompleted t) => new(t.Approved, t.Verified, null, t.NoChanges, DoneOutside: t.DoneOutside);

    private static CriticReview? Review(CriticReview? r) => r is null
        ? null
        : new CriticReview(r.Approved, "", [], Name(r.Provider) ?? "", r.DurationMs, Tokens(r.Tokens), r.CostUsd);

    private static IReadOnlyList<LeadUsage> Leads(IReadOnlyList<LeadUsage>? calls) => [.. (calls ?? []).Select(c => Lead(c)!)];

    private static LeadUsage? Lead(LeadUsage? u) => u is null
        ? null
        : new LeadUsage(Tokens(u.Tokens), u.CostUsd, u.DurationMs, Name(u.Model), u.Lean, u.Turns, Name(u.Provider));

    private static TokenUsage? Tokens(TokenUsage? t) => t is null
        ? null
        : new TokenUsage(t.InputTokens, t.CachedInputTokens, t.CacheWriteInputTokens, t.OutputTokens, t.ReasoningOutputTokens,
            t.CacheWrite5mInputTokens, t.CacheWrite1hInputTokens);

    private static RouteResolution? Route(RouteResolution? r) => r is null
        ? null
        : new RouteResolution(Code(r.Role) ?? "", Name(r.PlannedWorker) ?? "", Name(r.PlannedModel), Code(r.PlannedEffort),
            Name(r.Worker) ?? "", Name(r.Model), Code(r.Effort), Code(r.Reason) ?? "other");

    private static string Target(string job, string target) => target.StartsWith("subtask:", StringComparison.Ordinal)
        ? "subtask:" + Subtask(job, target["subtask:".Length..])
        : Code(target) ?? "";

    private static IReadOnlyList<string> Subtasks(string job, IReadOnlyList<string>? ids) => [.. (ids ?? []).Select(id => Subtask(job, id)!)];

    /// <summary>The lead names the subtasks after the work ("login-form"), so the name does not go.</summary>
    private static string? Subtask(string job, string? id) => id is null
        ? null
        : "s" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{job}\n{id}")).AsSpan(0, 5));

    /// <summary>Ids Capataz makes: hexadecimal, sometimes after a prefix such as "repair-".</summary>
    private static string? Id(string? id) => id is not null && IdPattern().IsMatch(id) ? id : null;

    /// <summary>A word of the vocabulary of Capataz; anything that looks like a sentence or a path is left out.</summary>
    private static string? Code(string? code) => code is not null && CodePattern().IsMatch(code) ? code : null;

    /// <summary>The name of a worker, a provider or a model ("openrouter/qwen3-coder:free").</summary>
    private static string? Name(string? name) => name is null ? null : NamePattern().IsMatch(name) ? name : "other";

    [GeneratedRegex(@"\A(?:[a-z]{1,12}-)?[0-9a-f-]{8,36}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_.-]{1,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"\A(?![A-Za-z]:[\\/])[A-Za-z0-9][A-Za-z0-9 _.:/@+()\[\]-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
