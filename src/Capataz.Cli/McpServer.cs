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
        "capataz_list_jobs", "capataz_list_workspaces", "capataz_wait_job", "capataz_workers",
    };

    private string? _mcpClientName;

    private async Task<bool> InsideWorkerAsync(CancellationToken ct) =>
        insideWorker is not null && await insideWorker(ct).ConfigureAwait(false);

    private async Task<object[]> VisibleToolsAsync(CancellationToken ct) =>
        await InsideWorkerAsync(ct).ConfigureAwait(false)
            ? [.. ToolDefinitions().Where(t => WorkerTools.Contains((string)t.GetType().GetProperty("name")!.GetValue(t)!))]
            : ToolDefinitions();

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
            protocolVersion = "2024-11-05",
            capabilities = new { tools = new { } },
            serverInfo = new { name = "capataz", version = "1.0.0" },
        };
    }

    private async Task<object> CallToolAsync(JsonElement @params, CancellationToken ct)
    {
        if (@params.ValueKind != JsonValueKind.Object
            || !@params.TryGetProperty("name", out var nameEl)
            || nameEl.GetString() is not { Length: > 0 } toolName)
            throw new ArgumentException("Missing tool name.");

        if (!WorkerTools.Contains(toolName) && await InsideWorkerAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException($"'{toolName}' is not available to a worker of a Capataz job. Do the subtask yourself.");

        @params.TryGetProperty("arguments", out var args);

        string text = toolName switch
        {
            "capataz_create_job" => await ToolCreateJobAsync(args, ct).ConfigureAwait(false),
            "capataz_get_job" => JsonSerializer.Serialize(
                await client.GetJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), CapatazJson.Options),
            "capataz_list_jobs" => JsonSerializer.Serialize(
                await client.ListJobsAsync(OptionalInt(args, "limit") ?? 20, ct).ConfigureAwait(false), CapatazJson.Options),
            "capataz_diff_job" => await client.GetJobDiffAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false),
            "capataz_merge_job" => JsonSerializer.Serialize(
                await client.MergeAsync(RequiredString(args, "jobId"), ct, "mcp").ConfigureAwait(false), CapatazJson.Options),
            "capataz_wait_job" => await ToolWaitJobAsync(args, ct).ConfigureAwait(false),
            "capataz_cancel_job" => (await client.CancelJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false)).GetRawText(),
            "capataz_steer_job" => (await client.SteerAsync(RequiredString(args, "jobId"), OptionalString(args, "subtaskId"), RequiredString(args, "text"), ct).ConfigureAwait(false)).GetRawText(),
            "capataz_resume_job" => JsonSerializer.Serialize(
                await client.ResumeJobAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), CapatazJson.Options),
            "capataz_discard_job" => JsonSerializer.Serialize(
                new { deleted = await client.DiscardAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false) }, CapatazJson.Options),
            "capataz_execute_plan" => JsonSerializer.Serialize(
                await client.ExecutePlanAsync(RequiredString(args, "jobId"), OptionalStringMap(args, "workers"), ct).ConfigureAwait(false),
                CapatazJson.Options),
            "capataz_sync_base" => JsonSerializer.Serialize(
                await client.SyncBaseAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), CapatazJson.Options),
            "capataz_ask_advisor" => await ToolAskAdvisorAsync(args, ct).ConfigureAwait(false),
            "capataz_workers" => (await client.GetWorkersAsync(ct).ConfigureAwait(false)).GetRawText(),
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

    private async Task<string> ToolCreateJobAsync(JsonElement args, CancellationToken ct)
    {
        var sessionId = Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID");
        if (string.IsNullOrWhiteSpace(sessionId))
            sessionId = null;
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
            Review: OptionalBool(args, "review"),
            ContinuesFrom: OptionalString(args, "continuesFrom"),
            Race: OptionalInt(args, "race"),
            ReproTest: OptionalBool(args, "reproTest"),
            Scout: OptionalBool(args, "scout"),
            Deferrable: OptionalBool(args, "deferrable"),
            Model: OptionalString(args, "model"),
            Effort: OptionalString(args, "effort"),
            ForceClaude: OptionalBool(args, "forceClaude"),
            Origin: new JobOrigin("mcp", _mcpClientName, sessionId));
        var job = await client.CreateJobAsync(req, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(job, CapatazJson.Options);
    }

    private async Task<string> ToolAskAdvisorAsync(JsonElement args, CancellationToken ct)
    {
        var answer = await client.AskAdvisorAsync(
            RequiredString(args, "jobId"), RequiredString(args, "subtaskId"), RequiredString(args, "question"), ct).ConfigureAwait(false);
        return answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("answer", out var text) && text.ValueKind == JsonValueKind.String
            ? text.GetString()!
            : answer.GetRawText();
    }

    private const int DefaultWaitSeconds = 300;
    private const int MaxWaitSeconds = 3600;

    private async Task<string> ToolWaitJobAsync(JsonElement args, CancellationToken ct)
    {
        var seconds = Math.Clamp(OptionalInt(args, "timeoutSeconds") ?? DefaultWaitSeconds, 1, MaxWaitSeconds);
        var job = await client.WaitJobAsync(RequiredString(args, "jobId"), TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(job, CapatazJson.Options);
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
            throw new KeyNotFoundException("Workspace not found.");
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
            throw new KeyNotFoundException("Workspace not found.");
        return JsonSerializer.Serialize(result, CapatazJson.Options);
    }

    private static object[] ToolDefinitions() =>
    [
        new
        {
            name = "capataz_create_job",
            description = "Create and start a Capataz job in a git repository.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["repoPath"] = new { type = "string" },
                    ["prompt"] = new { type = "string" },
                    ["testCommand"] = new { type = "string" },
                    ["buildCommand"] = new { type = "string" },
                    ["allowedWorkers"] = new { type = "array", items = new { type = "string" } },
                    ["baseRef"] = new { type = "string" },
                    ["planOnly"] = new { type = "boolean" },
                    ["skipPlan"] = new { type = "boolean" },
                    ["question"] = new { type = "boolean" },
                    ["review"] = new { type = "boolean" },
                    ["continuesFrom"] = new { type = "string", description = "Id of an earlier job whose integration branch this one builds on (repo, commands and workers are inherited)." },
                    ["race"] = new { type = "integer", description = "Run the request with 2 or 3 workers from different model families and keep the best result." },
                    ["reproTest"] = new { type = "boolean", description = "Write a failing reproduction test first (true) or never (false); omit to let the router decide." },
                    ["deferrable"] = new { type = "boolean", description = "The job may wait: it runs when no other job is running and a subscription has quota going unused." },
                    ["scout"] = new { type = "boolean", description = "Run a read-only scout per subtask first and hand its findings to the worker (true) or never (false); omit for the server default." },
                    ["model"] = new { type = "string" },
                    ["effort"] = new { type = "string", description = "low, medium or high." },
                    ["forceClaude"] = new { type = "boolean", description = "Ignore the Claude call limits for this job." },
                },
                required = new[] { "repoPath", "prompt" },
            },
        },
        new
        {
            name = "capataz_get_job",
            description = "Get full folded state of a Capataz job by id.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["jobId"] = new { type = "string" } },
                required = new[] { "jobId" },
            },
        },
        new
        {
            name = "capataz_list_jobs",
            description = "List recent Capataz jobs.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["limit"] = new { type = "integer" } },
            },
        },
        new
        {
            name = "capataz_diff_job",
            description = "Get unified git diff of a completed Capataz job.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["jobId"] = new { type = "string" } },
                required = new[] { "jobId" },
            },
        },
        new
        {
            name = "capataz_merge_job",
            description = "Merge a completed job integration branch into the repository current branch.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["jobId"] = new { type = "string" } },
                required = new[] { "jobId" },
            },
        },
        new
        {
            name = "capataz_sync_base",
            description = "Sync a completed job integration branch with current repository HEAD (auto-repairing conflicts/tests).",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["jobId"] = new { type = "string" } },
                required = new[] { "jobId" },
            },
        },
        new
        {
            name = "capataz_wait_job",
            description = "Wait for a Capataz job to finish (or for the timeout) and return its state; check isTerminal to tell which.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["jobId"] = new { type = "string" },
                    ["timeoutSeconds"] = new { type = "integer", description = $"Default {DefaultWaitSeconds}, at most {MaxWaitSeconds}." },
                },
                required = new[] { "jobId" },
            },
        },
        new
        {
            name = "capataz_cancel_job",
            description = "Cancel a running Capataz job.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["jobId"] = new { type = "string" } },
                required = new[] { "jobId" },
            },
        },
        new
        {
            name = "capataz_steer_job",
            description = "Correct the course of a running worker without cancelling the job: the correction interrupts the worker's turn and continues it (Codex app-server, ACP) or restarts the worker in the same worktree keeping its changes. Without subtaskId, the running subtask scheduled last. Returns subtaskId, taskId and method.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["jobId"] = new { type = "string" },
                    ["subtaskId"] = new { type = "string", description = "Optional: the running subtask to correct, e.g. T1." },
                    ["text"] = new { type = "string", description = "The correction." },
                },
                required = new[] { "jobId", "text" },
            },
        },
        new
        {
            name = "capataz_resume_job",
            description = "Resume a job the server interrupted, keeping its finished subtasks.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["jobId"] = new { type = "string" } },
                required = new[] { "jobId" },
            },
        },
        new
        {
            name = "capataz_discard_job",
            description = "Discard a job: delete its branches. Returns the names deleted.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["jobId"] = new { type = "string" } },
                required = new[] { "jobId" },
            },
        },
        new
        {
            name = "capataz_execute_plan",
            description = "Run the plan of a job created with planOnly. workers maps a subtask id to the worker that should run it instead.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["jobId"] = new { type = "string" },
                    ["workers"] = new { type = "object", additionalProperties = new { type = "string" } },
                },
                required = new[] { "jobId" },
            },
        },
        new
        {
            name = "capataz_ask_advisor",
            description = "Ask the advisor (Claude Opus, read-only, one turn, capped at US$ 0.50 per call, counted in the Claude call budget) for advice while working on a subtask of a running job. Returns the advice text.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["jobId"] = new { type = "string" },
                    ["subtaskId"] = new { type = "string", description = "Id of the subtask you are working on, e.g. T1." },
                    ["question"] = new { type = "string" },
                },
                required = new[] { "jobId", "subtaskId", "question" },
            },
        },
        new
        {
            name = "capataz_workers",
            description = "List registered Capataz workers and circuit-breaker health.",
            inputSchema = new { type = "object", properties = new Dictionary<string, object>() },
        },
        new
        {
            name = "capataz_errors",
            description = "Failed Capataz jobs of the last days, grouped by cause, with examples.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["days"] = new { type = "integer", description = "How many days back to look (default 7)." },
                    ["worker"] = new { type = "string", description = "Optional: filter by worker name (e.g. opencode)." },
                    ["origin"] = new { type = "string", description = "Optional: filter by origin source (e.g. mcp)." },
                },
            },
        },
        new
        {
            name = "capataz_list_workspaces",
            description = "List Capataz workspaces (projects).",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["includeArchived"] = new { type = "boolean", description = "Include archived workspaces." },
                },
            },
        },
        new
        {
            name = "capataz_get_workspace",
            description = "Get full workspace detail including context items.",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["workspaceId"] = new { type = "string" } },
                required = new[] { "workspaceId" },
            },
        },
        new
        {
            name = "capataz_create_workspace",
            description = "Create a new Capataz workspace (project).",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["name"] = new { type = "string", description = "Workspace name." },
                    ["description"] = new { type = "string" },
                    ["icon"] = new { type = "string" },
                    ["color"] = new { type = "string" },
                    ["repoPath"] = new { type = "string" },
                    ["defaultBaseRef"] = new { type = "string" },
                    ["instructions"] = new { type = "string" },
                    ["memoryMode"] = new { type = "string", description = "inherit or project_only" },
                    ["defaultWorker"] = new { type = "string" },
                    ["defaultModel"] = new { type = "string" },
                    ["testCommand"] = new { type = "string" },
                    ["buildCommand"] = new { type = "string" },
                    ["autoMerge"] = new { type = "boolean" },
                    ["instructionsMode"] = new { type = "string", description = "manual, suggest, or auto" },
                },
                required = new[] { "name" },
            },
        },
        new
        {
            name = "capataz_refresh_instructions",
            description = "Trigger an instructions refresh for a workspace (synthesizes from job history).",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["workspaceId"] = new { type = "string" },
                    ["forceApply"] = new { type = "boolean", description = "Apply the generated instructions immediately." },
                },
                required = new[] { "workspaceId" },
            },
        },
    ];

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
