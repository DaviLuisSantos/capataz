using System.Text.RegularExpressions;
using Capataz.Core.Contracts;

namespace Capataz.Core.Workers;

/// <summary>A final message without its status line; <paramref name="Partial"/> says what is left, null when complete.</summary>
/// <param name="NoChange">
/// Why the worker changed nothing, when it said so (<c>STATUS: no_change - &lt;why&gt;</c>): the request was a question,
/// was already done, or lacks the context to act on. Null otherwise. With <paramref name="DoneOutside"/>, what it did.
/// </param>
/// <param name="MemoryVotes">What the worker said about the memories it was given; null when it said nothing.</param>
/// <param name="Handoff">What it left for the other workers of the job; null when it left nothing.</param>
/// <param name="DoneOutside">
/// It changed nothing because the request was an action outside the repository, and it did it (<c>STATUS: done_outside - &lt;what&gt;</c>).
/// </param>
public sealed record WorkerReport(string? Message, string? Partial, string? NoChange = null,
    IReadOnlyList<MemoryVote>? MemoryVotes = null, WorkerHandoff? Handoff = null, bool DoneOutside = false);

public static partial class WorkerStatus
{
    public const string Instruction = "<instruction: end your final message with one line: STATUS: complete, or STATUS: partial - <what is left>, " +
                                      "or STATUS: no_change - <why no file needed changing> when you only answered or explained, the work was already done, or you lack the context to act, " +
                                      "or STATUS: done_outside - <what you did> when the request was for an action outside the repository (such as calls to a service) and you did it: " +
                                      "create no file to report it, and say in the message what you did now and, apart from it, what was already done before>";

    private const string UnspecifiedPartial = "the worker did not say what is left";
    private const string UnspecifiedNoChange = "the worker did not say why";

    /// <summary>
    /// Reads the status line that ends a final message, tolerating markdown around it and any casing. Without that line
    /// the message is returned as it came and the work counts as complete; a message that is only the line has no text.
    /// A <c>MEMORY: m12=useful, m15=wrong</c> line right before it is read into the votes and removed too,
    /// and so are the lines of <see cref="WorkerHandoff"/>, before or after that one.
    /// </summary>
    public static WorkerReport Parse(string? finalMessage)
    {
        if (finalMessage is null)
            return new WorkerReport(null, null);

        var lines = finalMessage.Split('\n');
        var index = lines.Length - 1;
        // Blank lines, rules and closing code fences may follow the status line.
        while (index >= 0 && DecorationLine().IsMatch(lines[index]))
            index--;
        if (index < 0 || StatusLine().Match(lines[index].Trim()) is not { Success: true } match)
            return new WorkerReport(finalMessage, null);

        var rest = match.Groups["rest"].Value;
        var value = match.Groups["value"].Value;
        string? partial = null, noChange = null, outside = null;
        if (value.Equals("complete", StringComparison.OrdinalIgnoreCase))
        {
            // "complete" followed by more words is prose, not the status line.
            if (rest.Any(char.IsLetterOrDigit))
                return new WorkerReport(finalMessage, null);
        }
        else
        {
            var reason = PartialSeparator().Replace(rest, "", 1).Trim();
            // Closes the markdown that opened the line, as in "**STATUS: partial - x**".
            var closing = new string(match.Groups["open"].Value.Where(c => c is '*' or '_' or '`' or '~').Reverse().ToArray());
            if (closing.Length > 0 && reason.EndsWith(closing, StringComparison.Ordinal))
                reason = reason[..^closing.Length].TrimEnd();
            var said = reason.Any(char.IsLetterOrDigit) ? reason : null;
            if (value.Equals("partial", StringComparison.OrdinalIgnoreCase))
                partial = said ?? UnspecifiedPartial;
            else
                noChange = said ?? UnspecifiedNoChange;
            if (value.StartsWith("done", StringComparison.OrdinalIgnoreCase))
                outside = noChange;
        }

        var before = lines[..index].ToList();
        var after = lines[(index + 1)..].ToList();
        while (before.Count > 0 && string.IsNullOrWhiteSpace(before[^1]))
            before.RemoveAt(before.Count - 1);
        var handoff = WorkerHandoff.TakeFrom(before);
        IReadOnlyList<MemoryVote>? votes = null;
        if (before.Count > 0 && TryReadVotes(before[^1], out votes))
        {
            before.RemoveAt(before.Count - 1);
            while (before.Count > 0 && string.IsNullOrWhiteSpace(before[^1]))
                before.RemoveAt(before.Count - 1);
            handoff = WorkerHandoff.Join(WorkerHandoff.TakeFrom(before), handoff);
        }
        if (after.Exists(IsFence))
        {
            // A fence around the line alone goes with it; one that closes an earlier block stays.
            if (before.Count > 0 && IsFence(before[^1]))
                before.RemoveAt(before.Count - 1);
            else
                before.AddRange(after);
        }
        var message = string.Join('\n', before).TrimEnd();
        // What was done outside is the whole report when the line came alone: asking again would risk doing it twice.
        return new WorkerReport(message.Length == 0 ? outside : message, partial, noChange, votes, handoff, outside is not null);
    }

