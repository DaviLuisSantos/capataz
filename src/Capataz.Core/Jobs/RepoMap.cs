using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Git;

namespace Capataz.Core.Jobs;

/// <summary>A compact map of the repository, handed to the lead so it does not explore with tools.</summary>
public static class RepoMap
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "dist", ".git", "vendor",
    };

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".svg", ".pdf", ".zip", ".gz", ".tar", ".7z", ".rar",
        ".dll", ".exe", ".pdb", ".so", ".dylib", ".class", ".jar", ".woff", ".woff2", ".ttf", ".eot", ".otf",
        ".mp3", ".mp4", ".mov", ".avi", ".wav", ".bin", ".lock",
    };

    private const int MaxCachedMaps = 32;
    private const int MaxSymbolsPerFile = 12;

    private readonly record struct MapKey(string Repo, string Commit, int MaxChars, bool Symbols);

    // A commit never changes, so the map of (repo, commit) is built once and reused by later jobs.
    private static readonly ConcurrentDictionary<MapKey, string> Cache = new();

    /// <param name="symbols">Adds an outline of public symbols (see <c>RepoMapSymbols</c>) when the file list fits in <paramref name="maxChars"/>.</param>
    public static async Task<string?> BuildAsync(
        GitClient git, string repo, string commit, int maxChars, CancellationToken ct, bool symbols = true)
    {
        var key = new MapKey(repo, commit, maxChars, symbols);
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        string output;
        try
        {
            output = await git.RunCheckedAsync(repo, ["-c", "core.quotepath=false", "ls-tree", "-r", "--name-only", commit], ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }

        var groups = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var path = raw.Replace('\\', '/');
            var parts = path.Split('/');
            if (parts.Take(parts.Length - 1).Any(IgnoredDirs.Contains))
                continue;
            var name = parts[^1];
            if (BinaryExtensions.Contains(Path.GetExtension(name)))
                continue;
            var dir = parts.Length == 1 ? "." : string.Join('/', parts[..^1]);
            if (!groups.TryGetValue(dir, out var list))
                groups[dir] = list = [];
            list.Add(name);
        }

        var total = groups.Values.Sum(l => l.Count);
        if (total == 0)
            return null;

        var sb = new StringBuilder();
        var shown = 0;
        foreach (var (dir, files) in groups)
        {
            var line = $"{dir}: {string.Join(", ", files)}";
            if (sb.Length + line.Length + 1 > maxChars)
                break;
            sb.Append(line).Append('\n');
            shown += files.Count;
        }

        if (shown < total)
            sb.Append($"... (+{total - shown} arquivos)\n");
        else if (symbols && sb.Length < maxChars)
            await AppendSymbolsAsync(sb, git, repo, commit, maxChars, ct).ConfigureAwait(false);
        var map = sb.ToString().TrimEnd('\n');
        Remember(key, map);
        return map;
    }

    private static void Remember(MapKey key, string map)
    {
        if (Cache.Count >= MaxCachedMaps)
            Cache.Clear();
        Cache[key] = map;
    }

    private static async Task AppendSymbolsAsync(
        StringBuilder sb, GitClient git, string repo, string commit, int maxChars, CancellationToken ct)
    {
        var perFile = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var lang in Languages)
        {
            GitResult result;
            try
            {
                var args = new List<string> { "-c", "core.quotepath=false", "grep", "-I", "-n", "--no-color", "-E", lang.GitPattern, commit, "--" };
                args.AddRange(lang.Extensions.Select(e => "*" + e));
                result = await git.RunAsync(repo, args, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                continue;
            }

            // Exit code 1 only means "no match".
            if (result.ExitCode != 0)
                continue;

            var prefix = commit + ":";
            foreach (var raw in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var row = raw.TrimEnd('\r');
                if (!row.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                row = row[prefix.Length..];
                var first = row.IndexOf(':');
                var second = first < 0 ? -1 : row.IndexOf(':', first + 1);
                if (second < 0)
                    continue;
                var path = row[..first].Replace('\\', '/');
                if (path.Split('/').SkipLast(1).Any(IgnoredDirs.Contains))
                    continue;
                var symbol = lang.Extract(row[(second + 1)..]);
                if (symbol is null)
                    continue;
                if (!perFile.TryGetValue(path, out var list))
                    perFile[path] = list = [];
                if (list.Count < MaxSymbolsPerFile && !list.Contains(symbol))
                    list.Add(symbol);
            }
        }

        var first2 = true;
        foreach (var (path, symbolsOfFile) in perFile)
        {
            if (symbolsOfFile.Count == 0)
                continue;
            var line = $"{path}: {string.Join(", ", symbolsOfFile)}";
            var header = first2 ? "Public symbols:\n".Length : 0;
            if (sb.Length + header + line.Length + 1 > maxChars)
                break;
            if (first2)
            {
                sb.Append("Public symbols:\n");
                first2 = false;
            }
            sb.Append(line).Append('\n');
        }
    }

    private sealed record Language(string[] Extensions, string GitPattern, Func<string, string?> Extract);

    private static Func<string, string?> FirstMatch(params Regex[] patterns) => text =>
    {
        foreach (var pattern in patterns)
        {
            var m = pattern.Match(text);
            if (m.Success)
                return string.Join(' ', m.Groups.Cast<Group>().Skip(1).Where(g => g.Success).Select(g => g.Value));
        }

        return null;
    };

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string? CsharpEndpoint(string text)
    {
        var m = CsEndpoint.Match(text);
        return m.Success ? $"{m.Groups[1].Value.ToUpperInvariant()} {m.Groups[2].Value}" : null;
    }

    private static readonly Regex CsEndpoint = Rx(@"\.Map(Get|Post|Put|Delete|Patch)\(\s*""([^""]+)""");

    private static readonly Func<string, string?> CsDeclaration = FirstMatch(Rx(
        @"^\s*(?:public|internal)\s+(?:(?:static|sealed|abstract|partial|readonly|unsafe|file)\s+)*(class|interface|record\s+struct|record|enum|struct)\s+(\w+)"));

    private static readonly Language[] Languages =
    [
        new([".cs"], @"^[[:space:]]*(public|internal)[[:space:]]|\.Map(Get|Post|Put|Delete|Patch)\(",
            text => CsharpEndpoint(text) ?? CsDeclaration(text)),
        new([".ts", ".tsx", ".js", ".jsx"], @"^export[[:space:]]",
            FirstMatch(Rx(@"^export\s+(?:default\s+)?(?:declare\s+)?(?:async\s+)?(?:abstract\s+)?(class|interface|enum|type|function\*?|const)\s+(\w+)"))),
        new([".py"], @"^(class|def|async def)[[:space:]]",
            FirstMatch(Rx(@"^(class|def|async\s+def)\s+([A-Za-z]\w*)"))),
        new([".go"], @"^(func|type)[[:space:]]",
            FirstMatch(Rx(@"^(func|type)\s+(?:\([^)]*\)\s*)?([A-Z]\w*)"))),
        new([".rs"], @"^[[:space:]]*pub[[:space:]]",
            FirstMatch(Rx(@"^\s*pub(?:\([^)]*\))?\s+(?:async\s+)?(?:unsafe\s+)?(fn|struct|enum|trait|type|mod)\s+(\w+)"))),
    ];
}
