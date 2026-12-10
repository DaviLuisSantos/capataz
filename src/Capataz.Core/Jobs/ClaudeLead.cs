using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Plans with `claude -p` in plan mode. It never edits the repository.</summary>
public sealed class ClaudeLead(LeadOptions options, RateLimitTelemetry? telemetry = null) : ILead
{
    public string Name => "claude";

    /// <summary>The error of an answer cut by <c>--max-turns</c>.</summary>
    public const string MaxTurnsError = "Lead hit max turns before producing a plan.";

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(options.Executable);
        if (exe is null)
            return Fail($"Lead executable '{options.Executable}' was not found on PATH.", 0, request.Model ?? options.Model);

        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan",
            "--json-schema", PlanSchema.For(request.AllowedWorkers),
            "--disallowedTools", "Edit,Write,NotebookEdit,Bash",
            "--no-session-persistence",
        };
        if (options.StablePrefix) args.AddRange(["--disable-slash-commands", "--strict-mcp-config"]);
        // The structured output then streams as input_json_delta chunks, which PlanStreamParser reads.
        if (options.StreamPlan) args.Add("--include-partial-messages");
        if (options.Lean) args.Add("--safe-mode");
        if (options.ExcludeDynamicSections) args.Add("--exclude-dynamic-system-prompt-sections");
        var model = !string.IsNullOrWhiteSpace(request.Model) ? request.Model : options.Model;
        if (!string.IsNullOrWhiteSpace(model)) { args.Add("--model"); args.Add(model); }
        if (!string.IsNullOrWhiteSpace(options.FallbackModel)
            && !string.Equals(options.FallbackModel, model, StringComparison.OrdinalIgnoreCase))
        { args.Add("--fallback-model"); args.Add(options.FallbackModel); }
        if (!string.IsNullOrWhiteSpace(options.Effort)) { args.Add("--effort"); args.Add(options.Effort); }
        if (options.MaxTurns > 0) { args.Add("--max-turns"); args.Add(options.MaxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        if (options.MaxBudgetUsd is { } budget && budget > 0) { args.Add("--max-budget-usd"); args.Add(budget.ToString(System.Globalization.CultureInfo.InvariantCulture)); }

        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = RealPath.Resolve(request.RepoPath),
            StandardInput = LeadPrompt.Build(request),
            Environment = ClaudeEnvironment.Overrides(stablePrefix: options.StablePrefix),
        };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var call = telemetry?.BeginCall("claude");
        var result = await ProcessRunner.RunAsync(
            spec,
            async line =>
            {
                (line.Stream == OutputStream.StdOut ? stdout : stderr).AppendLine(line.Text);
                if (line.Stream != OutputStream.StdOut) return;
                ClaudeWorker.ReportRateLimit(call, line.Text);
                if (request.OnLine is { } onLine) await onLine(line.Text).ConfigureAwait(false);
            },
            TimeSpan.FromSeconds(options.TimeoutSeconds),
            ct).ConfigureAwait(false);

        var ms = (long)result.Duration.TotalMilliseconds;
        var quota = call?.Delta;
        if (result.Cancelled) return WithQuota(Fail("Lead was cancelled.", ms, model), quota);
        if (result.TimedOut) return WithQuota(Fail($"Lead timed out after {options.TimeoutSeconds}s.", ms, model), quota);

        return WithQuota(Parse(stdout.ToString(), result.ExitCode, stderr.ToString(), ms, options.Lean, model), quota);
    }

    /// <summary>Parses the result line of `claude -p --output-format stream-json` or the single JSON of `json`.</summary>
    public static LeadResult Parse(string output, int exitCode, string stderr, long durationMs, bool lean, string? configuredModel = null)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(ClaudeWorker.ExtractResultJson(output));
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
            if (root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() != "result")
                return new LeadResult(null, $"Lead stream ended without a result line (exit {exitCode}): {Clip(stderr)}", usage);

            var isError = root.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
            var resultText = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var subtype = root.TryGetProperty("subtype", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
            if (subtype == "error_max_turns")
                return new LeadResult(null, MaxTurnsError, usage, HitMaxTurns: true);
            if (subtype == "error_max_budget_usd")
                return new LeadResult(null, "Lead hit its budget cap (Lead:MaxBudgetUsd) before producing a plan.", usage);
            if (isError || exitCode != 0)
                return new LeadResult(null, $"Lead failed (exit {exitCode}): {Clip(resultText ?? stderr)}", usage);

            if (root.TryGetProperty("structured_output", out var so) && so.ValueKind == JsonValueKind.Object)
                return LeadPlanParser.FromJson(so.GetRawText(), usage);

            if (resultText is not null)
                return LeadPlanParser.FromJson(LeadPlanParser.StripFences(resultText), usage);

            return new LeadResult(null, "Lead answer had neither structured_output nor result.", usage);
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
                tokens = ClaudeWorker.Tokens(u);
            }
            if (r.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number)
                cost = c.GetDecimal();
            if (r.TryGetProperty("modelUsage", out var mu) && mu.ValueKind == JsonValueKind.Object)
                model = mu.EnumerateObject().Select(p => p.Name).FirstOrDefault() ?? model;
            if (r.TryGetProperty("duration_ms", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt64(out var dm))
                duration = dm;
        }
        int? turns = null;
        if (root is { ValueKind: JsonValueKind.Object } rt
            && rt.TryGetProperty("num_turns", out var nt) && nt.ValueKind == JsonValueKind.Number && nt.TryGetInt32(out var n))
            turns = n;
        return new LeadUsage(tokens, cost, duration, model, lean, turns, "claude");
    }

    private static LeadResult WithQuota(LeadResult result, QuotaDelta? quota) =>
        quota is null ? result : result with { Usage = result.Usage with { Quota = quota } };

    private static string Clip(string? s)
    {
        s = (s ?? "").Trim();
        return s.Length > 1000 ? s[..1000] + "..." : s;
    }

    private LeadResult Fail(string error, long ms, string? model) =>
        new(null, error, new LeadUsage(null, null, ms, model, options.Lean, null, "claude"));
}