    /// <summary>
    /// Whether <paramref name="line"/> is the memory line, that is, "MEMORY:" followed only by <c>id=value</c> pairs, so
    /// prose that starts the same way stays in the message. A pair with an unknown id or value casts no vote.
    /// </summary>
    private static bool TryReadVotes(string line, out IReadOnlyList<MemoryVote>? votes)
    {
        votes = null;
        if (MemoryLine().Match(line.Trim()) is not { Success: true } match)
            return false;

        var pairs = match.Groups["rest"].Value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim(VoteDecoration))
            .Where(item => item.Length > 0)
            .Select(item => VotePair().Match(item))
            .ToList();
        if (pairs.Count == 0 || !pairs.TrueForAll(pair => pair.Success))
            return false;

        var read = new List<MemoryVote>();
        foreach (var pair in pairs)
        {
            var id = MemoryId().Match(pair.Groups["id"].Value);
            var value = pair.Groups["value"].Value;
            var useful = value.Equals("useful", StringComparison.OrdinalIgnoreCase);
            if (!id.Success || (!useful && !value.Equals("wrong", StringComparison.OrdinalIgnoreCase)))
                continue;
            var key = id.Groups["prefix"].Value.ToLowerInvariant() + id.Groups["key"].Value;
            if (!read.Exists(vote => vote.Id == key))
                read.Add(new MemoryVote(key, useful));
        }
        votes = read.Count == 0 ? null : read;
        return true;
    }

    private static readonly char[] VoteDecoration = [' ', '\t', '\r', '*', '_', '`', '~', '.'];

    [GeneratedRegex(@"^[\s>#*_`~\-+]*memory[\s*_`~]*:(?<rest>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MemoryLine();

    [GeneratedRegex(@"^(?<id>[^\s=*`~]+)[\s*_`~]*=[\s*_`~]*(?<value>[^\s=*_`~]+)$")]
    private static partial Regex VotePair();

    [GeneratedRegex(@"^(?:(?<prefix>m)(?<key>[0-9]+)|(?<prefix>e:)(?<key>[\w\-]+))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MemoryId();

    private static bool IsFence(string line) => line.TrimStart().StartsWith("```", StringComparison.Ordinal);

    [GeneratedRegex(@"^(?:\s*```\s*|[\s*_\-=]*)$")]
    private static partial Regex DecorationLine();

    [GeneratedRegex(@"^(?<open>[\s>#*_`~\-+]*)status[\s*_`~]*:[\s*_`~]*(?<value>complete|partial|no[_ \-]?changes?|done[_ \-]outside)(?![\p{L}\p{N}_])(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StatusLine();

    [GeneratedRegex(@"^[*_`~]*\s*[-–—:,;.]*\s*")]
    private static partial Regex PartialSeparator();
}
