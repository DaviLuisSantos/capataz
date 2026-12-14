using System.Text;

namespace Capataz.Core.Workspaces;

/// <summary>
/// Builds the project context block (instructions + knowledge) for prompt injection.
/// </summary>
public static class WorkspaceContextBuilder
{
    public const int DefaultMaxChars = 16_000;
    public const int MaxFileChars = 4_000;

    /// <summary>
    /// Builds the stable Markdown context block for a workspace (project), returning null when empty.
    /// </summary>
    /// <param name="detail">Workspace detail with context items.</param>
    /// <param name="repoRoot">Root path of the repository (for repo_path items).</param>
    /// <param name="maxChars">Total character budget for the context block.</param>
    /// <param name="filesRoot">Optional root path for uploaded files (e.g. <DataDirectory>/workspace-files/{workspaceId}).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Markdown context block or null if empty.</returns>
    public static async Task<string?> BuildAsync(
        WorkspaceDetail detail,
        string? repoRoot,
        int maxChars = DefaultMaxChars,
        string? filesRoot = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(detail.Workspace.Instructions) && (detail.ContextItems == null || detail.ContextItems.Count == 0))
            return null;

        var sb = new StringBuilder();
        var remaining = maxChars;

        // Block 1: Project instructions
        if (!string.IsNullOrWhiteSpace(detail.Workspace.Instructions))
        {
            var instr = detail.Workspace.Instructions.Trim();
            var header = "## Project instructions\n";
            var needed = header.Length + instr.Length + 1; // +1 for newline
            if (needed <= remaining)
            {
                sb.Append(header).Append(instr).Append('\n');
                remaining -= needed;
            }
            else if (remaining > header.Length + 10)
            {
                var trimmed = instr[..Math.Max(0, remaining - header.Length - 1)];
                sb.Append(header).Append(trimmed).Append('\n');
                remaining = 0;
            }
            else
            {
                remaining = 0;
            }
        }

        // Block 2: Project knowledge (pinned first, then sort order)
        var items = detail.ContextItems?
            .OrderByDescending(i => i.Pinned)
            .ThenBy(i => i.SortOrder)
            .ToList() ?? [];

