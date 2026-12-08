using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Jobs;

namespace Capataz.Cli;

/// <summary>
/// Minimal MCP (Model Context Protocol) server speaking JSON-RPC 2.0 over stdin/stdout so external AI clients
/// (Claude Code, Codex, Antigravity, Cursor) can orchestrate Capataz jobs directly.
/// </summary>
public sealed class McpServer(CapatazClient client, TextReader input, TextWriter output)
{
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string? response = await HandleLineAsync(line, ct).ConfigureAwait(false);
            if (response is not null)
            {
                await output.WriteLineAsync(response.AsMemory(), ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        return 0;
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
                    "initialize" => new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "capataz", version = "1.0.0" },
                    },
                    "ping" => new { },
                    "tools/list" => new { tools = ToolDefinitions() },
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

    private async Task<object> CallToolAsync(JsonElement @params, CancellationToken ct)
    {
        if (@params.ValueKind != JsonValueKind.Object
            || !@params.TryGetProperty("name", out var nameEl)
            || nameEl.GetString() is not { Length: > 0 } toolName)
            throw new ArgumentException("Missing tool name.");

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
                await client.MergeAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), CapatazJson.Options),
            "capataz_sync_base" => JsonSerializer.Serialize(
                await client.SyncBaseAsync(RequiredString(args, "jobId"), ct).ConfigureAwait(false), CapatazJson.Options),
            "capataz_workers" => (await client.GetWorkersAsync(ct).ConfigureAwait(false)).GetRawText(),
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
            Review: OptionalBool(args, "review"));
        var job = await client.CreateJobAsync(req, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(job, CapatazJson.Options);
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
            name = "capataz_workers",
            description = "List registered Capataz workers and circuit-breaker health.",
            inputSchema = new { type = "object", properties = new Dictionary<string, object>() },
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

    private static string SerializeError(JsonElement? id, int code, string message) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, CapatazJson.Options);
}
