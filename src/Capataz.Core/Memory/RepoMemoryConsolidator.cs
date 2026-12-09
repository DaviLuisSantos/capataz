using System.Text;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Memory;

/// <summary>
/// Turns what a finished job taught (repairs, blocking critic findings) into at most two repo memories, without an LLM:
/// a negative one (what failed) and a positive one (what fixed it). Running it again for the same job adds nothing.
/// </summary>
public sealed class RepoMemoryConsolidator(
    IEventStore store, IRepoMemoryStore memory, IOptions<CapatazOptions> options, TimeProvider time)
{
    private const int MaxFiles = 10;
    private const int MaxFindings = 2;
    private const int MaxMessageLength = 160;
    private const int MaxTextLength = 400;

    public async Task ConsolidateAsync(string jobId, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.Count == 0)
            return;

        var terminal = false;
        JobCreated? created = null;
        var scheduled = new List<SubtaskScheduled>();
        var committed = new List<(string? SubtaskId, string TaskId, IReadOnlyList<string> Files)>();
        var triggers = new Dictionary<(string Target, int Rung, int Attempt), string>();
        var repairs = new List<RepairFinished>();
        var blocking = new List<CriticFinding>();

        foreach (var e in events)
        {
            switch (e.Type)
            {
                case JobEventTypes.JobCreated:
                    created ??= e.GetPayload<JobCreated>();
                    break;
                case JobEventTypes.JobCompleted or JobEventTypes.JobFailed or JobEventTypes.JobCancelled:
                    terminal = true;
                    break;
                case JobEventTypes.JobResumed or JobEventTypes.PlanApproved:
                    terminal = false;
                    break;
                case JobEventTypes.SubtaskScheduled:
                    scheduled.Add(e.GetPayload<SubtaskScheduled>());
                    break;
                case EventTypes.ChangesCommitted:
                    committed.Add((e.SubtaskId, e.TaskId, e.GetPayload<ChangesCommitted>().Files));
                    break;
                case JobEventTypes.RepairStarted:
                    var started = e.GetPayload<RepairStarted>();
                    triggers[(started.Target, started.Rung, started.Attempt)] = started.Trigger;
                    break;
                case JobEventTypes.RepairFinished:
                    repairs.Add(e.GetPayload<RepairFinished>());
                    break;
                case JobEventTypes.CriticFinished:
                    var finished = e.GetPayload<CriticFinished>();
                    if (finished.Skipped is null && finished.Review?.Findings is { } findings)
                        blocking.AddRange(findings.Where(f =>
                            string.Equals(f.Severity, "blocking", StringComparison.OrdinalIgnoreCase)));
                    break;
            }
        }

        if (!terminal || created is null || (repairs.Count == 0 && blocking.Count == 0))
            return;
        var repoKey = ArmStatistics.RepoKey(created.RepoPath);
        if (repoKey.Length == 0)
            return;

        var now = time.GetUtcNow();
        var ttl = Math.Max(1, options.Value.Memory.TtlDays);
        var expires = now.AddDays(ttl);

        var items = new List<RepoMemoryItem>();

        // Negative: blocking critic findings first, else the failure that needed a repair.
        var negative = NegativeFromFindings(blocking) ?? NegativeFromRepairs(repairs, triggers, scheduled, committed);
        if (negative is { } n)
            items.Add(new RepoMemoryItem(repoKey, "negative", n.Text, n.Files, jobId, now, expires));

        // Positive: the first repair that worked.
        var fixedBy = repairs.FirstOrDefault(r => r.Succeeded);
        if (fixedBy is not null)
        {
            var files = FilesOfTarget(fixedBy.Target, scheduled, committed);
            if (files.Count == 0)
                files = Distinct(blocking.Select(f => f.File));
            var reason = triggers.TryGetValue((fixedBy.Target, fixedBy.Rung, fixedBy.Attempt), out var t) ? t : "falha";
            var text = $"{Prefix(files)}{reason} corrigido por {fixedBy.Worker}";
            items.Add(new RepoMemoryItem(repoKey, "positive", Cap(text, MaxTextLength), files, jobId, now, expires));
        }

        foreach (var item in items)
            await memory.AddAsync(item, ct).ConfigureAwait(false);
    }

    private static (string Text, IReadOnlyList<string> Files)? NegativeFromFindings(IReadOnlyList<CriticFinding> blocking)
    {
        if (blocking.Count == 0)
            return null;
        var picked = blocking
            .Select(f => (File: f.File?.Trim() ?? "", Message: Short(f.Message)))
            .Where(f => f.Message.Length > 0)
            .DistinctBy(f => (f.File, f.Message))
            .Take(MaxFindings)
            .ToList();
        if (picked.Count == 0)
            return null;
        var text = string.Join("; ", picked.Select(f => f.File.Length > 0 ? $"{f.File}: {f.Message}" : f.Message));
        return (Cap(text, MaxTextLength), Distinct(picked.Select(f => f.File)));
    }

    private static (string Text, IReadOnlyList<string> Files)? NegativeFromRepairs(
        IReadOnlyList<RepairFinished> repairs,
        IReadOnlyDictionary<(string Target, int Rung, int Attempt), string> triggers,
        IReadOnlyList<SubtaskScheduled> scheduled,
        IReadOnlyList<(string? SubtaskId, string TaskId, IReadOnlyList<string> Files)> committed)
    {
        if (repairs.Count == 0)
            return null;
        var first = repairs[0];
        var trigger = triggers.TryGetValue((first.Target, first.Rung, first.Attempt), out var t) ? t : "falha";
        var failure = repairs
            .Where(r => r.Target == first.Target && !r.Succeeded && !string.IsNullOrWhiteSpace(r.Reason))
            .Select(r => Short(r.Reason))
            .FirstOrDefault();
        var files = FilesOfTarget(first.Target, scheduled, committed);
        var text = $"{Prefix(files)}falha {trigger}" + (failure is null ? "" : $" ({failure})");
        return (Cap(text, MaxTextLength), files);
    }

    /// <summary>Files committed by the subtask a repair target ("subtask:{id}") points at; empty for the integration.</summary>
    private static IReadOnlyList<string> FilesOfTarget(
        string target,
        IReadOnlyList<SubtaskScheduled> scheduled,
        IReadOnlyList<(string? SubtaskId, string TaskId, IReadOnlyList<string> Files)> committed)
    {
        const string prefix = "subtask:";
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return [];
        var id = target[prefix.Length..];
        var taskIds = scheduled.Where(s => s.SubtaskId == id).Select(s => s.TaskId).ToHashSet(StringComparer.Ordinal);
        return Distinct(committed
            .Where(c => c.SubtaskId == id || taskIds.Contains(c.TaskId))
            .SelectMany(c => c.Files));
    }

    private static IReadOnlyList<string> Distinct(IEnumerable<string?> files) =>
        files.Select(f => f?.Trim() ?? "")
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxFiles)
            .ToList();

    private static string Prefix(IReadOnlyList<string> files) =>
        files.Count == 0 ? "" : string.Join(", ", files.Take(3)) + ": ";

    /// <summary>One line, whitespace collapsed, cut at a fixed length.</summary>
    private static string Short(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }
            if (space && sb.Length > 0)
                sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        return Cap(sb.ToString(), MaxMessageLength);
    }

    private static string Cap(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
}
