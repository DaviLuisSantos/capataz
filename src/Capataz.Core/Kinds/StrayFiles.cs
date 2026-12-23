using System.Text.RegularExpressions;
using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;
using Capataz.Core.Events;

namespace Capataz.Core.Kinds;

/// <param name="Asked">Text files outside the outputs that are part of the delivery: checked, audited and reviewed like the outputs.</param>
/// <param name="Verified">False when a file is where nobody clearly asked for it: the delivery is then not verified.</param>
public sealed record FilePlacement(IReadOnlyList<string> Asked, IReadOnlyList<CheckFinding> Findings, bool Verified);

/// <summary>
/// The files a job left outside the place of its outputs. They are in the commit, so they reach the user's folder with the
/// delivery. Words cannot tell for sure where a person wants a file, so they only decide what is said about it: a file is moved
/// only when the outputs have nothing and nothing in the request may be its place or its name.
/// </summary>
public static partial class StrayFiles
{
    public const string Rule = "output_misplaced";

    private const int MaxNamed = 10;

    // What a delivery of text or data is made of; anything else is only pointed out.
    private static readonly HashSet<string> TextTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".csv", ".tsv", ".json", ".html", ".htm",
    };

    /// <param name="changed">All that the job added or changed.</param>
    /// <param name="users">The files of the commit the job started from and those of the user's own commits: never misplaced.</param>
    /// <param name="request">All a person said of the delivery: the request, what was sent later and the instructions of the project.</param>
    /// <param name="root">The folder of the job, which the request may write in front of a path.</param>
    public static FilePlacement Of(IReadOnlyList<string> changed, IReadOnlyList<string> users, KindDefinition kind, string request, string root)
    {
        var existed = users.ToHashSet(StringComparer.OrdinalIgnoreCase);
        OutputSpec[] own = [.. kind.Outputs, .. kind.ContractFiles.Concat(kind.WorkingFiles ?? []).Select(g => new OutputSpec(g, ""))];
        var known = OutputFiles.Of(changed, own).ToHashSet(StringComparer.Ordinal);
        var said = new RequestedPlaces(request, root);
        var others = changed.Where(p => !known.Contains(p) && !IsHidden(p))
            .Select(p => (Path: p, Created: !existed.Contains(p), Mention: said.Of(p))).ToList();

        var missing = kind.Delivered(changed, kind.Outputs.Any(o => o.Role == ArtifactRoles.Final) ? ArtifactRoles.Final : null).Count == 0;
        var asked = others.Where(f => IsText(f.Path) && (f.Mention is Mention.Place or Mention.Name or Mention.Refused
            || (f.Mention == Mention.Maybe && missing))).ToList();

        var findings = new List<CheckFinding>();
        var created = others.Where(f => f.Created && IsText(f.Path)).ToList();
        if (missing && asked.Count == 0)
        {
            findings.AddRange(created.Take(MaxNamed).Select(f => new CheckFinding("blocking", Rule,
                $"{f.Path} was created by this job outside the place of the outputs. Move it: put its complete content in {Destination(f.Path, kind.Outputs)}, "
                + $"unless it is already there, and then overwrite {f.Path} with nothing. Capataz removes the empty file.", f.Path)));
            if (created.Count > MaxNamed)
                findings.Add(new CheckFinding("blocking", Rule, $"{created.Count - MaxNamed} more files were created outside the place of the outputs."));
            return new FilePlacement([], [.. findings, .. Others()], true);
        }

        // A user's file is misplaced by nobody, but one the request says to leave alone is not verified either.
        var doubtful = others.Where(f => IsText(f.Path) && (f.Mention == Mention.Refused
            || (f.Created && !(missing && f.Mention is Mention.Place or Mention.Name))
            || (missing && f.Mention == Mention.Maybe))).ToList();
        findings.AddRange(doubtful.Take(MaxNamed).Select(f => new CheckFinding("warning", Rule, f.Created
            ? $"{f.Path} was created by this job outside the place of the outputs, and is delivered with them."
            : $"{f.Path} was changed by this job, outside the place of the outputs, and the request does not clearly ask for that.", f.Path)));
        if (doubtful.Count > MaxNamed)
            findings.Add(new CheckFinding("warning", Rule, $"{doubtful.Count - MaxNamed} more files are outside the place of the outputs, and are delivered with them."));
        if (missing)
            findings.AddRange(created.Where(f => f.Mention == Mention.Place).Take(MaxNamed).Select(f => new CheckFinding("warning", Rule,
                $"{f.Path} counts as the delivery because the request mentions its folder or name: it is not in the place of the outputs.", f.Path)));
        return new FilePlacement([.. asked.Select(f => f.Path)], [.. findings, .. Others()], doubtful.Count == 0);

        IEnumerable<CheckFinding> Others()
        {
            var rest = others.Where(f => f.Created && !IsText(f.Path) && f.Mention is not (Mention.Place or Mention.Name)).Select(f => f.Path).ToList();
            if (rest.Count > 0)
                yield return new CheckFinding("warning", Rule,
                    $"Created by this job outside the place of the outputs, and delivered with them: {string.Join(", ", rest.Take(MaxNamed))}"
                    + $"{(rest.Count > MaxNamed ? $" and {rest.Count - MaxNamed} more" : "")}.");
        }
    }

    /// <summary>
    /// What a job delivers: its outputs (<see cref="KindDefinition.Delivered"/>) and, for a kind whose workers write them, the
    /// files of <see cref="FilePlacement.Asked"/>.
    /// </summary>
    public static IReadOnlyList<string> Delivered(IReadOnlyList<string> changed, IReadOnlyList<string> users, KindDefinition kind,
        string request, string root, string? role = null)
    {
        var outputs = kind.Delivered(changed, role);
        return JobKinds.CommitsOutputs(kind.Name) ? [.. outputs, .. Of(changed, users, kind, request, root).Asked] : outputs;
    }

    /// <summary>What the setup of the project left in the place of the outputs, or where the request points, and is in no commit.</summary>
    /// <param name="generated">The files the setup put there and nobody changed.</param>
    /// <param name="files">The files of the delivered commit.</param>
    public static IEnumerable<CheckFinding> LeftOut(IReadOnlyList<string> generated, IReadOnlyList<string> files, KindDefinition kind,
        string request, string root)
    {
        if (generated.Count == 0)
            return [];
        var delivered = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var said = new RequestedPlaces(request, root);
        var outputs = OutputFiles.Of(generated, kind.Outputs).ToHashSet(StringComparer.Ordinal);
        var left = generated.Where(p => !delivered.Contains(p) && !IsHidden(p)
            && (outputs.Contains(p) || said.Of(p) is Mention.Place or Mention.Name)).ToList();
        return left.Count == 0 ? [] : [new CheckFinding("warning", "output_unchanged",
            $"Not delivered, because the setup of the project (setupCommand, copyFiles) put them there and only what the job writes counts: "
            + $"{string.Join(", ", left.Take(MaxNamed))}{(left.Count > MaxNamed ? $" and {left.Count - MaxNamed} more" : "")}.")];
    }

    private static bool IsText(string path) => TextTypes.Contains(Path.GetExtension(path));

    private static bool IsHidden(string path) => path.Split('/').Any(part => part.StartsWith('.') || part == "node_modules");

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>The same name in the folder of the glob that takes its extension.</summary>
    private static string Destination(string path, IReadOnlyList<OutputSpec> outputs)
    {
        var name = Name(path);
        foreach (var output in outputs.OrderByDescending(o => o.Role == ArtifactRoles.Final))
        {
            var glob = output.Glob.Replace('\\', '/');
            var wild = glob.IndexOfAny(['*', '?']);
            var target = wild < 0 ? glob : glob[..(glob.LastIndexOf('/', wild) + 1)] + name;
            if (OutputFiles.Of([target], [output]).Count > 0)
                return target;
        }
        return $"a file that matches one of: {string.Join(", ", outputs.Select(o => o.Glob))}";
    }

    private enum Mention
    {
        /// <summary>Nothing in the request may be about the file.</summary>
        None,

        /// <summary>The request speaks of the folder of the project, of a place beside something or of new names, or has the name of the file as a word.</summary>
        Maybe,

        /// <summary>The folder or the name is there, only where the request says no.</summary>
        Refused,

        /// <summary>The name of one of its folders, or its own when files are called that with no extension.</summary>
        Place,

        /// <summary>The file, with its extension.</summary>
        Name,
    }

    /// <summary>
    /// Where the words of a request may put a file. Each name is looked for once, in a time linear in the text; no verb is read.
    /// </summary>
    private sealed class RequestedPlaces(string request, string root)
    {
        // A name that is always refused this often is refused.
        private const int MaxSeen = 1000;
        private const int Clause = 160;

        private readonly string _text = AccentFolding.Fold(request.Replace('\\', '/')
            .Replace(root.Replace('\\', '/').TrimEnd('/') is { Length: > 0 } folder ? folder : "\0", ".", StringComparison.OrdinalIgnoreCase)).ToLowerInvariant();

        private readonly Dictionary<(string Name, bool Whole), Mention> _found = [];
        private bool? _loose;

        public Mention Of(string file)
        {
            var path = AccentFolding.Fold(file).ToLowerInvariant();
            var parts = path.Split('/');
            var stem = Path.GetFileNameWithoutExtension(parts[^1]);
            List<Mention> found = [Find(path, true), Find(parts[^1], true), .. parts[..^1].Distinct().Select(folder => Find(folder, false))];
            // "a" is a word of every text, and "plano" may only say what to write; "README" is always the file.
            if (stem.Length > 2)
                found.Add(Find(stem, false) is Mention.Place && !KnownName().IsMatch(stem) ? Mention.Maybe : Find(stem, false));
            if (found.Max() is not Mention.None and var best)
                return best;
            return (_loose ??= Loose().IsMatch(_text)) ? Mention.Maybe : Mention.None;
        }

        /// <param name="whole">Whether the name is that of a file: "notas/a.md" does not name the a.md of the root.</param>
        private Mention Find(string name, bool whole)
        {
            if (name.Length == 0)
                return Mention.None;
            if (_found.TryGetValue((name, whole), out var known))
                return known;
            var best = Mention.None;
            var seen = 0;
            for (var at = _text.IndexOf(name, StringComparison.Ordinal); at >= 0 && best < (whole ? Mention.Name : Mention.Place) && seen < MaxSeen;
                at = _text.IndexOf(name, at + name.Length, StringComparison.Ordinal))
            {
                var end = at + name.Length;
                if ((at > 0 && IsWord(_text[at - 1])) || (end < _text.Length && IsWord(_text[end])))
                    continue;
                seen++;
                var mention = Refuses(at, end) ? Mention.Refused : whole && Alone(at, end) ? Mention.Name : Mention.Place;
                best = mention > best ? mention : best;
            }
            return _found[(name, whole)] = best;
        }

        private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

        /// <summary>Whether what is there is not part of a longer path or name.</summary>
        private bool Alone(int at, int end)
        {
            if (at > 1 && _text[at - 1] == '/' && _text[at - 2] == '.')
                at -= 2;
            return (at == 0 || !(IsWord(_text[at - 1]) || _text[at - 1] is '/' or '.' or '-'))
                && (end == _text.Length || !(_text[end] is '/' or '-' || (_text[end] == '.' && end + 1 < _text.Length && IsWord(_text[end + 1]))));
        }

        private bool Refuses(int at, int end)
        {
            var start = at;
            while (start > 0 && at - start < Clause && _text[start - 1] is not (';' or ',' or '!' or '?' or '\n')
                && !(_text[start - 1] == '.' && char.IsWhiteSpace(_text[start])))
                start--;
            return No().IsMatch(_text[start..at]) || NoAfter().IsMatch(_text[end..Math.Min(_text.Length, end + 40)]);
        }
    }

    [GeneratedRegex("^(?:readme|changelog|contributing|licen[sc]e|notice|todo|authors|code_of_conduct)$")]
    private static partial Regex KnownName();

    // Read in lower case and without accents. "No" is left out: in Portuguese it says where.
    [GeneratedRegex(@"\b(?:nao|nem|nunca|jamais|sem|evit[ae]\w{0,3}|exceto|not|never|without|except|avoid|\w{2,5}n['’]t|dont)\b")]
    private static partial Regex No();

    [GeneratedRegex(@"^\W{0,3}(?:\w{1,10} )?(?:nao|not|never)\b")]
    private static partial Regex NoAfter();

    // Every repetition has a limit, so the time is linear in the text.
    [GeneratedRegex("""(?<![^\s"'`“(])\.{1,2}/?(?![^\s"'`”),;])|"""
        + @"\b(?:raiz|root|renome\w{0,12}|renam\w{0,6}|ao lado|junto (?:d[aeo]s?|ao?s?|com)|next to|beside|alongside"
        + @"|(?:mesm[ao]|cada|nest[ae]|ness[ae]|same|each|every|this|current|project)\s{1,3}(?:pasta|diretorio|lugar|folder|directory|place)"
        + @"|(?:pasta|diretorio|folder|directory)\s{1,3}(?:\w{1,12}\s{1,3}){0,2}(?:projeto|repositorio|project|repository|repo|atual|cada|each)"
        + @"|(?:mud|troc|alter|chang)\w{0,8}\s{1,3}(?:\w{1,12}\s{1,3}){0,2}(?:nomes?|names?))\b")]
    private static partial Regex Loose();
}
