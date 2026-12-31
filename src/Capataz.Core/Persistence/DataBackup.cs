using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Capataz.Core.Persistence;

public sealed record BackupFile(string Path, long Size, string Sha256);
public sealed record BackupManifest(int FormatVersion, string CapatazVersion, DateTimeOffset DateUtc,
    List<BackupFile> Files, List<string> OmittedSecrets, List<string> Skipped);
public sealed record BackupEntry(string File, DateTimeOffset DateUtc);
public sealed record BackupStatus(DateTimeOffset DateUtc, string? File, string? Error);
public sealed record BackupListing(List<BackupEntry> Backups, BackupStatus? LastAttempt);
public sealed record BackupResult(string File, List<string> OmittedSecrets, List<string> Skipped)
{
    public bool RequiresSecretReentry => OmittedSecrets.Count > 0;
}

/// <summary>One instance per server. The periodic and on-demand paths share the same gate.</summary>
public sealed partial class DataBackup(string dataDirectory, BackupOptions options, TimeProvider time)
{
    private const string Stamp = "yyyyMMddHHmmssfff";
    private const string Prefix = "capataz-backup-";
    private const string Database = "capataz.db";
    private const string Fleet = "fleet.db";
    private const string Config = "config.json";
    private static readonly string[] Documents = [Config, "ui-state.json", "golden.json", "memory-eval.json",
        "installation.json", "anthropic-spend.json", "hooks-cursor.json", "lambda.json"];
    private static readonly string[] Trees = ["workspace-files", "artifacts", "chat", "folders"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lock Gate = new();
    private readonly string _root = Path.GetFullPath(dataDirectory);
    private string StatusPath => Path.Combine(_root, "backup-status.json");
    private string Destination => Path.TrimEndingDirectorySeparator(Path.GetFullPath(
        string.IsNullOrWhiteSpace(options.Directory) ? DatabaseBackup.Folder : options.Directory, _root));

    public List<BackupEntry> List()
    {
        var result = new List<BackupEntry>();
        var folder = Destination;
        if (Directory.Exists(folder))
            foreach (var path in Directory.EnumerateFiles(folder, Prefix + "*.zip"))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(".zip", StringComparison.Ordinal)
                    && DateTimeOffset.TryParseExact(name[Prefix.Length..^4], Stamp, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
                    result.Add(new(path, date));
            }
        return result.OrderByDescending(entry => entry.DateUtc).ToList();
    }

    public BackupStatus? LastAttempt()
    {
        try { return File.Exists(StatusPath) ? JsonSerializer.Deserialize<BackupStatus>(File.ReadAllText(StatusPath), Json) : null; }
        catch (JsonException) { return null; }
    }

    private void Record(BackupStatus status)
    {
        var temp = StatusPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(status, Json));
            File.Move(temp, StatusPath, true);
        }
        finally { File.Delete(temp); }
    }

    public void Prune()
    {
        lock (Gate)
            foreach (var entry in List().Skip(options.Keep))
                File.Delete(entry.File);
    }

    public BackupResult Create()
    {
        lock (Gate) return Run(onlyIfDue: false)!;
    }

    public BackupResult? CreateIfDue()
    {
        lock (Gate)
        {
            if (!options.Enabled) return null;
            return Run(onlyIfDue: true);
        }
    }

    private BackupResult? Run(bool onlyIfDue)
    {
        string? file = null;
        try
        {
            if (onlyIfDue && List().FirstOrDefault() is { } last &&
                (time.GetUtcNow() - last.DateUtc).TotalHours < options.IntervalHours)
                return null;
            var result = WriteArchive(safety: false);
            file = result.File;
            Record(new(time.GetUtcNow(), file, null));
            Prune();
            return result;
        }
        catch (Exception ex)
        {
            // Exception messages can contain configuration data. Store only a diagnostic code.
            var error = ex switch
            {
                SqliteException sql => $"SQLite {sql.SqliteErrorCode}",
                InvalidDataException { Message: "PRAGMA quick_check" } => "PRAGMA quick_check",
                _ => ex.GetType().Name
            };
            Record(new(time.GetUtcNow(), file, error));
            throw;
        }
    }

    private BackupResult WriteArchive(bool safety, List<string>? retained = null)
    {
        var folder = Destination;
        foreach (var tree in Trees)
        {
            var relative = Path.GetRelativePath(Path.Combine(_root, tree), folder);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException(nameof(BackupOptions.Directory));
        }

        Directory.CreateDirectory(folder);
        var date = time.GetUtcNow();
        var prefix = safety ? "capataz-before-restore-" : Prefix;
        string file;
        while (File.Exists(file = Path.Combine(folder, prefix + date.ToString(Stamp, CultureInfo.InvariantCulture) + ".zip")))
            date = date.AddMilliseconds(1);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var scratch = Directory.CreateTempSubdirectory("capataz-backup-").FullName;
        var manifest = new BackupManifest(1, DatabaseBackup.CurrentVersion(), date, [], [], []);
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                AddDatabase(zip, manifest, scratch, Database, safety);
                if (File.Exists(Path.Combine(_root, Fleet)))
                    AddDatabase(zip, manifest, scratch, Fleet, safety);
                foreach (var name in Documents)
                    if (File.Exists(Path.Combine(_root, name)))
                        AddDocument(zip, manifest, name);
                foreach (var tree in Trees)
                    if (Directory.Exists(Path.Combine(_root, tree)))
                        AddTree(zip, manifest, tree, retained);
                if (safety && manifest.Skipped.Count != 0) throw new IOException();
                // Apply the reader's path rules before publishing or rotating any existing copy.
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (manifest.Files.Any(f => !seen.Add(f.Path) || (!ValidName(f.Path) &&
                    !(safety && Sidecars.Any(s => f.Path == Database + s || f.Path == Fleet + s)))))
                    throw new InvalidDataException();
                using var output = zip.CreateEntry("manifest.json").Open();
                JsonSerializer.Serialize(output, manifest, Json);
            }
            File.Move(temp, file);
            return new(file, manifest.OmittedSecrets, manifest.Skipped);
        }
        finally
        {
            File.Delete(temp);
            Directory.Delete(scratch, true);
        }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = mode, Pooling = false }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static void CheckDatabase(string path, bool full)
    {
        if (new FileInfo(path).Length < 100) throw new InvalidDataException();
        using var connection = Open(path, SqliteOpenMode.ReadOnly);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = full ? "PRAGMA integrity_check" : "PRAGMA quick_check";
        if (cmd.ExecuteScalar() is not "ok") throw new InvalidDataException(cmd.CommandText);
    }

    private void AddDatabase(ZipArchive zip, BackupManifest manifest, string scratch, string name, bool safety)
    {
        var source = Path.Combine(_root, name);
        var copy = Path.Combine(scratch, name);
        if (Sidecars.Any(s => File.Exists(source + s) && File.GetAttributes(source + s).HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException();
        if (safety)
        {
            // Never open the live database during restore. Even opening SQLite can recover a journal.
            foreach (var suffix in Sidecars)
                if (File.Exists(source + suffix))
                    File.Copy(source + suffix, copy + suffix + ".raw");
            if (!File.Exists(source)) return;
            foreach (var suffix in Sidecars)
                if (File.Exists(copy + suffix + ".raw"))
                    File.Copy(copy + suffix + ".raw", copy + ".input" + suffix);
            source = copy + ".input";
        }
        try
        {
            if (new FileInfo(source).Length < 100) throw new InvalidDataException();
            if (safety) CheckDatabase(source, full: false);
            using var connection = Open(source, SqliteOpenMode.ReadWrite);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "VACUUM INTO $target";
            cmd.Parameters.AddWithValue("$target", copy);
            cmd.ExecuteNonQuery();
            CheckDatabase(copy, full: false);
        }
        catch (Exception ex) when (safety && ex is SqliteException or InvalidDataException)
        {
            foreach (var suffix in Sidecars)
                if (File.Exists(copy + suffix + ".raw"))
                    AddFile(zip, manifest, name + suffix, copy + suffix + ".raw");
            return;
        }
        AddFile(zip, manifest, name, copy);
    }

    private static readonly string[] Sidecars = ["", "-wal", "-shm", "-journal"];

    private static void AddFile(ZipArchive zip, BackupManifest manifest, string name, string path)
    {
        using var input = File.OpenRead(path);
        AddStream(zip, manifest, name, input);
    }

    private static void AddStream(ZipArchive zip, BackupManifest manifest, string name, Stream input)
    {
        using var output = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        var (size, hash) = CopyAndHash(input, output);
        manifest.Files.Add(new(name, size, hash));
    }

    private static (long Size, string Hash) CopyAndHash(Stream input, Stream output, long limit = long.MaxValue)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long size = 0;
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            size += count;
            if (size > limit) throw new InvalidDataException();
            hash.AppendData(buffer, 0, count);
            output.Write(buffer, 0, count);
        }
        return (size, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
