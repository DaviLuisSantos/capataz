using Capataz.Core.Events;

namespace Capataz.Core.Kinds;

/// <summary>A text the job wrote. The format is the one of the extension of <paramref name="Path"/>.</summary>
public sealed record AuditedText(string Path, string Content);

/// <summary>Everything a fact may come from.</summary>
/// <param name="Unread">
/// Sources that exist and are not in <paramref name="Texts"/>; null when there are none. While there are, an unknown fact may come
/// from them, so it never blocks.
/// </param>
public sealed record FactCorpus(IReadOnlyList<string> Texts, string? Unread = null)
{
    /// <summary>
    /// What people wrote, also part of <see cref="Texts"/>, and nothing a worker answered: a draft marker mentioned here may be the
    /// subject of the delivery, so it only warns.
    /// </summary>
    public IReadOnlyList<string> Request { get; init; } = [];
}

/// <summary>
/// Looks in the texts of a delivery for facts nobody gave (contacts, dates, figures) and for draft markers. It compares values,
/// not spellings; it does not know whether a fact is true, only that no source has it.
/// </summary>
public static class FactualAudit
{
    public const string UngroundedRule = "ungrounded_entity", DraftRule = "draft_marker";

    /// <summary>The rule of the finding that names a delivered file whose facts nobody checked.</summary>
    public const string NotAuditedRule = "not_audited";

