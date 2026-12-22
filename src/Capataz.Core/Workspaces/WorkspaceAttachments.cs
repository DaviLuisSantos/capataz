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

    /// <summary>What the lead and the workers of a job read about them; null when there are none.</summary>
    public static string? WorktreeNote(IReadOnlyList<WorkspaceAttachment> attachments)
    {
        if (attachments.Count == 0)
            return null;
        var sb = new StringBuilder();
        sb.AppendLine($"Files the user attached, in {Folder}/ of each worker's worktree. Git ignores that folder and nothing outside the "
            + "worker sees it: a file the delivery uses has to be copied into the project and referenced from there.");
        foreach (var attachment in attachments)
            sb.AppendLine($"- {Folder}/{attachment.Name}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>What a chat that can read the workspace's folder is told about them; null when there are none.</summary>
    public static string? ChatNote(IReadOnlyList<WorkspaceAttachment> attachments) => attachments.Count == 0 ? null
        : "Files the user attached; open one with Read when the message is about it:\n"
            + string.Join('\n', attachments.Select(a => $"- {a.Path}"));
}
