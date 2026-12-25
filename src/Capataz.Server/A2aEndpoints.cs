using System.Reflection;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>A part of an A2A message or artifact; only text is read and written.</summary>
public sealed record A2aPart(string? Text = null);

public sealed record A2aMessage(
    string? MessageId = null, string? Role = null, IReadOnlyList<A2aPart>? Parts = null, string? TaskId = null,
    string? ContextId = null, Dictionary<string, JsonElement>? Metadata = null);

/// <summary>The body of <c>POST /a2a/message:send</c>.</summary>
public sealed record A2aSendRequest(A2aMessage? Message = null, Dictionary<string, JsonElement>? Metadata = null);

public sealed record A2aTaskStatus(string State, DateTimeOffset Timestamp, A2aMessage? Message = null);

public sealed record A2aArtifact(string ArtifactId, string Name, IReadOnlyList<A2aPart> Parts);

public sealed record A2aTask(string Id, A2aTaskStatus Status, IReadOnlyList<A2aArtifact>? Artifacts = null);

/// <summary>
/// The Agent2Agent 1.0 protocol, HTTP+JSON binding, without streaming or push notifications: a job is a task.
/// Errors follow section 11.6 of the specification (the JSON form of <c>google.rpc.Status</c>).
/// </summary>
public static class A2aEndpoints
{
    public const string CardPath = "/.well-known/agent-card.json";
    public const string LegacyCardPath = "/.well-known/agent.json";
    public const string MediaType = "application/a2a+json";
    private const string ProtocolVersion = "1.0";
    private const string HowToApprove = "The plan waits for approval: send a message to this task with metadata.approvePlan = true.";

    /// <summary>The Agent2Agent (A2A) routes; none is mapped while <c>Capataz:A2A:Enabled</c> is off, so all answer 404.</summary>
    public static IEndpointRouteBuilder MapA2aEndpoints(this IEndpointRouteBuilder app)
    {
        if (!app.ServiceProvider.GetRequiredService<IOptions<CapatazOptions>>().Value.A2A.Enabled)
            return app;

        app.MapGet(CardPath, Card);
        app.MapGet(LegacyCardPath, Card);

        var a2a = app.MapGroup("/a2a");
        a2a.AddEndpointFilter(async (context, next) =>
        {
            var version = context.HttpContext.Request.Headers["A2A-Version"].ToString().Trim();
            return version is "" or ProtocolVersion
                ? await next(context)
                : Error(400, "FAILED_PRECONDITION", $"A2A version '{version}' is not supported; use {ProtocolVersion}.",
                    "VERSION_NOT_SUPPORTED");
        });
        a2a.MapPost("/message:send", SendAsync);
        a2a.MapGet("/tasks/{id}", GetAsync);
        a2a.MapPost("/tasks/{id}:cancel", CancelAsync);

        a2a.MapPost("/message:stream", Unsupported);
        a2a.MapMethods("/tasks/{id}:subscribe", [HttpMethods.Get, HttpMethods.Post], Unsupported);
        a2a.MapMethods("/tasks/{id}/pushNotificationConfigs", [HttpMethods.Get, HttpMethods.Post], Unsupported);
        a2a.MapMethods("/tasks/{id}/pushNotificationConfigs/{configId}", [HttpMethods.Get, HttpMethods.Delete], Unsupported);
        return app;
    }

    /// <summary>The task an A2A client sees for a job.</summary>
    public static A2aTask ToTask(JobState job)
    {
        var state = job switch
        {
            { Status: JobStatus.Completed } => "TASK_STATE_COMPLETED",
            { Status: JobStatus.Failed } => "TASK_STATE_FAILED",
            { Status: JobStatus.Cancelled } => "TASK_STATE_CANCELED",
            { Status: JobStatus.Planned } or { WaitingInput: true } => "TASK_STATE_INPUT_REQUIRED",
            { Status: JobStatus.Preparing } => "TASK_STATE_SUBMITTED",
            _ => "TASK_STATE_WORKING",
        };

        // What the client has to know besides the state: what is being asked, or why it failed.
        var note = job.Status == JobStatus.Failed ? job.Reason
            : job.WaitingInput ? string.Join("\n", job.PendingQuestions.Select(q => q.Question))
            : job.Status == JobStatus.Planned ? $"{job.Plan?.Summary}\n{HowToApprove}".Trim()
            : null;
        // The answer names a question by its id, and a plan is approved in the metadata: a text alone could be a change to it.
        Dictionary<string, JsonElement>? metadata = job.WaitingInput
            ? new() { ["questions"] = JsonSerializer.SerializeToElement(
                job.PendingQuestions.Select(q => new { Id = q.QuestionId, q.Question, q.Options }), CapatazJson.Options) }
            : null;
        var message = string.IsNullOrEmpty(note)
            ? null
            : new A2aMessage($"{job.Id}-status", "ROLE_AGENT", [new A2aPart(note)], Metadata: metadata);

        return new A2aTask(job.Id, new A2aTaskStatus(state, job.UpdatedAt, message),
            job.Status == JobStatus.Completed ? [new A2aArtifact("result", "result", [new A2aPart(ResultOf(job))])] : null);
    }

