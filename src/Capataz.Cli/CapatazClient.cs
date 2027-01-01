using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Capataz.Client.I18n;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Budget;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;

namespace Capataz.Cli;

/// <summary>The server answered with an error status (ProblemDetails text is folded into the message).</summary>
public sealed class ApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>One server-sent event frame.</summary>
public sealed record SseFrame(string? Id, string Event, JsonElement Data);

/// <summary>GET /stats/errors: the failures of a period, grouped by category.</summary>
public sealed record ErrorStats(int Days, int Total, IReadOnlyList<ErrorCategory> Categories);

/// <summary>One failure category with its count and a few examples.</summary>
public sealed record ErrorCategory(string Category, int Count, IReadOnlyList<ErrorExample> Examples);

/// <summary>One example failure of a category.</summary>
public sealed record ErrorExample(string JobId, DateTimeOffset At, string Reason);

/// <summary>One item of GET /jobs/{id}/artifacts.</summary>
public sealed record ArtifactInfo(
    string Id, string Name, string Role, string Mime, long Size, int Version, string? Stage = null, string? SubtaskId = null,
    IReadOnlyDictionary<string, string>? Meta = null);

/// <summary>POST /jobs/{id}/subtasks/{subtaskId}/question: answered, timedOut or noCaller.</summary>
public sealed record QuestionReply(string Status, string? Answer = null, string? Detail = null);

/// <summary>GET /jobs/{id}/activity: the latest tool calls of a job.</summary>
public sealed record JobActivity(bool Truncated, bool Approximate, long LastSeq, IReadOnlyList<ToolCall> Items);

/// <summary>Minimal typed HTTP client for the Capataz API.</summary>
public sealed partial class CapatazClient : IDisposable
{
    public const string DefaultUrl = "http://127.0.0.1:5317";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    /// <summary>A sync merges, verifies and may repair: far longer than an ordinary call.</summary>
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(300);
    /// <summary>The server gives the remote 5 s; the warning is not worth waiting much longer than that.</summary>
    private static readonly TimeSpan RemoteTimeout = TimeSpan.FromSeconds(8);
    /// <summary>A question waits for the caller of the job: the server ends the wait before this does.</summary>
    private static readonly TimeSpan QuestionTimeout = TimeSpan.FromMinutes(10.5);

    private readonly HttpClient _http;

    /// <param name="token">Access token of a server in remote mode, sent as <c>Authorization: Bearer</c>; null = none.</param>
    public CapatazClient(Uri baseUri, HttpMessageHandler? handler = null, string? token = null)
    {
        _http = handler is null
            ? new HttpClient { BaseAddress = baseUri, Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient(handler, disposeHandler: false) { BaseAddress = baseUri, Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrWhiteSpace(token))
            _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.Trim());
    }

    /// <summary>CAPATAZ_TOKEN, the access token of a remote server; null when unset.</summary>
    public static string? ResolveToken() =>
        Environment.GetEnvironmentVariable("CAPATAZ_TOKEN") is { Length: > 0 } token && !string.IsNullOrWhiteSpace(token) ? token.Trim() : null;

    public Uri BaseUri => _http.BaseAddress!;

