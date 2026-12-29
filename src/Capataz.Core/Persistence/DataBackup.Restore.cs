using System.IO.Compression;
using System.Text.Json;
using Capataz.Core.Config;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Core.Persistence;

public sealed partial class DataBackup
{
    public static BackupManifest Verify(string file)
    {
        var stage = Directory.CreateTempSubdirectory("capataz-verify-").FullName;
        try { return ExtractVerified(file, stage); }
        finally { Directory.Delete(stage, true); }
    }

    private static BackupManifest ExtractVerified(string file, string stage)
    {
        using var zip = ZipFile.OpenRead(file);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
            if (!entries.TryAdd(entry.FullName, entry)) throw new InvalidDataException();

        if (!entries.Remove("manifest.json", out var metadata) || metadata.FullName != "manifest.json")
            throw new InvalidDataException();
        using var input = metadata.Open();
        var manifest = JsonSerializer.Deserialize<BackupManifest>(input, Json);
        if (manifest is not { FormatVersion: 1, Files: not null, OmittedSecrets: not null, Skipped: not null }
            || string.IsNullOrWhiteSpace(manifest.CapatazVersion) || manifest.DateUtc == default
            || manifest.DateUtc.Offset != TimeSpan.Zero || manifest.Files.Count != entries.Count
            || !entries.ContainsKey(Database) || manifest.OmittedSecrets.Any(path => string.IsNullOrWhiteSpace(path)
                || !ConfigSchema.IsSecretPath(path))
            || manifest.Skipped.Any(path => !Trees.Contains(path) && (!ValidName(path) || path is Database or Fleet))
            || manifest.Skipped.Any(entries.ContainsKey))
            throw new InvalidDataException();

        foreach (var item in manifest.Files)
        {
            if (item is null || !ValidName(item.Path) || !entries.Remove(item.Path, out var entry)
                || entry.FullName != item.Path || entry.Length != item.Size || item.Size < 0)
                throw new InvalidDataException();
            var path = Path.GetFullPath(item.Path, stage);
            if (!path.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = entry.Open();
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var (size, hash) = CopyAndHash(source, output, item.Size);
            if (size != item.Size || !string.Equals(hash, item.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
        }

        var db = Path.Combine(stage, Database);
        CheckDatabase(db, full: true);
        using (var connection = Open(db, Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly))
        using (var context = new CapatazDbContext(new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite(connection).Options))
        {
            if (context.Database.GetAppliedMigrations().Except(context.Database.GetMigrations()).Any())
                throw new InvalidDataException("__EFMigrationsHistory");
        }
        var fleet = Path.Combine(stage, Fleet);
        if (File.Exists(fleet)) CheckDatabase(fleet, full: true);
        foreach (var suffix in Sidecars.Skip(1))
        {
            File.Delete(db + suffix);
            File.Delete(fleet + suffix);
        }

        var config = Path.Combine(stage, Config);
        if (File.Exists(config))
            VisitSecrets(ParseConfig(File.ReadAllText(config)), "", (_, _, _) => throw new InvalidDataException());
        return manifest;
    }

    private static bool ValidName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('\\') || name.Contains(':') || Path.IsPathRooted(name))
            return false;
        var parts = name.Split('/');
        if (parts.Length == 1) return name is Database or Fleet || Documents.Contains(name);
        return Trees.Contains(parts[0]) && parts.Skip(1).All(part => part.Length > 0
            && !part.EndsWith('.') && !part.EndsWith(' ') && !Excluded(part)
            && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    }

    /// <summary>Verifies and restores under the same exclusive lock the server takes before opening SQLite.</summary>
    public async Task<BackupResult?> RestoreAsync(string file, Func<BackupManifest, bool> confirm)
    {
        var existed = Directory.Exists(_root);
        Directory.CreateDirectory(_root);
        try { return await RestoreLockedAsync(file, confirm).ConfigureAwait(false); }
        finally
        {
            if (!existed)
            {
                // A refused restore into a new location leaves no empty data directory behind.
                try { if (!Directory.EnumerateFileSystemEntries(_root).Any()) Directory.Delete(_root); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private async Task<BackupResult?> RestoreLockedAsync(string file, Func<BackupManifest, bool> confirm)
    {
        using var lease = await DataDirectoryLock.TryAcquireAsync(_root, TimeSpan.Zero).ConfigureAwait(false)
            ?? throw new InvalidOperationException(DataDirectoryLock.FileName);
        var stage = Path.Combine(_root, ".restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var manifest = ExtractVerified(file, stage);
            if (!confirm(manifest)) return null;
            var retained = new List<string>();
            var safety = SafetyCopy(retained);
            PreserveSecrets(stage, manifest);
            retained.AddRange(manifest.Skipped.Where(p => p.Contains('/') &&
                (File.Exists(Path.Combine(_root, p)) || Directory.Exists(Path.Combine(_root, p)))));
            var keep = retained.Distinct().Where(p => !manifest.Skipped.Any(parent =>
                p.StartsWith(parent + "/", StringComparison.Ordinal))).ToList();
            foreach (var path in keep)
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(stage, path))!);
            Swap(stage, manifest, keep);
            return new(safety.File, manifest.OmittedSecrets, manifest.Skipped);
        }
        finally { Directory.Delete(stage, true); }
    }

    private BackupResult SafetyCopy(List<string> retained)
    {
        lock (Gate) return WriteArchive(safety: true, retained);
    }

    private void Swap(string stage, BackupManifest manifest, List<string> retained)
    {
        var previous = Path.Combine(_root, ".previous-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(previous);
        var undo = new Stack<(string From, string To)>();
        void Move(string from, string to)
        {
            if (Directory.Exists(from)) Directory.Move(from, to);
            else File.Move(from, to);
            undo.Push((to, from));
        }

        var names = Sidecars.SelectMany(s => new[] { Database + s, Fleet + s }).Concat(Documents).Concat(Trees);
        try
        {
            foreach (var name in names)
            {
                if (manifest.Skipped.Contains(name)) continue;
                var current = Path.Combine(_root, name);
                var next = Path.Combine(stage, name);
                var old = Path.Combine(previous, name);
                if (Trees.Contains(name) ? File.Exists(current) : Directory.Exists(current))
                    throw new IOException();
                if (File.Exists(current) || Directory.Exists(current)) Move(current, old);
                if (File.Exists(next) || Directory.Exists(next)) Move(next, current);
            }
            foreach (var path in retained)
                Move(Path.Combine(previous, path), Path.Combine(_root, path));
        }
        catch
        {
            while (undo.TryPop(out var step))
            {
                if (Directory.Exists(step.From)) Directory.Move(step.From, step.To);
                else File.Move(step.From, step.To);
            }
            Directory.Delete(previous);
            throw;
        }
        // Commit is complete. Cleanup must never trigger rollback of a partially deleted old tree.
        try
        {
            // Git keeps its objects read-only, and Windows does not delete such a file.
            foreach (var file in new DirectoryInfo(previous).EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.IsReadOnly) file.IsReadOnly = false;
            Directory.Delete(previous, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
