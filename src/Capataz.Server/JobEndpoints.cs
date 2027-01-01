using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace Capataz.Server;

public static partial class JobEndpoints
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/team-profiles", TeamProfileEndpoints.List);
        var jobs = app.MapGroup("/jobs");
        MapTeamRuntime(jobs);
        jobs.MapPost("", CreateAsync);
        jobs.MapGet("", ListAsync);
        jobs.MapGet("/search", (string? q, int? limit, IEventStore store, CancellationToken ct) => AnswerSearch.FindAsync(store, q, limit ?? 20, ct));
        jobs.MapGet("/{id}", GetAsync);
        jobs.MapGet("/{id}/events", StreamEventsAsync);
        jobs.MapGet("/{id}/activity", ActivityAsync);
        jobs.MapGet("/{id}/team-status", TeamStatusAsync);
        jobs.MapPost("/{id}/cancel", CancelAsync);
        jobs.MapPost("/{id}/pause", PauseAsync);
        jobs.MapPost("/{id}/release", ReleaseAsync);
        jobs.MapPost("/{id}/pr", OpenPullRequestAsync);
        jobs.MapPost("/{id}/resume", ResumeAsync);
        jobs.MapPost("/{id}/execute", ExecutePlanAsync);
        jobs.MapPatch("/{id}/plan", EditPlanAsync);
        jobs.MapGet("/{id}/diff", DiffAsync);
        jobs.MapPost("/{id}/discard", DiscardAsync);
        jobs.MapPost("/{id}/review", ReviewAsync);
        jobs.MapPost("/{id}/merge", MergeAsync);
        jobs.MapPost("/{id}/sync-base", SyncBaseAsync);
        jobs.MapPost("/{id}/subtasks/{subtaskId}/advice", AdviceAsync);
        jobs.MapPost("/{id}/subtasks/{subtaskId}/steer", SteerAsync);
        jobs.MapPost("/{id}/steer", SteerLatestAsync);
        jobs.MapPost("/{id}/subtasks/{subtaskId}/retry", RetryAsync);
        jobs.MapPost("/{id}/subtasks/{subtaskId}/question", QuestionAsync);
        jobs.MapPost("/{id}/subtasks/{subtaskId}/compile", CompileAsync);
        jobs.MapPost("/{id}/questions/{questionId}/reply", Reply);
        app.MapPost("/chat/warmup", Warmup);
        app.MapPost("/chat/access", (AccessRequest body, DirectAnswerer answerer, CancellationToken ct) =>
            answerer.PreviewAsync(body.Worker ?? "auto", body.WorkspaceId, body.McpServers, ct));
        return app;
    }

    /// <summary>The body of <c>POST /chat/warmup</c>: what identifies the first message of a new chat conversation.</summary>
    public sealed record AccessRequest(string? Worker, string? WorkspaceId, string[]? McpServers);
    public sealed record WarmupRequest(
        string? WorkspaceId = null, string? RepoPath = null, List<string>? McpServers = null, string? Model = null, string? Effort = null);

    /// <summary>
    /// Starts the Claude process of the next first chat message ahead of time. Answers 202 at once, whatever happens
    /// afterwards: nothing is created or recorded, and a process that cannot start is not reported.
    /// </summary>
    private static IResult Warmup([FromBody] WarmupRequest? body, DirectAnswerer answerer)
    {
        body ??= new WarmupRequest();
        answerer.Warm(new DirectAnswerer.ChatWarmRequest(body.WorkspaceId, body.RepoPath, body.McpServers, body.Model, body.Effort));
        return Results.Accepted();
    }

    /// <summary>The body of <c>POST /jobs/{id}/subtasks/{subtaskId}/steer</c>.</summary>
    public sealed record SteerRequest(string? Text);

    /// <summary>
    /// Sends a correction to the worker of a running subtask without cancelling the job: 202 with the subtask, its task
    /// and how the correction reaches the worker; 404 for an unknown job or subtask; 409 when the subtask is not running.
    /// </summary>
    private static Task<IResult> SteerAsync(
        string id, string subtaskId, [FromBody] SteerRequest? body, SubtaskSteerer steerer, CancellationToken ct) =>
        SteerCoreAsync(id, subtaskId, body, steerer, ct);

    /// <summary>The same for the running subtask scheduled last (<c>POST /jobs/{id}/steer</c>).</summary>
    private static Task<IResult> SteerLatestAsync(string id, [FromBody] SteerRequest? body, SubtaskSteerer steerer, CancellationToken ct) =>
        SteerCoreAsync(id, null, body, steerer, ct);

    private static async Task<IResult> SteerCoreAsync(
        string id, string? subtaskId, SteerRequest? body, SubtaskSteerer steerer, CancellationToken ct)
    {
        var r = await steerer.SteerAsync(id, subtaskId, body?.Text, ct);
        return r.Status switch
        {
            SteerStatus.Ok => Results.Accepted(value: new { subtaskId = r.SubtaskId, taskId = r.TaskId, method = r.Method }),
            SteerStatus.EmptyText => Results.ValidationProblem(new Dictionary<string, string[]> { ["text"] = ["A correction text is required."] }),
            SteerStatus.JobNotFound => JobNotFound(id),
            SteerStatus.SubtaskNotFound => Results.Problem(statusCode: 404, title: "Subtask not found.", detail: r.Detail),
            _ => Results.Problem(statusCode: 409, title: "Subtask not running.", detail: r.Detail),
        };
    }

    /// <summary>The body of <c>POST /jobs/{id}/subtasks/{subtaskId}/retry</c>; without a worker, the policy picks the next one.</summary>
    public sealed record RetryRequest(string? Worker = null, string? Model = null, string? Effort = null, bool? FromScratch = null);

    /// <summary>
    /// Stops the running attempt of a subtask and runs it again, from its partial work unless <c>fromScratch</c>: 202; 400 for
    /// an unknown or disabled worker; 404 for an unknown job or subtask; 409 when no attempt of the subtask is running, the job
    /// has finished or is a race.
    /// </summary>
    private static async Task<IResult> RetryAsync(
        string id, string subtaskId, [FromBody] RetryRequest? body, SubtaskSteerer steerer, CancellationToken ct)
    {
        var r = await steerer.RetryAsync(
            id, subtaskId, new SubtaskRetry(body?.Worker, body?.Model, body?.Effort, body?.FromScratch ?? false), ct);
        return r.Status switch
        {
            RetryStatus.Ok => Results.Accepted(value: new { ok = true }),
            RetryStatus.UnknownWorker => Results.ValidationProblem(new Dictionary<string, string[]> { ["worker"] = [r.Detail!] }),
            RetryStatus.JobNotFound => JobNotFound(id),
            RetryStatus.SubtaskNotFound => Results.Problem(statusCode: 404, title: "Subtask not found.", detail: r.Detail),
            _ => Results.Problem(statusCode: 409, title: "Subtask not running.", detail: r.Detail),
        };
    }

    /// <summary>The body of <c>POST /jobs/{id}/subtasks/{subtaskId}/question</c>.</summary>
    public sealed record QuestionRequest(string? Question, IReadOnlyList<string>? Options = null);

    /// <summary>The body of <c>POST /jobs/{id}/questions/{questionId}/reply</c>.</summary>
    public sealed record ReplyRequest(string? Answer);

    /// <summary>
    /// A running worker asks whoever created the job and waits: 200 with answered, timedOut or noCaller; 400 for an empty
    /// question; 404 for an unknown job or subtask; 409 when the job has finished or questions are turned off.
    /// </summary>
    private static async Task<IResult> QuestionAsync(
        string id, string subtaskId, [FromBody] QuestionRequest? body, WorkerQuestionBroker broker, CancellationToken ct)
    {
        var r = await broker.AskAsync(id, subtaskId, body?.Question, body?.Options, ct);
        return r.Status switch
        {
            WorkerQuestionStatus.Ok => Results.Ok(new { status = "answered", answer = r.Answer }),
            WorkerQuestionStatus.TimedOut => Results.Ok(new { status = "timedOut", detail = r.Detail }),
            WorkerQuestionStatus.NoCaller => Results.Ok(new { status = "noCaller", detail = r.Detail }),
            WorkerQuestionStatus.Empty => Results.ValidationProblem(new Dictionary<string, string[]> { ["question"] = [r.Detail!] }),
            WorkerQuestionStatus.JobNotFound => JobNotFound(id),
            WorkerQuestionStatus.SubtaskNotFound => Results.Problem(statusCode: 404, title: "Subtask not found.", detail: r.Detail),
            WorkerQuestionStatus.Disabled => Results.Problem(statusCode: 409, title: "Questions turned off.", detail: r.Detail),
            _ => Results.Problem(statusCode: 409, title: "Job finished.", detail: r.Detail),
        };
    }

    /// <summary>A running worker compiles what it changed so far: 200 with the result; 404 when no worker of the subtask runs.</summary>
    private static async Task<IResult> CompileAsync(string id, string subtaskId, SubtaskCompileCheck check, CancellationToken ct) =>
        await check.RunAsync(id, subtaskId, ct) is { } result
            ? Results.Ok(result)
            : Results.Problem(statusCode: 404, title: "Subtask not running.", detail: $"No worker of subtask '{subtaskId}' is running in job '{id}'.");

    /// <summary>The caller's answer to a pending question: 200; 400 when empty or too long; 409 when it no longer waits.</summary>
    private static IResult Reply(string id, string questionId, [FromBody] ReplyRequest? body, WorkerQuestionBroker broker)
    {
        if (string.IsNullOrWhiteSpace(body?.Answer) || body.Answer.Length > WorkerQuestionBroker.MaxChars)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["answer"] = [$"An answer of at most {WorkerQuestionBroker.MaxChars} characters is required."],
            });
        return broker.Reply(id, questionId, body.Answer)
            ? Results.Ok(new { questionId })
            : Results.Problem(statusCode: 409, title: "Question not pending.",
                detail: "This question was already answered or no longer waits.");
    }

    /// <summary>
    /// Newest jobs first (job ids are time-ordered UUIDv7), from <see cref="JobSummaryCache"/>; only the requested page
    /// is folded. Without the cache registered the streams are read, as before the cache existed.
    /// </summary>
    private static async Task<IResult> ListAsync(
        int? limit, string? repo, IEventStore store, TimeProvider time, [FromServices] JobSummaryCache? cache, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 50, 1, 500);
        if (cache is not null)
            return Results.Ok(await cache.ListAsync(take, repo, ct));

        var ordered = (await store.ListJobIdsAsync(ct)).OrderByDescending(i => i, StringComparer.Ordinal);
        var wanted = string.IsNullOrWhiteSpace(repo) ? null : NormalizePath(repo);
        var now = time.GetUtcNow();
        var list = new List<JobSummary>();
        foreach (var id in ordered)
        {
            if (list.Count >= take)
                break;
            var events = await store.ReadJobAsync(id, 0, ct);
            if (events.Count == 0 || events[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted))
                continue;
            var s = JobProjection.Fold(events, now);
            if (wanted is not null && NormalizePath(s.RepoPath) != wanted)
                continue;
            list.Add(JobSummaryCache.ToSummary(s));
        }
        return Results.Ok(list.OrderByDescending(j => j.CreatedAt));
    }

    /// <summary>Case-insensitive comparison key: forward slashes, no trailing separator.</summary>
    internal static string NormalizePath(string path) =>
        path.Trim().Replace('\\', '/').TrimEnd('/').ToUpperInvariant();

    private static async Task<IResult> DiscardAsync(string id, JobService service, CancellationToken ct)
    {
        var result = await service.DiscardAsync(id, ct);
        return result.Status switch
        {
            JobDiscardStatus.NotFound => JobNotFound(id),
            JobDiscardStatus.NotFinished => Results.Problem(statusCode: 409, title: "Job not finished.", detail: $"Job '{id}' is still running."),
            _ => Results.Ok(new { deleted = result.Deleted }),
        };
    }

    private static async Task<IResult> ReviewAsync(string id, JobReviewRequest body, JobService service, CancellationToken ct)
    {
        var status = await service.ReviewAsync(id, body.Verdict, body.Note, ct);
        return status switch
        {
            JobReviewStatus.InvalidVerdict => Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["verdict"] = ["Use correct, wrong or partial (certo, errado, parcial)."],
            }),
            JobReviewStatus.NotFound => JobNotFound(id),
            JobReviewStatus.NotApproved => Results.Problem(statusCode: 409, title: "Job not approved.",
                detail: $"Job '{id}' did not complete with changes: only an approved job can be reviewed."),
            _ => Results.Ok(new { review = ReviewVerdicts.Parse(body.Verdict) }),
        };
    }

    /// <summary>The body of <c>POST /jobs/{id}/subtasks/{subtaskId}/advice</c>.</summary>
    public sealed record AdviceRequest(string? Question);

    /// <summary>
    /// A worker asks the advisor (Claude Opus, read-only, capped per call) one question: 200 with the answer, its model,
    /// tokens, cost and duration; 429 when the Claude budget refuses; 404 for an unknown job or subtask; 409 for a
    /// finished job; 502 when the call ran but gave no answer.
    /// </summary>
    private static async Task<IResult> AdviceAsync(
        string id, string subtaskId, [FromBody] AdviceRequest? body, AdvisorService advisor, CancellationToken ct)
    {
        var r = await advisor.AskAsync(id, subtaskId, body?.Question, ct);
        return r.Status switch
        {
            AdvisorStatus.Ok => Results.Ok(new { answer = r.Answer, model = r.Model, tokens = r.Tokens, costUsd = r.CostUsd, durationMs = r.DurationMs }),
            AdvisorStatus.EmptyQuestion => Results.ValidationProblem(new Dictionary<string, string[]> { ["question"] = ["A question is required."] }),
            AdvisorStatus.JobNotFound => JobNotFound(id),
            AdvisorStatus.SubtaskNotFound => Results.Problem(statusCode: 404, title: "Subtask not found.", detail: r.Detail),
            AdvisorStatus.JobFinished => Results.Problem(statusCode: 409, title: "Job finished.", detail: r.Detail),
            AdvisorStatus.Disabled => Results.Problem(statusCode: 409, title: "Advisor disabled.", detail: r.Detail),
            AdvisorStatus.Refused => Results.Problem(statusCode: 429, title: "Claude budget refused the call.", detail: r.Detail),
            _ => Results.Problem(statusCode: 502, title: "The advisor gave no answer.", detail: r.Detail),
        };
    }

    /// <summary>The header that says who asked for a merge; the value goes into job.merged.</summary>
    internal const string ClientHeader = "X-Capataz-Client";

    private static string MergeSource(HttpRequest request) =>
        request.Headers[ClientHeader].FirstOrDefault()?.Trim().ToLowerInvariant() switch
        {
            "cli" => "cli",
            "mcp" => "mcp",
            _ => "ui",
        };

    private static async Task<IResult> MergeAsync(string id, HttpRequest request, JobMerger merger, CancellationToken ct)
    {
        var result = await merger.MergeAsync(id, ct, MergeSource(request));
        return result.Status switch
        {
            MergeStatuses.Merged => Results.Ok(result),
            MergeStatuses.NotFound => Results.Json(result, statusCode: 404),
            _ => Results.Json(result, statusCode: 409),
        };
    }

    /// <summary>
    /// 202 <c>{status:"started"}</c> at once while the sync runs in the background (job.sync.started, job.synced);
    /// <c>?wait=true</c> answers when it ends, with the sync result.
    /// </summary>
    private static async Task<IResult> SyncBaseAsync(string id, bool? wait, JobBaseSyncer syncer, JobService service, CancellationToken ct)
    {
        // A conflict or a failed test would be repaired by a worker.
        if (await service.ProjectPausedAsync(id, ct))
            return Results.Problem(statusCode: 409, title: "Project paused.", detail: ProjectGate.Refusal);
        if (wait != true)
        {
            var start = await syncer.StartAsync(id, ct);
            return start.Status switch
            {
                JobBaseSyncStartStatus.NotFound => JobNotFound(id),
                JobBaseSyncStartStatus.Running => Results.Problem(statusCode: 409, title: "Job still running.", detail: $"Job '{id}' is still running."),
                JobBaseSyncStartStatus.AlreadySyncing => Results.Problem(statusCode: 409, title: "Already syncing.", detail: $"Job '{id}' is already syncing with base."),
                _ => Results.Accepted($"/jobs/{id}", new { status = "started" }),
            };
        }

        var result = await syncer.SyncAsync(id, ct);
        return result.Status switch
        {
            SyncStatuses.Ok or SyncStatuses.AlreadyUpToDate => Results.Ok(result),
            SyncStatuses.NotFound => Results.Json(result, statusCode: 404),
            _ => Results.Json(result, statusCode: 409),
        };
    }

    private static async Task<IResult> DiffAsync(string id, JobService service, CancellationToken ct)
    {
        var result = await service.DiffAsync(id, ct);
        return result.Status switch
        {
            JobDiffStatus.NotFound => JobNotFound(id),
            JobDiffStatus.NotFinished => Results.Problem(statusCode: 409, title: "Job not finished.", detail: $"Job '{id}' is still running."),
            JobDiffStatus.NoIntegration => Results.Problem(statusCode: 404, title: "No integration branch.", detail: $"Job '{id}' has no integration branch."),
            _ => Results.Text(result.Diff ?? "", "text/plain"),
        };
    }

    private static async Task<IResult> CreateAsync(CreateJobRequest? request, JobService service, CancellationToken ct)
    {
        if (request is null)
            return Results.Problem(statusCode: 400, title: "A JSON body is required.");
        try
        {
            // Answers at once with the job still preparing; the rest of the preparation goes on in the background.
            var state = await service.AcceptAsync(request, ct);
            return Results.Accepted($"/jobs/{state.Id}", state);
        }
        catch (JobValidationException ex)
        {
            return Results.ValidationProblem(ex.Errors);
        }
    }

    /// <summary>The tool calls of a job, in order of start (the 1000 most recent); 404 for an unknown job.</summary>
    private static async Task<IResult> ActivityAsync(
        string id, IEventStore store, ToolCallRecorder recorder, DataPaths paths, CancellationToken ct) =>
        await JobActivityReader.ReadAsync(id, store, recorder, paths, ct) is { } r
            ? Results.Json(r, CapatazJson.Options)
            : JobNotFound(id);

    private static async Task<IResult> GetAsync(string id, JobService service, CancellationToken ct) =>
        await service.GetAsync(id, ct) is { } state ? Results.Ok(state) : JobNotFound(id);

    private static async Task<IResult> ResumeAsync(string id, JobService service, CancellationToken ct)
    {
        var result = await service.ResumeAsync(id, ct);
        return result.Status switch
        {
            JobResumeStatus.NotFound => JobNotFound(id),
            JobResumeStatus.AlreadyRunning => Results.Problem(statusCode: 409, title: "Job already running.", detail: $"Job '{id}' is running."),
            JobResumeStatus.NotResumable => Results.Problem(statusCode: 409, title: "Job cannot be resumed.", detail: result.Detail),
            _ => Results.Accepted($"/jobs/{id}", await service.GetAsync(id, ct)),
        };
    }

    /// <summary>
    /// Starts a job that waits for others without waiting any longer: 202 with the job; 404 for an unknown job; 409 when it
    /// waits for none, or continues one that is still running.
    /// </summary>
    private static async Task<IResult> ReleaseAsync(string id, JobService service, CancellationToken ct)
    {
        var result = await service.ReleaseAsync(id, ct);
        return result.Status switch
        {
            JobReleaseStatus.NotFound => JobNotFound(id),
            JobReleaseStatus.NotWaiting => Results.Problem(statusCode: 409, title: "Job not waiting.", detail: $"Job '{id}' is not waiting for another job."),
            JobReleaseStatus.NotReady => Results.Problem(statusCode: 409, title: "Job cannot start yet.", detail: result.Detail),
            _ => Results.Accepted($"/jobs/{id}", await service.GetAsync(id, ct)),
        };
    }

    /// <summary>The optional body of <c>POST /jobs/{id}/execute</c>: the worker to use instead, per subtask id.</summary>
    public sealed record ExecutePlanRequest(Dictionary<string, string>? Workers = null,
        Dictionary<string, SubtaskOverride>? Overrides = null);

    /// <summary>The header that says who edited a plan when no query parameter is given.</summary>
    internal const string SourceHeader = "X-Capataz-Source";

    private static string ResolvePlanEditSource(string? source, HttpRequest request)
    {
        var raw = !string.IsNullOrWhiteSpace(source)
            ? source
            : request.Headers[SourceHeader].FirstOrDefault();
        return string.IsNullOrWhiteSpace(raw) ? "ui" : raw.Trim();
    }

    private static async Task<IResult> EditPlanAsync(
        string id, string? source, [FromBody] Plan plan, HttpRequest request, JobService service, CancellationToken ct)
    {
        var result = await service.EditPlanAsync(id, plan, ResolvePlanEditSource(source, request), ct);
        return result.Status switch
        {
            JobEditPlanStatus.NotFound => JobNotFound(id),
            JobEditPlanStatus.NotPlanned => Results.Problem(statusCode: 409, title: "Job plan cannot be edited.", detail: result.Detail),
            JobEditPlanStatus.InvalidPlan => Results.Problem(statusCode: 400, title: "Invalid plan.", detail: result.Detail),
            _ => Results.Ok(await service.GetAsync(id, ct)),
        };
    }

    private static async Task<IResult> ExecutePlanAsync(string id, [FromBody] ExecutePlanRequest? body, JobService service, CancellationToken ct)
    {
        var result = await service.ExecutePlanAsync(id, body?.Workers, body?.Overrides, ct);
        return result.Status switch
        {
            JobExecutePlanStatus.NotFound => JobNotFound(id),
            JobExecutePlanStatus.AlreadyRunning => Results.Problem(statusCode: 409, title: "Job already running.", detail: $"Job '{id}' is running."),
            JobExecutePlanStatus.NotPlanned => Results.Problem(statusCode: 409, title: "Job plan cannot be executed.", detail: result.Detail),
            JobExecutePlanStatus.InvalidPlan => Results.Problem(statusCode: 400, title: "Invalid plan overrides.", detail: result.Detail),
            _ => Results.Accepted($"/jobs/{id}", await service.GetAsync(id, ct)),
        };
    }

    private static async Task<IResult> CancelAsync(string id, JobService service, CancellationToken ct) =>
        await service.CancelAsync(id, ct) switch
        {
            CancelOutcome.NotFound => JobNotFound(id),
            CancelOutcome.AlreadyFinished => Results.Problem(statusCode: 409, title: "Job already finished.", detail: $"Job '{id}' is no longer running."),
            CancelOutcome.Cancelled => Results.Ok(await service.GetAsync(id, ct)),
            _ => Results.Accepted($"/jobs/{id}", new { id, status = "cancelling" }),
        };

    /// <summary>
    /// Stops a job that is to be resumed later: 202 requested, 200 paused, 404 for an unknown job, 409 when it is not
    /// running. Every answer is a <see cref="PauseResponse"/>.
    /// </summary>
    private static async Task<IResult> PauseAsync(string id, HttpRequest request, JobService service, CancellationToken ct)
    {
        var result = await service.PauseAsync(id, MergeSource(request), ct);
        return result.Status switch
        {
            "paused" => Results.Ok(result),
            "requested" => Results.Json(result, statusCode: 202),
            "notFound" => Results.Json(result, statusCode: 404),
            _ => Results.Json(result, statusCode: 409),
        };
    }

    /// <summary>
    /// Publishes the integration branch of a finished job: 200 with the pull request opened or updated; 404 for an unknown
    /// job; 409 when it still runs or has no integration branch; 502 when git or gh failed. Every answer is a
    /// <see cref="PullRequestResponse"/>.
    /// </summary>
    private static async Task<IResult> OpenPullRequestAsync(
        string id, [FromBody] CreatePullRequestRequest? body, HttpRequest request, PullRequestService pulls, CancellationToken ct)
    {
        var result = await pulls.OpenAsync(id, body ?? new CreatePullRequestRequest(), MergeSource(request), ct);
        return result.Status switch
        {
            PullRequestStatuses.Opened or PullRequestStatuses.Updated => Results.Ok(result),
            PullRequestStatuses.NotFound => Results.Json(result, statusCode: 404),
            PullRequestStatuses.NotFinished or PullRequestStatuses.NoIntegration => Results.Json(result, statusCode: 409),
            _ => Results.Json(result, statusCode: 502),
        };
    }

    /// <summary>
    /// SSE for a whole job: its own events and its subtasks' task events, plus live worker output (no id).
    /// Durable frames carry the global event id as the SSE id, so Last-Event-ID resumes across all streams.
    /// Ends after the job's terminal event.
    /// </summary>
    private static async Task StreamEventsAsync(string id, HttpContext context, IEventStore store, TaskEventHub hub, TimeProvider time, CancellationToken ct)
    {
        var lastEventId = ParseLastEventId(context.Request);

        // Subscribe before reading history so nothing falls in between; duplicates are dropped by id.
        using var subscription = hub.SubscribeJob(id);
        var history = await store.ReadJobAsync(id, 0, ct);
        // A job still preparing starts with job.accepted.
        if (history.Count == 0 || history[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted))
        {
            await JobNotFound(id).ExecuteAsync(context);
            return;
        }

        var response = context.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await response.Body.FlushAsync(ct);

        var sentId = lastEventId;
        // A resumed or executed-from-plan job has a terminal event in its past: only the last of terminal/resumed/approved says whether it is over.
        var finished = history.LastOrDefault(e => e.TaskId == e.JobId
                && (JobEventTypes.IsTerminal(e.Type) || e.Type is JobEventTypes.JobResumed or JobEventTypes.PlanApproved)) is { } lastEnd
            && IsJobTerminal(lastEnd);
        foreach (var e in history.Where(e => e.Id > lastEventId))
        {
            await WriteAsync(response, StreamEvent.FromDurable(e), id, ct);
            sentId = e.Id;
        }
        // The pieces of the answer have no id to resume from: the text until now replaces whatever the client has.
        if (!finished && subscription.AnswerSoFar is { Length: > 0 } answer)
            await WriteAsync(response, StreamEvent.Transient(id, EventTypes.AnswerDelta, time.GetUtcNow(), new AnswerDelta(answer, Reset: true), id), id, ct);

        try
        {
            while (!finished)
            {
                StreamEvent item;
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    wait.CancelAfter(KeepAliveInterval);
                    try
                    {
                        item = await subscription.Reader.ReadAsync(wait.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await response.WriteAsync(": keep-alive\n\n", ct);
                        await response.Body.FlushAsync(ct);
                        continue;
                    }
                }

                if (item.Durable)
                {
                    if (item.Id is not { } eventId || eventId <= sentId)
                        continue;
                    sentId = eventId;
                    finished = item.TaskId == id && JobEventTypes.IsTerminal(item.Type);
                }
                await WriteAsync(response, item, id, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client went away.
        }
    }

    private static bool IsJobTerminal(TaskEvent e) => e.TaskId == e.JobId && JobEventTypes.IsTerminal(e.Type);

    private static long ParseLastEventId(HttpRequest request)
    {
        var raw = request.Headers["Last-Event-ID"].FirstOrDefault() ?? request.Query["lastEventId"].FirstOrDefault();
        return long.TryParse(raw, out var n) && n > 0 ? n : 0;
    }

    private static async Task WriteAsync(HttpResponse response, StreamEvent e, string jobId, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (e.Id is { } id)
            sb.Append("id: ").Append(id).Append('\n');
        sb.Append("event: ").Append(e.Type).Append('\n');
        object body = e.Durable
            ? new { JobId = e.JobId ?? jobId, e.TaskId, e.SubtaskId, e.Id, e.Seq, e.Type, e.OccurredAt, Payload = e.Data }
            : new { JobId = e.JobId ?? jobId, e.TaskId, e.SubtaskId, e.Type, e.OccurredAt, Data = e.Data };
        sb.Append("data: ").Append(JsonSerializer.Serialize(body, CapatazJson.Options)).Append("\n\n");
        await response.WriteAsync(sb.ToString(), ct);
        await response.Body.FlushAsync(ct);
    }

    private static IResult JobNotFound(string id) =>
        Results.Problem(statusCode: 404, title: "Job not found.", detail: $"No job with id '{id}'.");
}
