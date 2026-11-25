using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Core.Jobs;

/// <summary>Text of the earlier jobs of a thread; <paramref name="Cut"/> when something was left out for size.</summary>
public sealed record Conversation(string Text, bool Cut);

public static partial class ConversationBuilder
{
    internal const string CutMarker = "[... earlier text cut]";
    private const string Separator = "\n\n";

    /// <summary>
    /// Follows ContinuesFrom from <paramref name="continuesFrom"/> back to the first job and writes, oldest first, each
    /// job's request and the final message of each of its subtasks. Above <paramref name="maxChars"/> the oldest text is
    /// cut. Null when there is no earlier job.
    /// </summary>
    public static async Task<Conversation?> BuildAsync(IEventStore store, string? continuesFrom, int maxChars, CancellationToken ct)
    {
        var entries = new List<string>(); // newest first
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var length = -Separator.Length;
        var id = continuesFrom;
        // Once the newer jobs pass the limit, the older ones would be cut anyway.
        while (!string.IsNullOrWhiteSpace(id) && length <= maxChars && seen.Add(id))
        {
            var events = await store.ReadJobAsync(id, 0, ct).ConfigureAwait(false);
            if (events.Count == 0 || events[0].Type != JobEventTypes.JobCreated)
                break;
            var created = events[0].GetPayload<JobCreated>();
            var entry = Entry(created, events);
            entries.Add(entry);
            length += Separator.Length + entry.Length;
            id = created.ContinuesFrom;
        }

        if (entries.Count == 0)
            return null;

        entries.Reverse();
        var text = string.Join(Separator, entries);
        if (text.Length <= maxChars)
            return new Conversation(text, false);

        // The end is the most recent part, so it is what stays.
        var start = text.Length - Math.Max(0, maxChars - CutMarker.Length - 1);
        if (start < text.Length && char.IsLowSurrogate(text[start]))
            start++;
        return new Conversation($"{CutMarker}\n{text[start..]}", true);
    }

    private static string Entry(JobCreated created, IReadOnlyList<TaskEvent> events)
    {
        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        var heading = created.Question ? "### Earlier question"
            : state.Status != JobStatus.Completed ? "### Earlier request (it did not complete)"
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
        parts.AddRange(messages.Select(m => $"Final message (subtask {m.Subtask}):\n{m.Text}"));
        return string.Join(Separator, parts);
    }

    /// <summary>
    /// Removes instruction markers (a quoted read-only one must not turn a change into a read-only task) and status lines.
    /// </summary>
    private static string Sanitize(string? text)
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
