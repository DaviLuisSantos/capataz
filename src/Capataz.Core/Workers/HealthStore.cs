using System.Text.Json;

namespace Capataz.Core.Workers;

/// <summary>An open circuit, as saved across restarts.</summary>
public sealed record PersistedOpen(string Key, DateTimeOffset OpenUntil, string Reason);

public interface IHealthStore
{
    IReadOnlyList<PersistedOpen> Load();
    void Save(IReadOnlyList<PersistedOpen> opens);
}

/// <summary>
/// JSON file with the open circuits. Best effort: a missing, damaged or locked file never stops the server or a job.
/// </summary>
public sealed class FileHealthStore(string path) : IHealthStore
{
    public IReadOnlyList<PersistedOpen> Load()
    {
        try
        {
            if (!File.Exists(path))
                return [];
            var opens = JsonSerializer.Deserialize<List<PersistedOpen?>>(File.ReadAllText(path), CapatazJson.Options);
            return opens?.OfType<PersistedOpen>().Where(o => !string.IsNullOrWhiteSpace(o.Key)).ToList() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public void Save(IReadOnlyList<PersistedOpen> opens)
    {
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(opens, CapatazJson.Options));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing it only costs one failed call after the next restart.
        }
    }
}
