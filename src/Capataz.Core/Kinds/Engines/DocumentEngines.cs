using Capataz.Core.Config;

namespace Capataz.Core.Kinds.Engines;

/// <summary>Turns the entry file of a document into its pages and its PDF.</summary>
public interface IDocumentEngine
{
    string Name { get; }

    /// <summary>The program the engine runs, and how to get it.</summary>
    string Program { get; }
    string InstallHint { get; }

    /// <param name="theme">Whether the root has the theme file of the engine.</param>
    IReadOnlyList<CheckStage> Stages(string entry, bool theme);
}

public sealed class TypstEngine : IDocumentEngine
{
    public const string EngineName = "typst";

    public string Name => EngineName;
    public string Program => "typst";
    public string InstallHint => "install it with: winget install Typst.Typst";

    public IReadOnlyList<CheckStage> Stages(string entry, bool theme)
    {
        var pdf = $"{MakeFolder("out")} && typst compile \"{entry}\" \"out/{Path.GetFileNameWithoutExtension(entry)}.pdf\"";
        return
        [
            // Typst prints on the error output, and only the standard one is kept whole.
            new("compile", $"{pdf} 2>&1", "integration", CheckStage.TypstParse),
            new(DocumentKind.PagesStage,
                $"{MakeFolder("out/.capataz/pages")} && typst compile --ppi 100 \"{entry}\" \"out/.capataz/pages/p-{{0p}}.png\"",
                "integration", Collect: [DocumentKind.PagesGlob]),
            new("render", pdf, "final", Collect: [DocumentKind.PdfGlob]),
        ];
    }

    private static string MakeFolder(string path) => $"node -e \"require('fs').mkdirSync('{path}',{{recursive:true}})\"";
}

public sealed class MarpEngine : IDocumentEngine
{
    public const string EngineName = "marp";
    public const string CliVersion = "4.5.1";
    public const string ThemeFile = "theme.css";

    public string Name => EngineName;
    public string Program => "npx";
    public string InstallHint => "install Node.js";

    public IReadOnlyList<CheckStage> Stages(string entry, bool theme)
    {
        // Without --no-stdin it waits for a document on the standard input.
        var marp = $"npx --yes \"@marp-team/marp-cli@{CliVersion}\" \"{entry}\" --no-stdin --allow-local-files"
            + (theme ? $" --theme-set {ThemeFile}" : "");
        var pdf = $"{marp} --pdf -o \"out/{Path.GetFileNameWithoutExtension(entry)}.pdf\"";
        return
        [
            new("compile", pdf, "integration"),
            new(DocumentKind.PagesStage, $"{marp} --images png -o \"out/.capataz/pages/p.png\"", "integration",
                Collect: [DocumentKind.PagesGlob]),
            new("render", pdf, "final", Collect: [DocumentKind.PdfGlob]),
        ];
    }
}

public static class DocumentEngines
{
    /// <summary>The engine and the entry file of a document; <paramref name="Problem"/> says why there is no entry.</summary>
    public sealed record Project(IDocumentEngine Engine, string? Entry, string? Problem = null);

    /// <summary>
    /// The engine is the one of the repository configuration, else the one of the entry file in the root: a <c>.typ</c>, or
    /// a <c>.md</c> whose front matter has <c>marp: true</c>. Typst when nothing says.
    /// </summary>
    /// <param name="files">The paths of the repository, relative and with forward slashes.</param>
    public static async Task<Project> DetectAsync(IReadOnlyList<string> files, RepoConfig? repo,
        Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct)
    {
        var root = files.Where(f => !f.Contains('/')).Order(StringComparer.Ordinal).ToList();
        var configured = repo?.Engine?.Trim().ToLowerInvariant();
        var typst = root.Where(f => f.EndsWith(".typ", StringComparison.OrdinalIgnoreCase) && f != "theme.typ").ToList();
        if (configured != MarpEngine.EngineName && (configured == TypstEngine.EngineName || typst.Count > 0))
            return Choose(new TypstEngine(), typst, "main.typ");

        var decks = new List<string>();
        foreach (var file in root.Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
        {
            if (IsDeck(await readFile(file, ct).ConfigureAwait(false)))
                decks.Add(file);
        }
        return decks.Count > 0 || configured == MarpEngine.EngineName
            ? Choose(new MarpEngine(), decks, "main.md")
            : Choose(new TypstEngine(), typst, "main.typ");
    }

    private static Project Choose(IDocumentEngine engine, List<string> entries, string preferred) =>
        entries.Contains(preferred) ? new(engine, preferred)
        : entries.Count == 1 ? new(engine, entries[0])
        : new(engine, null, entries.Count == 0
            ? $"no document to compile: write {preferred} in the root of the repository"
            : $"more than one document in the root: name the entry file {preferred}");

    private static bool IsDeck(string? markdown)
    {
        var lines = (markdown ?? "").TrimStart('\uFEFF').Split('\n').Select(l => l.TrimEnd()).ToList();
        return lines.Count > 0 && lines[0] == "---"
            && lines.Skip(1).TakeWhile(l => l != "---").Any(l => l.Replace(" ", "") == "marp:true");
    }
}