    // The prompt of a repair keeps the end of a long list, so the blocking ones, which come first, must always fit.
    private const int MaxBlocking = 30, MaxOthers = 20, MaxLines = 5, MaxFigures = 40;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".typ", ".txt", ".csv", ".tsv", ".json", ".yaml", ".yml", ".html", ".htm", ".svg", ".bib",
    };

    // Files about the project, in the root; none of them is part of a delivery.
    private static readonly HashSet<string> ProjectFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "README.md", "CLAUDE.md", "AGENTS.md", "GEMINI.md", "package.json", "package-lock.json", "tsconfig.json",
    };

    /// <summary>Whether a file of the delivery is text worth auditing: not the contract, a theme or a configuration.</summary>
    /// <param name="path">Relative to the repository, with forward slashes.</param>
    /// <param name="contractFiles">What the kind calls its contract: how the delivery looks, not what it says.</param>
    public static bool Audits(string path, IReadOnlyList<string> contractFiles) =>
        Extensions.Contains(Path.GetExtension(path))
        && !path.Split('/').Any(segment => segment.StartsWith('.') || segment == "node_modules")
        && !ProjectFiles.Contains(path)
        && !contractFiles.Contains(path, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<CheckFinding> Run(IReadOnlyList<AuditedText> texts, FactCorpus corpus, FactualAuditOptions options,
        CancellationToken ct = default)
    {
        var known = new KnownFacts(corpus.Texts, ct);
        var contacts = Severity(options.Contacts, "blocking");
        var figures = Severity(options.DatesAndNumbers, "warning");
        if (corpus.Unread is not null && contacts == "blocking")
            contacts = "warning";

        var subjects = DraftSubjects.Of(corpus.Request);
        var findings = new List<CheckFinding>();
        var derived = new Lazy<DerivedFigures>(() => new DerivedFigures(corpus.Texts, known, ct));
        var unknownFigures = new List<(string Path, string Text)>();
        var unread = corpus.Unread is null ? "" : $" Not read: {corpus.Unread}.";
        foreach (var text in texts)
        {
            ct.ThrowIfCancellationRequested();
            var content = DeliveredText.Of(text.Path, text.Content);
            var lines = new LineIndex(content);
            var given = new Dictionary<int, bool>();
            bool IsGiven(int index)
            {
                var line = lines.LineOf(index);
                return given.TryGetValue(line, out var found) ? found : given[line] = known.HasLine(lines.TextAt(index));
            }

            findings.AddRange(FactExtractor.DraftMarkers(content)
                .Where(m => subjects.ContainsKey(DraftSubjects.KindOf(m.Text)) || !IsGiven(m.Index))
                .GroupBy(m => (Text: m.Text.ToUpperInvariant(), m.Button))
                .Select(g =>
                {
                    var marker = g.First().Text;
                    var mentioned = subjects.TryGetValue(DraftSubjects.KindOf(marker), out var refused) && !refused;
                    return new CheckFinding(mentioned || (g.Key.Button && !refused) ? "warning" : "blocking", DraftRule,
                        $"{Where(text.Path, lines, g.Select(m => m.Index))}: \"{marker}\" is a draft marker. "
                        + (mentioned ? "Keep it only where it is what the request is about." : "Write the final text, or leave the passage out."),
                        text.Path);
                }));

            var unknown = FactExtractor.Facts(content, text.Path).Where(f => !known.Has(f)).ToLookup(f => f.Kind == FactKind.Number);
            if (figures is not null)
            {
                unknownFigures.AddRange(unknown[true]
                    .Where(f =>
                    {
                        ct.ThrowIfCancellationRequested();
                        return !derived.Value.Confirms(f, lines.TextAt(f.Index), f.Index - lines.StartOf(lines.LineOf(f.Index)));
                    })
                    .GroupBy(f => f.Keys[0])
                    // The path once: the list is for a person too.
                    .Select((g, i) => (text.Path, $"{Where(text.Path, lines, g.Select(f => f.Index))[(i == 0 ? 0 : text.Path.Length + 1)..]} \"{g.First().Text}\"")));
            }

            foreach (var group in unknown[false].GroupBy(f => (f.Kind, f.Keys[0])))
            {
                var fact = group.First();
                var severity = fact.IsContact ? contacts : figures;
                if (severity is null)
                    continue;
                findings.Add(new CheckFinding(severity, UngroundedRule,
                    $"{Where(text.Path, lines, group.Select(f => f.Index))}: {Name(fact.Kind)} \"{fact.Text}\" is not in the request, its attachments or "
                    + $"the files the repository already had.{unread} {Advice(fact)}",
                    text.Path));
            }
        }

        // One for all of them: most are the result of a sum, so it is only a note, which no repair reads, unless figures block.
        if (unknownFigures.Count > 0)
        {
            var more = unknownFigures.Count > MaxFigures ? $" and {unknownFigures.Count - MaxFigures} more" : "";
            findings.Insert(0, new CheckFinding(figures == "blocking" ? figures : "note", UngroundedRule,
                $"Calculated or not found in the sources, check: {string.Join(", ", unknownFigures.Take(MaxFigures).Select(f => f.Text))}{more}.{unread} "
                + "Keep only those that follow from what was given.",
                unknownFigures.Select(f => f.Path).Distinct().Count() == 1 ? unknownFigures[0].Path : null));
        }

        // The note before the warnings: it stays where a person looks first, and takes none of their places.
        return
        [
            .. Capped(findings, "blocking", MaxBlocking), .. Capped(findings, "note", MaxOthers),
            .. Capped(findings, "warning", MaxOthers),
        ];
    }

    /// <summary>Null when the group is not looked at; a value nobody knows counts as the default.</summary>
    private static string? Severity(string? configured, string normal) => configured?.Trim().ToLowerInvariant() switch
    {
        "blocking" => "blocking",
        "warning" => "warning",
        "off" => null,
        _ => normal,
    };

    private static IEnumerable<CheckFinding> Capped(IEnumerable<CheckFinding> findings, string severity, int max)
    {
        var all = findings.Where(f => f.Severity == severity).ToList();
        return all.Count <= max
            ? all
            : [.. all.Take(max - 1), new CheckFinding(severity, all[max - 1].Rule, $"{all.Count - max + 1} more like these were left out.")];
    }

    private static string Where(string path, LineIndex lines, IEnumerable<int> indexes)
    {
        var numbers = indexes.Select(lines.LineOf).Distinct().ToList();
        var others = numbers.Skip(1).Take(MaxLines).ToList();
        return $"{path}:{numbers[0]}" + (others.Count == 0 ? "" : $" (also {string.Join(", ", others)}{(numbers.Count > MaxLines + 1 ? "..." : "")})");
    }

    private static string Name(FactKind kind) => kind switch
    {
        FactKind.Email => "the e-mail",
        FactKind.Url => "the address",
        FactKind.Phone => "the phone number",
        FactKind.LocalNumber => "the number",
        FactKind.Date => "the date",
        _ => "the time",
    };

    private static string Advice(Fact fact) => fact.IsContact
        ? "Leave it out or say it is not available; do not put another one in its place."
        : "Keep it only if it follows from what was given.";
}

/// <summary>The lines of a text, by position.</summary>
internal sealed class LineIndex
{
    private readonly string _text;
    private readonly List<int> _starts = [0];

    public LineIndex(string text)
    {
        _text = text;
        for (var i = text.IndexOf('\n'); i >= 0; i = text.IndexOf('\n', i + 1))
            _starts.Add(i + 1);
    }

    /// <summary>Counts from 1.</summary>
    public int LineOf(int index)
    {
        var found = _starts.BinarySearch(index);
        return found >= 0 ? found + 1 : ~found;
    }

    /// <param name="line">Counts from 1.</param>
    public int StartOf(int line) => _starts[line - 1];

    public string TextAt(int index)
    {
        var line = LineOf(index);
        var end = line < _starts.Count ? _starts[line] - 1 : _text.Length;
        return _text[_starts[line - 1]..end];
    }
}
