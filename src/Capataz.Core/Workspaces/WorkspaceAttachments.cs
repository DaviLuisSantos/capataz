using System.Security.Cryptography;
using System.Text;
using Capataz.Core.Contracts;
using Capataz.Core.Git;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Workspaces;

/// <param name="Name">The name of the file in <see cref="WorkspaceAttachments.Folder"/>, unique among the attachments.</param>
/// <param name="Path">Where the workspace keeps it.</param>
public sealed record WorkspaceAttachment(string Name, string Path)
{
    public bool IsImage => System.IO.Path.GetExtension(Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp";

    /// <summary>Text a worker reads as an input; it goes into the delivery only when the worker asks for it.</summary>
    public bool IsText => WorkspaceAttachments.IsTextName(Name);
}

/// <summary>
/// The files of a workspace that a model opens as files. A job of code gets only those whose content is not in the context;
/// the other kinds get the text ones too, since a report or a table is made from the whole file.
/// </summary>
public static class WorkspaceAttachments
{
    /// <summary>Where a worktree gets them, relative to its root.</summary>
    public const string Folder = ".capataz/anexos";

    /// <summary>Where a worker says, in <see cref="Folder"/>, which attachments go into the project.</summary>
    public const string CopyList = "copiar.txt";

    public static bool IsTextName(string name) => Path.GetExtension(name).ToLowerInvariant() is ".md" or ".txt" or ".csv" or ".json";

    public static string FilesRoot(DataPaths paths, string workspaceId) => Path.Combine(paths.Root, "workspace-files", workspaceId);

    /// <param name="kind">What the job delivers; the text files come with every kind but code, which is what null means.</param>
    /// <param name="repoPath">With <paramref name="baseCommit"/>, where the job starts from: a name the project already has in
    /// <see cref="Folder"/> is not used. Not looked at in a job of code, whose names stay as they are.</param>
    public static async Task<IReadOnlyList<WorkspaceAttachment>> ListAsync(
        IWorkspaceStore workspaces, DataPaths paths, string? workspaceId, CancellationToken ct, string? kind = null,
        string? repoPath = null, string? baseCommit = null, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceId)
            || await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false) is not { } detail)
            return [];

        var root = FilesRoot(paths, workspaceId);
        var withText = JobKinds.Normalize(kind) != JobKinds.Code;
        // An attachment never takes the name of the list a worker writes: its lines would be read as requests to copy.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CopyList };
        var found = new List<WorkspaceAttachment>();
        if (withText && repoPath is not null && baseCommit is not null && detail.ContextItems.Any(i => i.Kind == WorkspaceContextKinds.File))
        {
            var tracked = await new GitClient().RunAsync(repoPath, ["ls-tree", "--name-only", "-z", baseCommit, $"{Folder}/"], ct).ConfigureAwait(false);
            if (tracked.Success)
                names.UnionWith(tracked.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(p => Path.GetFileName(p)));
            else
                logger?.LogWarning("Could not list {Folder} in {Commit} of {Repo}, so an attachment may take the name of a file of the project: {Error}",
                    Folder, baseCommit, repoPath, tracked.StdErr.Trim());
        }
        foreach (var item in detail.ContextItems)
        {
            if (!string.Equals(item.Kind, WorkspaceContextKinds.File, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(item.Value) != item.Value
                || !(WorkspaceFileStore.IsBinaryName(item.Value) || item.Value.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
                    || (withText && IsTextName(item.Value))))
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
    /// <param name="textsHere">False when the reader itself does not have the texts in its folder, only the workers.</param>
    public static string? WorktreeNote(IReadOnlyList<WorkspaceAttachment> attachments, bool textsHere = true)
    {
        if (attachments.Count == 0)
            return null;
        var texts = attachments.Where(a => a.IsText).ToList();
        var others = attachments.Where(a => !a.IsText).ToList();
        return string.Join("\n\n", new[] { FilesNote(others), TextNote(texts, textsHere) }.Where(n => n is not null));
    }

    private static string? FilesNote(IReadOnlyList<WorkspaceAttachment> attachments)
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

    private static string? TextNote(IReadOnlyList<WorkspaceAttachment> attachments, bool here)
    {
        if (attachments.Count == 0)
            return null;
        var sb = new StringBuilder();
        sb.AppendLine($"Texts the user attached, to be read, in {Folder}/ of "
            + (here ? "the folder you work in and of each worker's worktree." : "each worker's worktree; you do not have them.")
            + " They are inputs, not part of the delivery: git ignores that folder, so do not edit them there nor link to them. One shown whole in the project knowledge "
            + $"needs no second reading. Only when the delivery must hold one of them, write {Folder}/{CopyList} with one line per "
            + "file, \"name -> path in the project\", and Capataz copies it when you finish.");
        foreach (var attachment in attachments)
            sb.AppendLine($"- {Folder}/{attachment.Name} ({Math.Max(1, (new FileInfo(attachment.Path).Length + 1023) / 1024)} kB)");
        return sb.ToString().TrimEnd();
    }

    /// <summary>What the texts are and say, for the key of a plan made from them; null when there are none.</summary>
    public static string? Fingerprint(IReadOnlyList<WorkspaceAttachment> attachments)
    {
        var texts = attachments.Where(a => a.IsText)
            .Select(a => $"{a.Name}:{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(a.Path)))}")
            .Order(StringComparer.Ordinal).ToList();
        return texts.Count == 0 ? null : string.Join('\n', texts);
    }

    /// <summary>The text files a worker finds in its worktree: the stored name of each and its path there.</summary>
    public static IReadOnlyDictionary<string, string> TextPaths(IReadOnlyList<WorkspaceAttachment> attachments)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attachment in attachments.Where(a => a.IsText))
            paths[Path.GetFileName(attachment.Path)] = $"{Folder}/{attachment.Name}";
        return paths;
    }

    /// <summary>What a chat that can read the workspace's folder is told about them; null when there are none.</summary>
    public static string? ChatNote(IReadOnlyList<WorkspaceAttachment> attachments) => attachments.Count == 0 ? null
        : "Files the user attached; open one with Read when the message is about it:\n"
            + string.Join('\n', attachments.Select(a => $"- {a.Path}"));
}
