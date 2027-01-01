using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Persistence;

/// <summary>Checks the database before anything writes to it, and rebuilds the full-text indexes when only they are damaged.</summary>
public static class DatabaseHealth
{
    /// <summary>The full-text tables: all they hold can be rebuilt from their own content.</summary>
    private static readonly string[] SearchTables = ["search_text", "search_trigram"];

    private const string DamagedPrefix = "damaged-";
    private const string StampFormat = "yyyyMMddHHmmssfff";

    /// <returns>True when the full-text indexes were rebuilt.</returns>
    /// <exception cref="InvalidOperationException">The damage is not only in the indexes: a person has to restore a backup.</exception>
    public static async Task<bool> EnsureAsync(
        SqliteConnection connection, string databasePath, string dataDirectory, ILogger logger, CancellationToken ct = default)
    {
        IReadOnlyList<string> problems;
        try
        {
            problems = await CheckAsync(connection, ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            throw Damaged(databasePath, ex.Message, ex);
        }
        if (problems.Count == 0)
            return false;
        if (!OnlySearch(problems))
            throw Damaged(databasePath, problems[0], null);

        var copy = Copy(databasePath, dataDirectory);
        logger.LogWarning("The search index of the database is damaged ({Problem}): rebuilding it. The files as they were are in {Copy}",
            problems[0], copy);
        try
        {
            foreach (var table in SearchTables)
            {
                await using var rebuild = connection.CreateCommand();
                rebuild.CommandText = $"INSERT INTO {table}({table}) VALUES('rebuild');";
                await rebuild.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            problems = await CheckAsync(connection, ct).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw Damaged(databasePath, ex.Message, ex);
        }
        return problems.Count == 0 ? true : throw Damaged(databasePath, problems[0], null);
    }

    /// <summary>When the indexes were found damaged, from the copies kept of the files.</summary>
    public static IReadOnlyList<DateTimeOffset> Rebuilds(string dataDirectory)
    {
        try
        {
            var folder = Path.Combine(dataDirectory, DatabaseBackup.Folder);
            return !Directory.Exists(folder) ? [] : [.. Directory.EnumerateDirectories(folder, DamagedPrefix + "*")
                .Select(d => DateTimeOffset.TryParseExact(Path.GetFileName(d)[DamagedPrefix.Length..], StampFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null)
                .OfType<DateTimeOffset>().Order()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Every problem is in the full-text tables or in the tables they keep their index in.</summary>
    internal static bool OnlySearch(IReadOnlyList<string> problems) =>
        problems.Count > 0 && problems.All(p => SearchTables.Any(t => p.Contains(t, StringComparison.OrdinalIgnoreCase)));

    private static async Task<IReadOnlyList<string>> CheckAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var found = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            if (reader.GetString(0) is var line && line != "ok")
                found.Add(line);
        return found;
    }

    private static string Copy(string databasePath, string dataDirectory)
    {
        var stamp = DateTime.UtcNow.ToString(StampFormat, CultureInfo.InvariantCulture);
        var folder = Directory.CreateDirectory(Path.Combine(dataDirectory, DatabaseBackup.Folder, DamagedPrefix + stamp)).FullName;
        foreach (var file in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" }.Where(File.Exists))
        {
            using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var to = File.Create(Path.Combine(folder, Path.GetFileName(file)));
            from.CopyTo(to);
        }
        return folder;
    }

    private static InvalidOperationException Damaged(string databasePath, string problem, Exception? inner) => new(
        $"The database {databasePath} is damaged ({problem}). Restore the latest backup with 'capataz backup restore' and start again.", inner);
}
