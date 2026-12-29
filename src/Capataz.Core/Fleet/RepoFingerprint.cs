using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Capataz.Core.Git;
using Capataz.Core.Stats;

namespace Capataz.Core.Fleet;

/// <summary>
/// The same key for the same project on every installation, whatever folder it is in: a hash of the address of its
/// <c>origin</c>. Without one, a hash of the folder, which only matches itself.
/// </summary>
public sealed class RepoFingerprint(GitClient git)
{
    private readonly ConcurrentDictionary<string, string> _known = new(StringComparer.Ordinal);

    public async Task<string> OfAsync(string repoPath, CancellationToken ct)
    {
        var path = ArmStatistics.RepoKey(repoPath);
        if (path.Length == 0)
            return "";
        if (_known.TryGetValue(path, out var known))
            return known;

        string? origin = null;
        if (Directory.Exists(repoPath))
        {
            var result = await git.RunAsync(repoPath, ["remote", "get-url", "origin"], ct).ConfigureAwait(false);
            if (result.Success)
                origin = Normalize(result.StdOut);
        }
        return _known[path] = origin is { Length: > 0 } ? "origin-" + Hash(origin) : "folder-" + Hash(path);
    }

    /// <summary><c>git@github.com:Owner/Repo.git</c> and <c>https://user:key@github.com/owner/repo</c> are both <c>github.com/owner/repo</c>.</summary>
    public static string Normalize(string url)
    {
        var text = url.Trim().ToLowerInvariant();
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
            text = text[(scheme + 3)..];
        var host = text.IndexOf('/');
        var user = text.LastIndexOf('@', host < 0 ? text.Length - 1 : host);
        if (user >= 0)
            text = text[(user + 1)..];
        // Only the short ssh form has the path after a colon; elsewhere it is a port.
        if (scheme < 0 && text.IndexOf(':') is > 1 and var colon)
            text = text[..colon] + "/" + text[(colon + 1)..].TrimStart('/');
        text = text.TrimEnd('/');
        return text.EndsWith(".git", StringComparison.Ordinal) ? text[..^4] : text;
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 8));
}