    public static Uri ResolveBaseUri()
    {
        var raw = Environment.GetEnvironmentVariable("CAPATAZ_URL");
        if (string.IsNullOrWhiteSpace(raw)) raw = DefaultUrl;
        if (!raw.EndsWith('/')) raw += "/";
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) ? uri : new Uri(DefaultUrl + "/");
    }

    public void Dispose() => _http.Dispose();

    /// <summary>GET /health; null when the server is not reachable.</summary>
    public async Task<HealthInfo?> TryHealthAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await _http.GetAsync("health", cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<HealthInfo>(CapatazJson.Options, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>
    /// GET /ui/remote: the upstream the checkout at <paramref name="path"/> is behind. Null when it is not behind and
    /// also when the check fails for any reason: it is only a warning and never gets in the way of a request.
    /// </summary>
    public async Task<RemoteBehind?> TryRemoteBehindAsync(string path, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RemoteTimeout);
            var url = $"ui/remote?path={Uri.EscapeDataString(path)}";
            var response = await SendAsync<RemoteResponse>(HttpMethod.Get, url, null, cts.Token).ConfigureAwait(false);
            return response.Behind is { Upstream: not null, RemoteCommit: not null } behind ? behind : null;
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private sealed record RemoteResponse(RemoteBehind? Behind);

    /// <summary>POST /local-git: the preview, or with its confirmation the commit and push of the checkout.</summary>
    public Task<LocalGitResult> LocalGitAsync(LocalGitRequest request, CancellationToken ct) =>
        SendAsync<LocalGitResult>(HttpMethod.Post, "local-git", request, ct, LocalGitTimeout);

    /// <summary>A push may take as long as the server lets git run, more than once.</summary>
    private static readonly TimeSpan LocalGitTimeout = TimeSpan.FromMinutes(6);

    public Task<JobState> CreateJobAsync(CreateJobRequest request, CancellationToken ct) =>
        SendAsync<JobState>(HttpMethod.Post, "jobs", request, ct);

    public Task<JsonElement> GetTeamProfilesAsync(string repoPath, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Get, "team-profiles?repoPath=" + Uri.EscapeDataString(repoPath), null, ct);

    public Task<JobState> GetJobAsync(string id, CancellationToken ct) =>
        SendAsync<JobState>(HttpMethod.Get, $"jobs/{Uri.EscapeDataString(id)}", null, ct);

    public Task<WorkspaceDetail> GetWorkspaceAsync(string id, CancellationToken ct) =>
        SendAsync<WorkspaceDetail>(HttpMethod.Get, $"workspaces/{Uri.EscapeDataString(id)}", null, ct);

    public Task<IReadOnlyList<WorkspaceSummary>> ListWorkspacesAsync(bool includeArchived, CancellationToken ct) =>
        SendAsync<IReadOnlyList<WorkspaceSummary>>(HttpMethod.Get, $"workspaces?includeArchived={includeArchived}", null, ct);

    public Task<WorkspaceDetail> CreateWorkspaceAsync(object request, CancellationToken ct) =>
        SendAsync<WorkspaceDetail>(HttpMethod.Post, "workspaces", request, ct);

    public Task<WorkspaceDetail?> UpdateWorkspaceAsync(string id, object request, CancellationToken ct) =>
        SendAsync<WorkspaceDetail?>(HttpMethod.Put, $"workspaces/{Uri.EscapeDataString(id)}", request, ct);

    public Task<bool> DeleteWorkspaceAsync(string id, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Delete, $"workspaces/{Uri.EscapeDataString(id)}", null, ct)
            .ContinueWith(t => t.Result.TryGetProperty("deleted", out var v) && v.GetBoolean(), TaskContinuationOptions.OnlyOnRanToCompletion);

    /// <param name="running">finish or pause; null leaves it to the server (finish).</param>
    public Task<WorkspaceDetail?> PauseWorkspaceAsync(string id, string? reason, DateTimeOffset? until, string? running, CancellationToken ct) =>
        SendAsync<WorkspaceDetail?>(HttpMethod.Post, $"workspaces/{Uri.EscapeDataString(id)}/pause", new { reason, until, running }, ct);

    public Task<WorkspaceDetail?> ResumeWorkspaceAsync(string id, CancellationToken ct) =>
        SendAsync<WorkspaceDetail?>(HttpMethod.Post, $"workspaces/{Uri.EscapeDataString(id)}/resume", null, ct);

    public Task<WorkspaceContextItem?> AddWorkspaceContextItemAsync(string id, object request, CancellationToken ct) =>
        SendAsync<WorkspaceContextItem?>(HttpMethod.Post, $"workspaces/{Uri.EscapeDataString(id)}/context", request, ct);

    public Task<bool> RemoveWorkspaceContextItemAsync(string id, string itemId, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Delete, $"workspaces/{Uri.EscapeDataString(id)}/context/{Uri.EscapeDataString(itemId)}", null, ct)
            .ContinueWith(t => t.IsCompletedSuccessfully, TaskContinuationOptions.OnlyOnRanToCompletion);

    public Task<InstructionsRefreshResult?> RefreshWorkspaceInstructionsAsync(string id, bool forceApply, CancellationToken ct) =>
        SendAsync<InstructionsRefreshResult?>(HttpMethod.Post, $"workspaces/{Uri.EscapeDataString(id)}/instructions/refresh", new { forceApply }, ct);

    public Task<WorkspaceDetail?> AcceptWorkspaceInstructionsAsync(string id, CancellationToken ct) =>
        SendAsync<WorkspaceDetail?>(HttpMethod.Post, $"workspaces/{Uri.EscapeDataString(id)}/instructions/accept", null, ct);

    public Task<WorkspaceDetail?> DiscardWorkspaceInstructionsAsync(string id, CancellationToken ct) =>
        SendAsync<WorkspaceDetail?>(HttpMethod.Post, $"workspaces/{Uri.EscapeDataString(id)}/instructions/discard", null, ct);

    public Task<WorkspaceDetail?> RevertWorkspaceInstructionsAsync(string id, CancellationToken ct) =>
        SendAsync<WorkspaceDetail?>(HttpMethod.Post, $"workspaces/{Uri.EscapeDataString(id)}/instructions/revert", null, ct);

    public Task<IReadOnlyList<RepoMemoryItem>> ListMemoriesAsync(
        string? repoPath, string? workspaceId, string? status, int? max, CancellationToken ct)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(repoPath)) query.Add("repoPath=" + Uri.EscapeDataString(repoPath));
        if (!string.IsNullOrWhiteSpace(workspaceId)) query.Add("workspaceId=" + Uri.EscapeDataString(workspaceId));
        if (!string.IsNullOrWhiteSpace(status)) query.Add("status=" + Uri.EscapeDataString(status));
        if (max is { } n) query.Add($"max={n}");
        return SendAsync<IReadOnlyList<RepoMemoryItem>>(
            HttpMethod.Get, query.Count == 0 ? "memory" : "memory?" + string.Join('&', query), null, ct);
    }

    public Task<RepoMemoryItem> UpdateMemoryAsync(long id, string? text, string? reason, string? kind, CancellationToken ct) =>
        SendAsync<RepoMemoryItem>(HttpMethod.Put, $"memory/{id}", new { text, reason, kind }, ct);

    public Task<RepoMemoryItem> ApproveMemoryAsync(long id, CancellationToken ct) =>
        SendAsync<RepoMemoryItem>(HttpMethod.Post, $"memory/{id}/approve", null, ct);

    public Task<RepoMemoryItem> RejectMemoryAsync(long id, CancellationToken ct) =>
        SendAsync<RepoMemoryItem>(HttpMethod.Post, $"memory/{id}/reject", null, ct);

    /// <summary>DELETE /memory/{id}; an unknown id is an <see cref="ApiException"/> (404).</summary>
    public async Task<bool> DeleteMemoryAsync(long id, CancellationToken ct)
    {
        var result = await SendAsync<JsonElement>(HttpMethod.Delete, $"memory/{id}", null, ct).ConfigureAwait(false);
        return result.TryGetProperty("deleted", out var deleted) && deleted.GetBoolean();
    }

    public Task<IReadOnlyList<RetrievalResult>> RecallMemoryAsync(
        string repoPath, string query, string? workspaceId, IReadOnlyList<string>? sources, int? max, CancellationToken ct) =>
        SendAsync<IReadOnlyList<RetrievalResult>>(
            HttpMethod.Post, "memory/recall", new { repoPath, query, workspaceId, sources, max }, ct);

    public Task<MemoryEvalInitResult> InitMemoryEvalAsync(bool force, CancellationToken ct) =>
        SendAsync<MemoryEvalInitResult>(HttpMethod.Post, $"memory/eval/init?force={(force ? "true" : "false")}", null, ct);

    /// <summary>GET /memory/eval/report; null when there is no evaluation file yet.</summary>
    public async Task<MemoryEvalReport?> GetMemoryEvalReportAsync(CancellationToken ct)
    {
        try
        {
            return await SendAsync<MemoryEvalReport>(HttpMethod.Get, "memory/eval/report", null, ct).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<IReadOnlyList<JobSummary>> ListJobsAsync(int limit, CancellationToken ct) =>
        SendAsync<IReadOnlyList<JobSummary>>(HttpMethod.Get, $"jobs?limit={limit}", null, ct);

    public Task<JsonElement> GetWorkersAsync(CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Get, "ui/workers", null, ct);

    public Task<JobState> ResumeJobAsync(string id, CancellationToken ct) =>
        SendAsync<JobState>(HttpMethod.Post, $"jobs/{Uri.EscapeDataString(id)}/resume", null, ct);

    /// <summary>POST /jobs/{id}/release: starts a job that waits for others without waiting any longer.</summary>
    public Task<JobState> ReleaseJobAsync(string id, CancellationToken ct) =>
        SendAsync<JobState>(HttpMethod.Post, $"jobs/{Uri.EscapeDataString(id)}/release", null, ct);

    /// <summary>
    /// POST /jobs/{id}/execute: runs the plan of a planned job. <paramref name="workers"/> (subtask id to worker name)
    /// swaps the worker of those subtasks; null or empty keeps the plan as it is.
    /// </summary>
    public Task<JobState> ExecutePlanAsync(string jobId, IReadOnlyDictionary<string, string>? workers, CancellationToken ct) =>
        ExecutePlanAsync(jobId, workers, null, ct);

    public Task<JobState> ExecutePlanAsync(string jobId, IReadOnlyDictionary<string, string>? workers,
        IReadOnlyDictionary<string, SubtaskOverride>? overrides, CancellationToken ct) =>
        SendAsync<JobState>(HttpMethod.Post, $"jobs/{Uri.EscapeDataString(jobId)}/execute",
            workers is { Count: > 0 } || overrides is { Count: > 0 } ? new ExecutePlanBody(workers, overrides) : null, ct);

    public Task<JobState> EditPlanAsync(string jobId, Plan plan, CancellationToken ct, string? source = null)
    {
        var url = $"jobs/{Uri.EscapeDataString(jobId)}/plan";
        if (!string.IsNullOrWhiteSpace(source))
            url += $"?source={Uri.EscapeDataString(source.Trim())}";
        return SendAsync<JobState>(HttpMethod.Patch, url, plan, ct);
    }

    private sealed record ExecutePlanBody(IReadOnlyDictionary<string, string>? Workers,
        IReadOnlyDictionary<string, SubtaskOverride>? Overrides = null);

    /// <summary>
    /// Waits for the job to reach a terminal state (following its SSE stream, reconnecting when it drops) or for
    /// <paramref name="timeout"/> to pass; returns the job as it is then (<c>IsTerminal</c> tells which).
    /// </summary>
    /// <param name="stopWhen">
    /// Also ends the wait: asked about the job as it is at the start and again when it asks for an approval or an answer.
    /// </param>
    /// <param name="onEvent">Receives the frames of what happens during the wait; earlier history is not repeated.</param>
    public async Task<JobState> WaitJobAsync(
        string jobId, TimeSpan timeout, CancellationToken ct, Func<JobState, bool>? stopWhen = null, Func<SseFrame, Task>? onEvent = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        var state = await GetJobAsync(jobId, ct).ConfigureAwait(false);
        // Followed from here on: what happened before the wait is already in the state.
        var last = state.LastEventId;
        bool Done(JobState job) => job.IsTerminal || stopWhen?.Invoke(job) == true;
        while (!Done(state))
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(remaining);
            JobState? woken = null;
            try
            {
                await StreamAsync($"jobs/{Uri.EscapeDataString(jobId)}/events", last, async frame =>
                {
                    if (long.TryParse(frame.Id, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n))
                    {
                        if (n <= last)
                            return;
                        last = n;
                    }
                    if (onEvent is not null)
                        await onEvent(frame).ConfigureAwait(false);
                    if (woken is null && stopWhen is not null
                        && frame.Event is JobEventTypes.ApprovalRequested or JobEventTypes.WorkerQuestionAsked)
                    {
                        var current = await GetJobAsync(jobId, cts.Token).ConfigureAwait(false);
                        if (stopWhen(current))
                        {
                            woken = current;
                            await cts.CancelAsync().ConfigureAwait(false);
                        }
                    }
                }, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Timed out while following the stream: report the job as it is.
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or ApiException)
            {
                // The stream is not there yet (job still preparing) or dropped: try again below.
            }

            if (woken is not null)
                return woken;
            state = await GetJobAsync(jobId, ct).ConfigureAwait(false);
            if (Done(state))
                break;
            var pause = deadline - DateTime.UtcNow;
            if (pause > TimeSpan.Zero)
                await Task.Delay(pause < WaitRetryDelay ? pause : WaitRetryDelay, ct).ConfigureAwait(false);
        }
        return state;
    }

    private static readonly TimeSpan WaitRetryDelay = TimeSpan.FromMilliseconds(500);

    public Task<JsonElement> CancelJobAsync(string id, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"jobs/{Uri.EscapeDataString(id)}/cancel", null, ct);

    /// <summary>
    /// POST /jobs/{id}/pause. A <see cref="PauseResponse"/> comes with 200, 202, 404 and 409; anything else is an
    /// <see cref="ApiException"/>. <paramref name="source"/> as in <see cref="MergeAsync"/>.
    /// </summary>
    public Task<PauseResponse> PauseAsync(string id, CancellationToken ct, string source = "cli") =>
        PostForStatusAsync<PauseResponse>($"jobs/{Uri.EscapeDataString(id)}/pause", null, source, r => r.Status, CallTimeout, ct);

    /// <summary>
    /// POST /jobs/{id}/pr. A <see cref="PullRequestResponse"/> comes with 200, 404, 409 and 502; anything else is an
    /// <see cref="ApiException"/>. The push and <c>gh</c> get the time of a sync.
    /// </summary>
    public Task<PullRequestResponse> OpenPullRequestAsync(
        string id, CreatePullRequestRequest request, CancellationToken ct, string source = "cli") =>
        PostForStatusAsync<PullRequestResponse>($"jobs/{Uri.EscapeDataString(id)}/pr", request, source, r => r.Status, SyncTimeout, ct);

    /// <summary>A POST whose error answers still carry the outcome in <typeparamref name="T"/>.</summary>
    private async Task<T> PostForStatusAsync<T>(
        string url, object? body, string source, Func<T, string?> status, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("X-Capataz-Client", source);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: CapatazJson.Options);
        using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode
            || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.BadGateway)
        {
            try
            {
                if (JsonSerializer.Deserialize<T>(text, CapatazJson.Options) is { } parsed && !string.IsNullOrEmpty(status(parsed)))
                    return parsed;
            }
            catch (JsonException)
            {
            }
        }
        throw new ApiException(response.StatusCode, DescribeProblem(response.StatusCode, text));
    }

    /// <summary>POST /jobs/{id}/review: records a person's verdict on an approved job.</summary>
    public Task<JsonElement> ReviewJobAsync(string id, string verdict, string? note, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"jobs/{Uri.EscapeDataString(id)}/review", new { verdict, note }, ct);

    /// <summary>POST /jobs/{id}/subtasks/{subtaskId}/advice: one read-only question to the advisor; returns its JSON answer.</summary>
    public Task<JsonElement> AskAdvisorAsync(string jobId, string subtaskId, string question, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post,
            $"jobs/{Uri.EscapeDataString(jobId)}/subtasks/{Uri.EscapeDataString(subtaskId)}/advice", new { question }, ct);

    /// <summary>
    /// POST /jobs/{id}/subtasks/{subtaskId}/steer (or /jobs/{id}/steer without a subtask: the running one scheduled
    /// last): corrects a running worker without cancelling the job; returns subtaskId, taskId and method.
    /// </summary>
    public Task<JsonElement> SteerAsync(string jobId, string? subtaskId, string text, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post,
            string.IsNullOrWhiteSpace(subtaskId)
                ? $"jobs/{Uri.EscapeDataString(jobId)}/steer"
                : $"jobs/{Uri.EscapeDataString(jobId)}/subtasks/{Uri.EscapeDataString(subtaskId)}/steer",
            new { text }, ct);

    /// <summary>
    /// POST /jobs/{id}/subtasks/{subtaskId}/retry: stops the running attempt and runs the subtask again, with another worker,
    /// model or effort when given.
    /// </summary>
    public Task<JsonElement> RetrySubtaskAsync(
        string jobId, string subtaskId, string? worker, string? model, string? effort, bool fromScratch, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post,
            $"jobs/{Uri.EscapeDataString(jobId)}/subtasks/{Uri.EscapeDataString(subtaskId)}/retry",
            new { worker, model, effort, fromScratch }, ct);

    /// <summary>A worker asks whoever created its job; answers only when the server has the answer or gives up.</summary>
    public Task<QuestionReply> AskCallerAsync(
        string jobId, string subtaskId, string question, IReadOnlyList<string>? options, CancellationToken ct) =>
        SendAsync<QuestionReply>(HttpMethod.Post,
            $"jobs/{Uri.EscapeDataString(jobId)}/subtasks/{Uri.EscapeDataString(subtaskId)}/question",
            new { question, options }, ct, QuestionTimeout);

    /// <summary>POST /jobs/{id}/subtasks/{subtaskId}/compile: whether what the worker changed so far compiles.</summary>
    public Task<JsonElement> CheckCompileAsync(string jobId, string subtaskId, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post,
            $"jobs/{Uri.EscapeDataString(jobId)}/subtasks/{Uri.EscapeDataString(subtaskId)}/compile", null, ct, QuestionTimeout);

    /// <summary>POST /jobs/{id}/questions/{questionId}/reply: the caller's answer to a pending question.</summary>
    public Task ReplyQuestionAsync(string jobId, string questionId, string answer, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post,
            $"jobs/{Uri.EscapeDataString(jobId)}/questions/{Uri.EscapeDataString(questionId)}/reply", new { answer }, ct);

    public Task<string> GetJobDiffAsync(string id, CancellationToken ct) =>
        SendTextAsync(HttpMethod.Get, $"jobs/{Uri.EscapeDataString(id)}/diff", null, ct);

    public Task<JobActivity> GetJobActivityAsync(string id, CancellationToken ct) =>
        SendAsync<JobActivity>(HttpMethod.Get, $"jobs/{Uri.EscapeDataString(id)}/activity", null, ct);

    public Task<IReadOnlyList<ArtifactInfo>> ListArtifactsAsync(string jobId, CancellationToken ct) =>
        SendAsync<IReadOnlyList<ArtifactInfo>>(HttpMethod.Get, $"jobs/{Uri.EscapeDataString(jobId)}/artifacts", null, ct);

    /// <summary>
    /// GET /artifacts/{id} into the file <paramref name="destination"/>, replacing it only when the whole content has arrived.
    /// No time limit: a video takes as long as it takes.
    /// </summary>
    public async Task DownloadArtifactAsync(string id, string destination, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"artifacts/{Uri.EscapeDataString(id)}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        var full = Path.GetFullPath(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var partial = full + ".part";
        try
        {
            await using (var file = File.Create(partial))
                await response.Content.CopyToAsync(file, ct).ConfigureAwait(false);
            File.Move(partial, full, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    /// <summary>
    /// POST /jobs/{id}/merge. The server answers a <see cref="MergeResponse"/> for 200 (merged), 404 and 409 (every other
    /// status); anything else is an <see cref="ApiException"/>. <paramref name="source"/> ("cli" or "mcp") goes in the
    /// <c>X-Capataz-Client</c> header so the server records who asked for the merge.
    /// </summary>
    public async Task<MergeResponse> MergeAsync(string id, CancellationToken ct, string source = "cli")
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"jobs/{Uri.EscapeDataString(id)}/merge");
        request.Headers.TryAddWithoutValidation("X-Capataz-Client", source);
        using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<MergeResponse>(text, CapatazJson.Options);
                if (parsed is not null && !string.IsNullOrEmpty(parsed.Status))
                    return parsed;
            }
            catch (JsonException)
            {
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new MergeResponse(MergeStatuses.NotFound, null, null, DescribeProblem(response.StatusCode, text));
        }
        throw new ApiException(response.StatusCode, DescribeProblem(response.StatusCode, text));
    }

    /// <summary>
    /// POST /jobs/{id}/sync-base?wait=true: merges repository HEAD into the job's integration branch and re-verifies,
    /// answering only when it is done (without <c>wait</c> the server answers 202 at once). Waits 300 s by default.
    /// </summary>
    public async Task<JobBaseSyncResult> SyncBaseAsync(string id, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? SyncTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"jobs/{Uri.EscapeDataString(id)}/sync-base?wait=true");
        using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<JobBaseSyncResult>(text, CapatazJson.Options);
                if (parsed is not null && !string.IsNullOrEmpty(parsed.Status))
                    return parsed;
            }
            catch (JsonException)
            {
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new JobBaseSyncResult(SyncStatuses.NotFound, null, null, false, DescribeProblem(response.StatusCode, text));
        }
        throw new ApiException(response.StatusCode, DescribeProblem(response.StatusCode, text));
    }

    /// <summary>POST /jobs/{id}/discard: deletes the job's branches; returns the names that were deleted.</summary>
    public async Task<IReadOnlyList<string>> DiscardAsync(string id, CancellationToken ct)
    {
        var result = await SendAsync<JsonElement>(HttpMethod.Post, $"jobs/{Uri.EscapeDataString(id)}/discard", null, ct).ConfigureAwait(false);
        var deleted = new List<string>();
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("deleted", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name)
                    deleted.Add(name);
        return deleted;
    }

    public Task<JsonElement> CreateTaskAsync(object request, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post, "tasks", request, ct);

    public Task<JsonElement> GetTaskAsync(string id, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Get, $"tasks/{Uri.EscapeDataString(id)}", null, ct);

    /// <param name="installation">Null for the installation of the server, "all", or the id or name of another it has the data of.</param>
    public Task<StatsReport> GetStatsAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct, string? installation = null)
    {
        var url = PeriodUrl("stats", from, to);
        if (installation is not null)
            url += $"{(url.Contains('?') ? '&' : '?')}installation={Uri.EscapeDataString(installation)}";
        return SendAsync<StatsReport>(HttpMethod.Get, url, null, ct);
    }

    public Task<TimingReport> GetTimingAsync(string jobId, CancellationToken ct) =>
        SendAsync<TimingReport>(HttpMethod.Get, $"jobs/{Uri.EscapeDataString(jobId)}/timing", null, ct);

    /// <summary>Raw JSON of GET /stats/errors?days=N: failed jobs of the last days grouped by cause.</summary>
    public Task<JsonElement> GetErrorsJsonAsync(int days, string? worker = null, string? origin = null, CancellationToken ct = default) =>
        SendAsync<JsonElement>(HttpMethod.Get, BuildErrorsUrl(days, worker, origin), null, ct);

    public Task<ErrorStats> GetErrorsAsync(int days, string? worker = null, string? origin = null, CancellationToken ct = default) =>
        SendAsync<ErrorStats>(HttpMethod.Get, BuildErrorsUrl(days, worker, origin), null, ct);

    private static string BuildErrorsUrl(int days, string? worker, string? origin)
    {
        var query = new List<string> { $"days={days}" };
        if (!string.IsNullOrWhiteSpace(worker))
            query.Add("worker=" + Uri.EscapeDataString(worker));
        if (!string.IsNullOrWhiteSpace(origin))
            query.Add("origin=" + Uri.EscapeDataString(origin));
        return "stats/errors?" + string.Join('&', query);
    }

    public Task<PairedSet> GetPairedCandidatesAsync(string name, CancellationToken ct) =>
        SendAsync<PairedSet>(HttpMethod.Get, $"paired/candidates?name={Uri.EscapeDataString(name)}", null, ct);

    public Task<PairedReport> GetPairedReportAsync(string set, CancellationToken ct) =>
        SendAsync<PairedReport>(HttpMethod.Get, $"paired/{Uri.EscapeDataString(set)}", null, ct);

    /// <summary>GET /golden: the golden set; null when there is none yet.</summary>
    public async Task<GoldenSet?> GetGoldenAsync(CancellationToken ct)
    {
        try
        {
            return await SendAsync<GoldenSet>(HttpMethod.Get, "golden", null, ct).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<GoldenInitResult> InitGoldenAsync(int? limit, bool force, CancellationToken ct) =>
        SendAsync<GoldenInitResult>(HttpMethod.Post,
            $"golden/init?force={(force ? "true" : "false")}{(limit is { } n ? $"&limit={n}" : "")}", null, ct);

    public Task<GoldenReport> GetGoldenReportAsync(CancellationToken ct) =>
        SendAsync<GoldenReport>(HttpMethod.Get, "golden/report", null, ct);

    /// <summary>GET /golden/eval: the trajectory grades of <paramref name="run"/>, or of the last run when null.</summary>
    public Task<GoldenEvalReport> GetGoldenEvalAsync(string? run, CancellationToken ct) =>
        SendAsync<GoldenEvalReport>(HttpMethod.Get,
            string.IsNullOrWhiteSpace(run) ? "golden/eval" : $"golden/eval?run={Uri.EscapeDataString(run)}", null, ct, SyncTimeout);

    public Task<QuotaWeightsFit> GetQuotaWeightsAsync(string window, CancellationToken ct) =>
        SendAsync<QuotaWeightsFit>(HttpMethod.Get, $"stats/quota-weights?window={Uri.EscapeDataString(window)}", null, ct);

    public Task<IReadOnlyList<RepairArm>> GetRepairStatsAsync(CancellationToken ct) =>
        SendAsync<IReadOnlyList<RepairArm>>(HttpMethod.Get, "stats/repairs", null, ct);

    public Task<AdvisorReport> GetAdvisorReportAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        SendAsync<AdvisorReport>(HttpMethod.Get, PeriodUrl("stats/advisor", from, to), null, ct);

    public Task<TrajectoryReport> GetTrajectoryReportAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        SendAsync<TrajectoryReport>(HttpMethod.Get, PeriodUrl("stats/trajectory", from, to), null, ct);

    public Task<DuelReport> GetDuelReportAsync(CancellationToken ct) =>
        SendAsync<DuelReport>(HttpMethod.Get, "stats/duels", null, ct);

    private static string PeriodUrl(string path, DateTimeOffset? from, DateTimeOffset? to)
    {
        var query = new List<string>();
        if (from is { } f) query.Add("from=" + Uri.EscapeDataString(f.UtcDateTime.ToString("O")));
        if (to is { } t) query.Add("to=" + Uri.EscapeDataString(t.UtcDateTime.ToString("O")));
        return query.Count == 0 ? path : path + "?" + string.Join('&', query);
    }

    public Task<BudgetStatus> GetBudgetAsync(CancellationToken ct) =>
        SendAsync<BudgetStatus>(HttpMethod.Get, "budget", null, ct);

    /// <summary>Raw JSON of GET /config/effective.</summary>
    public Task<string> GetEffectiveConfigJsonAsync(CancellationToken ct) =>
        SendTextAsync(HttpMethod.Get, "config/effective", null, ct);

    public async Task StopAsync(CancellationToken ct) =>
        await SendTextAsync(HttpMethod.Post, "admin/stop", null, ct).ConfigureAwait(false);

    /// <summary>
    /// POST /config/apply: the server starts its replacement and stops, now or (<paramref name="whenIdle"/>) once no job
    /// runs. Returns status and runningJobs.
    /// </summary>
    public Task<JsonElement> RestartAsync(bool whenIdle, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"config/apply?whenIdle={(whenIdle ? "true" : "false")}", null, ct);

    /// <summary>
    /// POST /admin/update: starts the detached updater. With <paramref name="whenIdle"/> it starts only when no job is
    /// running (otherwise the server answers "waiting" and starts it later). Returns status and runningJobs.
    /// </summary>
    public Task<JsonElement> TriggerUpdateAsync(
        bool whenIdle, string? repo, string? installDir, CancellationToken ct,
        string? channel = null, string? version = null, bool rollback = false, bool force = false)
    {
        var query = new List<string> { $"whenIdle={(whenIdle ? "true" : "false")}" };
        if (!string.IsNullOrWhiteSpace(repo)) query.Add("repo=" + Uri.EscapeDataString(repo));
        if (!string.IsNullOrWhiteSpace(installDir)) query.Add("installDir=" + Uri.EscapeDataString(installDir));
        if (!string.IsNullOrWhiteSpace(channel)) query.Add("channel=" + Uri.EscapeDataString(channel));
        if (!string.IsNullOrWhiteSpace(version)) query.Add("version=" + Uri.EscapeDataString(version));
        if (rollback) query.Add("rollback=true");
        if (force) query.Add("force=true");
        return SendAsync<JsonElement>(HttpMethod.Post, "admin/update?" + string.Join('&', query), null, ct);
    }

    /// <summary>GET /admin/update/available: the running version against the newest release of the channel; null when the server lacks it.</summary>
    public async Task<UpdateAvailability?> TryUpdateAvailableAsync(CancellationToken ct)
    {
        try
        {
            return await SendAsync<UpdateAvailability>(HttpMethod.Get, "admin/update/available", null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Follows an SSE endpoint until the server ends the stream. Frames without a name are skipped.</summary>
    public async Task StreamAsync(string url, long? lastEventId, Func<SseFrame, Task> onFrame, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (lastEventId is > 0)
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId.Value.ToString());
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? id = null, name = null;
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                if (name is not null && data.Length > 0)
                {
                    JsonElement element;
                    try
                    {
                        element = JsonDocument.Parse(data.ToString()).RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        element = default;
                    }
                    if (element.ValueKind != JsonValueKind.Undefined)
                        await onFrame(new SseFrame(id, name, element)).ConfigureAwait(false);
                }
                id = null;
                name = null;
                data.Clear();
                continue;
            }

            if (line[0] == ':') continue; // comment / keep-alive
            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..].TrimStart(' ');
            switch (field)
            {
                case "id": id = value; break;
                case "event": name = value; break;
                case "data":
                    if (data.Length > 0) data.Append('\n');
                    data.Append(value);
                    break;
            }
        }
    }

    public Task<Core.Persistence.BackupListing> BackupsAsync(CancellationToken ct) =>
        SendAsync<Core.Persistence.BackupListing>(HttpMethod.Get, "backup", null, ct);

    public Task<Core.Persistence.BackupResult> BackupAsync(CancellationToken ct) =>
        SendAsync<Core.Persistence.BackupResult>(HttpMethod.Post, "backup", null, ct, Timeout.InfiniteTimeSpan);

    private async Task<T> SendAsync<T>(HttpMethod method, string url, object? body, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? CallTimeout);
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: CapatazJson.Options);
        using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cts.Token).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<T>(CapatazJson.Options, cts.Token).ConfigureAwait(false)
            ?? throw new ApiException(response.StatusCode, Texts.T("cli-run.client.emptyResponse"));
    }

    private async Task<string> SendTextAsync(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: CapatazJson.Options);
        using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cts.Token).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw new ApiException(response.StatusCode, DescribeProblem(response.StatusCode, text));
    }

    /// <summary>Turns a ProblemDetails / ValidationProblemDetails body into one readable line.</summary>
    public static string DescribeProblem(HttpStatusCode status, string body)
    {
        var message = $"HTTP {(int)status}";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return message;
            var parts = new List<string>();
            if (root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
                parts.Add(title.GetString()!);
            if (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
                parts.Add(detail.GetString()!);
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                foreach (var field in errors.EnumerateObject())
                    if (field.Value.ValueKind == JsonValueKind.Array)
                        foreach (var msg in field.Value.EnumerateArray())
                            parts.Add($"{field.Name}: {msg.GetString()}");
            return parts.Count == 0 ? message : $"{message} - {string.Join("; ", parts)}";
        }
        catch (JsonException)
        {
            return string.IsNullOrWhiteSpace(body) ? message : $"{message} - {body.Trim()}";
        }
    }
}
