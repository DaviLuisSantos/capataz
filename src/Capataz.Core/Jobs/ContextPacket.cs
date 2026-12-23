using System.Text;
using Capataz.Core.Git;

namespace Capataz.Core.Jobs;

/// <summary>
/// The files of a subtask copied into its worker prompt, so that the worker starts editing instead of reading: first the
/// files it creates or edits, then the ones the lead read to decide (<see cref="Subtask.ContextFiles"/>), then the
/// repository map lines of their folders. Never longer than <see cref="ContextPacketOptions.MaxChars"/>.
/// </summary>
public static class ContextPacket
{
    private const int MaxRepoMapChars = 4000;
    private const int BinaryProbeChars = 8192;
    private const string ReadFromWorkingCopy = "changed by a subtask yours depends on: read it from your working copy";

    /// <summary>Reads a file as it is at <paramref name="commit"/>; null when it is not a file there.</summary>
    public static Func<string, CancellationToken, Task<string?>> GitReader(string repoPath, string commit)
    {
        var git = new GitClient();
        return async (path, ct) =>
        {
            try
            {
                // "cat-file blob" and not "show": a folder must give nothing, not the list of its entries.
                var result = await git.RunAsync(repoPath, ["cat-file", "blob", $"{commit}:{path}"], ct).ConfigureAwait(false);
                return result.Success ? result.StdOut : null;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        };
    }

    /// <param name="read">Content of a repository path at the base commit, or null when it does not exist there.</param>
    /// <param name="staleFiles">Files (or folders ending in "/") changed by subtasks this one depends on: named, never copied.</param>
    /// <returns>The packet, or null when it is turned off or there is no file to show or name.</returns>
    public static async Task<string?> BuildAsync(
        Subtask subtask, Func<string, CancellationToken, Task<string?>> read, IReadOnlySet<string> staleFiles,
        string? repoMap, ContextPacketOptions options, CancellationToken ct)
    {
        if (!options.Enabled || options.MaxChars <= 0)
            return null;

        var paths = (subtask.Files ?? [])
            .Concat((subtask.ContextFiles ?? []).Take(PlanSchema.MaxContextFiles))
            .Select(Normalize)
            .Where(IsSafe)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
            return null;

        // Room kept for the names listed after the contents.
        var reserve = Math.Min(options.MaxChars / 4, paths.Sum(p => p.Length + ReadFromWorkingCopy.Length + 8));
        var sb = new StringBuilder();
        var shown = new List<string>();
        var stale = new List<string>();
        var left = new List<string>();
        foreach (var path in paths)
        {
            if (staleFiles.Any(s => PlanValidator.Overlaps(s, path)))
            {
                stale.Add(path);
                continue;
            }

            var content = await read(path, ct).ConfigureAwait(false);
            if (content is null || content.AsSpan(0, Math.Min(content.Length, BinaryProbeChars)).Contains('\0'))
                continue;
            if (left.Count == 0)
            {
                var block = Block(path, content, options.MaxFileChars);
                if (sb.Length + block.Length <= options.MaxChars - reserve)
                {
                    sb.Append(block);
                    shown.Add(path);
                    continue;
                }
            }

            left.Add(path);
        }

        if (shown.Count == 0 && stale.Count == 0 && left.Count == 0)
            return null;

        foreach (var path in stale)
            AppendWithin(sb, $"- {path} ({ReadFromWorkingCopy})\n", options.MaxChars);
        if (left.Count > 0)
        {
            AppendWithin(sb, "Not included (read them if you need them):\n", options.MaxChars);
            foreach (var path in left)
                AppendWithin(sb, $"- {path}\n", options.MaxChars);
        }

        var map = MapLines(repoMap, shown.Concat(stale).Concat(left), Math.Min(MaxRepoMapChars, options.MaxChars - sb.Length - 64));
        if (map.Length > 0)
            AppendWithin(sb, "\nRepository map (folders of these files):\n" + map, options.MaxChars);

        var packet = sb.ToString().TrimEnd();
        return packet.Length == 0 ? null : packet;
    }

    private static void AppendWithin(StringBuilder sb, string text, int maxChars)
    {
        if (sb.Length + text.Length <= maxChars)
            sb.Append(text);
    }

    /// <summary>A path as a repository writes it: forward slashes and no leading "./".</summary>
    internal static string Normalize(string? path)
    {
        var p = (path ?? "").Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        return p;
    }

    /// <summary>A relative file path inside the repository; a colon would be a drive or git ref syntax.</summary>
    internal static bool IsSafe(string path) =>
        path.Length > 0
        && path[0] != '/'
        && path[^1] != '/'
        && !Path.IsPathRooted(path)
        && path.IndexOfAny([':', '\0', '\n', '\r']) < 0
        && !path.Split('/').Contains("..");

    /// <summary>One file with line numbers, cut at a whole line when it passes <paramref name="maxChars"/>.</summary>
    private static string Block(string path, string content, int maxChars)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var count = lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        var sb = new StringBuilder().Append("### ").Append(path).Append('\n');
        // Room for the truncation note.
        var limit = maxChars - 40;
        for (var i = 0; i < count; i++)
        {
            var line = $"{i + 1}| {lines[i]}\n";
            if (sb.Length + line.Length > limit)
            {
                sb.Append("...[truncated: ").Append(count - i).Append(" lines]\n");
                break;
            }

            sb.Append(line);
        }

        return sb.Append('\n').ToString();
    }

    /// <summary>The lines of the repository map about the folders of <paramref name="paths"/>: their file lists and symbols.</summary>
    private static string MapLines(string? repoMap, IEnumerable<string> paths, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(repoMap) || maxChars <= 0)
            return "";

        static string Folder(string path)
        {
            var slash = path.LastIndexOf('/');
            return slash < 0 ? "." : path[..slash];
        }

        var folders = paths.Select(Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        var symbols = false;
        var keep = false;
        foreach (var raw in repoMap.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line == "Public symbols:")
            {
                symbols = true;
                continue;
            }

            // Indented lines are the signatures of the file above them.
            if (!line.StartsWith(' '))
            {
                var colon = line.IndexOf(':');
                var head = colon < 0 ? "" : line[..colon];
                // Before the symbols a line is "folder: files"; after them, "path: symbols".
                keep = head.Length > 0 && folders.Contains(symbols ? Folder(head) : head);
            }

            if (!keep)
                continue;
            if (sb.Length + line.Length + 1 > maxChars)
                break;
            sb.Append(line).Append('\n');
        }

        return sb.ToString();
    }
}
