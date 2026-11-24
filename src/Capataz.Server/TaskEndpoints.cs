using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Microsoft.AspNetCore.Http.Features;

namespace Capataz.Server;

public static class TaskEndpoints
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        var tasks = app.MapGroup("/tasks");
        tasks.MapPost("", CreateAsync);
        tasks.MapGet("/{id}", GetAsync);
        tasks.MapGet("/{id}/events", StreamEventsAsync);
        tasks.MapGet("/{id}/diff", DiffAsync);
        tasks.MapPost("/{id}/cancel", CancelAsync);
        return app;
    }

    private static async Task<IResult> CreateAsync(CreateTaskRequest? request, TaskService service, CancellationToken ct)
    {
        if (request is null)
            return Results.Problem(statusCode: 400, title: "A JSON body is required.");
        try
        {
            var state = await service.CreateAsync(request, ct);
            return Results.Accepted($"/tasks/{state.Id}", state);
        }
        catch (TaskValidationException ex)
        {
            return Results.ValidationProblem(ex.Errors);
        }
    }

    private static async Task<IResult> GetAsync(string id, TaskService service, CancellationToken ct) =>
        await service.GetAsync(id, ct) is { } state ? Results.Ok(state) : TaskNotFound(id);

    private static async Task<IResult> DiffAsync(string id, TaskService service, CancellationToken ct) =>
        await service.GetDiffAsync(id, ct) switch
        {
            DiffOutcome.Ok ok => Results.Text(ok.Diff, "text/x-diff; charset=utf-8", Encoding.UTF8),
            DiffOutcome.NoChanges none => Results.Problem(statusCode: 409, title: "No diff available.", detail: none.Reason),
            _ => TaskNotFound(id),
        };

    private static async Task<IResult> CancelAsync(string id, TaskService service, CancellationToken ct) =>
        await service.CancelAsync(id, ct) switch
        {
            CancelOutcome.NotFound => TaskNotFound(id),
            CancelOutcome.AlreadyFinished => Results.Problem(statusCode: 409, title: "Task already finished.", detail: $"Task '{id}' is no longer running."),
            CancelOutcome.Cancelled => Results.Ok(await service.GetAsync(id, ct)),
            _ => Results.Accepted($"/tasks/{id}", new { id, status = "cancelling" }),
        };

    /// <summary>
    /// SSE: replays durable events after Last-Event-ID, then follows live, including worker output
    /// (sent without an id, so reconnects resume from the last durable event). Ends after the terminal event.
    /// </summary>
    private static async Task StreamEventsAsync(string id, HttpContext context, IEventStore store, TaskEventHub hub, CancellationToken ct)
    {
        var lastEventId = ParseLastEventId(context.Request);

        // Subscribe before reading history so nothing falls in between; duplicates are dropped by seq.
        using var subscription = hub.Subscribe(id);
        var history = await store.ReadAsync(id, 0, ct);
        if (history.Count == 0)
        {
            await TaskNotFound(id).ExecuteAsync(context);
            return;
        }

        var response = context.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await response.Body.FlushAsync(ct);

        var sentSeq = lastEventId;
        var finished = history.Any(e => EventTypes.IsTerminal(e.Type));
        foreach (var e in history.Where(e => e.Seq > lastEventId))
        {
            await WriteAsync(response, StreamEvent.FromDurable(e), ct);
            sentSeq = e.Seq;
        }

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
                    if (item.Seq <= sentSeq)
                        continue;
                    sentSeq = item.Seq!.Value;
                    finished = EventTypes.IsTerminal(item.Type);
                }
                await WriteAsync(response, item, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client went away.
        }
    }

    private static int ParseLastEventId(HttpRequest request)
    {
        var raw = request.Headers["Last-Event-ID"].FirstOrDefault() ?? request.Query["lastEventId"].FirstOrDefault();
        return int.TryParse(raw, out var n) && n > 0 ? n : 0;
    }

    private static async Task WriteAsync(HttpResponse response, StreamEvent e, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (e.Seq is { } seq)
            sb.Append("id: ").Append(seq).Append('\n');
        sb.Append("event: ").Append(e.Type).Append('\n');
        object body = e.Durable
            ? new { e.TaskId, e.Seq, e.Type, e.OccurredAt, Payload = e.Data }
            : new { e.TaskId, e.Type, e.OccurredAt, Data = e.Data };
        sb.Append("data: ").Append(JsonSerializer.Serialize(body, CapatazJson.Options)).Append("\n\n");
        await response.WriteAsync(sb.ToString(), ct);
        await response.Body.FlushAsync(ct);
    }

    private static IResult TaskNotFound(string id) =>
        Results.Problem(statusCode: 404, title: "Task not found.", detail: $"No task with id '{id}'.");
}
