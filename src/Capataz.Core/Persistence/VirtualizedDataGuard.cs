using Capataz.Core.Processes;

namespace Capataz.Core.Persistence;

/// <summary>
/// Tells when the database a process would open is not the one of the data directory. Inside an MSIX package (a shell of a
/// packaged desktop app) Windows redirects single files of <c>%LOCALAPPDATA%</c> to
/// <c>Packages\&lt;family&gt;\LocalCache</c> and leaves the rest of the folder where it is: the server would then mix a private
/// copy with the real files, read it as malformed and could damage it.
/// </summary>
public static class VirtualizedDataGuard
{
    /// <summary>The redirected file of the database at <paramref name="databasePath"/>; null when it may be opened.</summary>
    public static string? Redirected(string databasePath) =>
        OperatingSystem.IsWindows() && Path.GetDirectoryName(databasePath) is { Length: > 0 } directory
            ? Redirected(
                RealPath.Resolve(directory),
                new[] { databasePath, databasePath + "-wal", databasePath + "-shm" }.Where(File.Exists).Select(RealPath.ResolveFile))
            : null;

    /// <summary>The first of <paramref name="files"/> that is in a package cache while <paramref name="directory"/> is not in the same one.</summary>
    internal static string? Redirected(string directory, IEnumerable<string> files) =>
        files.FirstOrDefault(file => PackageCache(file) is { } cache
            && !directory.StartsWith(cache, StringComparison.OrdinalIgnoreCase));

    private static string? PackageCache(string path)
    {
        const string marker = @"\LocalCache\";
        var packages = path.IndexOf(@"\Packages\", StringComparison.OrdinalIgnoreCase);
        var cache = packages < 0 ? -1 : path.IndexOf(marker, packages, StringComparison.OrdinalIgnoreCase);
        return cache < 0 ? null : path[..(cache + marker.Length)];
    }
}
