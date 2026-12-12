using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <summary>A final message without its status line; <paramref name="Partial"/> says what is left, null when complete.</summary>
/// <param name="NoChange">
/// Why the worker changed nothing, when it said so (<c>STATUS: no_change - &lt;why&gt;</c>): the request was a question,
/// was already done, or lacks the context to act on. Null otherwise.
/// </param>
public sealed record WorkerReport(string? Message, string? Partial, string? NoChange = null);

public static partial class WorkerStatus
{
    public const string Instruction = "<instruction: end your final message with one line: STATUS: complete, or STATUS: partial - <what is left>, " +
                                      "or STATUS: no_change - <why no file needed changing> when you only answered or explained, the work was already done, or you lack the context to act>";

    private const string UnspecifiedPartial = "the worker did not say what is left";
    private const string UnspecifiedNoChange = "the worker did not say why";

    /// <summary>
    /// Reads the status line that ends a final message, tolerating markdown around it and any casing. Without that line
    /// the message is returned as it came and the work counts as complete; a message that is only the line has no text.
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
        string? partial = null, noChange = null;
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
        }

        var before = lines[..index].ToList();
        var after = lines[(index + 1)..].ToList();
        while (before.Count > 0 && string.IsNullOrWhiteSpace(before[^1]))
            before.RemoveAt(before.Count - 1);
        if (after.Exists(IsFence))
        {
            // A fence around the line alone goes with it; one that closes an earlier block stays.
            if (before.Count > 0 && IsFence(before[^1]))
                before.RemoveAt(before.Count - 1);
            else
                before.AddRange(after);
        }
        var message = string.Join('\n', before).TrimEnd();
        return new WorkerReport(message.Length == 0 ? null : message, partial, noChange);
    }

    private static bool IsFence(string line) => line.TrimStart().StartsWith("```", StringComparison.Ordinal);

    [GeneratedRegex(@"^(?:\s*```\s*|[\s*_\-=]*)$")]
    private static partial Regex DecorationLine();

    [GeneratedRegex(@"^(?<open>[\s>#*_`~\-+]*)status[\s*_`~]*:[\s*_`~]*(?<value>complete|partial|no[_ \-]?changes?)(?![\p{L}\p{N}_])(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StatusLine();

    [GeneratedRegex(@"^[*_`~]*\s*[-–—:,;.]*\s*")]
    private static partial Regex PartialSeparator();
}
