using System.Text.RegularExpressions;
using Capataz.Core.Events;

namespace Capataz.Core.Kinds.Engines;

/// <summary>Reads what <c>typst compile</c> prints: each error blocks, each warning warns, both with the file and the line.</summary>
public static partial class TypstDiagnostics
{
    public const string ErrorRule = "typst_error", WarningRule = "typst_warning";

    private const int MaxFindings = 20, MaxPlaces = 5;

    private sealed class Diagnostic(bool error, string message)
    {
        public bool Error { get; } = error;
        public string Message { get; set; } = message;
        public string? Place { get; set; }
        public string? File { get; set; }
        public List<string> Notes { get; } = [];
    }

    /// <param name="files">
    /// The paths of the commit, relative and with forward slashes. Typst names a file by its full path in the worktree of the
    /// check, which is gone when somebody reads the finding.
    /// </param>
    public static IReadOnlyList<CheckFinding> Parse(string output, IReadOnlyList<string> files)
    {
        var found = Read(output, files);
        // The same warning often comes once per place.
        var findings = found.GroupBy(d => (d.Error, d.Message, d.File, Notes: string.Join("; ", d.Notes)))
            .OrderByDescending(g => g.Key.Error)
            .Select(g =>
            {
                var places = g.Select(d => d.Place).OfType<string>().Distinct().ToList();
                var text = places.Count > 0 ? $"{g.Key.File}:{places[0]}: {g.Key.Message}" : g.Key.Message;
                if (g.Key.Notes.Length > 0) text += $" ({g.Key.Notes})";
                if (places.Count > 1)
                    text += $" (also at {string.Join(", ", places.Skip(1).Take(MaxPlaces))}{(places.Count > MaxPlaces + 1 ? $" and {places.Count - MaxPlaces - 1} more" : "")})";
                return new CheckFinding(g.Key.Error ? "blocking" : "warning", g.Key.Error ? ErrorRule : WarningRule, text, g.Key.File);
            })
            .ToList();
        return findings.Count <= MaxFindings ? findings
            : [.. findings.Take(MaxFindings), new CheckFinding("warning", WarningRule, $"and {findings.Count - MaxFindings} more")];
    }

    private static List<Diagnostic> Read(string output, IReadOnlyList<string> files)
    {
        var found = new List<Diagnostic>();
        Diagnostic? current = null;
        string? root = null;
        foreach (var line in output.ReplaceLineEndings("\n").Split('\n'))
        {
            if (Header().Match(line) is { Success: true } header)
            {
                current = new Diagnostic(header.Groups[1].Value == "error", header.Groups[2].Value.Trim());
                found.Add(current);
            }
            else if (current is null)
            {
                continue;
            }
            else if (current.Place is null && Location().Match(line) is { Success: true } location)
            {
                root = Root(location.Groups[1].Value, files, root);
                current.File = Relative(location.Groups[1].Value, files);
                current.Place = location.Groups[2].Value;
            }
            else if (Hint().Match(line) is { Success: true } hint)
            {
                current.Notes.Add($"hint: {hint.Groups[1].Value.Trim()}");
            }
            // An error inside a function of the theme says in which part the call is.
            else if (Trace().Match(line) is { Success: true } trace)
            {
                root = Root(trace.Groups[2].Value, files, root);
                current.Notes.Add($"{trace.Groups[1].Value} at {Relative(trace.Groups[2].Value, files)}:{trace.Groups[3].Value}");
            }
        }
        // A file that was not found comes with its full path in the message, and the worktree is another one in each check.
        if (root is { Length: > 0 })
            foreach (var diagnostic in found)
                diagnostic.Message = diagnostic.Message.Replace(root, "", StringComparison.OrdinalIgnoreCase);
        return found;
    }

    /// <summary>
    /// The folder of the commit's files, with its last separator, as Typst wrote it; the shortest one, since a file that is not in the
    /// commit may be named like one that is.
    /// </summary>
    private static string? Root(string path, IReadOnlyList<string> files, string? known)
    {
        if (PackageFile(path, files) is not null)
            return known;
        var full = path.Replace('\\', '/');
        var file = files.Where(f => full.EndsWith("/" + f, StringComparison.OrdinalIgnoreCase)).MaxBy(f => f.Length);
        return file is null || known?.Length <= path.Length - file.Length ? known : path[..^file.Length];
    }

    /// <summary><c>@namespace/name/version/file</c> for a file of a package Typst keeps outside the repository; null for any other.</summary>
    private static string? PackageFile(string path, IReadOnlyList<string> files)
    {
        if (path.StartsWith('@'))
            return path.Replace('\\', '/');
        var package = Package().Match(path.Replace('\\', '/'));
        return package.Success && !files.Any(f => $"/{f}".EndsWith(package.Value, StringComparison.OrdinalIgnoreCase))
            ? "@" + package.Groups[1].Value
            : null;
    }

    private static string Relative(string path, IReadOnlyList<string> files)
    {
        if (PackageFile(path, files) is { } package)
            return package;
        var full = path.Replace('\\', '/');
        return files.Where(f => full == f || full.EndsWith("/" + f, StringComparison.OrdinalIgnoreCase)).MaxBy(f => f.Length)
            ?? full[(full.LastIndexOf('/') + 1)..];
    }

    [GeneratedRegex(@"^(error|warning): (.+)$")]
    private static partial Regex Header();

    [GeneratedRegex(@"^\s*┌─ (.+?):(\d+:\d+)\s*$")]
    private static partial Regex Location();

    [GeneratedRegex("/typst/packages/([^/]+/[^/]+/[^/]+/.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Package();

    [GeneratedRegex(@"^\s*= hint: (.+)$")]
    private static partial Regex Hint();

    [GeneratedRegex(@"^\s+(while .+?) at (.+):(\d+:\d+)\s*$")]
    private static partial Regex Trace();
}
