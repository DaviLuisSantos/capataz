using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Core.Persistence;

/// <summary>
/// Copy of the database taken right before a migration changes it, so an update can be rolled back.
/// The copy goes to <c>&lt;data&gt;/backups/capataz-before-&lt;version&gt;-&lt;yyyyMMddHHmmss&gt;.db</c>; the 3 newest are kept.
/// </summary>
public static class DatabaseBackup
{
    public const string Folder = "backups";
    public const int Keep = 3;
    private const string Prefix = "capataz-before-";

    /// <summary>The running version (<c>InformationalVersion</c> of the entry assembly, without "+commit").</summary>
    public static string CurrentVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(DatabaseBackup).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "0.0.0";
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }

    /// <summary>
    /// Backs up the database when it exists and has pending migrations. Returns the backup file, or null when none was needed.
    /// </summary>
    public static async Task<string?> BackupIfPendingAsync(
        DbContext db, string databasePath, string dataDirectory, string version, CancellationToken ct = default)
    {
        if (!File.Exists(databasePath))
            return null;
        if (!(await db.Database.GetPendingMigrationsAsync(ct).ConfigureAwait(false)).Any())
            return null;

        var directory = Path.Combine(dataDirectory, Folder);
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory,
            $"{Prefix}{Sanitize(version)}-{DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.db");
        if (File.Exists(target))
            File.Delete(target);

        await db.Database.ExecuteSqlAsync($"VACUUM INTO {target}", ct).ConfigureAwait(false);

        Prune(directory);
        return target;
    }

    /// <summary>Deletes all but the <see cref="Keep"/> newest backups in the folder.</summary>
    public static void Prune(string backupsDirectory)
    {
        foreach (var old in Backups(backupsDirectory).Skip(Keep))
        {
            try { File.Delete(old.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The newest backup taken before migrating from <paramref name="version"/>, or null.</summary>
    public static string? FindBefore(string dataDirectory, string version)
    {
        var directory = Path.Combine(dataDirectory, Folder);
        if (!Directory.Exists(directory))
            return null;
        var wanted = Sanitize(version);
        return Backups(directory)
            .Where(b => string.Equals(b.Version, wanted, StringComparison.OrdinalIgnoreCase))
            .Select(b => b.Path)
            .FirstOrDefault();
    }

    private static string Sanitize(string version)
    {
        var plus = version.IndexOf('+');
        if (plus >= 0)
            version = version[..plus];
        return string.Concat(version.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
    }

    private static readonly Regex NamePattern = new(@"^capataz-before-(?<v>.+)-(?<t>\d{14})\.db$", RegexOptions.Compiled);

    /// <summary>Backups in the folder, newest first.</summary>
    private static List<(string Path, string Version, string Stamp)> Backups(string directory) =>
        Directory.GetFiles(directory, Prefix + "*.db")
            .Select(p => (Path: p, Match: NamePattern.Match(System.IO.Path.GetFileName(p))))
            .Where(x => x.Match.Success)
            .Select(x => (x.Path, Version: x.Match.Groups["v"].Value, Stamp: x.Match.Groups["t"].Value))
            .OrderByDescending(x => x.Stamp, StringComparer.Ordinal)
            .ToList();
}
