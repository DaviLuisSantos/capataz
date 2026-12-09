using System.Globalization;
using System.Text.Json;
using Capataz.Core.Events;

namespace Capataz.Cli;

/// <summary>Turns the durable events of a job (or single task) into one readable terminal line each.</summary>
public sealed class EventRenderer(TextWriter output)
{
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

    private static string? Describe(string type, JsonElement p)
    {
        switch (type)
        {
            case JobEventTypes.JobCreated:
                return $"job created (base {Str(p, "baseRef")})"
                    + (Decision(p) is { } decision ? $"\n{decision}" : "");
            case JobEventTypes.PlanRequested:
                return $"lead: planning (attempt {Int(p, "attempt")})";
            case JobEventTypes.PlanCreated:
                return DescribePlan(p);
            case JobEventTypes.PlanRejected:
                return $"plan rejected: {Str(p, "reason")}";
            case JobEventTypes.SubtaskScheduled:
                return $"scheduled on {Str(p, "worker")}";
            case JobEventTypes.SubtaskSkipped:
                return $"skipped: {Str(p, "reason")}";
            case EventTypes.WorkerStarted:
                return $"{Str(p, "worker")} started";
            case EventTypes.WorkerFinished:
                return $"worker finished (exit {Int(p, "exitCode")}{Cost(p, "estimatedCostUsd")}, {Duration(Long(p, "durationMs"))}{(Bool(p, "timedOut") ? ", timed out" : "")})";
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
                return $"repair rung {Int(p, "rung")} {(Bool(p, "succeeded") ? "succeeded" : "failed")}{Cost(p, "costUsd")}";
            case JobEventTypes.EscalationStarted:
                return $"escalating {Str(p, "target")} to rung {Int(p, "toRung")} ({Str(p, "worker")})";
            case JobEventTypes.BudgetWarning:
                return $"budget warning ({Str(p, "kind")}): {Dec(p, "used")} of {Dec(p, "limit")} ({Frac(p)}%)";
            case JobEventTypes.BudgetBlocked:
                return $"budget blocked ({Str(p, "kind")}): {Str(p, "action")}"
                    + (Str(p, "fromWorker") is { Length: > 0 } source ? $" {source} -> {Str(p, "toWorker")}" : "");
            case JobEventTypes.RaceStarted:
                return $"race started: {string.Join(", ", Items(p, "contestants").Select(c => $"{Str(c, "worker")} ({Str(c, "family")})"))}";
            case JobEventTypes.RaceFinished:
                return (Str(p, "winner") is { Length: > 0 } winner
                    ? $"race finished: winner {winner}"
                    : "race finished: no winner")
                    + (Str(p, "reason") is { Length: > 0 } why ? $" ({why})" : "");
            case JobEventTypes.JobRepro:
                return $"repro check: {Str(p, "outcome")}"
                    + (Str(p, "message") is { Length: > 0 } msg ? $" - {msg.ReplaceLineEndings(" ")}" : "");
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
        lines.Add($"plan created: {subtasks.GetArrayLength()} subtask(s)");
        foreach (var s in subtasks.EnumerateArray())
        {
            var deps = Strings(s, "dependsOn");
            lines.Add($"  {Str(s, "id")} [{Str(s, "worker")}] {Str(s, "title")}"
                + (deps.Count > 0 ? $" (after {string.Join(", ", deps)})" : ""));
        }
        return string.Join('\n', lines);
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
