using System.Text;

namespace Capataz.Core.Workspaces;

/// <param name="Name">The name of the file in <see cref="WorkspaceAttachments.Folder"/>, unique among the attachments.</param>
/// <param name="Path">Where the workspace keeps it.</param>
public sealed record WorkspaceAttachment(string Name, string Path)
{
    public bool IsImage => System.IO.Path.GetExtension(Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp";
}

/// <summary>The files of a workspace that a model has to open as files, since their content is not in the context.</summary>
public static class WorkspaceAttachments
{
    /// <summary>Where a worktree gets them, relative to its root.</summary>
    public const string Folder = ".capataz/anexos";

    /// <summary>Where a worker says, in <see cref="Folder"/>, which attachments go into the project.</summary>
    public const string CopyList = "copiar.txt";

    public static string FilesRoot(DataPaths paths, string workspaceId) => Path.Combine(paths.Root, "workspace-files", workspaceId);

    public static async Task<IReadOnlyList<WorkspaceAttachment>> ListAsync(
        IWorkspaceStore workspaces, DataPaths paths, string? workspaceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspaceId)
            || await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false) is not { } detail)
            return [];

        var root = FilesRoot(paths, workspaceId);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<WorkspaceAttachment>();
        foreach (var item in detail.ContextItems)
        {
            if (!string.Equals(item.Kind, WorkspaceContextKinds.File, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(item.Value) != item.Value
                || !(WorkspaceFileStore.IsBinaryName(item.Value) || item.Value.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)))
                continue;
            var path = Path.Combine(root, item.Value);
            if (!File.Exists(path))
                continue;

            // The label can be edited by the user; the stored name is always a valid file name.
            var stored = item.Value[(item.Value.IndexOf('_') + 1)..];
            var name = stored;
            for (var n = 2; !names.Add(name); n++)
                name = $"{Path.GetFileNameWithoutExtension(stored)}-{n}{Path.GetExtension(stored)}";
            found.Add(new WorkspaceAttachment(name, path));
        }
        return found;
    }

    /// <summary>Copies them into the worktree, in a folder that git ignores: no commit ever has them.</summary>
    public static void CopyInto(string worktree, IReadOnlyList<WorkspaceAttachment> attachments)
    {
        if (attachments.Count == 0)
            return;
        var folder = Path.Combine(worktree, Folder);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".gitignore"), "*\n");
        foreach (var attachment in attachments)
            File.Copy(attachment.Path, Path.Combine(folder, attachment.Name), overwrite: true);
    }

    /// <summary>
    /// Copies into the project the attachments the worker listed in <see cref="CopyList"/>: most workers write only text, so
    /// they cannot copy an image or a font. A line that names no attachment or leaves the worktree is ignored.
    /// </summary>
    public static void CopyRequested(string worktree)
    {
        var root = Path.GetFullPath(worktree);
        var folder = Path.Combine(root, Folder);
        var list = Path.Combine(folder, CopyList);
        if (!File.Exists(list))
            return;
        foreach (var line in File.ReadAllLines(list))
        {
            if (line.Split("->", StringSplitOptions.TrimEntries) is not [var name, var target]
                || name.Length == 0 || Path.GetFileName(name) != name || name is CopyList or ".gitignore"
                || target.Length == 0 || target.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || target.Contains(':'))
                continue;
            var source = Path.Combine(folder, name);
            var destination = Path.GetFullPath(target.EndsWith('/') ? target + name : target, root);
            if (!File.Exists(source) || !StaysInside(root, destination))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
        }
    }

    /// <summary>Inside the worktree, outside <c>.git</c> and <c>.capataz</c>, and reached through no link.</summary>
    private static bool StaysInside(string root, string path)
    {
        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
        // Windows drops dots and spaces at the end of a name, so ".git." is .git.
        if (Path.IsPathRooted(parts[0]) || parts[0].TrimEnd('.', ' ').ToLowerInvariant() is "" or ".git" or ".capataz")
            return false;
        var current = root;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            if (Directory.Exists(current) && (part == parts[^1] && current == path || IsLink(current)) || File.Exists(current) && IsLink(current))
                return false;
        }
        return true;
    }

    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    /// <summary>What the lead and the workers of a job read about them; null when there are none.</summary>
    public static string? WorktreeNote(IReadOnlyList<WorkspaceAttachment> attachments)
    {
        if (attachments.Count == 0)
            return null;
        var sb = new StringBuilder();
        sb.AppendLine($"Files the user attached, in {Folder}/ of each worker's worktree. Git ignores that folder and nothing outside the "
            + $"worker sees it. For a file the delivery uses, write {Folder}/{CopyList} with one line per file, \"name -> path in the project\" "
            + "(for example \"logo.png -> assets/logo.png\"), and reference it by that path: Capataz copies it when you finish.");
        foreach (var attachment in attachments)
            sb.AppendLine($"- {Folder}/{attachment.Name}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>What a chat that can read the workspace's folder is told about them; null when there are none.</summary>
    public static string? ChatNote(IReadOnlyList<WorkspaceAttachment> attachments) => attachments.Count == 0 ? null
        : "Files the user attached; open one with Read when the message is about it:\n"
            + string.Join('\n', attachments.Select(a => $"- {a.Path}"));
}
