using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Capataz.Core.Stats;
using Capataz.Core.Workers;

namespace Capataz.Core.Memory;

/// <summary>
/// Sums up the events of a finished job as a <see cref="JobEpisode"/>. Every free text goes through
/// <see cref="SecretMask"/>.
/// </summary>
public static partial class JobEpisodeBuilder
{
    private const int MaxRequestLength = 500;
    private const int MaxDetailLength = 2000;
    private const int MaxLineLength = 300;
    private const int MaxOutputLines = 5;

    /// <summary>
    /// The episode of the job whose events these are, in order; null when the job has not finished, is a chat or has no
    /// repository.
    /// </summary>
    public static JobEpisode? Build(IReadOnlyList<TaskEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        TaskEvent? createdEvent = null;
        JobCreated? created = null;
        string? outcome = null;
        DateTimeOffset finishedAt = default;
        var discarded = false;
        bool? testPassed = null;
        string? lastCommit = null;
        string? integrationCommit = null;
        var files = new List<string>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var triggers = new Dictionary<(string Target, int Rung, int Attempt), string>();
        var repairs = new List<string>();
        var failures = new List<string>();
        var fixes = new List<string>();

        foreach (var e in events)
        {
            switch (e.Type)
            {
                case JobEventTypes.JobCreated when created is null:
                    createdEvent = e;
                    created = e.GetPayload<JobCreated>();
                    break;
                case JobEventTypes.JobCompleted:
                    outcome = "completed";
                    finishedAt = e.OccurredAt;
                    integrationCommit = e.GetPayload<JobCompleted>().IntegrationCommit ?? integrationCommit;
                    break;
                case JobEventTypes.JobFailed:
                    outcome = "failed";
                    finishedAt = e.OccurredAt;
                    failures.Add(Line(e.GetPayload<JobFailed>().Reason));
                    break;
                case JobEventTypes.JobCancelled:
                    outcome = "cancelled";
                    finishedAt = e.OccurredAt;
                    failures.Add(Line(e.GetPayload<JobCancelled>().Reason));
                    break;
                case JobEventTypes.JobResumed or JobEventTypes.PlanApproved:
                    outcome = null;
                    break;
                case JobEventTypes.JobDiscarded:
                    discarded = true;
                    break;
                case JobEventTypes.JobSynced:
                    integrationCommit = e.GetPayload<JobSynced>().IntegrationCommit;
                    break;
                case EventTypes.ChangesCommitted:
                    var changes = e.GetPayload<ChangesCommitted>();
                    lastCommit = changes.Commit;
                    files.AddRange(changes.Files.Where(f => !string.IsNullOrWhiteSpace(f) && seenFiles.Add(f)));
                    break;
                case EventTypes.TaskFailed:
                    failures.Add(Line(e.GetPayload<TaskFailed>().Reason));
                    break;
                case JobEventTypes.JobVerifyFinished:
                    var verify = e.GetPayload<JobVerifyFinished>();
                    testPassed = verify.Passed;
                    if (!verify.Passed)
                        failures.Add(Line($"teste falhou (saída {verify.ExitCode}): "
                            + string.Join(" | ", verify.OutputTail.TakeLast(MaxOutputLines))));
                    break;
                case JobEventTypes.RepairStarted:
                    var started = e.GetPayload<RepairStarted>();
                    triggers[(started.Target, started.Rung, started.Attempt)] = started.Trigger;
                    break;
                case JobEventTypes.RepairFinished:
                    var repair = e.GetPayload<RepairFinished>();
                    var trigger = triggers.GetValueOrDefault((repair.Target, repair.Rung, repair.Attempt), "falha");
                    var line = Line($"{repair.Target}: {trigger}, rung {repair.Rung} ({repair.Worker}) "
                        + (repair.Succeeded ? "ok" : "falhou")
                        + (string.IsNullOrWhiteSpace(repair.Reason) ? "" : $" - {repair.Reason}"));
                    repairs.Add(line);
                    (repair.Succeeded ? fixes : failures).Add(line);
                    break;
                case JobEventTypes.RepairUndone:
                    for (var left = e.GetPayload<RepairUndone>().Repairs; left > 0; left--)
                    {
                        var last = fixes.FindLastIndex(f => f.StartsWith("integration: ", StringComparison.Ordinal));
                        if (last < 0)
                            break;
                        failures.Add(Line($"{fixes[last]} - desfeito"));
                        fixes.RemoveAt(last);
                    }
                    break;
            }
        }

        if (discarded)
        {
            outcome = "discarded";
            if (finishedAt == default)
                finishedAt = events[^1].OccurredAt;
        }

        if (created is null || createdEvent is null || outcome is null || created.Chat)
            return null;
        var repoKey = ArmStatistics.RepoKey(created.RepoPath);
        if (repoKey.Length == 0)
            return null;

        var commit = integrationCommit ?? lastCommit ?? created.BaseCommit;
        return new JobEpisode(
            createdEvent.JobId ?? createdEvent.TaskId,
            repoKey,
            created.WorkspaceId,
            Cap(Masked(created.Prompt).Trim(), MaxRequestLength),
            files,
            outcome,
            testPassed,
            repairs,
            Detail(failures, fixes),
            string.IsNullOrWhiteSpace(commit) ? null : commit,
            finishedAt);
    }

    private static string? Detail(IReadOnlyList<string> failures, IReadOnlyList<string> fixes)
    {
        // The fixes come first: a long list of failures must not push them past the cap.
        var sections = new List<string>();
        var resolved = fixes.Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (resolved.Count > 0)
            sections.Add("Resolveu:\n" + string.Join('\n', resolved));
        var failed = failures.Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (failed.Count > 0)
            sections.Add("Falhou:\n" + string.Join('\n', failed));
        return sections.Count == 0 ? null : Cap(string.Join('\n', sections), MaxDetailLength);
    }

    /// <summary>Masked, on one line and cut. Masking comes first so that a cut never leaves part of a secret.</summary>
    private static string Line(string? text) =>
        Cap(SpaceRegex().Replace(Masked(text), " ").Trim(), MaxLineLength);

    private static string Masked(string? text) => SecretMask.Apply(text) ?? "";

    private static string Cap(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();
}
