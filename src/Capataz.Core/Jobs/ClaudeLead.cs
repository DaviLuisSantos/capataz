using System.Text;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Plans with `claude -p` in plan mode. It never edits the repository.</summary>
public sealed class ClaudeLead(LeadOptions options) : ILead
{
    public string Name => "claude";

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(options.Executable);
        if (exe is null)
            return Fail($"Lead executable '{options.Executable}' was not found on PATH.", 0);

        var args = new List<string>
        {
            "-p", "--output-format", "json", "--permission-mode", "plan",
            "--json-schema", PlanSchema.For(request.AllowedWorkers),
            "--disallowedTools", "Edit,Write,NotebookEdit,Bash",
            "--no-session-persistence",
        };
        if (options.Lean) args.Add("--safe-mode");
        if (!string.IsNullOrWhiteSpace(options.Model)) { args.Add("--model"); args.Add(options.Model); }

        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = RealPath.Resolve(request.RepoPath),
            StandardInput = LeadPrompt.Build(request),
            Environment = new Dictionary<string, string?> { ["ANTHROPIC_API_KEY"] = null },
        };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                (line.Stream == OutputStream.StdOut ? stdout : stderr).AppendLine(line.Text);
                return ValueTask.CompletedTask;
            },
            TimeSpan.FromSeconds(options.TimeoutSeconds),
            ct).ConfigureAwait(false);

        var ms = (long)result.Duration.TotalMilliseconds;
        if (result.Cancelled) return Fail("Lead was cancelled.", ms);
        if (result.TimedOut) return Fail($"Lead timed out after {options.TimeoutSeconds}s.", ms);

        return Parse(stdout.ToString(), result.ExitCode, stderr.ToString(), ms, options.Lean, options.Model);
    }

    /// <summary>Parses the final JSON printed by `claude -p --output-format json`.</summary>
    public static LeadResult Parse(string output, int exitCode, string stderr, long durationMs, bool lean, string? configuredModel = null)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(ExtractJson(output));
        }
        catch (JsonException)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? output : stderr;
            return new LeadResult(null, $"Lead output was not JSON (exit {exitCode}): {Clip(detail)}",
                Usage(null, durationMs, lean, configuredModel));
        }

        using (doc)
        {
            var root = doc.RootElement;
            var usage = Usage(root, durationMs, lean, configuredModel);
            if (root.ValueKind != JsonValueKind.Object)
                return new LeadResult(null, "Lead output was not a JSON object.", usage);

            var isError = root.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
            var resultText = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            if (isError || exitCode != 0)
                return new LeadResult(null, $"Lead failed (exit {exitCode}): {Clip(resultText ?? stderr)}", usage);

            if (root.TryGetProperty("structured_output", out var so) && so.ValueKind == JsonValueKind.Object)
                return FromPlanJson(so.GetRawText(), usage);

            if (resultText is not null)
                return FromPlanJson(StripFences(resultText), usage);

            return new LeadResult(null, "Lead answer had neither structured_output nor result.", usage);
        }
    }

    private static LeadResult FromPlanJson(string json, LeadUsage usage)
    {
        try
        {
            var plan = JsonSerializer.Deserialize<Plan>(json, CapatazJson.Options);
            if (plan?.Subtasks is null)
                return new LeadResult(null, "Lead plan has no 'subtasks' array.", usage);
            return new LeadResult(plan, null, usage);
        }
        catch (JsonException e)
        {
            return new LeadResult(null, $"Lead plan could not be parsed: {e.Message}", usage);
        }
    }

    private static LeadUsage Usage(JsonElement? root, long wallMs, bool lean, string? model)
    {
        TokenUsage? tokens = null;
        decimal? cost = null;
        var duration = wallMs;
        if (root is { ValueKind: JsonValueKind.Object } r)
        {
            if (r.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                var input = Long(u, "input_tokens");
                var create = Long(u, "cache_creation_input_tokens");
                var read = Long(u, "cache_read_input_tokens");
                tokens = new TokenUsage(input + create + read, read, create, Long(u, "output_tokens"), 0);
            }
            if (r.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number)
                cost = c.GetDecimal();
            if (r.TryGetProperty("modelUsage", out var mu) && mu.ValueKind == JsonValueKind.Object)
                model = mu.EnumerateObject().Select(p => p.Name).FirstOrDefault() ?? model;
            if (r.TryGetProperty("duration_ms", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt64(out var dm))
                duration = dm;
        }
        return new LeadUsage(tokens, cost, duration, model, lean);
    }

    private static long Long(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static string ExtractJson(string output)
    {
        var text = output.Trim();
        if (text.StartsWith('{')) return text;
        var line = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));
        return line ?? text;
    }

    internal static string StripFences(string text)
    {
        var t = text.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;
        var nl = t.IndexOf('\n');
        if (nl < 0) return t;
        t = t[(nl + 1)..];
        var end = t.LastIndexOf("```", StringComparison.Ordinal);
        if (end >= 0) t = t[..end];
        return t.Trim();
    }

    private static string Clip(string? s)
    {
        s = (s ?? "").Trim();
        return s.Length > 1000 ? s[..1000] + "..." : s;
    }

    private LeadResult Fail(string error, long ms) =>
        new(null, error, new LeadUsage(null, null, ms, options.Model, options.Lean));
}
