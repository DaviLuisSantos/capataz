using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Client;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Api;
using Capataz.Core.Approvals;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Cli;

/// <summary>
/// Minimal MCP (Model Context Protocol) server speaking JSON-RPC 2.0 over stdin/stdout so external AI clients
/// (Claude Code, Codex, Antigravity, Cursor) can orchestrate Capataz jobs directly.
/// </summary>
/// <param name="insideWorker">
/// True when this process was started by a worker of the Capataz server. Such a client only gets the tools that read
/// the advisor and the question to the caller: with the others a worker could create jobs inside its own job, or merge them.
/// </param>
/// <param name="time">Clock of the progress heartbeat; the system one when null.</param>
/// <param name="environment">Reads the environment variables that name the client session; the process ones when null.</param>
public sealed partial class McpServer(
    CapatazClient client, TextReader input, TextWriter output, Func<CancellationToken, Task<bool>>? insideWorker = null,
    TimeProvider? time = null, Func<string, string?>? environment = null)
{
    /// <summary>The tools a client outside a worker does not get.</summary>
    private const string AskCaller = "capataz_ask_caller";
    private const string CheckCompile = "capataz_check_compile";

    /// <summary>What a worker reads when its question ends without an answer.</summary>
    private const string GoOn = "Go on with the most reasonable assumption and state it in your final message.";

    private static readonly HashSet<string> WorkerTools = new(StringComparer.Ordinal)
    {
        AskCaller, CheckCompile, "capataz_ask_advisor", "capataz_diff_job", "capataz_get_job", "capataz_get_workspace",
        "capataz_list_jobs", "capataz_list_workspaces", "capataz_recall", "capataz_wait_all", "capataz_wait_job", "capataz_workers",
    };

    /// <summary>
    /// What a worker is shown when Capataz itself gave it this server (<c>CAPATAZ_SUBTASK_ID</c>): it is there to ask, and
    /// every other description would only cost it tokens.
    /// </summary>
    private static readonly HashSet<string> AskingTools = new(StringComparer.Ordinal) { AskCaller, CheckCompile, "capataz_ask_advisor" };

    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    /// <summary>Where the session id of the client is looked for, in this order.</summary>
    private static readonly string[] SessionVariables =
        ["CAPATAZ_MCP_SESSION_ID", "CLAUDE_CODE_SESSION_ID", "ANTIGRAVITY_SESSION_ID", "CODEX_SESSION_ID"];

    private const int DefaultActivity = 30;
    private const int MaxActivity = 200;
    private const int MaxArtifactText = 32 * 1024;

    /// <summary>The session of a client that names none: the same for the whole connection.</summary>
    private readonly string _connectionId = Guid.NewGuid().ToString();

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    /// <summary>Requests being answered, by the raw JSON of their id.</summary>
    private readonly ConcurrentDictionary<string, Call> _calls = new(StringComparer.Ordinal);
    /// <summary>Approvals and questions this client has already been shown: they do not end another wait.</summary>
    private readonly ConcurrentDictionary<string, bool> _shown = new(StringComparer.Ordinal);
    private volatile bool _muted;
    private string? _mcpClientName;

    private async Task<bool> InsideWorkerAsync(CancellationToken ct) =>
        insideWorker is not null && await insideWorker(ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<JsonElement>> VisibleToolsAsync(CancellationToken ct)
    {
        var team = await ReadMemberContextAsync(ct).ConfigureAwait(false);
        if (team.Required)
            return team.Context is null ? [] : [.. McpTools.All.Where(tool => MemberAllows(team.Context, McpTools.NameOf(tool)))];
        if (!await InsideWorkerAsync(ct).ConfigureAwait(false))
            return [.. McpTools.All.Where(t => McpTools.NameOf(t) is not (AskCaller or CheckCompile))];
        var shown = string.IsNullOrWhiteSpace(Variable("CAPATAZ_SUBTASK_ID")) ? WorkerTools : AskingTools;
        var cannotAsk = !string.IsNullOrWhiteSpace(Variable(McpAccess.CannotAskVariable));
        return [.. McpTools.All.Where(t => shown.Contains(McpTools.NameOf(t)) && !(cannotAsk && McpTools.NameOf(t) == AskCaller))];
    }

    private string? Variable(string name) => (environment ?? Environment.GetEnvironmentVariable)(name);

    /// <summary>
    /// Reads requests until the input ends. Every line is handled on its own task so a slow tool (a job wait, a sync)
    /// never blocks <c>ping</c> or the other tools; responses go out one at a time, in the order they finish.
    /// </summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var pending = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await input.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                pending.RemoveAll(t => t.IsCompleted);
                // Received here, in the order of the input: a cancellation must find the call it names.
                var answer = Receive(line, ct);
                pending.Add(Task.Run(() => DispatchAsync(answer, ct), CancellationToken.None));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
        return 0;
    }

    private async Task DispatchAsync(Func<Task<string?>> answer, CancellationToken ct)
    {
        try
        {
            string? response = await answer().ConfigureAwait(false);
            if (response is null)
                return;

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await WriteLineAsync(response, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
            // The client closed its end: nothing left to answer to.
        }
    }

    /// <summary>Only under <see cref="_writeLock"/>.</summary>
    private async Task WriteLineAsync(string line, CancellationToken ct)
    {
        await output.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    public Task<string?> HandleLineAsync(string line, CancellationToken ct) => Receive(line, ct)();

    /// <summary>
    /// Reads one line, registers its request (or cancels the one it names) before returning, and gives back the work of
    /// answering it: null when there is nothing to answer.
    /// </summary>
    private Func<Task<string?>> Receive(string line, CancellationToken ct)
    {
        static Func<Task<string?>> Ready(string? response) => () => Task.FromResult(response);

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(line);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return Ready(SerializeError(null, -32700, $"Parse error: {ex.Message}"));
        }

        if (root.ValueKind != JsonValueKind.Object)
            return Ready(SerializeError(null, -32600, "Invalid Request"));

        var hasId = root.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null;
        var method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
            ? mEl.GetString()
            : null;

        if (!hasId)
        {
            // Notifications expect no response.
            if (method == "notifications/cancelled")
                CancelCall(root);
            return Ready(null);
        }

        if (method is null)
            return Ready(SerializeError(id, -32600, "Missing method"));

        var key = id.GetRawText();
        var call = new Call(CancellationTokenSource.CreateLinkedTokenSource(ct));
        _calls[key] = call;
        return async () =>
        {
            try
            {
                if (call.CancelledByClient)
                    return null;
                var response = await RespondAsync(root, id, method, call.Cancellation.Token, ct).ConfigureAwait(false);
                // A cancelled request is not answered.
                return call.CancelledByClient ? null : response;
            }
            finally
            {
                _calls.TryRemove(KeyValuePair.Create(key, call));
                call.Cancellation.Dispose();
            }
        };
    }

    private void CancelCall(JsonElement root)
    {
        if (root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("requestId", out var requestId) && _calls.TryGetValue(requestId.GetRawText(), out var call))
            call.Cancel();
    }

    /// <param name="ct">Of this call: the client can cancel it.</param>
    /// <param name="serverCt">Of the whole server.</param>
    private async Task<string> RespondAsync(JsonElement root, JsonElement id, string method, CancellationToken ct, CancellationToken serverCt)
    {
        try
        {
            object result = method switch
            {
                "initialize" => await InitializeAsync(root, ct).ConfigureAwait(false),
                "ping" => new { },
                "logging/setLevel" => SetLogLevel(root),
                "tools/list" => new { tools = await VisibleToolsAsync(ct).ConfigureAwait(false) },
                "tools/call" => await CallToolAsync(
                    root.TryGetProperty("params", out var p) ? p : default, ct).ConfigureAwait(false),
                _ => throw new KeyNotFoundException($"Method not found: {method}"),
            };

            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, CapatazJson.Options);
        }
        catch (KeyNotFoundException ex)
        {
            return SerializeError(id, -32601, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return SerializeError(id, -32602, ex.Message);
        }
        catch (Exception ex) when (!serverCt.IsCancellationRequested)
        {
            var errPayload = new
            {
                content = new[] { new { type = "text", text = string.IsNullOrWhiteSpace(ex.Message)
                    ? $"Capataz: {ex.GetType().Name}. Check capataz_list_jobs before repeating a submission." : ex.Message } },
                isError = true,
            };
            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = errPayload }, CapatazJson.Options);
        }
    }

    /// <summary>Messages are sent at level info: a client that asks for a higher one gets none.</summary>
    private object SetLogLevel(JsonElement root)
    {
        var level = root.TryGetProperty("params", out var p) ? OptionalString(p, "level") : null;
        _muted = level is not (null or "debug" or "info");
        return new { };
    }

    private async Task<object> InitializeAsync(JsonElement root, CancellationToken ct)
    {
        if (root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("clientInfo", out var ci) && ci.ValueKind == JsonValueKind.Object
            && ci.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
            _mcpClientName = nameEl.GetString();

        return new
        {
            protocolVersion = ProtocolVersion(p),
            capabilities = new { tools = new { }, logging = new { } },
            serverInfo = new { name = "capataz", version = "1.0.0" },
            instructions = await InsideWorkerAsync(ct).ConfigureAwait(false) ? McpTools.WorkerInstructions : McpTools.Instructions,
        };
    }

    private const string OldestProtocol = "2024-11-05";
    private const string NewestProtocol = "2025-06-18";

    /// <summary>
    /// The newest version the client can also speak. The one in between (2025-03-26) is not offered: it requires
    /// JSON-RPC batches, which this server does not read.
    /// </summary>
    private static string ProtocolVersion(JsonElement @params) =>
        OptionalString(@params, "protocolVersion") is { } asked && string.CompareOrdinal(asked, NewestProtocol) >= 0
            ? NewestProtocol
            : OldestProtocol;

    private async Task<object> CallToolAsync(JsonElement @params, CancellationToken ct)
    {
        if (@params.ValueKind != JsonValueKind.Object
            || !@params.TryGetProperty("name", out var nameEl)
            || nameEl.GetString() is not { Length: > 0 } toolName)
            throw new ArgumentException("Missing tool name.");

        var team = await ReadMemberContextAsync(ct).ConfigureAwait(false);
        if (team.Required && (team.Context is null || !MemberAllows(team.Context, toolName)))
            throw new InvalidOperationException($"'{toolName}' is not allowed by the authenticated team member's role.");
        if (!team.Required && !WorkerTools.Contains(toolName) && await InsideWorkerAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException($"'{toolName}' is not available to a worker of a Capataz job. Do the subtask yourself.");
        if (!team.Required && toolName is AskCaller or CheckCompile && !await InsideWorkerAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException($"'{toolName}' is only for a worker of a Capataz job." + (toolName == AskCaller ? " Ask the user directly." : ""));

        @params.TryGetProperty("arguments", out var args);
        // A tool result, not a protocol error: the model reads it and can correct the call.
        if (McpTools.ArgumentError(toolName, args) is { } argumentError)
            throw new InvalidOperationException(argumentError);

        // Disposed before the result is returned: no notification follows the response.
        await using var notifier = new Notifier(this, ProgressToken(@params), ct);

        string text = toolName switch
        {
            "capataz_add_member" or "capataz_remove_member" or "capataz_create_task" or "capataz_claim_task"
                or "capataz_update_task" or "capataz_reassign_task" or "capataz_send_message" =>
                await ToolTeamAsync(toolName, args, ct).ConfigureAwait(false),
            "capataz_create_job" => await ToolCreateJobAsync(args, ct).ConfigureAwait(false),
            "capataz_create_batch" => await ToolCreateBatchAsync(args, ct).ConfigureAwait(false),
            "capataz_get_job" => JobText(await client.GetJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), args),
            "capataz_list_jobs" => ToText(
                (await client.ListJobsAsync(OptionalInt(args, "limit") ?? 20, ct).ConfigureAwait(false)).Select(McpJobView.Summary).ToList()),
            "capataz_diff_job" => await ToolDiffJobAsync(args, ct).ConfigureAwait(false),
            "capataz_merge_job" => JsonSerializer.Serialize(
                await client.MergeAsync(RequiredString(args, "jobId"), ct, "mcp").ConfigureAwait(false), CapatazJson.Options),
            "capataz_open_pr" => ToText(await client.OpenPullRequestAsync(
                RequiredString(args, "jobId"),
                new CreatePullRequestRequest(
                    OptionalString(args, "title"), OptionalString(args, "body"), OptionalString(args, "base"),
                    OptionalBool(args, "draft") ?? false),
                ct, "mcp").ConfigureAwait(false)),
            "capataz_local_git" => ToText(await ToolLocalGitAsync(args, ct).ConfigureAwait(false)),
            "capataz_pause_job" => ToText(await client.PauseAsync(RequiredString(args, "jobId"), ct, "mcp").ConfigureAwait(false)),
            "capataz_release_job" => JobText(await client.ReleaseJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), args),
            "capataz_wait_job" => await ToolWaitJobAsync(args, notifier, ct).ConfigureAwait(false),
            "capataz_wait_all" => await ToolWaitAllAsync(args, notifier, ct).ConfigureAwait(false),
            "capataz_cancel_job" => (await client.CancelJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false)).GetRawText(),
            "capataz_steer_job" => (await client.SteerAsync(RequiredString(args, "jobId"), OptionalString(args, "subtaskId"), RequiredString(args, "text"), ct).ConfigureAwait(false)).GetRawText(),
            "capataz_retry_subtask" => (await client.RetrySubtaskAsync(
                RequiredString(args, "jobId"), RequiredString(args, "subtaskId"), OptionalString(args, "worker"), OptionalString(args, "model"),
                OptionalString(args, "effort"), OptionalBool(args, "fromScratch") ?? false, ct).ConfigureAwait(false)).GetRawText(),
            "capataz_resume_job" => JobText(await client.ResumeJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), args),
            "capataz_discard_job" => JsonSerializer.Serialize(
                new { deleted = await client.DiscardAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false) }, CapatazJson.Options),
            "capataz_execute_plan" => JobText(
                await client.ExecutePlanAsync(RequiredString(args, "jobId"), OptionalStringMap(args, "workers"),
                    args.TryGetProperty("overrides", out var overrides) && overrides.ValueKind != JsonValueKind.Null
                        ? overrides.Deserialize<Dictionary<string, SubtaskOverride>>(CapatazJson.Options) : null, ct).ConfigureAwait(false), args),
            "capataz_amend_task" => JobText(await ToolAmendTaskAsync(args, ct).ConfigureAwait(false), args),
            "capataz_team_status" => (await client.GetTeamStatusAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false)).GetRawText(),
            "capataz_sync_base" => await ToolSyncBaseAsync(args, notifier, ct).ConfigureAwait(false),
            "capataz_ask_advisor" => await ToolAskAdvisorAsync(args, ct).ConfigureAwait(false),
            CheckCompile => await ToolCheckCompileAsync(args, notifier, ct).ConfigureAwait(false),
            AskCaller => await ToolAskCallerAsync(args, notifier, ct).ConfigureAwait(false),
            "capataz_reply_question" => await ToolReplyQuestionAsync(args, ct).ConfigureAwait(false),
            "capataz_workers" => (await client.GetWorkersAsync(ct).ConfigureAwait(false)).GetRawText(),
            "capataz_recall" => await ToolRecallAsync(args, ct).ConfigureAwait(false),
            "capataz_job_activity" => await ToolJobActivityAsync(args, ct).ConfigureAwait(false),
            "capataz_job_artifacts" => await ToolJobArtifactsAsync(args, ct).ConfigureAwait(false),
            "capataz_errors" => (await client.GetErrorsJsonAsync(OptionalInt(args, "days") ?? 7, OptionalString(args, "worker"), OptionalString(args, "origin"), ct).ConfigureAwait(false)).GetRawText(),
            "capataz_list_workspaces" => await ToolListWorkspacesAsync(args, ct).ConfigureAwait(false),
            "capataz_get_workspace" => await ToolGetWorkspaceAsync(args, ct).ConfigureAwait(false),
            "capataz_create_workspace" => await ToolCreateWorkspaceAsync(args, ct).ConfigureAwait(false),
            "capataz_pause_workspace" => await ToolPauseWorkspaceAsync(args, ct).ConfigureAwait(false),
            "capataz_resume_workspace" => await ToolResumeWorkspaceAsync(args, ct).ConfigureAwait(false),
            "capataz_refresh_instructions" => await ToolRefreshInstructionsAsync(args, ct).ConfigureAwait(false),
            _ => throw new KeyNotFoundException($"Unknown tool '{toolName}'."),
        };

        return new
        {
            content = new[] { new { type = "text", text } },
            isError = false,
        };
    }

    private async Task<object> ToolLocalGitAsync(JsonElement args, CancellationToken ct)
    {
        var confirmation = OptionalString(args, "confirmation");
        var result = await client.LocalGitAsync(
            new LocalGitRequest(RequiredString(args, "repoPath"), RequiredString(args, "prompt"), confirmation), ct).ConfigureAwait(false);
        var nextStep =
            !result.Matched ? "This is not a commit or push of the checkout: nothing was done. For a change to the code, use capataz_create_job."
            : result.Blocked is not null ? "Nothing was changed. Tell the user why (blocked.message)."
            : result.Partial is not null ? "The push failed (partial). Tell the user; to try it again, start over with the prompt \"push\"."
            : confirmation is not null ? "Done."
            : result.Confirmation is null ? "There is nothing to commit or push."
            : "Nothing was changed yet. Show the user the branch, files, message, commits and remote, and only after they agree call this again with the same "
              + "arguments and this confirmation (valid for 5 minutes).";
        return result.Matched ? new { result, nextStep } : new { matched = false, nextStep };
    }

    private async Task<string> ToolCreateJobAsync(JsonElement args, CancellationToken ct) =>
        JobText(await CreateJobAsync(args, ct).ConfigureAwait(false), args);

    private async Task<string> ToolCreateBatchAsync(JsonElement args, CancellationToken ct)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array
            || jobs.GetArrayLength() is 0 or > McpTools.MaxBatchJobs)
            throw new InvalidOperationException($"Argument 'jobs' must have 1 to {McpTools.MaxBatchJobs} items.");

        var created = new List<object>();
        // One at a time: a repeated item then comes back as the duplicate of the one just created.
        foreach (var item in jobs.EnumerateArray())
        {
            try
            {
                if (McpTools.ArgumentError("capataz_create_job", item) is { } error)
                {
                    created.Add(new { error });
                    continue;
                }
                var job = await CreateJobAsync(item, ct).ConfigureAwait(false);
                created.Add(new { jobId = job.Id, job.Status, duplicate = job.Duplicate == true, url = UrlOf(job) });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                created.Add(new { error = ex.Message });
            }
        }
        return ToText(new { jobs = created });
    }

    private async Task<JobState> CreateJobAsync(JsonElement args, CancellationToken ct)
    {
        var readVariable = environment ?? Environment.GetEnvironmentVariable;
        var sessionId = SessionVariables.Select(readVariable).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? _connectionId;
        var workspaceId = OptionalString(args, "workspaceId");
        var repoPath = OptionalString(args, "repoPath");
        var continuesFrom = OptionalString(args, "continuesFrom");
        if (string.IsNullOrWhiteSpace(repoPath) && string.IsNullOrWhiteSpace(continuesFrom))
            throw new ArgumentException("Missing required argument 'repoPath'.");
        var req = new CreateJobRequest(
            RepoPath: repoPath ?? "",
            Prompt: RequiredString(args, "prompt"),
            TestCommand: OptionalString(args, "testCommand"),
            BuildCommand: OptionalString(args, "buildCommand"),
            AllowedWorkers: OptionalStringList(args, "allowedWorkers"),
            BaseRef: OptionalString(args, "baseRef"),
            PlanOnly: OptionalBool(args, "planOnly"),
            SkipPlan: OptionalBool(args, "skipPlan"),
            Question: OptionalBool(args, "question"),
            // Off unless asked for, as the tool says: the caller reads the diff itself.
            Review: OptionalBool(args, "review") ?? false,
            ContinuesFrom: continuesFrom,
            Race: OptionalInt(args, "race"),
            ReproTest: OptionalBool(args, "reproTest"),
            Scout: OptionalBool(args, "scout"),
            Deferrable: OptionalBool(args, "deferrable"),
            Model: OptionalString(args, "model"),
            Effort: OptionalString(args, "effort"),
            ForceClaude: OptionalBool(args, "forceClaude"),
            Origin: new JobOrigin("mcp", _mcpClientName, sessionId),
            Kind: OptionalString(args, "kind"),
            WorkspaceId: workspaceId,
            // A project whose sessions are chats does not make a chat of a job.
            Chat: workspaceId is null ? null : false,
            AdoptFolder: OptionalBool(args, "adoptFolder"),
            IncludeUncommitted: OptionalBool(args, "includeUncommitted"),
            EscalateOnFailure: OptionalBool(args, "escalateOnFailure"),
            Files: OptionalStringList(args, "files"),
            ContextFiles: OptionalStringList(args, "contextFiles"),
            Decisions: OptionalStringList(args, "decisions"),
            Acceptance: OptionalString(args, "acceptance"),
            Plan: OptionalPlan(args),
            TestsMayChange: OptionalStringList(args, "testsMayChange"),
            Swarm: OptionalString(args, "swarm"),
            Profile: OptionalString(args, "profile"),
            Approval: OptionalString(args, "approval"),
            IdempotencyKey: OptionalString(args, "idempotencyKey"),
            WaitFor: OptionalStringList(args, "waitFor"),
            WaitUntil: OptionalString(args, "waitUntil"));
        return await client.CreateJobAsync(req, ct).ConfigureAwait(false);
    }

    private async Task<JobState> ToolAmendTaskAsync(JsonElement args, CancellationToken ct)
    {
        var jobId = RequiredString(args, "jobId");
        var taskId = RequiredString(args, "subtaskId");
        var job = await client.GetJobAsync(jobId, ct).ConfigureAwait(false);
        if (job.Plan is not { } plan || !plan.Subtasks.Any(task => task.Id == taskId))
            throw new InvalidOperationException($"Job '{jobId}' has no planned subtask '{taskId}'.");
        var edited = plan with
        {
            Subtasks = plan.Subtasks.Select(task => task.Id != taskId ? task : task with
            {
                Worker = OptionalString(args, "worker") ?? task.Worker,
                Model = OptionalString(args, "model") ?? task.Model,
                Effort = OptionalString(args, "effort") ?? task.Effort,
                RolePrompt = OptionalString(args, "rolePrompt") ?? task.RolePrompt,
                DependsOn = OptionalStringList(args, "dependsOn") ?? task.DependsOn,
                Title = OptionalString(args, "title") ?? task.Title,
                Description = OptionalString(args, "description") ?? task.Description,
                Acceptance = OptionalString(args, "acceptance") ?? task.Acceptance,
                Files = OptionalStringList(args, "files") ?? task.Files,
            }).ToArray(),
        };
        return await client.EditPlanAsync(jobId, edited, ct, source: "mcp").ConfigureAwait(false);
    }

    private async Task<string> ToolDiffJobAsync(JsonElement args, CancellationToken ct)
    {
        var diff = await client.GetJobDiffAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false);
        if (OptionalStringList(args, "files") is { Count: > 0 } files)
        {
            diff = McpDiff.Only(diff, files);
            if (diff.Length == 0)
                return "No file of this diff matches 'files'. Call capataz_diff_job with stat: true to see the paths.";
        }
        return OptionalBool(args, "stat") == true ? McpDiff.Stat(diff) : diff;
    }

    private string JobText(JobState job, JsonElement args, string? stat = null, ToolCall? last = null)
    {
        MarkShown(job);
        var full = OptionalBool(args, "full") == true;
        var node = Linked(full ? job : McpJobView.Job(job, last), job);
        // The full state already carries its artifacts.
        if (!full && job.Artifacts.Count > 0)
        {
            node["artifacts"] = JsonSerializer.SerializeToNode(
                job.Artifacts
                    .GroupBy(a => a.Name, StringComparer.Ordinal)
                    .Select(g => g.MaxBy(a => a.Version)!)
                    .Select(a => new { a.Name, a.Role, a.Mime, a.Size, a.Id })
                    .ToList(),
                CapatazJson.Options);
        }
        if (stat is not null)
            node["stat"] = stat;
        return node.ToJsonString(TextOptions);
    }

    /// <summary>Where a person sees the job.</summary>
    private string UrlOf(JobState job) => DesktopOptions.UiUrl(client.BaseUri, job.Id);

    /// <summary>A view of a job with its page.</summary>
    private JsonObject Linked(object view, JobState job)
    {
        var node = JsonSerializer.SerializeToNode(view, CapatazJson.Options)!.AsObject();
        node["url"] = UrlOf(job);
        return node;
    }

    /// <summary>The job waits for something this client has not been shown yet.</summary>
    private bool Asks(JobState job) =>
        job.PendingApprovals.Any(a => !_shown.ContainsKey(a.ApprovalId))
        || job.PendingQuestions.Any(q => !_shown.ContainsKey(q.QuestionId));

    private void MarkShown(JobState job)
    {
        foreach (var approval in job.PendingApprovals)
            _shown[approval.ApprovalId] = true;
        foreach (var question in job.PendingQuestions)
            _shown[question.QuestionId] = true;
    }

    /// <summary>The text of a result: accents and quotes as they are, since escaping them only costs the client context.</summary>
    private static string ToText(object value) => JsonSerializer.Serialize(value, TextOptions);

    private static readonly JsonSerializerOptions TextOptions = new(CapatazJson.Options)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private async Task<string> ToolAskAdvisorAsync(JsonElement args, CancellationToken ct)
    {
        var answer = await client.AskAdvisorAsync(
            RequiredString(args, "jobId"), RequiredString(args, "subtaskId"), RequiredString(args, "question"), ct).ConfigureAwait(false);
        return answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("answer", out var text) && text.ValueKind == JsonValueKind.String
            ? text.GetString()!
            : answer.GetRawText();
    }

    private async Task<string> ToolCheckCompileAsync(JsonElement args, Notifier notifier, CancellationToken ct)
    {
        var jobId = OptionalString(args, "jobId") ?? Variable("CAPATAZ_JOB_ID");
        var subtaskId = OptionalString(args, "subtaskId") ?? Variable("CAPATAZ_SUBTASK_ID");
        if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(subtaskId))
            throw new InvalidOperationException("Pass jobId and subtaskId: CAPATAZ_JOB_ID and CAPATAZ_SUBTASK_ID are not set.");
        notifier.StartHeartbeat("Compiling");
        return ToText(await client.CheckCompileAsync(jobId, subtaskId, ct).ConfigureAwait(false));
    }

    /// <summary>Whatever ends the question, the worker gets a text it can act on.</summary>
    private async Task<string> ToolAskCallerAsync(JsonElement args, Notifier notifier, CancellationToken ct)
    {
        var jobId = OptionalString(args, "jobId") ?? Variable("CAPATAZ_JOB_ID");
        var subtaskId = OptionalString(args, "subtaskId") ?? Variable("CAPATAZ_SUBTASK_ID");
        if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(subtaskId))
            throw new InvalidOperationException("Pass jobId and subtaskId: CAPATAZ_JOB_ID and CAPATAZ_SUBTASK_ID are not set.");

        var question = RequiredString(args, "question");
        notifier.StartHeartbeat("Waiting for the answer");
        try
        {
            var reply = await client.AskCallerAsync(jobId, subtaskId, question, OptionalStringList(args, "options"), ct).ConfigureAwait(false);
            return reply is { Status: "answered", Answer: { } answer } ? answer : reply.Detail ?? $"No answer. {GoOn}";
        }
        catch (ApiException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            // The job ended or questions were turned off.
            return $"No answer: {ex.Message.TrimEnd('.')}. {GoOn}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"No answer came in time. {GoOn}";
        }
    }

    private async Task<string> ToolReplyQuestionAsync(JsonElement args, CancellationToken ct)
    {
        var jobId = RequiredString(args, "jobId");
        var questionId = RequiredString(args, "questionId");
        await client.ReplyQuestionAsync(jobId, questionId, RequiredString(args, "answer"), ct).ConfigureAwait(false);
        return ToText(new { jobId, questionId, delivered = true, nextStep = "Call capataz_wait_job." });
    }

    private async Task<string> ToolWaitJobAsync(JsonElement args, Notifier notifier, CancellationToken ct)
    {
        var jobId = RequiredString(args, "jobId");
        notifier.StartHeartbeat("Still waiting");
        var job = await client.WaitJobAsync(jobId, WaitTimeout(args), ct, Asks, notifier.EventsOf(jobId)).ConfigureAwait(false);
        var stat = OptionalBool(args, "includeStat") == false ? null : await StatOfAsync(job, ct).ConfigureAwait(false);
        var last = job.IsTerminal ? null : await LastActivityOfAsync(job.Id, ct).ConfigureAwait(false);
        return JobText(job, args, stat, last);
    }

    /// <summary>The latest tool call of a job still running; without it the rest of the answer still holds.</summary>
    private async Task<ToolCall?> LastActivityOfAsync(string jobId, CancellationToken ct)
    {
        try
        {
            return (await client.GetJobActivityAsync(jobId, ct).ConfigureAwait(false)).Items.MaxBy(c => c.Seq);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<string> ToolJobActivityAsync(JsonElement args, CancellationToken ct)
    {
        var activity = await client.GetJobActivityAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false);
        var subtaskId = OptionalString(args, "subtaskId");
        var since = OptionalInt(args, "sinceSeq");
        var limit = Math.Clamp(OptionalInt(args, "limit") ?? DefaultActivity, 1, MaxActivity);
        var matching = activity.Items
            .Where(c => (subtaskId is null || string.Equals(c.SubtaskId, subtaskId, StringComparison.OrdinalIgnoreCase))
                && (since is null || c.Seq > since))
            .OrderBy(c => c.Seq)
            .ToList();
        return ToText(new
        {
            items = matching.TakeLast(limit).Select(McpJobView.Activity).ToList(),
            activity.LastSeq,
            // Older calls that match exist and are not here.
            truncated = activity.Truncated || matching.Count > limit ? true : (bool?)null,
            approximate = activity.Approximate ? true : (bool?)null,
        });
    }

    private async Task<string> ToolJobArtifactsAsync(JsonElement args, CancellationToken ct)
    {
        var jobId = RequiredString(args, "jobId");
        var artifactId = OptionalString(args, "artifactId");
        var saveTo = OptionalString(args, "saveTo");
        if (artifactId is null && saveTo is not null)
            throw new InvalidOperationException("Argument 'saveTo' needs artifactId.");

        var artifacts = await client.ListArtifactsAsync(jobId, ct).ConfigureAwait(false);
        if (artifactId is null)
            return ToText(new { artifacts = artifacts.Select(a => new { a.Id, a.Name, a.Role, a.Mime, a.Size, a.Version, a.SubtaskId }).ToList() });

        // Only an id in the list of this job is served.
        var artifact = artifacts.FirstOrDefault(a => a.Id == artifactId) ?? throw new InvalidOperationException(
            $"Job '{jobId}' has no artifact '{artifactId}'. Call capataz_job_artifacts with only jobId to list them.");
        return saveTo is null
            ? await ReadArtifactAsync(artifact, ct).ConfigureAwait(false)
            : await SaveArtifactAsync(artifact, saveTo, ct).ConfigureAwait(false);
    }

    private async Task<string> SaveArtifactAsync(ArtifactInfo artifact, string saveTo, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(saveTo))
            throw new InvalidOperationException("Argument 'saveTo' must be the absolute path of a new file.");
        var target = Path.GetFullPath(saveTo);
        if (Path.Exists(target))
            throw new InvalidOperationException($"'{target}' already exists and is not overwritten: pass another path.");

        var partial = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            await client.DownloadArtifactAsync(artifact.Id, partial, ct).ConfigureAwait(false);
            // Fails, and keeps the other file, if one appeared meanwhile.
            File.Move(partial, target, overwrite: false);
        }
        finally
        {
            if (File.Exists(partial))
                File.Delete(partial);
        }
        return ToText(new { artifact.Name, artifact.Size, savedTo = target });
    }

    /// <summary>
    /// The content of a small text artifact. The server tells a type from the first bytes, so plain text, markdown or CSV
    /// come as application/octet-stream: those are text when they are valid UTF-8 without a NUL.
    /// </summary>
    private async Task<string> ReadArtifactAsync(ArtifactInfo artifact, CancellationToken ct)
    {
        InvalidOperationException NotReadable(string why) =>
            new($"'{artifact.Name}' {why}: pass saveTo (an absolute path) to write it to a file.");

        if (!artifact.Mime.StartsWith("text/", StringComparison.Ordinal)
            && artifact.Mime is not ("application/json" or "application/xml" or "application/octet-stream"))
            throw NotReadable($"is {artifact.Mime}, not text");
        if (artifact.Size > MaxArtifactText)
            throw NotReadable($"has {artifact.Size} bytes, over the {MaxArtifactText / 1024} KB returned as text");

        var temp = Path.Combine(Path.GetTempPath(), $"capataz-artifact-{Guid.NewGuid():N}");
        try
        {
            await client.DownloadArtifactAsync(artifact.Id, temp, ct).ConfigureAwait(false);
            var bytes = await File.ReadAllBytesAsync(temp, ct).ConfigureAwait(false);
            if (Array.IndexOf(bytes, (byte)0) >= 0)
                throw NotReadable("is not text");
            try
            {
                return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF');
            }
            catch (DecoderFallbackException)
            {
                throw NotReadable("is not UTF-8 text");
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private async Task<string> ToolWaitAllAsync(JsonElement args, Notifier notifier, CancellationToken ct)
    {
        if (OptionalStringList(args, "jobIds") is not { Count: > 0 } jobIds)
            throw new InvalidOperationException("Argument 'jobIds' must have at least one id.");

        var timeout = WaitTimeout(args);
        var any = OptionalBool(args, "any") == true;
        notifier.StartHeartbeat("Still waiting");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waits = jobIds.Distinct().Select(id => WaitOneAsync(id, timeout, notifier, stop.Token, ct)).ToList();
        var left = waits.ToList();
        while (left.Count > 0)
        {
            var done = await Task.WhenAny(left).ConfigureAwait(false);
            left.Remove(done);
            // The first to end (any), or one that asks for something: the others are reported as they are.
            if (any || done.IsCompletedSuccessfully && done.Result.Asks)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                break;
            }
        }
        var results = await Task.WhenAll(waits).ConfigureAwait(false);
        return ToText(new { jobs = results.Select(r => r.View).ToList() });
    }

    private async Task<(object View, bool Asks)> WaitOneAsync(
        string jobId, TimeSpan timeout, Notifier notifier, CancellationToken stop, CancellationToken ct)
    {
        try
        {
            JobState job;
            try
            {
                job = await client.WaitJobAsync(jobId, timeout, stop, Asks, notifier.EventsOf(jobId)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Another job ended this wait: this one is reported as it is now.
                job = await client.GetJobAsync(jobId, ct).ConfigureAwait(false);
            }
            var asks = !job.IsTerminal && Asks(job);
            MarkShown(job);
            return (Linked(McpJobView.Waited(job, await StatOfAsync(job, ct).ConfigureAwait(false)), job), asks);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (new { jobId, error = ex.Message }, false);
        }
    }

    private async Task<string> ToolSyncBaseAsync(JsonElement args, Notifier notifier, CancellationToken ct)
    {
        var jobId = RequiredString(args, "jobId");
        var timeout = WaitTimeout(args);
        notifier.StartHeartbeat("Still syncing");
        try
        {
            var result = await client.SyncBaseAsync(jobId, ct, timeout).ConfigureAwait(false);
            if (result.Status == SyncStatuses.AlreadySyncing)
                result = await EndOfSyncAsync(jobId, timeout, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(result, CapatazJson.Options);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"The sync did not finish in {timeout.TotalSeconds:0} s. Call capataz_sync_base again with a larger timeoutSeconds.");
        }
    }

    /// <summary>The result of a sync somebody else started, such as a merge that found new commits in the repository.</summary>
    private async Task<JobBaseSyncResult> EndOfSyncAsync(string jobId, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        while (true)
        {
            var job = await client.GetJobAsync(jobId, cts.Token).ConfigureAwait(false);
            if (!job.Syncing)
                return job.LastSync is { } last
                    ? new JobBaseSyncResult(last.Reason is not null && !last.Verified ? SyncStatuses.Failed : SyncStatuses.Ok,
                        last.BaseCommit, last.IntegrationCommit, last.Repaired, last.Reason)
                    : new JobBaseSyncResult(SyncStatuses.Failed, null, null, false, "The sync ended without a result.");
            await Task.Delay(TimeSpan.FromSeconds(1), cts.Token).ConfigureAwait(false);
        }
    }

    /// <summary>The stat of a finished job that left a branch; without it the rest of the answer still holds.</summary>
    private async Task<string?> StatOfAsync(JobState job, CancellationToken ct)
    {
        if (!job.IsTerminal || job.IntegrationBranch is null)
            return null;
        try
        {
            return McpDiff.Stat(await client.GetJobDiffAsync(job.Id, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is ApiException or HttpRequestException or IOException)
        {
            return null;
        }
    }

    private static TimeSpan WaitTimeout(JsonElement args) => TimeSpan.FromSeconds(
        Math.Clamp(OptionalInt(args, "timeoutSeconds") ?? McpTools.DefaultWaitSeconds, 1, McpTools.MaxWaitSeconds));

    private async Task<string> ToolRecallAsync(JsonElement args, CancellationToken ct)
    {
        var kind = OptionalString(args, "kind");
        if (kind is not (null or "memory" or "episode"))
            throw new InvalidOperationException("Argument 'kind' must be memory or episode.");
        var results = await client.RecallMemoryAsync(
            RequiredString(args, "repoPath"), RequiredString(args, "query"), OptionalString(args, "workspaceId"),
            kind is null ? null : [kind], OptionalInt(args, "max"), ct).ConfigureAwait(false);
        return ToText(results);
    }

    private async Task<string> ToolListWorkspacesAsync(JsonElement args, CancellationToken ct)
    {
        var includeArchived = OptionalBool(args, "includeArchived") ?? false;
        var workspaces = await client.ListWorkspacesAsync(includeArchived, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(workspaces, CapatazJson.Options);
    }

    private async Task<string> ToolGetWorkspaceAsync(JsonElement args, CancellationToken ct)
    {
        var workspace = await client.GetWorkspaceAsync(RequiredString(args, "workspaceId"), ct).ConfigureAwait(false);
        if (workspace is null)
            throw new InvalidOperationException("Workspace not found.");
        return JsonSerializer.Serialize(workspace, CapatazJson.Options);
    }

    private async Task<string> ToolCreateWorkspaceAsync(JsonElement args, CancellationToken ct)
    {
        var request = new
        {
            Name = RequiredString(args, "name"),
            Description = OptionalString(args, "description"),
            Icon = OptionalString(args, "icon"),
            Color = OptionalString(args, "color"),
            RepoPath = OptionalString(args, "repoPath"),
            DefaultBaseRef = OptionalString(args, "defaultBaseRef"),
            Instructions = OptionalString(args, "instructions"),
            MemoryMode = OptionalString(args, "memoryMode"),
            DefaultWorker = OptionalString(args, "defaultWorker"),
            DefaultModel = OptionalString(args, "defaultModel"),
            TestCommand = OptionalString(args, "testCommand"),
            BuildCommand = OptionalString(args, "buildCommand"),
            AutoMerge = OptionalBool(args, "autoMerge"),
            InstructionsMode = OptionalString(args, "instructionsMode"),
        };
        var detail = await client.CreateWorkspaceAsync(request, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(detail, CapatazJson.Options);
    }

    private async Task<string> ToolPauseWorkspaceAsync(JsonElement args, CancellationToken ct)
    {
        DateTimeOffset? until = null;
        if (OptionalString(args, "until") is { } raw)
        {
            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
                throw new ArgumentException("until must be a date and time in ISO 8601.");
            until = parsed;
        }
        var detail = await client.PauseWorkspaceAsync(RequiredString(args, "workspaceId"), OptionalString(args, "reason"), until,
            OptionalString(args, "running"), ct).ConfigureAwait(false) ?? throw new InvalidOperationException("Workspace not found.");
        return JsonSerializer.Serialize(detail, CapatazJson.Options);
    }

    private async Task<string> ToolResumeWorkspaceAsync(JsonElement args, CancellationToken ct)
    {
        var detail = await client.ResumeWorkspaceAsync(RequiredString(args, "workspaceId"), ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Workspace not found.");
        return JsonSerializer.Serialize(detail, CapatazJson.Options);
    }

    private async Task<string> ToolRefreshInstructionsAsync(JsonElement args, CancellationToken ct)
    {
        var workspaceId = RequiredString(args, "workspaceId");
        var forceApply = OptionalBool(args, "forceApply") ?? false;
        var result = await client.RefreshWorkspaceInstructionsAsync(workspaceId, forceApply, ct).ConfigureAwait(false);
        if (result is null)
            throw new InvalidOperationException("Workspace not found.");
        return JsonSerializer.Serialize(result, CapatazJson.Options);
    }

    private static string RequiredString(JsonElement args, string name) =>
        OptionalString(args, name) ?? throw new ArgumentException($"Missing required string argument '{name}'.");

    private static string? OptionalString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool? OptionalBool(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static int? OptionalInt(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.TryGetInt32(out var n)
            ? n
            : null;

    /// <summary>The <c>plan</c> argument; its shape was already checked against the schema.</summary>
    private static CallerPlanRequest? OptionalPlan(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty("plan", out var v) && v.ValueKind == JsonValueKind.Object
            ? v.Deserialize<CallerPlanRequest>(CapatazJson.Options)
            : null;

    private static IReadOnlyList<string>? OptionalStringList(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
            return null;
        return v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
    }

    private static IReadOnlyDictionary<string, string>? OptionalStringMap(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Object)
            return null;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in v.EnumerateObject())
            if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } worker)
                map[p.Name] = worker;
        return map.Count == 0 ? null : map;
    }

    private static string SerializeError(JsonElement? id, int code, string message) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, CapatazJson.Options);

    private static JsonElement? ProgressToken(JsonElement @params) =>
        @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("progressToken", out var token) && token.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? token
            : null;

    /// <summary>What a job event says to a waiting client; null for the events that are not milestones.</summary>
    private static string? Milestone(string type) => type switch
    {
        JobEventTypes.PlanCreated => "plan created",
        JobEventTypes.PlanAmended => "plan changed",
        JobEventTypes.SubtaskScheduled => "subtask scheduled",
        EventTypes.WorkerStarted => "worker started",
        EventTypes.VerifyStarted or JobEventTypes.JobVerifyStarted => "verification started",
        JobEventTypes.RepairStarted => "repair started",
        JobEventTypes.ApprovalRequested => "waiting for the user to approve a tool call",
        JobEventTypes.WorkerQuestionAsked => "a worker asked a question",
        _ => null,
    };

    private sealed class Call(CancellationTokenSource cancellation)
    {
        private volatile bool _cancelled;

        public CancellationTokenSource Cancellation { get; } = cancellation;
        public bool CancelledByClient => _cancelled;

        public void Cancel()
        {
            _cancelled = true;
            try
            {
                // Async: the reading thread must not run what the cancellation wakes.
                _ = Cancellation.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // It ended meanwhile.
            }
        }
    }

    /// <summary>
    /// The notifications of one tool call: <c>notifications/progress</c> when the client sent a progress token, else a log
    /// message for the milestones only.
    /// </summary>
    private sealed class Notifier(McpServer server, JsonElement? token, CancellationToken ct) : IAsyncDisposable
    {
        private ITimer? _heartbeat;
        private int _beats;
        private int _progress;
        private bool _closed;

        public void StartHeartbeat(string what) =>
            _heartbeat = server._time.CreateTimer(
                _ =>
                {
                    var seconds = Interlocked.Increment(ref _beats) * (int)HeartbeatInterval.TotalSeconds;
                    _ = SendAsync($"{what} ({seconds} s)", milestone: false);
                },
                null, HeartbeatInterval, HeartbeatInterval);

        public Func<SseFrame, Task> EventsOf(string jobId) => frame =>
        {
            if (Milestone(frame.Event) is not { } what)
                return Task.CompletedTask;
            var subtask = OptionalString(frame.Data, "subtaskId");
            return SendAsync(subtask is null ? $"{jobId}: {what}" : $"{jobId}: {what} ({subtask})", milestone: true);
        };

        private async Task SendAsync(string message, bool milestone)
        {
            if (token is null && (!milestone || server._muted))
                return;
            try
            {
                await server._writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (_closed || ct.IsCancellationRequested)
                        return;
                    object notification = token is { } progressToken
                        ? new { jsonrpc = "2.0", method = "notifications/progress", @params = new { progressToken, progress = ++_progress, message } }
                        : new { jsonrpc = "2.0", method = "notifications/message", @params = new { level = "info", logger = "capataz", data = message } };
                    await server.WriteLineAsync(ToText(notification), CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    server._writeLock.Release();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The client closed its end.
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_heartbeat is not null)
                await _heartbeat.DisposeAsync().ConfigureAwait(false);
            await server._writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            _closed = true;
            server._writeLock.Release();
        }
    }
}
