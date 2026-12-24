using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Plans with `claude -p` in plan mode. It never edits the repository.</summary>
public sealed class ClaudeLead(
    LeadOptions options,
    RateLimitTelemetry telemetry) : ILead
{
    public string Name => "claude";

    /// <summary>The error of an answer cut by <c>--max-turns</c>.</summary>
    public const string MaxTurnsError = "Lead hit max turns before producing a plan.";

    public Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct) => PlanAsync(request, ct, skipPrimer: false);

    private async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct, bool skipPrimer)
    {
        var exe = ExecutableResolver.Resolve(options.Executable);
        if (exe is null)
            return Fail($"Lead executable '{options.Executable}' was not found on PATH.", 0, request.Model ?? options.Model);

        var model = !string.IsNullOrWhiteSpace(request.Model) ? request.Model : options.Model;
        var args = BaseArgs(request, model);
        var stdin = LeadPrompt.Build(request);
        var workDir = RealPath.Resolve(request.RepoPath);

        // Primer (Lead:Primer): the stable prefix lives in a session of its own; this call forks it, so the prefix is
        // read from the prompt cache instead of written again. A plan never waits for it: without a live primer it runs
        // whole and the primer is warmed in the background for the next ones.
        LeadPrimers.Entry? primer = null;
        if (options.Primer && !skipPrimer && !request.OutOfTurns && request.Amendment is null && !string.IsNullOrWhiteSpace(request.RepoMap))
        {
            var prefix = LeadPrompt.StablePrefix(request);
            var key = LeadPrimers.Key(exe, args, prefix);
            var ttl = TimeSpan.FromMinutes(Math.Max(1, options.PrimerTtlMinutes));
            primer = _primers.TryGet(key, ttl);
            if (primer is not null)
            {
                args.AddRange(["--resume", primer.SessionId, "--fork-session"]);
                stdin = LeadPrompt.JobPart(request);
            }
            else
            {
                var primerArgs = args.ToList(); // a copy: args still changes below
                // Not the job's token: the primer serves later jobs (CreatePrimerAsync has its own timeout).
                _primers.WarmInBackground(key, () => CreatePrimerAsync(exe, primerArgs, prefix, workDir, CancellationToken.None), ttl);
            }
        }
        args.Add("--no-session-persistence");

        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = workDir,
            StandardInput = stdin,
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

        var parsed = Parse(stdout.ToString(), result.ExitCode, stderr.ToString(), ms, options.Lean, model);
        if (primer is not null)
        {
            if (parsed.Plan is null && LeadPrimers.IsMissingSession(stdout.ToString() + stderr))
            {
                // The primer session is gone (deleted, expired on the CLI side): forget it and plan without it.
                _primers.Forget(primer);
                return await PlanAsync(request, ct, skipPrimer: true).ConfigureAwait(false);
            }
            // total_cost_usd of a forked session includes the primer's cost: it is charged once, to the first fork.
            if (parsed.Usage.CostUsd is { } total && !_primers.TakeCharge(primer))
                parsed = parsed with { Usage = parsed.Usage with { CostUsd = Math.Max(0m, total - primer.CostUsd) } };
        }
        return WithQuota(parsed, quota);
    }

    private readonly LeadPrimers _primers = new();

    /// <summary>Completes when the primers being warmed in the background are ready (or failed).</summary>
    public Task PrimersWarmed() => _primers.WhenIdle();

    private List<string> BaseArgs(LeadRequest request, string? model)
    {
        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan",
            "--json-schema", PlanSchema.For(request.AllowedWorkers),
        };
        if (request.SingleShot)
            args.AddRange(["--tools", ""]);
        else
            args.AddRange(["--disallowedTools", "Edit,Write,NotebookEdit,Bash"]);
        if (options.StablePrefix) args.AddRange(["--disable-slash-commands", "--strict-mcp-config"]);
        // The structured output then streams as input_json_delta chunks, which PlanStreamParser reads.
        if (options.StreamPlan) args.Add("--include-partial-messages");
        if (options.Lean) args.Add("--safe-mode");
        // Omit --exclude-dynamic-system-prompt-sections when Primer is on to avoid cache breaks on --resume (#78720).
        if (options.ExcludeDynamicSections && !options.Primer) args.Add("--exclude-dynamic-system-prompt-sections");
        if (!string.IsNullOrWhiteSpace(model)) { args.Add("--model"); args.Add(model); }
        if (!string.IsNullOrWhiteSpace(options.FallbackModel)
            && !string.Equals(options.FallbackModel, model, StringComparison.OrdinalIgnoreCase))
        { args.Add("--fallback-model"); args.Add(options.FallbackModel); }
        var effort = string.IsNullOrWhiteSpace(request.Effort) ? options.Effort : request.Effort;
        if (!string.IsNullOrWhiteSpace(effort)) { args.Add("--effort"); args.Add(effort); }
        if (!request.SingleShot && options.MaxTurns > 0) { args.Add("--max-turns"); args.Add(options.MaxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        if (options.MaxBudgetUsd is { } budget && budget > 0) { args.Add("--max-budget-usd"); args.Add(budget.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        return args;
    }

    /// <summary>
    /// Sends the stable prefix alone, with the same flags as the planning call (tools and system prompt must match for
    /// the cache), in a persisted session. Null when the call fails or returns no session id.
    /// </summary>
    private async Task<LeadPrimers.Entry?> CreatePrimerAsync(string exe, List<string> args, string prefix, string workDir, CancellationToken ct)
    {
        var primerArgs = args.Where((a, i) => a != "--max-turns" && (i == 0 || args[i - 1] != "--max-turns")).ToList();
        primerArgs.AddRange(["--max-turns", "1"]);
        var stdout = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            new ProcessSpec
            {
                FileName = exe,
                Arguments = primerArgs,
                WorkingDirectory = workDir,
                StandardInput = prefix + LeadPrimers.PrimerInstruction,
                Environment = ClaudeEnvironment.Overrides(stablePrefix: options.StablePrefix),
            },
            line => { if (line.Stream == OutputStream.StdOut) stdout.AppendLine(line.Text); return ValueTask.CompletedTask; },
            TimeSpan.FromSeconds(options.TimeoutSeconds),
            ct).ConfigureAwait(false);
        if (result.Cancelled || result.TimedOut) return null;
        return LeadPrimers.ParseEntry(stdout.ToString());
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
                return LeadPlanParser.FromJson(JsonText.StripFences(resultText), usage);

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
