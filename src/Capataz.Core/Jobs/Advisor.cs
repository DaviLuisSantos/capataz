using System.Globalization;
using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public enum AdvisorStatus { Ok, Disabled, EmptyQuestion, JobNotFound, SubtaskNotFound, JobFinished, Refused, Failed }

/// <param name="Detail">Why the call was refused or failed.</param>
public sealed record AdvisorResult(
    AdvisorStatus Status, string? Answer = null, string? Detail = null, string? Model = null,
    TokenUsage? Tokens = null, decimal? CostUsd = null, long DurationMs = 0);

/// <summary>
/// `capataz_ask_advisor`: a running worker asks Claude Opus for advice in one read-only turn (plan mode, no edit tools,
/// `--max-budget-usd` capped), on the Claude subscription. The call counts against the Claude call budget and its
/// cost and tokens are recorded as an advisor.answered event of the job, scoped to the subtask that asked. A call refused
/// for an expired login also opens the circuit of "claude".
/// </summary>
public sealed class AdvisorService(
    IEventStore store,
    IOptions<CapatazOptions> options,
    IBudgetGuard budget,
    RateLimitTelemetry telemetry,
    IWorkerHealth health,
    DataPaths paths)
{
    public const string RefusedByBudget = "budget";
    private const int MaxQuestionChars = 8000;
    private const int MaxJobPromptChars = 4000;

    public async Task<AdvisorResult> AskAsync(string jobId, string subtaskId, string? question, CancellationToken ct)
    {
        var o = options.Value.Advisor;
        if (!o.Enabled)
            return new AdvisorResult(AdvisorStatus.Disabled, Detail: "The advisor is disabled (Capataz:Advisor:Enabled).");
        if (string.IsNullOrWhiteSpace(question))
            return new AdvisorResult(AdvisorStatus.EmptyQuestion, Detail: "A question is required.");

        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.Count == 0 || events[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted))
            return new AdvisorResult(AdvisorStatus.JobNotFound, Detail: $"Job '{jobId}' was not found.");
        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        var subtask = state.Subtasks.FirstOrDefault(s => string.Equals(s.Id, subtaskId, StringComparison.Ordinal));
        if (subtask is null)
            return new AdvisorResult(AdvisorStatus.SubtaskNotFound, Detail: $"Job '{jobId}' has no subtask '{subtaskId}'.");
        if (state.IsTerminal)
            return new AdvisorResult(AdvisorStatus.JobFinished, Detail: $"Job '{jobId}' is finished.");

        using var privacy = Privacy.DataScope.Enter(options.Value, state.RepoPath, sent => store.AppendAsync(
            jobId, JobEventTypes.DataSent, sent, new EventScope(jobId, subtaskId), CancellationToken.None));
        if (Privacy.DataScope.Refusal("claude", o.Model) is { } refusal)
            return new AdvisorResult(AdvisorStatus.Refused, Detail: refusal);

        if (budget is not null)
        {
            var check = await budget.CheckClaudeCallAsync(jobId, false, ct).ConfigureAwait(false);
            if (check.Action == BudgetAction.Refuse)
                return new AdvisorResult(AdvisorStatus.Refused, Detail: check.Reason ?? "Claude call refused by the budget.");
        }

        var exe = ExecutableResolver.Resolve(o.Executable);
        if (exe is null)
            return new AdvisorResult(AdvisorStatus.Failed, Detail: $"Advisor executable '{o.Executable}' was not found on PATH.", Model: o.Model);

        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan",
            "--disallowedTools", "Edit,Write,NotebookEdit,Bash",
            "--no-session-persistence",
            "--model", o.Model,
        };
        if (o.MaxTurns > 0) { args.Add("--max-turns"); args.Add(o.MaxTurns.ToString(CultureInfo.InvariantCulture)); }
        if (o.MaxBudgetUsd is { } cap && cap > 0) { args.Add("--max-budget-usd"); args.Add(cap.ToString(CultureInfo.InvariantCulture)); }

        // The subtask's worktree shows the work in progress; it is temporary, so the job's repository is the fallback.
        var worktree = subtask.TaskId is { Length: > 0 } taskId && Directory.Exists(paths.TaskWorktree(taskId))
            ? paths.TaskWorktree(taskId)
            : null;
        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = RealPath.Resolve(worktree ?? state.RepoPath),
            StandardInput = BuildPrompt(state, subtask, question, worktree is not null),
            Environment = ClaudeEnvironment.Overrides(),
        };

        if (await Privacy.DataScope.PassAsync(options.Value, "claude", o.Model).ConfigureAwait(false) is { } kept)
            return new AdvisorResult(AdvisorStatus.Refused, Detail: kept);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var call = telemetry?.BeginCall("claude");
        var run = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                (line.Stream == OutputStream.StdOut ? stdout : stderr).AppendLine(line.Text);
                if (line.Stream == OutputStream.StdOut) ClaudeWorker.ReportRateLimit(call, line.Text);
                return ValueTask.CompletedTask;
            },
            TimeSpan.FromSeconds(o.TimeoutSeconds),
            ct).ConfigureAwait(false);

        var ms = (long)run.Duration.TotalMilliseconds;
        var parsed = run.Cancelled ? new Parsed(null, "The advisor call was cancelled.", null, null, null, ms)
            : run.TimedOut ? new Parsed(null, $"The advisor timed out after {o.TimeoutSeconds}s.", null, null, null, ms)
            : Parse(stdout.ToString(), run.ExitCode, stderr.ToString(), ms);
        var model = parsed.Model ?? o.Model;
        if (parsed.LoginNotice is { } notice)
            health.RecordFailure("claude", $"advisor: {notice}");

        // The call ran, so it is recorded (and counts as a Claude call) even when it gave no answer.
        await store.AppendAsync(jobId, JobEventTypes.AdvisorAnswered,
            new AdvisorAnswered(subtaskId, Clip(question, MaxQuestionChars), parsed.Answer, parsed.Error, model, parsed.Tokens,
                parsed.CostUsd, parsed.DurationMs, call?.Delta),
            new EventScope(jobId, subtaskId), CancellationToken.None).ConfigureAwait(false);

        return parsed.Answer is { } answer
            ? new AdvisorResult(AdvisorStatus.Ok, answer, null, model, parsed.Tokens, parsed.CostUsd, parsed.DurationMs)
            : new AdvisorResult(AdvisorStatus.Failed, null, parsed.Error, model, parsed.Tokens, parsed.CostUsd, parsed.DurationMs);
    }

    /// <param name="LoginNotice">What the CLI said when the call failed for lack of a valid login.</param>
    private sealed record Parsed(
        string? Answer, string? Error, string? Model, TokenUsage? Tokens, decimal? CostUsd, long DurationMs,
        string? LoginNotice = null);

    private static string? LoginNoticeOf(string said) =>
        WorkerFailures.SaysLoginExpired(said) ? Clip(said.Trim(), 1000) : null;

    private static Parsed Parse(string output, int exitCode, string stderr, long wallMs)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(ClaudeWorker.ExtractResultJson(output));
        }
        catch (JsonException)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? output : stderr;
            return new Parsed(null, $"Advisor output was not JSON (exit {exitCode}): {Clip(detail.Trim(), 1000)}", null, null, null, wallMs,
                LoginNoticeOf(detail));
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new Parsed(null, "Advisor output was not a JSON object.", null, null, null, wallMs);

            TokenUsage? tokens = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object ? ClaudeWorker.Tokens(u) : null;
            decimal? cost = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDecimal() : null;
            string? model = root.TryGetProperty("modelUsage", out var mu) && mu.ValueKind == JsonValueKind.Object
                ? mu.EnumerateObject().Select(p => p.Name).FirstOrDefault() : null;
            var duration = root.TryGetProperty("duration_ms", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt64(out var dm) ? dm : wallMs;

            var text = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var subtype = root.TryGetProperty("subtype", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
            var isError = root.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;

            if (subtype == "error_max_budget_usd")
                return new Parsed(null, "The advisor hit its budget cap (Capataz:Advisor:MaxBudgetUsd) before answering.", model, tokens, cost, duration);
            if (subtype == "error_max_turns")
                return new Parsed(null, "The advisor hit max turns before answering.", model, tokens, cost, duration);
            if (isError || exitCode != 0)
                return new Parsed(null, $"Advisor failed (exit {exitCode}): {Clip((text ?? stderr).Trim(), 1000)}", model, tokens, cost, duration,
                    LoginNoticeOf(text ?? stderr));
            if (string.IsNullOrWhiteSpace(text))
                return new Parsed(null, "The advisor gave an empty answer.", model, tokens, cost, duration);
            return new Parsed(text.Trim(), null, model, tokens, cost, duration);
        }
    }

    private static string BuildPrompt(JobState job, SubtaskState subtask, string question, bool inWorktree)
    {
        var p = new StringBuilder();
        p.AppendLine("You are an advisor for a coding agent working on a subtask of a larger job. Answer ONE question with concrete,");
        p.AppendLine("actionable advice. You are read-only: you may read the repository, but never edit files or run commands.");
        p.AppendLine("Be concise. Do not ask questions back: if something is ambiguous, state your assumption.");
        p.AppendLine(inWorktree
            ? "Your working directory is the subtask's worktree: it shows the agent's changes in progress."
            : "Your working directory is the job's repository: the agent's changes are not in it.");
        p.AppendLine();
        p.AppendLine("Job request (context only):");
        p.AppendLine("<job>");
        p.AppendLine(Clip(job.Prompt, MaxJobPromptChars));
        p.AppendLine("</job>");
        p.AppendLine($"Subtask {subtask.Id}: {subtask.Title}");
        if (!string.IsNullOrWhiteSpace(subtask.Branch))
            p.AppendLine($"Its branch: {subtask.Branch}");
        p.AppendLine();
        p.AppendLine("Question from the worker:");
        p.AppendLine("<question>");
        p.AppendLine(Clip(question, MaxQuestionChars));
        p.AppendLine("</question>");
        return p.ToString();
    }

    private static string Clip(string s, int max) => s.Length > max ? s[..max] + "..." : s;
}
