using System.Text.RegularExpressions;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;

namespace Capataz.Core.Kinds;

/// <summary>
/// The files a job created outside the place of its outputs: they are in the commit, so they would reach the user's folder with the
/// delivery, such as a first version in the root of the one that is in <c>out/</c>.
/// </summary>
public static class StrayFiles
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
    /// <param name="root">The folder of the job, which the request may write in front of a path.</param>
    public static IReadOnlyList<string> Of(IEnumerable<string> changed, IEnumerable<string> before, KindDefinition kind, string request, string root)
    {
        var existed = before.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var created = changed.Where(p => !existed.Contains(p) && !p.Split('/').Any(part => part.StartsWith('.') || part == "node_modules")).ToList();
        OutputSpec[] own = [.. kind.Outputs, .. kind.ContractFiles.Concat(kind.WorkingFiles ?? []).Select(g => new OutputSpec(g, ""))];
        var expected = OutputFiles.Of(created, own).ToHashSet(StringComparer.Ordinal);
        var delivered = OutputFiles.Of(changed, kind.Outputs).Select(Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var asked = request.Replace('\\', '/').Replace(root.Replace('\\', '/').TrimEnd('/') + "/", "", StringComparison.OrdinalIgnoreCase);
        // The name alone does not ask for two copies of the file.
        return [.. created.Where(p => !expected.Contains(p) && !(Asks(asked, p) && !(!p.Contains('/') && delivered.Contains(p))))];
    }

    /// <summary>The findings of the files <see cref="Of"/> gave: one that looks like the delivery blocks.</summary>
    public static IEnumerable<CheckFinding> Findings(IReadOnlyList<string> strays, IReadOnlyList<OutputSpec> outputs)
    {
        foreach (var path in strays.Where(IsText).Take(MaxNamed))
            yield return new CheckFinding("blocking", Rule,
                $"{path} was created by this job outside the place of the outputs. Move it: put its complete content in {Destination(path, outputs)}, "
                + $"unless it is already there, and then overwrite {path} with nothing. Capataz removes the empty file.", path);
        if (strays.Count(IsText) - MaxNamed is > 0 and var more)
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

    /// <summary>Whether the request names the file, its folder as a place, or the root for a file that is there.</summary>
    private static bool Asks(string request, string path)
    {
        if (Matches($@"(?<![\w./-])(?:\./)?{Regex.Escape(path)}(?![\w/-])"))
            return true;
        var slash = path.LastIndexOf('/');
        if (slash < 0)
            return Matches(@"(?<!\w)(?:raiz|root)(?!\w)");
        // "notas/a.md" names an input, not the folder: only "notas/" or "pasta notas" does.
        for (; slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            var folder = Regex.Escape(path[..slash]);
            if (Matches($@"(?<![\w./-])(?:\./)?{folder}/(?![\w.*-])") || Matches($@"(?<!\w)(?:pasta|diret[óo]rio|folder|directory)\s+[""'`“]?{folder}(?![\w/-])")
                || Matches($@"(?<![\w./-]){folder}[""'`”]?\s+(?:folder|directory)(?!\w)"))
                return true;
        }
        return false;

        bool Matches(string pattern) =>
            Regex.IsMatch(request, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
    }
}
