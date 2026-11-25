using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>
/// Routes a request with one cheap `claude -p` call without tools. Any failure (budget, missing CLI, timeout,
/// unreadable answer) falls back to <see cref="RuleRouter"/>; the usage of a call that was made is always kept.
/// </summary>
public sealed class ClaudeRouter(RouterOptions options, IBudgetGuard? budget = null) : IRouter
{
    public const string Source = "haiku";

    private const int MaxPromptChars = 8000;
    private const int MaxReasonChars = 300;

    private static readonly string[] Models = ["sonnet", "opus"];
    private static readonly string[] Efforts = ["low", "medium", "high"];

    public async Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct)
    {
        LeadUsage? usage = null;
        try
        {
            if (budget is not null)
            {
                var check = await budget.CheckClaudeCallAsync(null, request.ForceClaude, ct).ConfigureAwait(false);
                if (check.Action == BudgetAction.Refuse)
                    return Rules(request, check.Reason ?? "Claude call refused by the budget", null);
            }

            var exe = ExecutableResolver.Resolve(options.Executable);
            if (exe is null)
                return Rules(request, $"router executable '{options.Executable}' was not found on PATH", null);

            var spec = new ProcessSpec
            {
                FileName = exe,
                Arguments =
                [
                    "-p", "--output-format", "json",
                    "--model", options.Model,
                    "--json-schema", Schema(request.Candidates),
                    "--tools", "",
                    "--safe-mode", "--no-session-persistence",
                ],
                WorkingDirectory = RealPath.Resolve(request.RepoPath),
                StandardInput = BuildPrompt(request),
                Environment = ClaudeEnvironment.Overrides(),
            };

            var stdout = new StringBuilder();
            var result = await ProcessRunner.RunAsync(
                spec,
                line =>
                {
                    if (line.Stream == OutputStream.StdOut) stdout.AppendLine(line.Text);
                    return ValueTask.CompletedTask;
                },
                TimeSpan.FromSeconds(options.TimeoutSeconds),
                ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            // The envelope is the same one the lead reads, so its usage parsing is reused.
            var output = stdout.ToString();
            usage = ClaudeLead.Parse(output, result.ExitCode, "", (long)result.Duration.TotalMilliseconds,
                lean: true, options.Model).Usage;

            if (result.TimedOut)
                return Rules(request, $"router timed out after {options.TimeoutSeconds}s", usage);

            var decision = Parse(output, result.ExitCode, request.Candidates, out var error);
            if (decision is null)
                return Rules(request, error, usage);

            decision = await ReplaceUnaffordableClaudeAsync(decision, request, ct).ConfigureAwait(false);
            return decision with { Usage = usage };
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return Rules(request, $"router failed: {e.Message}", usage);
        }
    }

    /// <summary>
    /// Reads the final JSON of `claude -p --output-format json` and sanitizes the decision. Null (with
    /// <paramref name="error"/> set) when the call failed or the answer cannot be used.
    /// </summary>
    public static RouteDecision? Parse(string output, int exitCode, IReadOnlyList<string> candidates, out string error)
    {
        try
        {
            var text = output.Trim();
            if (!text.StartsWith('{'))
                text = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{')) ?? text;

            using var envelope = JsonDocument.Parse(text);
            var root = envelope.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "router output was not a JSON object";
                return null;
            }

            if (exitCode != 0 || Bool(root, "is_error") == true)
            {
                error = $"router call failed (exit {exitCode})";
                return null;
            }

            if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
                return Sanitize(structured, candidates, out error);

            if (Text(root, "result") is { } answer)
            {
                using var doc = JsonDocument.Parse(LeadPlanParser.StripFences(answer));
                return Sanitize(doc.RootElement, candidates, out error);
            }

            error = "router answer had neither structured_output nor result";
            return null;
        }
        catch (JsonException)
        {
            error = $"router answer was not readable JSON (exit {exitCode})";
            return null;
        }
    }

    private static RouteDecision? Sanitize(JsonElement answer, IReadOnlyList<string> candidates, out string error)
    {
        if (answer.ValueKind != JsonValueKind.Object || Bool(answer, "question") is not { } question)
        {
            error = "router answer has no 'question' flag";
            return null;
        }

        var named = Text(answer, "worker")?.Trim();
        var worker = candidates.FirstOrDefault(c => string.Equals(c, named, StringComparison.OrdinalIgnoreCase));
        if (worker is null)
        {
            error = "router answer has no allowed 'worker'";
            return null;
        }

        // Doubt means question: reading is cheap and changes nothing.
        question |= Bool(answer, "confident") != true;
        var claude = Is(worker, "claude");
        var model = claude ? OneOf(Text(answer, "model"), Models) : null;
        var effort = claude || Is(worker, "codex") ? OneOf(Text(answer, "effort"), Efforts) : null;
        // `claude` always runs directly: it is never handed to a plan.
        var plan = !question && !claude && Bool(answer, "plan") == true;

        var reason = Text(answer, "reason")?.Trim() ?? "";
        if (reason.Length > MaxReasonChars)
            reason = reason[..MaxReasonChars] + "...";

        error = "";
        return new RouteDecision(question, worker, model, effort, plan, reason, Source);
    }

    /// <summary>Uses `codex` when the budget has no Claude call left for the worker after this routing call.</summary>
    private async Task<RouteDecision> ReplaceUnaffordableClaudeAsync(RouteDecision decision, RouteRequest request, CancellationToken ct)
    {
        if (budget is null || request.ForceClaude || !Is(decision.Worker, "claude"))
            return decision;
        var codex = request.Candidates.FirstOrDefault(c => Is(c, "codex"));
        if (codex is null)
            return decision;

        var status = await budget.GetStatusAsync(null, ct).ConfigureAwait(false);
        // The routing call is only recorded with the job, so it is added here.
        var refused = status.ClaudeCallsToday + 1 >= status.ClaudeCallsPerDay
            || status.ClaudeCallsThisWeek + 1 >= status.ClaudeCallsPerWeek;
        return refused ? decision with { Worker = codex, Model = null } : decision;
    }

    private static RouteDecision Rules(RouteRequest request, string reason, LeadUsage? usage) =>
        RuleRouter.Decide(request.Candidates, reason) with { Usage = usage };

    private static string Schema(IReadOnlyList<string> candidates) => JsonSerializer.Serialize(new
    {
        type = "object",
        additionalProperties = false,
        properties = new
        {
            question = new { type = "boolean" },
            worker = new { type = "string", @enum = candidates },
            model = new { type = "string", @enum = Models },
            effort = new { type = "string", @enum = Efforts },
            plan = new { type = "boolean" },
            confident = new { type = "boolean" },
            reason = new { type = "string" },
        },
        required = new[] { "question", "worker", "plan", "confident", "reason" },
    });

    public static string BuildPrompt(RouteRequest request)
    {
        var p = new StringBuilder();
        p.AppendLine("You route requests of a system that runs coding agents on a git repository.");
        p.AppendLine("Do NOT carry out the request and do not answer it. Only classify it, using the JSON schema.");
        p.AppendLine();
        p.AppendLine("question: true when the request only needs reading the repository and answering (check, verify, list,");
        p.AppendLine("explain, review, status, pending items, next steps). false only when it clearly asks to change files");
        p.AppendLine("(fix, implement, add, remove, rename, update). The request may be in any language.");
        p.AppendLine("confident: false when you doubt whether files must change. When in doubt, it is a question.");
        p.AppendLine();
        p.AppendLine("worker: the cheapest one able to do the work. Allowed values:");
        foreach (var candidate in request.Candidates)
        {
            var cost = candidate.ToLowerInvariant() switch
            {
                "dsh" => "cheap (pay per use). Default for questions and ordinary changes.",
                "codex" => "flat subscription. For harder changes.",
                "claude" => "expensive. Only for difficult or risky work.",
                _ => "another worker.",
            };
            p.AppendLine($"- {candidate}: {cost}");
        }
        p.AppendLine("model: only for claude; sonnet, or opus for the hardest work.");
        p.AppendLine("effort: only for claude and codex; low, medium or high.");
        p.AppendLine("plan: true only for a broad change with independent parts that can be done separately. Never for a");
        p.AppendLine("question or a small or single change.");
        p.AppendLine("reason: one short sentence, in the language of the request.");

        if (!string.IsNullOrWhiteSpace(request.PreviousPrompt))
        {
            p.AppendLine();
            p.AppendLine("The request continues an earlier one (context only):");
            p.AppendLine("<previous>");
            p.AppendLine(Clip(request.PreviousPrompt));
            p.AppendLine("</previous>");
        }

        p.AppendLine();
        p.AppendLine("Request to classify:");
        p.AppendLine("<request>");
        p.AppendLine(Clip(request.Prompt));
        p.AppendLine("</request>");
        return p.ToString();
    }

    private static string Clip(string text) =>
        text.Length > MaxPromptChars ? text[..MaxPromptChars] + "..." : text;

    private static bool Is(string worker, string name) => string.Equals(worker, name, StringComparison.OrdinalIgnoreCase);

    private static string? OneOf(string? value, string[] allowed) =>
        allowed.FirstOrDefault(a => string.Equals(a, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool? Bool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static string? Text(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
