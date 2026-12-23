using System.Text;
using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>
/// Extracts repository-relative file paths cited in a job prompt and reads their contents so tool-less
/// planning leads (such as OpenRouter or Gemini) can plan concrete edits without emitting read-only subtasks.
/// </summary>
public static partial class ReferencedFilesReader
{
    public const int DefaultMaxTotalChars = 24_000;
    public const int DefaultMaxFileChars = 16_000;

    private static readonly HashSet<string> KnownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".json", ".yaml", ".yml", ".cs", ".csproj",
        ".ts", ".tsx", ".js", ".jsx", ".css", ".html", ".py",
        ".sql", ".xml", ".toml", ".ps1", ".sh"
    };

    [GeneratedRegex(@"[^\s""'`<>()\[\]{},;]+")]
    private static partial Regex CandidateToken();

    [GeneratedRegex(@"\.[A-Za-z][A-Za-z0-9]{0,7}$")]
    private static partial Regex HasExtension();

    /// <summary>
    /// Extracts deduplicated repository-relative file paths mentioned in <paramref name="prompt"/>.
    /// Ignores URLs, absolute paths, Windows drive paths, and any path containing <c>..</c>.
    /// </summary>
    public static IReadOnlyList<string> ExtractPaths(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        foreach (Match m in CandidateToken().Matches(prompt))
        {
            var raw = m.Value.Trim('`', '"', '\'', '(', ')', '[', ']', '{', '}', ',', ';', ':');
            raw = raw.TrimEnd('.');
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            if (raw.Contains("://", StringComparison.Ordinal)
                || raw.StartsWith('/')
                || raw.StartsWith('\\')
                || (raw.Length >= 2 && raw[1] == ':')
                || raw.Contains("..", StringComparison.Ordinal)
                || Path.IsPathRooted(raw))
            {
                continue;
            }

            var normalized = raw.Replace('\\', '/');
            while (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized[2..];

            if (string.IsNullOrWhiteSpace(normalized) || normalized.EndsWith('/'))
                continue;

            var ext = Path.GetExtension(normalized);
            var isKnownExt = !string.IsNullOrEmpty(ext) && KnownExtensions.Contains(ext);
            var hasSlashAndExt = normalized.Contains('/', StringComparison.Ordinal) && HasExtension().IsMatch(normalized);
            if (!isKnownExt && !hasSlashAndExt)
                continue;

            if (seen.Add(normalized))
                result.Add(normalized);
        }

        return result;
    }

    /// <summary>The same, where an absolute path inside <paramref name="sourceRoot"/> counts as relative.</summary>
    internal static IReadOnlyList<string> ExtractPaths(string? prompt, string? sourceRoot) =>
        ExtractPaths(prompt is null ? null : StripRoot(prompt, sourceRoot));

    /// <summary>
    /// Reads existing non-binary referenced files under <paramref name="repoRoot"/> within the given character budgets.
    /// Returns null when no cited file exists or fits.
    /// </summary>
    /// <param name="sourceRoot">
    /// Repository the request was written against, when <paramref name="repoRoot"/> is a checkout of it: an absolute
    /// path cited inside it is read as the same relative path.
    /// </param>
    public static async Task<string?> ReadAsync(
        string repoRoot,
        string? prompt,
        int maxTotalChars = DefaultMaxTotalChars,
        int maxFileChars = DefaultMaxFileChars,
        CancellationToken ct = default,
        string? sourceRoot = null)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return null;
        return await ReadPathsAsync(repoRoot, ExtractPaths(StripRoot(prompt, sourceRoot)), maxTotalChars, maxFileChars, ct)
            .ConfigureAwait(false);
    }

    /// <summary><see cref="ReadAsync"/> for paths already known, relative to <paramref name="repoRoot"/>; they may contain spaces.</summary>
    public static async Task<string?> ReadPathsAsync(
        string repoRoot,
        IReadOnlyList<string> paths,
        int maxTotalChars = DefaultMaxTotalChars,
        int maxFileChars = DefaultMaxFileChars,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || paths.Count == 0 || maxTotalChars <= 0 || maxFileChars <= 0)
            return null;

        string repoRootFull;
        try
        {
            repoRootFull = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }

        const string header =
            "## Referenced files (from the request)\n"
            + "The prompt refers to these repository files; their contents are included below so you can plan concrete implementation subtasks directly without creating a subtask to read them.\n";

        var sb = new StringBuilder();
        var remaining = maxTotalChars - header.Length;
        if (remaining <= 20)
            return null;

        var includedAny = false;
        foreach (var relativePath in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (remaining <= 0)
                break;

            var fullPath = TryResolveInsideRepo(repoRootFull, relativePath);
            if (fullPath is null)
                continue;

            string? content;
            try
            {
                var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
                if (IsBinary(bytes))
                    continue;
                content = Encoding.UTF8.GetString(bytes);
                if (content.Length > 0 && content[0] == '\uFEFF')
                    content = content[1..];
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                continue;
            }

            var sectionHeader = $"\n### {relativePath}\n";
            var availableForContent = Math.Min(maxFileChars, remaining - sectionHeader.Length - 1);
            if (availableForContent <= 20)
                break;

            const string suffix = "\n[... truncated]";
            string toAppend;
            if (content.Length > availableForContent)
            {
                var cut = Math.Max(0, availableForContent - suffix.Length);
                toAppend = content[..cut] + suffix;
            }
            else
            {
                toAppend = content;
            }

            if (!includedAny)
            {
                sb.Append(header);
                includedAny = true;
            }

            sb.Append(sectionHeader).Append(toAppend).Append('\n');
            remaining -= sectionHeader.Length + toAppend.Length + 1;
        }

        return includedAny ? sb.ToString().TrimEnd() : null;
    }

    // Done on the whole prompt, before tokenizing, because the root itself may contain spaces.
    private static string StripRoot(string prompt, string? root)
    {
        var segments = root?.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments is not { Length: > 0 })
            return prompt;

        var lead = root![0] is '/' or '\\' ? @"[\\/]+" : "";
        var pattern = @"(?<![\w.\\/-])" + lead + string.Join(@"[\\/]+", segments.Select(Regex.Escape)) + @"[\\/]+";
        return Regex.Replace(prompt, pattern, "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static bool Exists(string repoRoot, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(relativePath))
            return false;

        string repoRootFull;
        try
        {
            repoRootFull = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        var resolved = TryResolveInsideRepo(repoRootFull, relativePath);
        return resolved is not null;
    }

    private static string? TryResolveInsideRepo(string repoRootFull, string relativePath)
    {
        try
        {
            var combined = Path.GetFullPath(Path.Combine(repoRootFull, relativePath));
            var prefix = repoRootFull + Path.DirectorySeparatorChar;
            if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;
            return File.Exists(combined) ? combined : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsBinary(byte[] bytes)
    {
        var checkLen = Math.Min(bytes.Length, 4096);
        for (var i = 0; i < checkLen; i++)
        {
            if (bytes[i] == 0)
                return true;
        }
        return false;
    }
}
