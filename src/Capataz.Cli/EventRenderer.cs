using System.Globalization;
using System.Text.Json;
using Capataz.Core.Events;

namespace Capataz.Cli;

/// <summary>Turns the durable events of a job (or single task) into one readable terminal line each.</summary>
public sealed class EventRenderer(TextWriter output)
{
    /// <summary>
    /// Event types the terminal deliberately shows nothing for: streamed output (too noisy, or handled by
    /// <see cref="LiveRenderer"/>) and the quota readings of the "quota" stream. Every other type has its own line in
    /// <see cref="Describe"/>; a test fails when a new type gets neither.
    /// </summary>
    public static readonly IReadOnlySet<string> Silent = new HashSet<string>(StringComparer.Ordinal)
    {
        EventTypes.QuotaRead,
        EventTypes.FreeQuotaUsage,
        EventTypes.WorkerOutput,
        EventTypes.VerifyOutput,
        EventTypes.WorkerActivity,
        EventTypes.AnswerDelta,
        EventTypes.ToolCall,
        // A diagnostic record of the route selector in shadow; it is not a step of the job.
        Capataz.Core.Routing.EventStoreRouteShadowSink.EventType,
    };

    /// <summary>Writes one line (or a few, for a plan) per durable frame; live worker output is skipped.</summary>
    public void Render(SseFrame frame)
    {
        var root = frame.Data;
        // Live worker output has no payload (it carries "data") and is far too noisy for the terminal.
        if (!root.TryGetProperty("payload", out var p))
            return;

        var prefix = root.TryGetProperty("subtaskId", out var sid) && sid.ValueKind == JsonValueKind.String
            ? $"[{sid.GetString()}] " : "";
        var line = Describe(frame.Event, p);
        if (line is null) return;
        foreach (var l in line.Split('\n'))
            output.WriteLine($"{prefix}{l}");
    }

