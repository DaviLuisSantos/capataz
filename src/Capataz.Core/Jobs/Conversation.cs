using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Core.Jobs;

/// <summary>Text of the earlier jobs of a thread; <paramref name="Cut"/> when something was left out for size.</summary>
public sealed record Conversation(string Text, bool Cut)
{
    /// <summary>Only what people wrote in those jobs, whole: requests, their issues and what was sent to a running worker.</summary>
    public IReadOnlyList<string> Requests { get; init; } = [];
}

public static partial class ConversationBuilder
{
    internal const string CutMarker = "[... earlier text cut]";
    private const string Separator = "\n\n";

    private sealed record Turn(string Entry, string Prompt, bool Question, bool Planned, IReadOnlyList<string> Files);

    /// <summary>
    /// Follows ContinuesFrom from <paramref name="continuesFrom"/> back to the root job and writes, oldest first, each
    /// job's request and the final message of each of its subtasks. Above <paramref name="maxChars"/>, threads with
    /// 3+ turns condense middle turns while preserving the original root request and full latest turn; shorter threads
    /// keep the tail cut with <see cref="CutMarker"/>. Null when there is no earlier job.
    /// </summary>
    public static async Task<Conversation?> BuildAsync(IEventStore store, string? continuesFrom, int maxChars, CancellationToken ct)
    {
        var turns = new List<Turn>(); // newest first
        var requests = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var id = continuesFrom;
        while (!string.IsNullOrWhiteSpace(id) && turns.Count < 50 && seen.Add(id))
        {
            var events = await store.ReadJobAsync(id, 0, ct).ConfigureAwait(false);
            // A job accepted first has its job.created after job.accepted; one still being prepared has none yet.
            if (events.Count == 0 || events[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted)
                || events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated) is not { } createdEvent)
                break;
            var created = createdEvent.GetPayload<JobCreated>();
            var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
            var entry = Entry(created, state, events);
            var files = events
                .Where(e => e.Type == EventTypes.ChangesCommitted)
                .SelectMany(e => e.GetPayload<ChangesCommitted>().Files)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            turns.Add(new Turn(entry, Sanitize(created.Prompt), created.Question, state.Status == JobStatus.Planned, files));
            requests.Add(JobPrompts.WithIssues(created).Prompt);
            requests.AddRange(events.Where(e => e.Type == JobEventTypes.SubtaskSteered).Select(e => e.GetPayload<SubtaskSteered>().Text));
            id = created.ContinuesFrom;
        }

        if (turns.Count == 0)
            return null;

        turns.Reverse();
        var text = string.Join(Separator, turns.Select(t => t.Entry));
        if (text.Length <= maxChars)
            return new Conversation(text, false) { Requests = requests };

        if (turns.Count >= 3)
        {
            var condensed = Condense(turns);
            if (condensed.Length <= maxChars)
                return new Conversation(condensed, true) { Requests = requests };
            text = condensed;
        }

        // The end is the most recent part, so it is what stays.
        var start = text.Length - Math.Max(0, maxChars - CutMarker.Length - 1);
        if (start < text.Length && char.IsLowSurrogate(text[start]))
            start++;
        return new Conversation($"{CutMarker}\n{text[start..]}", true) { Requests = requests };
    }

    private static string Condense(IReadOnlyList<Turn> turns)
    {
        var parts = new List<string>();
        var root = turns[0];
        var rootText = $"### Earlier request (root)\n{ClipLine(root.Prompt, 240)}";
        if (root.Files.Count > 0)
            rootText += $"\nFiles: {string.Join(", ", root.Files.Take(10))}";
        parts.Add(rootText);

        var middleLines = new List<string> { "[Earlier turns condensed]" };
        for (var i = 1; i < turns.Count - 1; i++)
        {
            var t = turns[i];
            var kind = t.Question ? "Q" : t.Planned ? "Plan" : "Change";
            var files = t.Files.Count > 0 ? $" (files: {string.Join(", ", t.Files.Take(6))})" : "";
            middleLines.Add($"- {kind}: {ClipLine(t.Prompt, 140)}{files}");
        }
        parts.Add(string.Join('\n', middleLines));
        parts.Add(turns[^1].Entry);
        return string.Join(Separator, parts);
    }

    private static string ClipLine(string text, int max)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= max ? single : single[..max] + "...";
    }

    private static string Entry(JobCreated created, JobState state, IReadOnlyList<TaskEvent> events)
    {
        var heading = created.Question ? "### Earlier question"
            : state.Status == JobStatus.Planned ? "### Earlier plan (not executed yet)"
            : state.Status != JobStatus.Completed ? "### Earlier request (it did not complete)"
            : state.DoneOutside ? "### Earlier request (done outside the repository, as the worker said; no file was changed)"
            : state.NoChanges ? "### Earlier request (no file was changed)"
            : "### Earlier request (its changes are already applied on this base)";

        // A subtask that ran more than once keeps only its last message.
        var messages = new List<(string? Subtask, string Text)>();
        foreach (var e in events.Where(e => e.Type == EventTypes.WorkerFinished))
        {
            var message = Sanitize(e.GetPayload<WorkerFinished>().FinalMessage);
            if (message.Length == 0)
                continue;
            messages.RemoveAll(m => m.Subtask == e.SubtaskId);
            messages.Add((e.SubtaskId, message));
        }

        var parts = new List<string> { $"{heading}\n{Sanitize(created.Prompt)}" };
        if (state.Status == JobStatus.Planned && state.Plan is { } plan)
        {
            var summary = Sanitize(plan.Summary);
            if (summary.Length > 0)
                parts.Add($"Plan summary:\n{summary}");
            if (plan.Subtasks.Count > 0)
            {
                var subLines = plan.Subtasks.Select(s =>
                {
                    var files = s.Files.Count > 0 ? $"; files: {string.Join(", ", s.Files)}" : "";
                    return $"- [{s.Id}] {s.Title} (worker: {s.Worker}{files}): {Sanitize(s.Description)}";
                });
                parts.Add($"Planned subtasks:\n{string.Join('\n', subLines)}");
            }
        }
        parts.AddRange(messages.Select(m => $"Final message (subtask {m.Subtask}):\n{m.Text}"));
        return string.Join(Separator, parts);
    }

    /// <summary>
    /// Removes instruction markers (a quoted read-only one must not turn a change into a read-only task) and status lines.
    /// </summary>
    internal static string Sanitize(string? text)
    {
        if (text is null)
            return "";
        string before;
        do
        {
            before = text;
            text = InstructionMarker().Replace(text, "");
        }
        while (text.Length != before.Length);
        return StatusLine().Replace(text, "").Trim();
    }

    // A marker may hold one level of angle brackets, as in "<instruction: ... <what is left>>".
    [GeneratedRegex(@"<instruction:(?:[^<>]|<[^<>]*>)*>", RegexOptions.IgnoreCase)]
    private static partial Regex InstructionMarker();

    // Tolerates markdown around the line, such as "**STATUS:** complete" or "> `STATUS: partial - x`".
    [GeneratedRegex(@"^[ \t>#*_`~-]*status[*_`~]*[ \t]*:[ \t*_`~]*(?:complete|partial)(?![a-z])[^\n]*(?:\n|$)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex StatusLine();
}
