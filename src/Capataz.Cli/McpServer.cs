using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Jobs;

namespace Capataz.Cli;

/// <summary>
/// Minimal MCP (Model Context Protocol) server speaking JSON-RPC 2.0 over stdin/stdout so external AI clients
/// (Claude Code, Codex, Antigravity, Cursor) can orchestrate Capataz jobs directly.
/// </summary>
/// <param name="insideWorker">
/// True when this process was started by a worker of the Capataz server. Such a client only gets the tools that read
/// and the advisor: with the others a worker could create jobs inside its own job, or merge them.
/// </param>
public sealed class McpServer(
    CapatazClient client, TextReader input, TextWriter output, Func<CancellationToken, Task<bool>>? insideWorker = null)
{
    private static readonly HashSet<string> WorkerTools = new(StringComparer.Ordinal)
    {
        "capataz_ask_advisor", "capataz_diff_job", "capataz_get_job", "capataz_get_workspace",
        "capataz_list_jobs", "capataz_list_workspaces", "capataz_recall", "capataz_wait_all", "capataz_wait_job", "capataz_workers",
    };

    private string? _mcpClientName;

    private async Task<bool> InsideWorkerAsync(CancellationToken ct) =>
        insideWorker is not null && await insideWorker(ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<JsonElement>> VisibleToolsAsync(CancellationToken ct) =>
        await InsideWorkerAsync(ct).ConfigureAwait(false)
            ? [.. McpTools.All.Where(t => WorkerTools.Contains(McpTools.NameOf(t)))]
            : McpTools.All;

    /// <summary>
    /// Reads requests until the input ends. Every line is handled on its own task so a slow tool (a job wait, a sync)
    /// never blocks <c>ping</c> or the other tools; responses go out one at a time, in the order they finish.
    /// </summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var writeLock = new SemaphoreSlim(1, 1);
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
                pending.Add(Task.Run(() => DispatchAsync(line, writeLock, ct), CancellationToken.None));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
        return 0;
    }

    private async Task DispatchAsync(string line, SemaphoreSlim writeLock, CancellationToken ct)
    {
        try
        {
            string? response = await HandleLineAsync(line, ct).ConfigureAwait(false);
            if (response is null)
                return;

            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await output.WriteLineAsync(response.AsMemory(), ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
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

    public async Task<string?> HandleLineAsync(string line, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            return SerializeError(null, -32700, $"Parse error: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return SerializeError(null, -32600, "Invalid Request");

            var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null;
            var id = hasId ? JsonSerializer.Deserialize<JsonElement>(idEl.GetRawText()) : (JsonElement?)null;
            var method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString()
                : null;

            if (!hasId)
                return null; // Notifications expect no response.

            if (method is null)
                return SerializeError(id, -32600, "Missing method");

            try
            {
                object result = method switch
                {
                    "initialize" => Initialize(root),
                    "ping" => new { },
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
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var errPayload = new
                {
                    content = new[] { new { type = "text", text = ex.Message } },
                    isError = true,
                };
                return JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = errPayload }, CapatazJson.Options);
            }
        }
    }

    private object Initialize(JsonElement root)
    {
        if (root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("clientInfo", out var ci) && ci.ValueKind == JsonValueKind.Object
            && ci.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
            _mcpClientName = nameEl.GetString();

        return new
        {
            protocolVersion = ProtocolVersion(p),
            capabilities = new { tools = new { } },
            serverInfo = new { name = "capataz", version = "1.0.0" },
            instructions = McpTools.Instructions,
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

        if (!WorkerTools.Contains(toolName) && await InsideWorkerAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException($"'{toolName}' is not available to a worker of a Capataz job. Do the subtask yourself.");

        @params.TryGetProperty("arguments", out var args);
        // A tool result, not a protocol error: the model reads it and can correct the call.
        if (McpTools.ArgumentError(toolName, args) is { } argumentError)
            throw new InvalidOperationException(argumentError);

        string text = toolName switch
        {
            "capataz_create_job" => await ToolCreateJobAsync(args, ct).ConfigureAwait(false),
            "capataz_create_batch" => await ToolCreateBatchAsync(args, ct).ConfigureAwait(false),
            "capataz_get_job" => JobText(await client.GetJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), args),
            "capataz_list_jobs" => ToText(
                (await client.ListJobsAsync(OptionalInt(args, "limit") ?? 20, ct).ConfigureAwait(false)).Select(McpJobView.Summary).ToList()),
            "capataz_diff_job" => await ToolDiffJobAsync(args, ct).ConfigureAwait(false),
            "capataz_merge_job" => JsonSerializer.Serialize(
                await client.MergeAsync(RequiredString(args, "jobId"), ct, "mcp").ConfigureAwait(false), CapatazJson.Options),
            "capataz_wait_job" => await ToolWaitJobAsync(args, ct).ConfigureAwait(false),
            "capataz_wait_all" => await ToolWaitAllAsync(args, ct).ConfigureAwait(false),
            "capataz_cancel_job" => (await client.CancelJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false)).GetRawText(),
            "capataz_steer_job" => (await client.SteerAsync(RequiredString(args, "jobId"), OptionalString(args, "subtaskId"), RequiredString(args, "text"), ct).ConfigureAwait(false)).GetRawText(),
            "capataz_resume_job" => JobText(await client.ResumeJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), args),
            "capataz_discard_job" => JsonSerializer.Serialize(
                new { deleted = await client.DiscardAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false) }, CapatazJson.Options),
            "capataz_execute_plan" => JobText(
                await client.ExecutePlanAsync(RequiredString(args, "jobId"), OptionalStringMap(args, "workers"), ct).ConfigureAwait(false), args),
            "capataz_sync_base" => JsonSerializer.Serialize(
                await client.SyncBaseAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), CapatazJson.Options),
            "capataz_ask_advisor" => await ToolAskAdvisorAsync(args, ct).ConfigureAwait(false),
            "capataz_workers" => (await client.GetWorkersAsync(ct).ConfigureAwait(false)).GetRawText(),
            "capataz_recall" => await ToolRecallAsync(args, ct).ConfigureAwait(false),
            "capataz_errors" => (await client.GetErrorsJsonAsync(OptionalInt(args, "days") ?? 7, OptionalString(args, "worker"), OptionalString(args, "origin"), ct).ConfigureAwait(false)).GetRawText(),
            "capataz_list_workspaces" => await ToolListWorkspacesAsync(args, ct).ConfigureAwait(false),
            "capataz_get_workspace" => await ToolGetWorkspaceAsync(args, ct).ConfigureAwait(false),
            "capataz_create_workspace" => await ToolCreateWorkspaceAsync(args, ct).ConfigureAwait(false),
            "capataz_refresh_instructions" => await ToolRefreshInstructionsAsync(args, ct).ConfigureAwait(false),
            _ => throw new KeyNotFoundException($"Unknown tool '{toolName}'."),
        };

        return new
        {
            content = new[] { new { type = "text", text } },
            isError = false,
        };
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
                created.Add(new { jobId = job.Id, job.Status, duplicate = job.Duplicate == true });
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
        var sessionId = Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID");
        if (string.IsNullOrWhiteSpace(sessionId))
            sessionId = null;
        var workspaceId = OptionalString(args, "workspaceId");
        var req = new CreateJobRequest(
            RepoPath: RequiredString(args, "repoPath"),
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
            ContinuesFrom: OptionalString(args, "continuesFrom"),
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
            AdoptFolder: OptionalBool(args, "adoptFolder"));
        return await client.CreateJobAsync(req, ct).ConfigureAwait(false);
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

    private static string JobText(JobState job, JsonElement args)
    {
        // The full state already carries its artifacts.
        if (OptionalBool(args, "full") == true)
            return ToText(job);
        if (job.Artifacts.Count == 0)
            return ToText(McpJobView.Job(job));

        var view = JsonSerializer.SerializeToNode(McpJobView.Job(job), CapatazJson.Options)!.AsObject();
        view["artifacts"] = JsonSerializer.SerializeToNode(
            job.Artifacts
                .GroupBy(a => a.Name, StringComparer.Ordinal)
                .Select(g => g.MaxBy(a => a.Version)!)
                .Select(a => new { a.Name, a.Role, a.Mime, a.Size, a.Id })
                .ToList(),
            CapatazJson.Options);
        return view.ToJsonString(TextOptions);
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

    private async Task<string> ToolWaitJobAsync(JsonElement args, CancellationToken ct)
    {
        var job = await client.WaitJobAsync(RequiredString(args, "jobId"), WaitTimeout(args), ct).ConfigureAwait(false);
        return JobText(job, args);
    }

    private async Task<string> ToolWaitAllAsync(JsonElement args, CancellationToken ct)
    {
        if (OptionalStringList(args, "jobIds") is not { Count: > 0 } jobIds)
            throw new InvalidOperationException("Argument 'jobIds' must have at least one id.");

        var timeout = WaitTimeout(args);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waits = jobIds.Distinct().Select(id => WaitOneAsync(id, timeout, stop.Token, ct)).ToList();
        if (OptionalBool(args, "any") == true)
        {
            await Task.WhenAny(waits).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
        }
        return ToText(new { jobs = await Task.WhenAll(waits).ConfigureAwait(false) });
    }

    private async Task<object> WaitOneAsync(string jobId, TimeSpan timeout, CancellationToken stop, CancellationToken ct)
    {
        try
        {
            JobState job;
            try
            {
                job = await client.WaitJobAsync(jobId, timeout, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Another job ended first: this one is reported as it is now.
                job = await client.GetJobAsync(jobId, ct).ConfigureAwait(false);
            }
            return McpJobView.Waited(job, await StatOfAsync(job, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new { jobId, error = ex.Message };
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
}
