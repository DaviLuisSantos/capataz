using System.Runtime.InteropServices;

namespace Capataz.Core.Git;

public sealed record AssetSync(IReadOnlyList<string> Linked, IReadOnlyList<string> Copied);

/// <summary>Brings into a worktree the files the folder keeps out of git, by hard link when possible.</summary>
public static class WorktreeAssets
{
    /// <summary>
    /// Gives the worktree of an adopted folder the large files its commits do not have; does nothing for any other
    /// repository. For every worktree where the project runs.
    /// </summary>
    public static void SyncAdopted(string repo, string worktree)
    {
        if (FolderAdoption.IsAdopted(repo))
            Sync(repo, worktree, FolderAdoption.LargeFiles(repo));
    }

    public static AssetSync Sync(string sourceRoot, string worktree, IReadOnlyList<string> files,
        Func<string, string, bool>? link = null)
    {
        link ??= TryHardLink;
        var linked = new List<string>();
        var copied = new List<string>();

        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file) || Path.IsPathRooted(file) || file.Split('/', '\\').Contains(".."))
                continue;

            var source = Path.Combine(sourceRoot, file);
            var target = Path.Combine(worktree, file);
            if (!File.Exists(source) || Path.Exists(target))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (link(source, target))
            {
                linked.Add(file);
            }
            else
            {
                File.Copy(source, target);
                copied.Add(file);
            }
        }

        return new AssetSync(linked, copied);
    }

    public static bool TryHardLink(string existing, string created)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? WindowsNative.CreateHardLinkW(created, existing, IntPtr.Zero)
                : UnixNative.link(existing, created) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static class WindowsNative
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);
    }

    private static class UnixNative
    {
        [DllImport("libc", SetLastError = true)]
        public static extern int link(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string existing,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string created);
    }
}