    /// <summary>The answer of a question, else the summary of the change; followed by the branch that holds it.</summary>
    private static string ResultOf(JobState job)
    {
        var text = job.Answer ?? job.Plan?.Summary ?? string.Join("; ", job.Subtasks.Select(s => s.Title));
        if (text.Length == 0)
            text = "Completed.";
        return job.IntegrationBranch is { } branch ? $"{text}\nBranch: {branch}" : text;
    }

    private static IResult Card(HttpRequest request, IOptions<CapatazOptions> options)
    {
        var settings = options.Value;
        var baseUrl = string.IsNullOrWhiteSpace(settings.A2A.PublicUrl)
            ? $"{request.Scheme}://{request.Host}{request.PathBase}"
            : settings.A2A.PublicUrl.Trim();
        var secured = settings.Remote.Enabled;
        return Results.Json(new
        {
            Name = "Capataz",
            Description = "Orchestrates coding jobs: agents change a git repository in isolated worktrees, and the result is verified.",
            Version = ServerVersion(),
            SupportedInterfaces = new[]
            {
                new { Url = $"{baseUrl.TrimEnd('/')}/a2a", ProtocolBinding = "HTTP+JSON", ProtocolVersion },
            },
            Capabilities = new { Streaming = false, PushNotifications = false },
            DefaultInputModes = new[] { "text/plain" },
            DefaultOutputModes = new[] { "text/plain" },
            Skills = new[]
            {
                new
                {
                    Id = "code-change",
                    Name = "Code change",
                    Description = "Changes the code of a git repository (metadata.repoPath) and delivers a branch; metadata.testCommand verifies it.",
                    Tags = new[] { "code", "git" },
                },
                new
                {
                    Id = "repository-question",
                    Name = "Question about a repository",
                    Description = "Answers a question about a repository without changing it (metadata.question = true).",
                    Tags = new[] { "code", "question" },
                },
            },
            SecuritySchemes = secured
                ? new Dictionary<string, object> { ["bearer"] = new { HttpAuthSecurityScheme = new { Scheme = "Bearer" } } }
                : null,
            SecurityRequirements = secured
                ? new[] { new { Schemes = new Dictionary<string, object> { ["bearer"] = new { List = Array.Empty<string>() } } } }
                : null,
        }, CapatazJson.Options);
    }

    private static string ServerVersion()
    {
        var assembly = typeof(A2aEndpoints).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString()
                      ?? "0.0.0";
        // Drop the "+commit" build metadata.
        return version.Split('+')[0];
    }

    private static async Task<IResult> SendAsync(
        HttpRequest request, JobService service, WorkerQuestionBroker broker, CancellationToken ct)
    {
        if (!request.HasJsonContentType())
            return Error(400, "INVALID_ARGUMENT", $"Send the request as {MediaType}.", "CONTENT_TYPE_NOT_SUPPORTED");

        A2aSendRequest? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<A2aSendRequest>(request.Body, CapatazJson.Options, ct);
        }
        catch (JsonException)
        {
            return Error(400, "INVALID_ARGUMENT", "The body is not a valid SendMessage request.");
        }