        if (items.Count > 0 && remaining > 0)
        {
            sb.Append("## Project knowledge\n");
            remaining -= "## Project knowledge\n".Length;

            var overflowPaths = new List<string>();

            foreach (var item in items)
            {
                if (remaining <= 0)
                {
                    if (item.Kind == WorkspaceContextKinds.RepoPath)
                        overflowPaths.Add(item.Value);
                    continue;
                }

                if (item.Kind == WorkspaceContextKinds.Note)
                {
                    var noteHeader = $"\n### {item.Label}\n";
                    var noteContent = item.Value.Trim();
                    var needed = noteHeader.Length + noteContent.Length + 1;
                    if (needed <= remaining)
                    {
                        sb.Append(noteHeader).Append(noteContent).Append('\n');
                        remaining -= needed;
                    }
                    else if (remaining > noteHeader.Length + 10)
                    {
                        var trimmed = noteContent[..Math.Max(0, remaining - noteHeader.Length - 1)];
                        sb.Append(noteHeader).Append(trimmed).Append('\n');
                        remaining = 0;
                    }
                    else
                    {
                        remaining = 0;
                    }
                }
                else if (item.Kind == WorkspaceContextKinds.File && !string.IsNullOrWhiteSpace(filesRoot))
                {
                    var filePath = TryResolveFile(filesRoot, item.Value);
                    if (filePath is null)
                    {
                        // Silently ignore invalid paths
                        continue;
                    }

                    string fileContent;
                    try
                    {
                        fileContent = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // File not readable, skip silently
                        continue;
                    }

                    var fileHeader = $"\n### {item.Label}\n";
                    var maxContent = Math.Min(MaxFileChars, remaining - fileHeader.Length - 1);
                    if (maxContent <= 0)
                    {
                        // File doesn't fit in remaining budget, add to overflow
                        overflowPaths.Add(item.Value);
                        continue;
                    }

                    var contentToUse = fileContent;
                    if (fileContent.Length > MaxFileChars)
                    {
                        contentToUse = fileContent[..MaxFileChars] + "\n[... truncated]";
                    }

                    var needed = fileHeader.Length + contentToUse.Length + 1;
                    if (needed <= remaining)
                    {
                        sb.Append(fileHeader).Append(contentToUse).Append('\n');
                        remaining -= needed;
                    }
                    else
                    {
                        // File doesn't fit in remaining budget, add to overflow
                        overflowPaths.Add(item.Value);
                    }
                }
                else if (item.Kind == WorkspaceContextKinds.RepoPath && !string.IsNullOrWhiteSpace(repoRoot))
                {
                    var filePath = TryResolveRepoFile(repoRoot, item.Value);
                    if (filePath is null)
                    {
                        // Silently ignore invalid paths (path traversal, absolute, outside repo)
                        continue;
                    }

                    string fileContent;
                    try
                    {
                        fileContent = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // File not readable, skip silently
                        continue;
                    }

                    var fileHeader = $"\n### {item.Label}\n";
                    var maxContent = Math.Min(MaxFileChars, remaining - fileHeader.Length - 1);
                    if (maxContent <= 0)
                    {
                        overflowPaths.Add(item.Value);
                        continue;
                    }

                    var truncated = false;
                    var contentToUse = fileContent;
                    if (fileContent.Length > MaxFileChars)
                    {
                        contentToUse = fileContent[..MaxFileChars] + "\n[... truncated]";
                        truncated = true;
                    }

                    var needed = fileHeader.Length + contentToUse.Length + 1;
                    if (needed <= remaining)
                    {
                        sb.Append(fileHeader).Append(contentToUse).Append('\n');
                        remaining -= needed;
                    }
                    else
                    {
                        // File doesn't fit in remaining budget, add to overflow
                        overflowPaths.Add(item.Value);
                    }
                }
            }

            // Add overflow list
            if (overflowPaths.Count > 0)
            {
                var overflowHeader = "\n### Additional project files (read on demand)\n";
                var overflowContent = string.Join("\n", overflowPaths.Select(p => $"- {p}"));
                var needed = overflowHeader.Length + overflowContent.Length + 1;
                if (needed <= remaining)
                {
                    sb.Append(overflowHeader).Append(overflowContent).Append('\n');
                }
            }
        }

        var result = sb.ToString().TrimEnd('\n');
        return string.IsNullOrEmpty(result) ? null : result;
    }

    private static string? TryResolveRepoFile(string repoRoot, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        // Reject absolute paths
        if (Path.IsPathRooted(relativePath))
            return null;

        // Reject path traversal attempts
        if (relativePath.Contains("..", StringComparison.Ordinal))
            return null;

        try
        {
            var repoRootFull = Path.GetFullPath(repoRoot);
            var combined = Path.GetFullPath(Path.Combine(repoRootFull, relativePath));

            // Ensure the resolved path is within the repo root
            if (!combined.StartsWith(repoRootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && combined != repoRootFull)
                return null;

            if (!File.Exists(combined))
                return null;

            return combined;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryResolveFile(string filesRoot, string storedName)
    {
        if (string.IsNullOrWhiteSpace(storedName))
            return null;

        // Reject absolute paths
        if (Path.IsPathRooted(storedName))
            return null;

        // Reject path traversal attempts
        if (storedName.Contains("..", StringComparison.Ordinal))
            return null;

        try
        {
            var filesRootFull = Path.GetFullPath(filesRoot);
            var combined = Path.GetFullPath(Path.Combine(filesRootFull, storedName));

            // Ensure the resolved path is within the files root
            if (!combined.StartsWith(filesRootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && combined != filesRootFull)
                return null;

            if (!File.Exists(combined))
                return null;

            return combined;
        }
        catch
        {
            return null;
        }
    }
}
