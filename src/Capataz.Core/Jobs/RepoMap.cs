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
    private const int MaxParallelGreps = 3;
    private const int MaxRankedSymbols = 300;
    private const int RankChunk = 100;
    private const int FocusFileBoost = 1000;
    private const int FocusSymbolBoost = 500;
    private const int MaxSignatureChars = 160;
    private const string SignatureIndent = "  ";

    /// <summary>A listed symbol: its short name ("class Svc"), its declaration line and whether it takes part in the reference rank.</summary>
    private sealed record Symbol(string Name, string Signature, bool Ranked);

    private readonly record struct MapKey(string Repo, string Commit, int MaxChars, bool Symbols);

    /// <summary>Raw data of one (repo, commit, maxChars, symbols): no ranking by <c>focus</c> is baked into it.</summary>
    private sealed class RawMap
    {
        public required List<(string Dir, List<string> Files)> Dirs { get; init; }
        public required int Total { get; init; }
        public required SortedDictionary<string, List<Symbol>> Symbols { get; init; }
        public required Dictionary<string, int> Refs { get; init; }
        public string? Default { get; set; }
    }

    // A commit never changes, so the map of (repo, commit) is built once and reused by later jobs.
    private static readonly ConcurrentDictionary<MapKey, RawMap> Cache = new();

    /// <param name="symbols">Adds an outline of public symbols (see <c>RepoMapSymbols</c>) when the file list fits in <paramref name="maxChars"/>.</param>
    /// <param name="focus">Text of the request: files and symbols it names go first. Only reorders; it is not part of the cache key.</param>
    public static async Task<string?> BuildAsync(
        GitClient git, string repo, string commit, int maxChars, CancellationToken ct, bool symbols = true, string? focus = null)
    {
        var key = new MapKey(repo, commit, maxChars, symbols);
        if (!Cache.TryGetValue(key, out var raw))
        {
            raw = await CollectAsync(git, repo, commit, maxChars, symbols, ct).ConfigureAwait(false);
            if (raw is null)
                return null;
            Remember(key, raw);
        }

        if (string.IsNullOrWhiteSpace(focus))
            return raw.Default ??= Render(raw, maxChars, symbols, null);
        return Render(raw, maxChars, symbols, focus);
    }

    /// <summary>Names of the supported languages that have at least one of the given files.</summary>
    public static IReadOnlyList<string> PresentLanguages(IEnumerable<string> paths)
    {
        var extensions = paths.Select(p => Path.GetExtension(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Languages.Where(l => l.Extensions.Any(extensions.Contains)).Select(l => l.Name).ToList();
    }

    private static async Task<RawMap?> CollectAsync(
        GitClient git, string repo, string commit, int maxChars, bool symbols, CancellationToken ct)
    {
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
            if (IsGeneratedFile(name))
                continue;
            var dir = parts.Length == 1 ? "." : string.Join('/', parts[..^1]);
            if (!groups.TryGetValue(dir, out var list))
                groups[dir] = list = [];
            list.Add(name);
        }

        var total = groups.Values.Sum(l => l.Count);
        if (total == 0)
            return null;

        var dirs = groups.Select(g => (g.Key, g.Value)).ToList();
        var perFile = new SortedDictionary<string, List<Symbol>>(StringComparer.Ordinal);
        var refs = new Dictionary<string, int>(StringComparer.Ordinal);

        // The outline only exists when every file line fits, which does not depend on the order of the lines.
        var listingLength = groups.Sum(g => g.Key.Length + 2 + string.Join(", ", g.Value).Length + 1);
        if (symbols && listingLength < maxChars)
        {
            var present = PresentLanguages(groups.SelectMany(g => g.Value));
            await CollectSymbolsAsync(perFile, refs, git, repo, commit, present, ct).ConfigureAwait(false);
        }

        return new RawMap { Dirs = dirs, Total = total, Symbols = perFile, Refs = refs };
    }

    private static void Remember(MapKey key, RawMap map)
    {
        if (Cache.Count >= MaxCachedMaps)
            Cache.Clear();
        Cache[key] = map;
    }

    private static async Task<T[]> RunLimitedAsync<T>(IReadOnlyList<Func<Task<T>>> jobs, int max, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(max);
        var tasks = jobs.Select(async job =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await job().ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task CollectSymbolsAsync(
        SortedDictionary<string, List<Symbol>> perFile, Dictionary<string, int> refs,
        GitClient git, string repo, string commit, IReadOnlyList<string> present, CancellationToken ct)
    {
        var languages = Languages.Where(l => present.Contains(l.Name)).ToList();
        var results = await RunLimitedAsync(
            languages.Select(lang => (Func<Task<Dictionary<string, List<Symbol>>>>)(() => GrepLanguageAsync(git, repo, commit, lang, ct))).ToList(),
            MaxParallelGreps, ct).ConfigureAwait(false);

        foreach (var found in results)
            foreach (var (path, list) in found)
                perFile[path] = list;

        await RankByReferencesAsync(perFile, refs, git, repo, commit, languages, ct).ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, List<Symbol>>> GrepLanguageAsync(
        GitClient git, string repo, string commit, Language lang, CancellationToken ct)
    {
        var found = new Dictionary<string, List<Symbol>>(StringComparer.Ordinal);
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
            return found;
        }

        // Exit code 1 only means "no match".
        if (result.ExitCode != 0)
            return found;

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
            if (IsGeneratedFile(path))
                continue;
            var text = row[(second + 1)..];
            if (lang.Extract(text) is not { } symbol)
                continue;
            if (!found.TryGetValue(path, out var list))
                found[path] = list = [];
            if (list.Count < MaxSymbolsPerFile && !list.Any(s => s.Name == symbol.Name))
                list.Add(new Symbol(symbol.Name, symbol.Signature ?? Signature(text), symbol.Ranked));
        }

        return found;
    }

    /// <summary>
    /// The declaration line reduced to one line: no body, no trailing <c>{</c>, <c>;</c> or <c>:</c>, whitespace collapsed,
    /// capped at <see cref="MaxSignatureChars"/>.
    /// </summary>
    public static string Signature(string line)
    {
        var text = Regex.Replace(line.Trim(), @"\s+", " ");
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '(' or '[')
                depth++;
            else if (c is ')' or ']')
                depth = Math.Max(0, depth - 1);
            else if (depth == 0 && (c == '{' || (c == '=' && i + 1 < text.Length && text[i + 1] == '>')))
            {
                text = text[..i];
                break;
            }
        }

        text = text.TrimEnd().TrimEnd(';', ':', '=').TrimEnd();
        return text.Length <= MaxSignatureChars ? text : text[..(MaxSignatureChars - 3)].TrimEnd() + "...";
    }

    /// <summary>The identifier of a declaration symbol such as "class Svc"; null for endpoints and names too short to search for.</summary>
    private static string? Identifier(string symbol)
    {
        var name = symbol[(symbol.LastIndexOf(' ') + 1)..];
        return name.Length >= 3 && name.All(c => char.IsLetterOrDigit(c) || c == '_') ? name : null;
    }

    /// <summary>
    /// Simplified cross-reference rank: a few batched <c>git grep -F</c> calls list where the public identifiers are named;
    /// the score of a file is how many other files cite its symbols.
    /// </summary>
    private static async Task RankByReferencesAsync(
        SortedDictionary<string, List<Symbol>> perFile, Dictionary<string, int> refs,
        GitClient git, string repo, string commit, IReadOnlyList<Language> languages, CancellationToken ct)
    {
        var owners = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (path, list) in perFile)
            foreach (var symbol in list)
            {
                if (!symbol.Ranked)
                    continue;
                var id = Identifier(symbol.Name);
                if (id is null)
                    continue;
                if (!owners.TryGetValue(id, out var files))
                {
                    if (owners.Count >= MaxRankedSymbols)
                        continue;
                    owners[id] = files = [];
                }

                files.Add(path);
            }

        if (owners.Count == 0)
            return;

        var pathspec = languages.SelectMany(l => l.Extensions).Select(e => "*" + e).ToList();
        var chunks = owners.Keys.Chunk(RankChunk).ToList();
        var results = await RunLimitedAsync(
            chunks.Select(chunk => (Func<Task<GitResult?>>)(async () =>
            {
                try
                {
                    var args = new List<string> { "-c", "core.quotepath=false", "grep", "-I", "-o", "-w", "-F", "--no-color" };
                    foreach (var id in chunk)
                    {
                        args.Add("-e");
                        args.Add(id);
                    }

                    args.Add(commit);
                    args.Add("--");
                    args.AddRange(pathspec);
                    return await git.RunAsync(repo, args, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    return null;
                }
            })).ToList(),
            MaxParallelGreps, ct).ConfigureAwait(false);

        var citers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var prefix = commit + ":";
        foreach (var result in results)
        {
            if (result is null || result.ExitCode != 0)
                continue;
            foreach (var raw in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var row = raw.TrimEnd('\r');
                if (!row.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                row = row[prefix.Length..];
                var sep = row.LastIndexOf(':');
                if (sep <= 0)
                    continue;
                var path = row[..sep].Replace('\\', '/');
                var id = row[(sep + 1)..];
                if (!owners.TryGetValue(id, out var declaring) || declaring.Contains(path))
                    continue;
                if (!citers.TryGetValue(id, out var set))
                    citers[id] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(path);
            }
        }

        foreach (var (id, files) in owners)
        {
            if (!citers.TryGetValue(id, out var set))
                continue;
            foreach (var file in files)
                refs[file] = refs.GetValueOrDefault(file) + set.Count;
        }
    }

    private static bool IsTestSegment(string segment) =>
        segment.Equals("test", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("__tests__", StringComparison.OrdinalIgnoreCase)
        || segment.Contains("tests", StringComparison.OrdinalIgnoreCase);

    private static bool IsTestDir(string dir) => dir != "." && dir.Split('/').Any(IsTestSegment);

    private static bool IsTestPath(string path)
    {
        var parts = path.Split('/');
        if (parts.SkipLast(1).Any(IsTestSegment))
            return true;
        var name = parts[^1];
        return name.Contains("Tests.", StringComparison.OrdinalIgnoreCase)
               || name.Contains(".test.", StringComparison.OrdinalIgnoreCase)
               || name.Contains(".spec.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGeneratedFile(string name) =>
        name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase);

    private sealed record FocusTerms(string Text, HashSet<string> Words)
    {
        public bool IsEmpty => Words.Count == 0;
    }

    private static FocusTerms? ParseFocus(string? focus)
    {
        if (string.IsNullOrWhiteSpace(focus))
            return null;
        var words = Regex.Matches(focus, @"[A-Za-z0-9_]+").Select(m => m.Value.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        return new FocusTerms(focus.Replace('\\', '/').ToLowerInvariant(), words);
    }

    private static int FileBoost(FocusTerms? focus, string dir, string name)
    {
        if (focus is null)
            return 0;
        var path = dir == "." ? name : dir + "/" + name;
        if (path.Contains('/') && focus.Text.Contains(path.ToLowerInvariant(), StringComparison.Ordinal))
            return FocusFileBoost;
        if (focus.Words.Contains(name.ToLowerInvariant()) || focus.Text.Contains(name.ToLowerInvariant(), StringComparison.Ordinal))
            return FocusFileBoost;
        var stem = Path.GetFileNameWithoutExtension(name).ToLowerInvariant();
        return stem.Length >= 3 && focus.Words.Contains(stem) ? FocusFileBoost : 0;
    }

    private static int SymbolBoost(FocusTerms? focus, Symbol symbol)
    {
        if (focus is null)
            return 0;
        var id = Identifier(symbol.Name);
        return id is not null && focus.Words.Contains(id.ToLowerInvariant()) ? FocusSymbolBoost : 0;
    }

    private static string Render(RawMap raw, int maxChars, bool symbols, string? focusText)
    {
        var focus = ParseFocus(focusText);
        var ordered = raw.Dirs
            .Select(d => (d.Dir, d.Files,
                Test: IsTestDir(d.Dir),
                Boost: d.Files.Count == 0 ? 0 : d.Files.Max(f => FileBoost(focus, d.Dir, f))))
            .OrderBy(d => d.Test)
            .ThenByDescending(d => d.Boost)
            .ToList();

        var sb = new StringBuilder();
        var shown = 0;
        foreach (var (dir, files, _, _) in ordered)
        {
            var names = focus is null ? files : files.OrderByDescending(f => FileBoost(focus, dir, f)).ToList();
            var line = $"{dir}: {string.Join(", ", names)}";
            if (sb.Length + line.Length + 1 > maxChars)
                break;
            sb.Append(line).Append('\n');
            shown += files.Count;
        }

        if (shown < raw.Total)
            sb.Append($"... (+{raw.Total - shown} arquivos)\n");
        else if (symbols && sb.Length < maxChars)
            AppendSymbols(sb, raw, maxChars, focus);
        return sb.ToString().TrimEnd('\n');
    }

    private static void AppendSymbols(StringBuilder sb, RawMap raw, int maxChars, FocusTerms? focus)
    {
        var entries = raw.Symbols
            .Where(kv => kv.Value.Count > 0)
            .Select(kv => (Path: kv.Key,
                Symbols: focus is null ? kv.Value : kv.Value.OrderByDescending(s => SymbolBoost(focus, s)).ToList(),
                Test: IsTestPath(kv.Key),
                Boost: Math.Max(
                    FileBoost(focus, kv.Key.Contains('/') ? kv.Key[..kv.Key.LastIndexOf('/')] : ".", kv.Key[(kv.Key.LastIndexOf('/') + 1)..]),
                    kv.Value.Count == 0 ? 0 : kv.Value.Max(s => SymbolBoost(focus, s))),
                Refs: raw.Refs.GetValueOrDefault(kv.Key)))
            .OrderBy(e => e.Test)
            .ThenByDescending(e => e.Boost)
            .ThenByDescending(e => e.Refs)
            .ToList();

        var first = true;
        foreach (var (path, symbolsOfFile, _, _, _) in entries)
        {
            // One signature per line when it fits; otherwise the names only, so the budget reaches more files.
            var header = first ? "Public symbols:\n".Length : 0;
            var line = WithSignatures(path, symbolsOfFile);
            if (sb.Length + header + line.Length + 1 > maxChars)
                line = $"{path}: {string.Join(", ", symbolsOfFile.Select(s => s.Name))}";
            if (sb.Length + header + line.Length + 1 > maxChars)
                break;
            if (first)
            {
                sb.Append("Public symbols:\n");
                first = false;
            }

            sb.Append(line).Append('\n');
        }
    }

    private static string WithSignatures(string path, IReadOnlyList<Symbol> symbols)
    {
        var sb = new StringBuilder(path).Append(':');
        foreach (var symbol in symbols)
            sb.Append('\n').Append(SignatureIndent).Append(symbol.Signature);
        return sb.ToString();
    }

    /// <summary>What a language extracts from a matching line: the short name, an explicit signature (null = the line itself) and whether it is ranked.</summary>
    private readonly record struct Extracted(string Name, string? Signature = null, bool Ranked = true);

    private sealed record Language(string Name, string[] Extensions, string GitPattern, Func<string, Extracted?> Extract);

    private static Func<string, Extracted?> FirstMatch(params Regex[] patterns) => text =>
        FirstName(text, patterns) is { } name ? new Extracted(name) : null;

    private static string? FirstName(string text, params Regex[] patterns)
    {
        foreach (var pattern in patterns)
        {
            var m = pattern.Match(text);
            if (m.Success)
                return string.Join(' ', m.Groups.Cast<Group>().Skip(1).Where(g => g.Success).Select(g => g.Value));
        }

        return null;
    }

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static Extracted? Csharp(string text)
    {
        var endpoint = CsEndpoint.Match(text);
        if (endpoint.Success)
        {
            var route = $"{endpoint.Groups[1].Value.ToUpperInvariant()} {endpoint.Groups[2].Value}";
            return new Extracted(route, route);
        }

        if (FirstName(text, CsDeclaration) is { } declaration)
            return new Extracted(declaration);

        // Public methods add a signature to the outline but stay out of the reference rank (their names are too common).
        var method = CsMethod.Match(text);
        return method.Success ? new Extracted("method " + method.Groups[1].Value, Ranked: false) : null;
    }

    private static readonly Regex CsEndpoint = Rx(@"\.Map(Get|Post|Put|Delete|Patch)\(\s*""([^""]+)""");

    private static readonly Regex CsDeclaration = Rx(
        @"^\s*(?:public|internal)\s+(?:(?:static|sealed|abstract|partial|readonly|unsafe|file)\s+)*(class|interface|record\s+struct|record|enum|struct)\s+(\w+)");

    private static readonly Regex CsMethod = Rx(
        @"^\s*public\s+(?:[\w<>\[\],.?]+\s+)+?(\w+)\s*(?:<[^()]*>)?\(");

    private static readonly Language[] Languages =
    [
        new("cs", [".cs"], @"^[[:space:]]*(public|internal)[[:space:]]|\.Map(Get|Post|Put|Delete|Patch)\(",
            Csharp),
        new("ts", [".ts", ".tsx", ".js", ".jsx"], @"^export[[:space:]]",
            FirstMatch(Rx(@"^export\s+(?:default\s+)?(?:declare\s+)?(?:async\s+)?(?:abstract\s+)?(class|interface|enum|type|function\*?|const)\s+(\w+)"))),
        new("py", [".py"], @"^(class|def|async def)[[:space:]]",
            FirstMatch(Rx(@"^(class|def|async\s+def)\s+([A-Za-z]\w*)"))),
        new("go", [".go"], @"^(func|type)[[:space:]]",
            FirstMatch(Rx(@"^(func|type)\s+(?:\([^)]*\)\s*)?([A-Z]\w*)"))),
        new("rs", [".rs"], @"^[[:space:]]*pub[[:space:]]",
            FirstMatch(Rx(@"^\s*pub(?:\([^)]*\))?\s+(?:async\s+)?(?:unsafe\s+)?(fn|struct|enum|trait|type|mod)\s+(\w+)"))),
    ];
}
