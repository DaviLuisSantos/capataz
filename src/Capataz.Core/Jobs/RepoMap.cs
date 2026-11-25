using System.Text;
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

    public static async Task<string?> BuildAsync(GitClient git, string repo, string commit, int maxChars, CancellationToken ct)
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
        return sb.ToString().TrimEnd('\n');
    }
}
