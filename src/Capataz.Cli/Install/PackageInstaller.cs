using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Capataz.Client.I18n;
using Capataz.Core.Persistence;

namespace Capataz.Cli.Install;

public sealed record InstallResult(string FromVersion, string ToVersion);

/// <summary>
/// Puts a verified release package (zip or tar.gz) over an install folder, keeping the replaced files in
/// <c>previous\</c> so <see cref="Rollback"/> can bring them back. Files in use are renamed to <c>name.old-&lt;ticks&gt;</c>.
/// </summary>
public sealed class PackageInstaller(string installDir)
{
    public const string PreviousFolder = "previous";
    public const string OldMarker = ".old-";
    private const string VersionFile = "version.txt";
    private const string CreatedFile = "created.txt"; // files the package added; rollback deletes them
    private const string StateFile = "update.json";

    private static string ExeName => OperatingSystem.IsWindows() ? "capataz.exe" : "capataz";

    public string InstallDir { get; } = installDir;

    /// <summary>True when an earlier install left <c>previous\</c> to go back to.</summary>
    public bool HasPrevious => File.Exists(Path.Combine(InstallDir, PreviousFolder, VersionFile));

    /// <summary>
    /// Installs the package. <paramref name="dataDirectory"/> (optional) receives <c>update.json</c>;
    /// <paramref name="newVersion"/> defaults to the one in the file name (<c>capataz-&lt;v&gt;-&lt;rid&gt;.zip</c>).
    /// Nothing in the install folder is touched unless the package extracted fine and has the <c>capataz</c> executable.
    /// </summary>
    public InstallResult Install(string packageFile, string currentVersion, string? dataDirectory = null, string? newVersion = null)
    {
        var staging = Path.Combine(Path.GetTempPath(), "capataz-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            Extract(packageFile, staging);
            var root = FindPackageRoot(staging)
                ?? throw new InvalidDataException(Texts.T("cli-reports.packageInstaller.noExecutable", ("exe", ExeName), ("file", Path.GetFileName(packageFile))));
            var toVersion = !string.IsNullOrWhiteSpace(newVersion) ? newVersion : VersionFromName(packageFile) ?? "unknown";

            Directory.CreateDirectory(InstallDir);
            var previous = Path.Combine(InstallDir, PreviousFolder);
            if (Directory.Exists(previous))
                Directory.Delete(previous, true);
            Directory.CreateDirectory(previous);

            var undo = new List<(string Moved, string Original)>();
            var created = new List<string>();
            try
            {
                foreach (var source in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(root, source);
                    if (IsReserved(rel)) continue;
                    var dest = Path.Combine(InstallDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (File.Exists(dest))
                    {
                        var keep = Path.Combine(previous, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(keep)!);
                        File.Copy(dest, keep, true);
                        var old = dest + OldMarker + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
                        File.Move(dest, old);
                        undo.Add((old, dest));
                    }
                    else
                    {
                        created.Add(dest);
                    }
                    File.Move(source, dest);
                }
            }
            catch
            {
                foreach (var path in created) TryDelete(path);
                foreach (var (moved, original) in undo)
                {
                    TryDelete(original);
                    try { File.Move(moved, original); } catch (IOException) { }
                }
                try { Directory.Delete(previous, true); } catch (IOException) { }
                throw;
            }

            File.WriteAllLines(Path.Combine(previous, CreatedFile), created.Select(c => Path.GetRelativePath(InstallDir, c)));
            File.WriteAllText(Path.Combine(previous, VersionFile), currentVersion);
            if (!string.IsNullOrWhiteSpace(dataDirectory))
                WriteState(dataDirectory, toVersion, currentVersion);
            return new InstallResult(currentVersion, toVersion);
        }
        finally
        {
            try { Directory.Delete(staging, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Brings back <c>previous\</c> and the database backup taken before the migration of the current version.</summary>
    public InstallResult Rollback(string dataDirectory)
    {
        var previous = Path.Combine(InstallDir, PreviousFolder);
        var versionPath = Path.Combine(previous, VersionFile);
        if (!File.Exists(versionPath))
            throw new InvalidOperationException(Texts.T("cli-reports.packageInstaller.noPrevious"));
        var toVersion = File.ReadAllText(versionPath).Trim();
        var fromVersion = ReadStateVersion(dataDirectory) ?? "unknown";

        var backup = DatabaseBackup.FindBefore(dataDirectory, fromVersion);
        var undo = new List<(string Moved, string Original)>();
        try
        {
            foreach (var source in Directory.EnumerateFiles(previous, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(previous, source);
                if (rel is VersionFile or CreatedFile) continue;
                var dest = Path.Combine(InstallDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (File.Exists(dest))
                {
                    var old = dest + OldMarker + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
                    File.Move(dest, old);
                    undo.Add((old, dest));
                }
                File.Copy(source, dest, true);
            }
        }
        catch
        {
            foreach (var (moved, original) in undo)
            {
                TryDelete(original);
                try { File.Move(moved, original); } catch (IOException) { }
            }
            throw;
        }

        var createdList = Path.Combine(previous, CreatedFile);
        if (File.Exists(createdList))
            foreach (var rel in File.ReadAllLines(createdList).Where(l => l.Length > 0 && !IsReserved(l)))
                TryDelete(SafePath(InstallDir, rel));

        if (backup is not null)
        {
            var db = Path.Combine(dataDirectory, "capataz.db");
            TryDelete(db + "-wal");
            TryDelete(db + "-shm");
            File.Copy(backup, db, true);
        }

        Directory.Delete(previous, true);
        WriteState(dataDirectory, toVersion, fromVersion);
        return new InstallResult(fromVersion, toVersion);
    }

    /// <summary>Removes the <c>*.old-*</c> leftovers of earlier swaps (best effort: one still in use stays for next time).</summary>
    public void CleanupOld()
    {
        if (!Directory.Exists(InstallDir)) return;
        foreach (var file in Directory.EnumerateFiles(InstallDir, "*" + OldMarker + "*", SearchOption.AllDirectories))
            TryDelete(file);
    }

    private static bool IsReserved(string rel) =>
        rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0] == PreviousFolder;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string? VersionFromName(string file)
    {
        var m = Regex.Match(Path.GetFileName(file), @"^capataz-(?<v>.+?)-(win|linux|osx)-[^.]+\.(zip|tar\.gz)$", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups["v"].Value : null;
    }

    private static string? FindPackageRoot(string staging)
    {
        if (File.Exists(Path.Combine(staging, ExeName))) return staging;
        var dirs = Directory.GetDirectories(staging);
        return dirs.Length == 1 && File.Exists(Path.Combine(dirs[0], ExeName)) ? dirs[0] : null;
    }

    private static void Extract(string packageFile, string staging)
    {
        if (packageFile.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ExtractZip(packageFile, staging);
        else
            ExtractTar(packageFile, staging);
    }

    private static string SafePath(string staging, string entryName)
    {
        var full = Path.GetFullPath(Path.Combine(staging, entryName));
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(staging)) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Texts.T("cli-reports.packageInstaller.outsidePackage", ("entry", entryName)));
        return full;
    }

    private static void ExtractZip(string file, string staging)
    {
        using var zip = ZipFile.OpenRead(file);
        foreach (var entry in zip.Entries)
        {
            var target = SafePath(staging, entry.FullName);
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, true);
        }
    }

    private static void ExtractTar(string file, string staging)
    {
        using var raw = File.OpenRead(file);
        using var gz = new GZipStream(raw, CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (tar.GetNextEntry() is { } entry)
        {
            var target = SafePath(staging, entry.Name);
            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(target);
            }
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true); // applies the stored mode (0755) on Linux
            }
            else if (entry.EntryType is not (TarEntryType.ExtendedAttributes or TarEntryType.GlobalExtendedAttributes))
            {
                throw new InvalidDataException(Texts.T("cli-reports.packageInstaller.unsupportedEntry", ("entry", entry.Name)));
            }
        }
    }

    private string? ReadStateVersion(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, StateFile);
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject o
                ? o["version"]?.GetValue<string>()
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { return null; }
    }

    private void WriteState(string dataDirectory, string version, string previousVersion)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = Path.Combine(dataDirectory, StateFile);
        JsonObject state;
        try
        {
            state = File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject o ? o : new JsonObject();
        }
        catch (Exception ex) when (ex is JsonException or IOException) { state = new JsonObject(); }
        state["installDir"] = InstallDir;
        state["source"] = "package";
        state["version"] = version;
        state["previousVersion"] = previousVersion;
        state["updatedAt"] = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        File.WriteAllText(path, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
