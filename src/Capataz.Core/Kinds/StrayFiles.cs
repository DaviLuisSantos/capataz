using System.Text.RegularExpressions;
using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;
using Capataz.Core.Events;

namespace Capataz.Core.Kinds;

/// <summary>
/// The files a job created outside the place of its outputs: they are in the commit, so they would reach the user's folder with the
/// delivery, such as a first version in the root of the one that is in <c>out/</c>.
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

    /// <summary>
    /// The paths of <paramref name="changed"/> that this job created, are no output, contract or working file, and the request does
    /// not name. A file that existed before the job is never one.
    /// </summary>
    /// <param name="before">The files of the commit the job started from.</param>
    /// <param name="request">All a person said of the delivery: the request, what was sent later and the instructions of the project.</param>
    /// <param name="root">The folder of the job, which the request may write in front of a path.</param>
    public static IReadOnlyList<string> Of(IReadOnlyList<string> changed, IReadOnlyList<string> before, KindDefinition kind, string request, string root)
    {
        var existed = before.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var created = changed.Where(p => !existed.Contains(p) && !p.Split('/').Any(part => part.StartsWith('.') || part == "node_modules")).ToList();
        OutputSpec[] own = [.. kind.Outputs, .. kind.ContractFiles.Concat(kind.WorkingFiles ?? []).Select(g => new OutputSpec(g, ""))];
        var expected = OutputFiles.Of(created, own).ToHashSet(StringComparer.Ordinal);
        var delivered = OutputFiles.Of(changed, kind.Outputs).Select(Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var asked = Asking(request, root);
        var folders = Folders(before);
        // The name alone does not ask for two copies of the file.
        return [.. created.Where(p => !expected.Contains(p) && !(Asks(asked, p, folders) && !(!p.Contains('/') && delivered.Contains(p))))];
    }

    /// <summary>
    /// What a job delivers: its outputs (<see cref="KindDefinition.Delivered"/>) and, for a kind whose workers write them, the text
    /// files it wrote where the request asked for them.
    /// </summary>
    public static IReadOnlyList<string> Delivered(IReadOnlyList<string> changed, IReadOnlyList<string> before, KindDefinition kind,
        string request, string root, string? role = null)
    {
        var outputs = kind.Delivered(changed, role);
        if (!JobKinds.CommitsOutputs(kind.Name))
            return outputs;
        OutputSpec[] own = [.. kind.Outputs, .. kind.ContractFiles.Concat(kind.WorkingFiles ?? []).Select(g => new OutputSpec(g, ""))];
        var known = OutputFiles.Of(changed, own).ToHashSet(StringComparer.Ordinal);
        var asked = Asking(request, root);
        var folders = Folders(before);
        return [.. outputs, .. changed.Where(p => IsText(p) && !known.Contains(p) && !p.Split('/').Any(part => part.StartsWith('.') || part == "node_modules")
            && Asks(asked, p, folders))];
    }

    private static string Asking(string request, string root) =>
        AccentFolding.Fold(request.Replace('\\', '/').Replace(root.Replace('\\', '/').TrimEnd('/') + "/", "", StringComparison.OrdinalIgnoreCase));

    private static HashSet<string> Folders(IEnumerable<string> files) =>
        files.Select(f => f[..Math.Max(0, f.LastIndexOf('/'))]).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The findings of the files <see cref="Of"/> gave: one that looks like the delivery blocks.</summary>
    /// <param name="keep">Whether the repairs are over: what is left is delivered where it is, with a warning.</param>
    public static IEnumerable<CheckFinding> Findings(IReadOnlyList<string> strays, IReadOnlyList<OutputSpec> outputs, bool keep = false)
    {
        if (keep)
        {
            foreach (var path in strays.Where(IsText).Take(MaxNamed))
                yield return new CheckFinding("warning", Rule, $"{path} was created by this job outside the place of the outputs, and is delivered with them.", path);
            if (strays.Count(IsText) - MaxNamed is > 0 and var rest)
                yield return new CheckFinding("warning", Rule, $"{rest} more files were created outside the place of the outputs, and are delivered with them.");
        }
        else foreach (var path in strays.Where(IsText).Take(MaxNamed))
            yield return new CheckFinding("blocking", Rule,
                $"{path} was created by this job outside the place of the outputs. Move it: put its complete content in {Destination(path, outputs)}, "
                + $"unless it is already there, and then overwrite {path} with nothing. Capataz removes the empty file.", path);
        if (!keep && strays.Count(IsText) - MaxNamed is > 0 and var more)
            yield return new CheckFinding("blocking", Rule, $"{more} more files were created outside the place of the outputs.");
        var others = strays.Where(p => !IsText(p)).ToList();
        if (others.Count > 0)
            yield return new CheckFinding("warning", Rule,
                $"Created by this job outside the place of the outputs, and delivered with them: {string.Join(", ", others.Take(MaxNamed))}"
                + $"{(others.Count > MaxNamed ? $" and {others.Count - MaxNamed} more" : "")}.");
    }

    public static bool IsText(string path) => TextTypes.Contains(Path.GetExtension(path));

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

    // "Grave em X", "save it to X": the words between them must not turn X into what is read.
    private const string WriteTo = @"(?<!\w)(?:grav|salv|coloqu|coloc|ponha|poe|por(?=\s)|escrev|cri[ea]|ger[ea]|entreg|export|guard|deix|traduz|mov|copi"
        + @"|sav|put|writ|stor|plac|creat|generat|deliver|drop|leav|output|mov|cop[yi]|translat|add)\w*"
        + @"(?:(?!\b(?:que|est(?:a|ao)|com base|a partir|segundo|conforme|lei?a|ler|usando|from|based|using|read|that|which|are|is|found)\b)[^.;\n]){0,160}?"
        + @"\s(?:em|n[ao]s?|para|dentro d[eao]|sob|to|in|into|inside|under)\s+(?:(?:[ao]s?|uma?|the|an?)\s+)?";

    private const string FolderWord = @"(?:pasta|diretorio|folder|directory)\s+(?:(?:d[eao]s?|chamad[ao]|nomead[ao]|named|called)\s+)?";

    // Files people call by this name, with no extension.
    [GeneratedRegex("^(?:readme|changelog|contributing|licen[sc]e|notice|todo|authors|code_of_conduct)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownName();

    [GeneratedRegex(@"(?<!\w)(?:ao lado d|junto (?:d|a|com)|n[ao] mesm[ao] (?:pasta|diretorio|lugar)|next to|beside|alongside|in the same (?:folder|directory|place))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BesideWhatExists();

    /// <summary>Whether the request names the file, its folder as a place, or the root for a file that is there.</summary>
    /// <param name="folders">The folders that had files before the job.</param>
    private static bool Asks(string request, string file, HashSet<string> folders)
    {
        var path = AccentFolding.Fold(file);
        if (Matches($@"(?<![\w./-])(?:\./)?{Regex.Escape(path)}(?![\w/-])"))
            return true;
        var stem = path[..^Path.GetExtension(path).Length];
        var name = Name(stem);
        // "Crie um README": a common word, such as "plano", says what to write, not the name of the file.
        if (name.Length > 0 && (stem.Contains('/') && Matches($@"(?<![\w./-])(?:\./)?{Regex.Escape(stem)}(?![\w/.-]|\.\w)")
            || KnownName().IsMatch(name) && Matches($@"(?<![\w./-]){Regex.Escape(name)}(?![\w/-])")
            || name.Length > 3 && Regex.IsMatch(request, $@"(?<![\w./-]){Regex.Escape(name.ToUpperInvariant())}(?![\w/-])", RegexOptions.CultureInvariant)))
            return true;
        if (folders.Contains(file[..Math.Max(0, file.LastIndexOf('/'))]) && BesideWhatExists().IsMatch(request))
            return true;
        var slash = path.LastIndexOf('/');
        if (slash < 0)
            return Matches(@"(?<!\w)(?:raiz|root)(?!\w)");
        // "notas/a.md" names an input, not the folder: only "notas/" or "pasta notas" does.
        for (; slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            var folder = Regex.Escape(path[..slash]);
            if (Matches($@"(?<![\w./-])(?:\./)?{folder}/(?![\w.*-])") || Matches($@"(?<!\w){FolderWord}[""'`“]?{folder}(?![\w/-])")
                || Matches($@"{WriteTo}(?:{FolderWord})?[""'`“]?{folder}(?![\w/-]|\.\w)")
                || Matches($@"(?<![\w./-]){folder}[""'`”]?\s+(?:folder|directory)(?!\w)"))
                return true;
        }
        return false;

        bool Matches(string pattern) =>
            Regex.IsMatch(request, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
    }
}
