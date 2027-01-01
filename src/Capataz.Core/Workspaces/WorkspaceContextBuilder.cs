using System.Text;
using Capataz.Core.Artifacts;

namespace Capataz.Core.Workspaces;

/// <summary>
/// Builds the project context block (instructions + knowledge) for prompt injection.
/// </summary>
public static class WorkspaceContextBuilder
{
    public const int DefaultMaxChars = 16_000;
    public const int MaxFileChars = 4_000;

    private const string PartialNotice = "[partial file: only the sections that match the request, in document order]\n";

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
        var result = await BuildWithReportAsync(detail, repoRoot, maxChars, MaxFileChars, filesRoot, ct).ConfigureAwait(false);
        return result.Text;
    }

    /// <summary>
    /// Builds the stable Markdown context block for a workspace (project) and reports how the character budget was used,
    /// returning <c>Text = null</c> when the block is empty.
    /// </summary>
    /// <param name="detail">Workspace detail with context items.</param>
    /// <param name="repoRoot">Root path of the repository (for repo_path items).</param>
    /// <param name="maxChars">Total character budget for the context block.</param>
    /// <param name="maxFileChars">Maximum characters read from a single file before truncation.</param>
    /// <param name="filesRoot">Optional root path for uploaded files (e.g. <DataDirectory>/workspace-files/{workspaceId}).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="query">The request being worked on: a file above <paramref name="maxFileChars"/> then enters by its
    /// matching sections instead of its beginning.</param>
    /// <param name="inWorktree">The uploaded text files the reader also has as files (stored name, path): one that does not fit
    /// whole is only pointed at, instead of entering in part.</param>
    /// <param name="chat">Optional snapshot of source versions and selected excerpts for conversation resumption.</param>
    /// <returns>The built block and its budget report.</returns>
    public static async Task<WorkspaceContextBuildResult> BuildWithReportAsync(
        WorkspaceDetail detail,
        string? repoRoot,
        int maxChars = DefaultMaxChars,
        int maxFileChars = MaxFileChars,
        string? filesRoot = null,
        CancellationToken ct = default,
        string? query = null,
        IReadOnlyDictionary<string, string>? inWorktree = null, ChatContext? chat = null)
    {
        chat?.Begin(detail);
        var items = detail.ContextItems?
            .OrderByDescending(i => i.Pinned)
            .ThenBy(i => i.SortOrder)
            .ToList() ?? [];
        var budgets = new List<WorkspaceContextItemBudget>(items.Count);

        if (string.IsNullOrWhiteSpace(detail.Workspace.Instructions) && items.Count == 0)
            return new WorkspaceContextBuildResult(null, 0, maxChars, 0, false, budgets);

        var sb = new StringBuilder();
        var remaining = maxChars;
        var instructionsChars = 0;
        var instructionsTruncated = false;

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
                instructionsChars = instr.Length;
            }
            else if (remaining > header.Length + 10)
            {
                var trimmed = instr[..Math.Max(0, remaining - header.Length - 1)];
                sb.Append(header).Append(trimmed).Append('\n');
                instructionsChars = trimmed.Length;
                instructionsTruncated = true;
                remaining = 0;
            }
            else
            {
                instructionsTruncated = true;
                remaining = 0;
            }
        }

        // Block 2: Project knowledge (pinned first, then sort order)
        if (items.Count > 0 && remaining > 0)
        {
            sb.Append("## Project knowledge\n");
            remaining -= "## Project knowledge\n".Length;

            var overflowPaths = new List<string>();

            foreach (var item in items)
            {
                var originalChars = item.Kind == WorkspaceContextKinds.Note ? item.Value.Trim().Length : 0;
                var includedChars = 0;
                var truncated = false;
                var overflow = false;
                var missing = false;

                if (remaining <= 0)
                {
                    if (item.Kind == WorkspaceContextKinds.RepoPath)
                        overflowPaths.Add(item.Value);
                    budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, false, true, false));
                    continue;
                }

                if (item.Kind == WorkspaceContextKinds.Note)
                {
                    var noteHeader = $"\n### {item.Label}\n";
                    var noteContent = item.Value.Trim();
                    if (chat is not null && noteContent.Length > maxFileChars && remaining > noteHeader.Length + 64)
                    {
                        noteContent = chat.Select(item, noteContent, query, repoRoot, Math.Min(maxFileChars, remaining - noteHeader.Length - 1));
                        truncated = true;
                    }
                    var needed = noteHeader.Length + noteContent.Length + 1;
                    if (needed <= remaining)
                    {
                        sb.Append(noteHeader).Append(noteContent).Append('\n');
                        remaining -= needed;
                        includedChars = noteContent.Length;
                    }
                    else if (remaining > noteHeader.Length + 10)
                    {
                        var trimmed = noteContent[..Math.Max(0, remaining - noteHeader.Length - 1)];
                        sb.Append(noteHeader).Append(trimmed).Append('\n');
                        includedChars = trimmed.Length;
                        truncated = true;
                        remaining = 0;
                    }
                    else
                    {
                        overflow = true;
                        remaining = 0;
                    }
                }
                else if (item.Kind == WorkspaceContextKinds.File && !string.IsNullOrWhiteSpace(filesRoot))
                {
                    var filePath = TryResolveFile(filesRoot, item.Value);
                    if (filePath is null)
                    {
                        budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, false, false, true));
                        continue;
                    }

                    if (WorkspaceFileStore.IsBinaryName(item.Value))
                    {
                        string line;
                        try
                        {
                            var length = new FileInfo(filePath).Length;
                            var head = new byte[4096];
                            int headLength;
                            await using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true))
                            {
                                headLength = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                            }

                            var mime = MimeSniffer.Detect(head.AsSpan(0, headLength), item.Value);
                            var sizeKb = Math.Max(1, (length + 1023) / 1024);
                            line = $"\nanexo: {item.Label}, {mime}, {sizeKb} kB\n";
                        }
                        catch when (!ct.IsCancellationRequested)
                        {
                            budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, false, false, true));
                            continue;
                        }

                        originalChars = line.Length;
                        if (line.Length <= remaining)
                        {
                            sb.Append(line);
                            remaining -= line.Length;
                            includedChars = line.Length;
                        }
                        else
                        {
                            overflowPaths.Add(item.Value);
                            overflow = true;
                        }
                    }
                    else
                    {
                        string fileContent;
                        try
                        {
                            fileContent = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
                        }
                        catch when (!ct.IsCancellationRequested)
                        {
                            budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, false, false, true));
                            continue;
                        }

                        chat?.Observe(item, fileContent);
                        originalChars = fileContent.Length;
                        var fileHeader = $"\n### {item.Label}\n";
                        if (inWorktree?.GetValueOrDefault(item.Value) is { } whole
                            && fileContent.Length > Math.Min(maxFileChars, remaining - fileHeader.Length - 1))
                        {
                            var pointer = $"{fileHeader}[{fileContent.Length} characters, not shown here: read the whole file in {whole}]\n";
                            // Without room for this line, the list of the attachments still names the file.
                            var fits = pointer.Length <= remaining;
                            if (fits)
                            {
                                sb.Append(pointer);
                                remaining -= pointer.Length;
                            }
                            budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, fits, !fits, false));
                            continue;
                        }
                        var maxContent = Math.Min(maxFileChars, remaining - fileHeader.Length - 1);
                        if (maxContent <= 0)
                        {
                            overflowPaths.Add(item.Value);
                            budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, false, true, false));
                            continue;
                        }

                        var (contentToUse, contentChars) = chat is not null && fileContent.Length > maxContent
                            ? (chat.Select(item, fileContent, query, repoRoot, maxContent), maxContent)
                            : FitFile(fileContent, maxFileChars, query, repoRoot);
                        truncated = fileContent.Length > (chat is null ? maxFileChars : maxContent);
                        if (chat is not null) contentChars = contentToUse.Length;

                        var needed = fileHeader.Length + contentToUse.Length + 1;
                        if (needed <= remaining)
                        {
                            sb.Append(fileHeader).Append(contentToUse).Append('\n');
                            remaining -= needed;
                            includedChars = contentChars;
                        }
                        else
                        {
                            overflowPaths.Add(item.Value);
                            overflow = true;
                        }
                    }
                }
                else if (item.Kind == WorkspaceContextKinds.RepoPath && !string.IsNullOrWhiteSpace(repoRoot))
                {
                    var filePath = TryResolveRepoFile(repoRoot, item.Value);
                    if (filePath is null)
                    {
                        budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, false, false, true));
                        continue;
                    }

                    string fileContent;
                    try
                    {
                        fileContent = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
                    }
                    catch when (!ct.IsCancellationRequested)
                    {
                        budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, false, false, true));
                        continue;
                    }

                    chat?.Observe(item, fileContent);
                    originalChars = fileContent.Length;
                    var fileHeader = $"\n### {item.Label}\n";
                    var maxContent = Math.Min(maxFileChars, remaining - fileHeader.Length - 1);
                    if (maxContent <= 0)
                    {
                        overflowPaths.Add(item.Value);
                        budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, false, true, false));
                        continue;
                    }

                    var (contentToUse, contentChars) = chat is not null && fileContent.Length > maxContent
                        ? (chat.Select(item, fileContent, query, repoRoot, maxContent), maxContent)
                        : FitFile(fileContent, maxFileChars, query, repoRoot);
                    truncated = fileContent.Length > (chat is null ? maxFileChars : maxContent);
                    if (chat is not null) contentChars = contentToUse.Length;

                    var needed = fileHeader.Length + contentToUse.Length + 1;
                    if (needed <= remaining)
                    {
                        sb.Append(fileHeader).Append(contentToUse).Append('\n');
                        remaining -= needed;
                        includedChars = contentChars;
                    }
                    else
                    {
                        overflowPaths.Add(item.Value);
                        overflow = true;
                    }
                }
                else
                {
                    missing = true;
                }

                budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, includedChars, originalChars, truncated, overflow, missing));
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
        else
        {
            foreach (var item in items)
            {
                var originalChars = item.Kind == WorkspaceContextKinds.Note ? item.Value.Trim().Length : 0;
                budgets.Add(new WorkspaceContextItemBudget(item.Id, item.Label, item.Kind, item.Pinned, 0, originalChars, false, true, false));
            }
        }

        var result = sb.ToString().TrimEnd('\n');
        var text = string.IsNullOrEmpty(result) ? null : result;
        return new WorkspaceContextBuildResult(
            text,
            text?.Length ?? 0,
            maxChars,
            instructionsChars,
            instructionsTruncated,
            budgets);
    }

    // A file that fits enters whole; a longer one by the sections that match the query, else by its beginning.
    private static (string Content, int IncludedChars) FitFile(string content, int maxFileChars, string? query, string? repoKey)
    {
        if (content.Length <= maxFileChars)
            return (content, content.Length);

        if (!string.IsNullOrWhiteSpace(query) && DocumentSections.Select(content, query, repoKey, maxFileChars) is { } sections)
            return (PartialNotice + sections, sections.Length);

        return (content[..maxFileChars] + "\n[... truncated]", maxFileChars);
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