    /// <summary>The line(s) for one event; null for a <see cref="Silent"/> type; the raw type for one this CLI does not know.</summary>
    public static string? Describe(string type, JsonElement p)
    {
        if (Silent.Contains(type))
            return null;
        switch (type)
        {
            case EventTypes.TaskCreated:
                return $"task created on {Str(p, "worker")}"
                    + (Str(p, "title") is { Length: > 0 } taskTitle ? $": {taskTitle.ReplaceLineEndings(" ")}" : "");
            case EventTypes.WorktreeCreated:
                return $"worktree ready on {Str(p, "branch")}"
                    + (Count(p, "mergedBranches") > 0 ? $" (merged {string.Join(", ", Strings(p, "mergedBranches"))})" : "");
            case EventTypes.WorktreeSetup:
                return Bool(p, "succeeded")
                    ? $"worktree setup done ({Count(p, "copiedFiles")} file(s) copied{(Count(p, "directories") > 0 ? $", {Count(p, "directories")} dir(s) cloned/copied" : "")}, {Duration(Long(p, "durationMs"))})"
                    : $"worktree setup failed: {Str(p, "error").ReplaceLineEndings(" ")}";
            case EventTypes.DependenciesSynced:
                return Bool(p, "succeeded")
                    ? $"dependencies synced in {Str(p, "directory")} ({Str(p, "command")})"
                    : $"dependency sync failed in {Str(p, "directory")} (exit {Int(p, "exitCode")}{(Bool(p, "timedOut") ? ", timed out" : "")})";
            case EventTypes.TestsGuarded:
                return Count(p, "findings") > 0
                    ? $"test guard: {string.Join("; ", Strings(p, "findings"))}"
                    : $"test guard: restored {string.Join(", ", Strings(p, "restored"))}";
            case JobEventTypes.JobCreated:
                return $"job created (base {Str(p, "baseRef")})"
                    + (Decision(p) is { } decision ? $"\n{decision}" : "");
            case JobEventTypes.PlanRequested:
                return $"lead: planning (attempt {Int(p, "attempt")})";
            case JobEventTypes.PlanCreated:
                return DescribePlan(p);
            case JobEventTypes.PlanRejected:
                return $"plan rejected: {Str(p, "reason")}";
            case JobEventTypes.PlanEarlyDispatched:
                return $"started {(p.ValueKind == JsonValueKind.Object && p.TryGetProperty("subtask", out var early) ? Str(early, "id") : "")} early, {Long(p, "elapsedMs")} ms into the plan";
            case JobEventTypes.PlanEarlyDiscarded:
                return $"discarded early subtask {Str(p, "subtaskId")} ({Str(p, "reason")})";
            case JobEventTypes.PlanReplan:
                return $"lead ran out of turns (attempt {Int(p, "attempt")}); asking for the plan without more exploration";
            case JobEventTypes.SubtaskScheduled:
                return $"scheduled on {Str(p, "worker")}";
            case JobEventTypes.SubtaskSkipped:
                return $"skipped: {Str(p, "reason")}";
            case EventTypes.WorkerStarted:
                return $"{Str(p, "worker")} started";
            case EventTypes.WorkerFinished:
                return $"worker finished (exit {Int(p, "exitCode")}{Cost(p, "estimatedCostUsd")}, {Duration(Long(p, "durationMs"))}"
                    + (Bool(p, "timedOut") ? ", timed out" : "")
                    + (Bool(p, "stepLimitHit") ? ", step limit" : "")
                    + QuotaMove(p) + ")";
            case EventTypes.ChangesCommitted:
                return $"{Count(p, "files")} file(s) changed";
            case EventTypes.VerifyStarted:
                return "verifying";
            case EventTypes.VerifyFinished:
                return Bool(p, "passed") ? "tests passed" : $"tests failed (exit {Int(p, "exitCode")}{(Bool(p, "timedOut") ? ", timed out" : "")})";
            case EventTypes.TaskCompleted:
                return (Bool(p, "approved") ? "done: approved" : "done: rejected")
                    + (Str(p, "partial") is { Length: > 0 } left ? $" (partial: {left.ReplaceLineEndings(" ")})" : "");
            case EventTypes.TaskFailed:
                return $"failed: {Str(p, "reason")}";
            case EventTypes.TaskCancelled:
                return $"cancelled: {Str(p, "reason")}";
            case EventTypes.TrajectoryEscalated:
                return $"escalating early: {Str(p, "reason")}";
            case JobEventTypes.IntegrationStarted:
                return $"integrating {Count(p, "branches")} branch(es) into {Str(p, "branch")}";
            case JobEventTypes.IntegrationMerged:
                return $"integration merged ({Short(Str(p, "commit"))})";
            case JobEventTypes.IntegrationConflict:
                return $"integration conflict in: {string.Join(", ", Strings(p, "conflictFiles"))}";
            case JobEventTypes.JobVerifyStarted:
                return $"verifying integration: {Str(p, "command")}";
            case JobEventTypes.JobVerifyFinished:
                return Bool(p, "passed") ? "integration tests passed" : $"integration tests failed (exit {Int(p, "exitCode")})";
            case JobEventTypes.RepairStarted:
                return $"repair rung {Int(p, "rung")} attempt {Int(p, "attempt")} on {Str(p, "target")} with {Str(p, "worker")} ({Str(p, "trigger")})";
            case JobEventTypes.RepairFinished:
                return $"repair rung {Int(p, "rung")} {(Bool(p, "succeeded") ? "succeeded" : "failed")}{Cost(p, "costUsd")}"
                    + (!Bool(p, "succeeded") && Str(p, "reason") is { Length: > 0 } repairWhy ? $": {Clip(repairWhy)}" : "");
            case JobEventTypes.EscalationStarted:
                return $"escalating {Str(p, "target")} from rung {Int(p, "fromRung")} to rung {Int(p, "toRung")} ({Str(p, "worker")})";
            case JobEventTypes.BudgetWarning:
                return $"budget warning ({Str(p, "kind")}): {Dec(p, "used")} of {Dec(p, "limit")} ({Frac(p)}%)";
            case JobEventTypes.BudgetBlocked:
                return $"budget blocked ({Str(p, "kind")}): {Str(p, "action")}"
                    + (Str(p, "fromWorker") is { Length: > 0 } source ? $" {source} -> {Str(p, "toWorker")}" : "");
            case JobEventTypes.RaceStarted:
                return $"race started: {string.Join(", ", Items(p, "contestants").Select(c => $"{Str(c, "worker")} ({Str(c, "family")})"))}";
            case JobEventTypes.DuelRecorded:
                return $"duel: {Str(p, "winner")} beat {Str(p, "loser")}";
            case JobEventTypes.RaceFinished:
                return (Str(p, "winner") is { Length: > 0 } winner
                    ? $"race finished: winner {winner}"
                    : "race finished: no winner")
                    + (Str(p, "reason") is { Length: > 0 } why ? $" ({why})" : "")
                    + (Str(p, "layer") is { Length: > 0 } layer ? $" [layer: {layer}]" : "");
            case JobEventTypes.ScoutFinished:
                var scoutRole = Str(p, "subtaskId") == Capataz.Core.Jobs.Scout.ExplorerSubtaskId ? "explorer" : "scout";
                return Bool(p, "ok")
                    ? $"{scoutRole} {Str(p, "worker")}: {Int(p, "files")} file(s){Cost(p, "costUsd")}, {Duration(Long(p, "durationMs"))}"
                    : $"{scoutRole} {Str(p, "worker")} failed{(Str(p, "reason") is { Length: > 0 } scoutWhy ? $": {scoutWhy.ReplaceLineEndings(" ")}" : "")}";
            case JobEventTypes.WaveReviewed:
                return $"wave review{(Str(p, "critic") is { Length: > 0 } waveCritic ? $" ({waveCritic})" : "")}: {Int(p, "blocking")} blocking"
                    + (Bool(p, "repaired") ? ", repaired" : "")
                    + (Str(p, "reason") is { Length: > 0 } waveWhy ? $" - {waveWhy.ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.WaveVerified:
                return $"wave {Int(p, "wave")} check [{string.Join(", ", Strings(p, "subtasks"))}]: "
                    + (Str(p, "skipped") is { Length: > 0 } waveSkipped
                        ? $"skipped ({waveSkipped.ReplaceLineEndings(" ")})"
                        : Bool(p, "passed") ? "passed" : Bool(p, "timedOut") ? "timed out" : $"failed (exit {Int(p, "exitCode")})");
            case JobEventTypes.JobRepro:
                return $"repro check: {Str(p, "outcome")}"
                    + (Str(p, "message") is { Length: > 0 } msg ? $" - {msg.ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.JobAccepted:
                return "job accepted: preparing";
            case JobEventTypes.JobDeferred:
                return Str(p, "reason") switch
                {
                    "busy" => "job deferred: waiting for the running work to finish",
                    "no_idle_quota" => "job deferred: waiting for idle quota",
                    var other => $"job deferred ({other})",
                };
            case JobEventTypes.JobAdmitted:
                return $"job admitted after {Duration(Long(p, "waitedSeconds") * 1000)} ({Str(p, "reason")})";
            case JobEventTypes.JobEscalated:
                return $"job escalated to {Str(p, "newJobId")}: {Str(p, "reason")}";
            case JobEventTypes.JobResumed:
                return $"job resumed (kept {Count(p, "reusedSubtasks")} subtask(s))";
            case JobEventTypes.JobSyncStarted:
                return "syncing with the base";
            case JobEventTypes.JobSynced:
                return $"synced with {Str(p, "baseRef")} ({Short(Str(p, "integrationCommit"))})"
                    + (Bool(p, "repaired") ? ", repaired" : "")
                    + (Bool(p, "verified") ? ", verified" : "")
                    + (Str(p, "reason") is { Length: > 0 } syncReason ? $" - {syncReason.ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.JobAutoMerge:
                return $"auto merge: {Str(p, "status")}"
                    + (Str(p, "branch") is { Length: > 0 } mergeBranch ? $" ({mergeBranch})" : "")
                    + (Str(p, "message") is { Length: > 0 } mergeMsg ? $" - {mergeMsg.ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.JobMerged:
                return $"merged{(Str(p, "commit") is { Length: > 0 } mergedCommit ? $" ({Short(mergedCommit)})" : "")}"
                    + (Str(p, "source") is { Length: > 0 } mergedBy ? $" via {mergedBy}" : "");
            case JobEventTypes.JobDiscarded:
                return Count(p, "deleted") == 0
                    ? "discarded: nothing to delete"
                    : $"discarded: {string.Join(", ", Strings(p, "deleted"))}";
            case JobEventTypes.JobReviewed:
                return $"reviewed: {Str(p, "verdict")}{(Str(p, "note") is { Length: > 0 } reviewNote ? $" - {reviewNote.ReplaceLineEndings(" ")}" : "")}";
            case JobEventTypes.AdvisorAnswered:
                return $"advisor asked by {Str(p, "subtaskId")}: " + (Str(p, "answer") is { Length: > 0 } ? "answered" : $"no answer - {Str(p, "error")}");
            case JobEventTypes.ApprovalRequested:
                return $"waiting for your approval in the Web UI: {Str(p, "server")} / {Str(p, "tool")}";
            case JobEventTypes.ApprovalDecided:
                return $"{(Bool(p, "allowed") ? "approved" : "refused")}: {Str(p, "server")} / {Str(p, "tool")}";
            case JobEventTypes.McpSkipped:
                return $"MCP servers not given to {Str(p, "worker")}: {string.Join(", ", Strings(p, "servers"))}";
            case JobEventTypes.SubtaskSteered:
                return $"correction sent to {Str(p, "subtaskId")}" + (Str(p, "method") switch
                {
                    "turn_interrupt" => " (turn interrupted)",
                    "session_cancel" => " (prompt cancelled)",
                    "restart" => " (worker restarted)",
                    { Length: > 0 } other => $" ({other})",
                    _ => "",
                }) + (Str(p, "text") is { Length: > 0 } steerText ? $": {Clip(steerText.ReplaceLineEndings(" "))}" : "");
            case JobEventTypes.SubtaskClaimed:
                return $"subtask claimed by {Str(p, "worker")}";
            case JobEventTypes.SubtaskProgress:
                return $"subtask progress: {Str(p, "message")}";
            case JobEventTypes.SubtaskCompleted:
                return $"subtask completed: {Str(p, "summary")}";
            case JobEventTypes.SubtaskFailed:
                return $"subtask failed: {Str(p, "reason")}";
            case JobEventTypes.PlanApproved:
                return DescribeApproval(p);
            case JobEventTypes.CriticStarted:
                return $"critic reviewing with {Str(p, "provider")}{(Str(p, "model") is { Length: > 0 } cm ? $" ({cm})" : "")}";
            case JobEventTypes.CriticFinished:
                return DescribeCritic(p);
            case JobEventTypes.JobCompleted:
                return Bool(p, "planOnly") ? "plan ready" : "job completed";
            case JobEventTypes.JobFailed:
                return $"job failed: {Str(p, "reason")}";
            case JobEventTypes.JobCancelled:
                return $"job cancelled: {Str(p, "reason")}";
            default:
                return type;
        }
    }

    /// <summary>The decision line of a <c>job.created</c> payload; null when it carries no decision.</summary>
    public static string? Decision(JsonElement p) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty("decision", out var d) && d.ValueKind == JsonValueKind.Object
            ? Reports.DecisionLine(Bool(d, "question"), Str(d, "worker"), Str(d, "model"), Str(d, "effort"), Bool(d, "plan"), Str(d, "source"))
            : null;

    private static string DescribePlan(JsonElement p)
    {
        var lines = new List<string>();
        if (!p.TryGetProperty("plan", out var plan) || !plan.TryGetProperty("subtasks", out var subtasks)
            || subtasks.ValueKind != JsonValueKind.Array)
            return "plan created";
        var reused = p.TryGetProperty("reusedFrom", out var from) && from.ValueKind == JsonValueKind.String
            ? $" (reused from job {from.GetString()}, no lead call)"
            : "";
        lines.Add($"plan created: {subtasks.GetArrayLength()} subtask(s){reused}");
        foreach (var s in subtasks.EnumerateArray())
        {
            var deps = Strings(s, "dependsOn");
            lines.Add($"  {Str(s, "id")} [{Str(s, "worker")}] {Str(s, "title")}"
                + (deps.Count > 0 ? $" (after {string.Join(", ", deps)})" : ""));
        }
        return string.Join('\n', lines);
    }

    private static string DescribeApproval(JsonElement p)
    {
        var line = "plan approved";
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("workers", out var workers) && workers.ValueKind == JsonValueKind.Object)
        {
            var swaps = workers.EnumerateObject()
                .Where(w => w.Value.ValueKind == JsonValueKind.String)
                .Select(w => $"{w.Name}={w.Value.GetString()}").ToList();
            if (swaps.Count > 0)
                line += $" (workers: {string.Join(", ", swaps)})";
        }
        return line;
    }

    private static string DescribeCritic(JsonElement p)
    {
        if (Str(p, "skipped") is { Length: > 0 } skipped)
            return $"critic skipped: {skipped.ReplaceLineEndings(" ")}";
        if (!p.TryGetProperty("review", out var review) || review.ValueKind != JsonValueKind.Object)
            return "critic finished";
        var findings = Items(review, "findings");
        var line = Bool(review, "approved") ? "critic approved" : "critic requested changes";
        if (findings.Count > 0)
            line += $" ({findings.Count} finding(s))";
        if (Str(review, "summary") is { Length: > 0 } summary)
            line += $": {summary.ReplaceLineEndings(" ")}";
        foreach (var f in findings)
            line += $"\n  [{Str(f, "severity")}] {Str(f, "file")}: {Str(f, "message").ReplaceLineEndings(" ")}";
        return line;
    }

    /// <summary>", 5h 41%->43%" from a worker's quota delta; empty without one.</summary>
    private static string QuotaMove(JsonElement p)
    {
        if (!p.TryGetProperty("quota", out var q) || q.ValueKind != JsonValueKind.Object
            || !q.TryGetProperty("fiveHourAfter", out var after) || after.ValueKind != JsonValueKind.Number)
            return "";
        var before = q.TryGetProperty("fiveHourBefore", out var b) && b.ValueKind == JsonValueKind.Number
            ? Percent(b.GetDouble()) + "->" : "";
        return $", 5h {before}{Percent(after.GetDouble())}";
    }

    /// <summary>Utilization as a percentage; the provider reports a fraction (0..1).</summary>
    private static string Percent(double fraction) =>
        (fraction * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    private static string Clip(string text)
    {
        text = text.ReplaceLineEndings(" ");
        return text.Length <= 160 ? text : text[..157] + "...";
    }

    private static string Short(string sha) => sha.Length > 10 ? sha[..10] : sha;

    public static string Duration(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalMinutes >= 1
            ? $"{(int)t.TotalMinutes}m{t.Seconds:00}s"
            : $"{t.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)}s";
    }

    public static string Usd(decimal value) =>
        "$" + value.ToString("0.0000", CultureInfo.InvariantCulture);

    private static string Cost(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)
            ? $", {Usd(d)}" : "";

    private static string Str(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static int Int(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private static long Long(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static string Dec(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)
            ? d.ToString("0.##", CultureInfo.InvariantCulture) : "?";

    private static string Frac(JsonElement p) =>
        p.TryGetProperty("fraction", out var v) && v.ValueKind == JsonValueKind.Number
            ? (v.GetDouble() * 100).ToString("0", CultureInfo.InvariantCulture) : "?";

    private static bool Bool(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static int Count(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0;

    private static List<JsonElement> Items(JsonElement p, string name)
    {
        var list = new List<JsonElement>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object) list.Add(item);
        return list;
    }

    private static List<string> Strings(JsonElement p, string name)
    {
        var list = new List<string>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) list.Add(item.GetString() ?? "");
        return list;
    }
}