        if (body?.Message is not { Parts.Count: > 0 } message)
            return Error(400, "INVALID_ARGUMENT", "message.parts is required.");
        var prompt = string.Join("\n", message.Parts.Select(p => p?.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (prompt.Length == 0)
            return Error(400, "INVALID_ARGUMENT", "Only text parts are supported.", "CONTENT_TYPE_NOT_SUPPORTED");

        var previous = string.IsNullOrWhiteSpace(message.TaskId) ? null : message.TaskId.Trim();
        string? previousRepo = null;
        if (previous is not null)
        {
            if (await service.GetAsync(previous, ct) is not { } task)
                return TaskNotFound(previous);
            // A task that asked for something gets it; any other one is continued by a new task.
            if (task.WaitingInput)
                return Answer(task, prompt, Text(Metadata(body, "questionId")), broker);
            if (task.Status == JobStatus.Planned)
                return Is(body, "approvePlan")
                    ? await ApproveAsync(previous, service, ct)
                    : Error(400, "FAILED_PRECONDITION", HowToApprove);
            previousRepo = task.RepoPath;
        }

        var repoPath = Text(Metadata(body, "repoPath")) ?? previousRepo;
        if (string.IsNullOrWhiteSpace(repoPath))
            return Error(400, "INVALID_ARGUMENT", "metadata.repoPath is required.");

        try
        {
            var job = await service.AcceptAsync(new CreateJobRequest(
                RepoPath: repoPath,
                Prompt: prompt,
                TestCommand: Text(Metadata(body, "testCommand")),
                BuildCommand: null,
                AllowedWorkers: null,
                BaseRef: null,
                PlanOnly: Is(body, "planOnly") ? true : null,
                ContinuesFrom: previous,
                Question: Is(body, "question") ? true : null), ct);
            return Reply(new { Task = ToTask(job) });
        }
        catch (JobValidationException ex)
        {
            return Error(400, "INVALID_ARGUMENT",
                string.Join("; ", ex.Errors.SelectMany(e => e.Value.Select(m => $"{e.Key}: {m}"))));
        }
    }

    /// <summary>Gives the message to the question it answers; the task that comes back no longer has it pending.</summary>
    private static IResult Answer(JobState task, string answer, string? questionId, WorkerQuestionBroker broker)
    {
        if (questionId is null && task.PendingQuestions.Count > 1)
            return Error(400, "INVALID_ARGUMENT", "More than one question is pending: say which in metadata.questionId.");
        if (answer.Length > WorkerQuestionBroker.MaxChars)
            return Error(400, "INVALID_ARGUMENT", $"An answer has at most {WorkerQuestionBroker.MaxChars} characters.");

        var id = questionId ?? task.PendingQuestions[0].QuestionId;
        return broker.Reply(task.Id, id, answer)
            ? Reply(new { Task = ToTask(task with { PendingQuestions = [.. task.PendingQuestions.Where(q => q.QuestionId != id)] }) })
            : Error(400, "FAILED_PRECONDITION", $"Question '{id}' was already answered or no longer waits.");
    }

    private static async Task<IResult> ApproveAsync(string id, JobService service, CancellationToken ct)
    {
        var result = await service.ExecutePlanAsync(id, ct);
        return result.Status is JobExecutePlanStatus.Started or JobExecutePlanStatus.AlreadyRunning
            && await service.GetAsync(id, ct) is { } job
                ? Reply(new { Task = ToTask(job) })
                : Error(400, "FAILED_PRECONDITION", result.Detail ?? "The plan cannot be executed.");
    }

    private static bool Is(A2aSendRequest body, string name) => Metadata(body, name) is { ValueKind: JsonValueKind.True };

    /// <summary>A metadata value of the request, else of its message.</summary>
    private static JsonElement? Metadata(A2aSendRequest body, string name) =>
        body.Metadata is { } own && own.TryGetValue(name, out var value)
        || body.Message?.Metadata is { } inner && inner.TryGetValue(name, out value)
            ? value
            : null;

    private static string? Text(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static async Task<IResult> GetAsync(string id, JobService service, CancellationToken ct) =>
        await service.GetAsync(id, ct) is { } job ? Reply(ToTask(job)) : TaskNotFound(id);

    private static async Task<IResult> CancelAsync(string id, JobService service, CancellationToken ct)
    {
        switch (await service.CancelAsync(id, ct))
        {
            case CancelOutcome.NotFound:
                return TaskNotFound(id);
            case CancelOutcome.AlreadyFinished:
                return Error(400, "FAILED_PRECONDITION", $"Task '{id}' has already ended.", "TASK_NOT_CANCELABLE", id);
            default:
                return await GetAsync(id, service, ct);
        }
    }

    private static IResult Unsupported() =>
        Error(400, "FAILED_PRECONDITION", "Streaming and push notifications are not supported.", "UNSUPPORTED_OPERATION");

    private static IResult TaskNotFound(string id) =>
        Error(404, "NOT_FOUND", $"No task with id '{id}'.", "TASK_NOT_FOUND", id);

    private static IResult Reply(object body, int statusCode = 200) =>
        Results.Json(body, CapatazJson.Options, MediaType, statusCode);

    /// <summary>An error; the errors of the protocol itself carry an <c>ErrorInfo</c> with their reason.</summary>
    private static IResult Error(int code, string status, string message, string? reason = null, string? taskId = null)
    {
        var details = new List<Dictionary<string, object>>();
        if (reason is not null)
        {
            var info = new Dictionary<string, object>
            {
                ["@type"] = "type.googleapis.com/google.rpc.ErrorInfo",
                ["reason"] = reason,
                ["domain"] = "a2a-protocol.org",
            };
            if (taskId is not null)
                info["metadata"] = new Dictionary<string, string> { ["taskId"] = taskId };
            details.Add(info);
        }
        return Reply(new { Error = new { Code = code, Status = status, Message = message, Details = details } }, code);
    }
}
