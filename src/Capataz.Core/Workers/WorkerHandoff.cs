using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <param name="Subject">A path, a <c>path:line</c> or a symbol, as the kind of line asks.</param>
public sealed record HandoffNote(string Subject, string Text);

/// <summary>What a worker of a split job left for the others, in lines of its final message right before the status.</summary>
/// <param name="Needs">Files outside its list that it needs to edit, and why.</param>
/// <param name="Tasks">Work that is missing and belongs to no subtask.</param>
/// <param name="Changed">Interfaces it changed that others use.</param>
/// <param name="Found">Facts useful to the next workers, by place.</param>
public sealed partial record WorkerHandoff(
    IReadOnlyList<HandoffNote> Needs, IReadOnlyList<string> Tasks, IReadOnlyList<HandoffNote> Changed, IReadOnlyList<HandoffNote> Found)
{
    /// <summary>Lines of one kind that are read; the others stay in the text.</summary>
    public const int MaxPerKind = 5;

    public const int MaxLineChars = 200;

    /// <summary>Asked only of the workers of a split job. The lines are optional: nothing fails without them.</summary>
    public const string Instruction =
        "Other workers do the other parts of this job, and only Capataz reads what you write here. When it applies, and only then, "
        + "write these lines right before the STATUS line, one per line, in upper case, at most 5 of each:\n"
        + "NEEDS: path/of/file - why (you must edit a file " + NotInList + ": do not edit it, do the rest of the work and stop)\n"
        + "TASK: description (the job needs work that is not in your subtask)\n"
        + "CHANGED: symbol - what changed (you changed a signature or a contract that other code uses)\n"
        + "FOUND: path/of/file:line - fact (something the next workers must know and would not see)";

    private const string NotInList = "that is not in your list";

    /// <summary>The instruction for a subtask whose list of files is a guess: only the files of the others are off limits.</summary>
    public static readonly string InstructionForGuessedFiles =
        Instruction.Replace(NotInList, "that belongs to another subtask", StringComparison.Ordinal);

    private const string Decoration = @"[\s>#*_`~\-+]*";

    /// <summary>
    /// Takes the lines off the end of <paramref name="lines"/>, the blank ones between them included. Reading stops at the first
    /// line that is not one of them: prose is never taken. Null when there is none.
    /// </summary>
    internal static WorkerHandoff? TakeFrom(List<string> lines)
    {
        var needs = new List<HandoffNote>();
        var tasks = new List<string>();
        var changed = new List<HandoffNote>();
        var found = new List<HandoffNote>();
        var kept = lines.Count;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;
            if (Line().Match(lines[i].Trim()) is not { Success: true } match || match.Length > MaxLineChars)
                break;
            var text = match.Groups["rest"].Value.Trim().Trim('*', '_', '~').Trim();
            var kind = match.Groups["kind"].Value;
            if (kind == "TASK")
            {
                if (tasks.Count == MaxPerKind || !text.Any(char.IsLetterOrDigit))
                    break;
                tasks.Insert(0, text);
            }
            else
            {
                var list = kind == "NEEDS" ? needs : kind == "CHANGED" ? changed : found;
                if (list.Count == MaxPerKind || NoteOf(text, kind) is not { } note)
                    break;
                list.Insert(0, note);
            }
            kept = i;
        }
        if (kept == lines.Count)
            return null;
        lines.RemoveRange(kept, lines.Count - kept);
        return new WorkerHandoff(needs, tasks, changed, found);
    }

    /// <summary>The lines above and below the one of the memories.</summary>
    internal static WorkerHandoff? Join(WorkerHandoff? above, WorkerHandoff? below) =>
        above is null ? below : below is null ? above : new WorkerHandoff(
            [.. above.Needs, .. below.Needs], [.. above.Tasks, .. below.Tasks], [.. above.Changed, .. below.Changed], [.. above.Found, .. below.Found]);

    private static HandoffNote? NoteOf(string text, string kind)
    {
        if (Pair().Match(text) is not { Success: true } pair)
            return null;
        var subject = pair.Groups["subject"].Value.Trim(' ', '`', '*', '_', '"', '\'');
        if (kind != "CHANGED")
        {
            // A sentence is not a path.
            subject = subject.Replace('\\', '/');
            if (subject.Any(char.IsWhiteSpace) || !(subject.Contains('/') || subject.Contains('.')))
                return null;
            while (subject.StartsWith("./", StringComparison.Ordinal))
                subject = subject[2..];
        }
        return subject.Length == 0 ? null : new HandoffNote(subject, pair.Groups["text"].Value.Trim());
    }

    // The words are read only in upper case, as they are asked for: "Found: ..." opens many a sentence.
    [GeneratedRegex("^" + Decoration + @"(?<kind>NEEDS|TASK|CHANGED|FOUND)[*_`~]*:(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Line();

    [GeneratedRegex(@"^(?<subject>.+?)\s+[-–—]+\s+(?<text>.*[\p{L}\p{N}].*)$")]
    private static partial Regex Pair();
}
