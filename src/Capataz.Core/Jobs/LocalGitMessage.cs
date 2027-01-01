using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>
/// The message of a local commit whose request gives none. It comes from the changed files alone: the same preview always
/// has the same message, and no code leaves the machine for it. The user sees it before the commit.
/// </summary>
public static partial class LocalGitMessage
{
    private const int MaxNamed = 3;

    /// <param name="changes">The status letter of git (A, M, D, T) and the path of each file.</param>
    public static string Suggest(string prompt, IReadOnlyList<(char Status, string Path)> changes)
    {
        var english = English().IsMatch(prompt);
        var verb = changes.Select(c => c.Status).Distinct().ToList() switch
        {
            ['A'] => english ? "Add" : "Adiciona",
            ['D'] => english ? "Remove" : "Remove",
            _ => english ? "Update" : "Atualiza",
        };
        if (changes.Count <= MaxNamed)
        {
            var names = changes.Select(c => Path.GetFileName(c.Path)).ToList();
            // Two files of the same name say nothing without their folders.
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() < names.Count)
                names = [.. changes.Select(c => c.Path)];
            var last = names.Count > 1 ? (english ? " and " : " e ") + names[^1] : "";
            return $"{verb} {string.Join(", ", names.Count > 1 ? names[..^1] : names)}{last}";
        }
        var folder = CommonFolder(changes.Select(c => c.Path));
        return $"{verb} {changes.Count} {(english ? "files" : "arquivos")}" + (folder.Length == 0 ? "" : (english ? " in " : " em ") + folder);
    }

    private static string CommonFolder(IEnumerable<string> paths)
    {
        string[]? common = null;
        foreach (var path in paths)
        {
            var folders = path.Split('/')[..^1];
            common = common is null ? folders : [.. common.Zip(folders).TakeWhile(p => p.First == p.Second).Select(p => p.First)];
        }
        return string.Join('/', common ?? []);
    }

    [GeneratedRegex(@"\b(?:all|everything|changes|and|the|with|only|just|files?|please|my|what)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex English();
}
