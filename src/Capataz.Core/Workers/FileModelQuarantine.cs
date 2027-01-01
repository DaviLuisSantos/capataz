using System.Text.Json;
using Capataz.Core.Contracts;

namespace Capataz.Core.Workers;

/// <summary>
/// The quarantine in a JSON file. Best effort like <see cref="FileHealthStore"/>: a missing, damaged or locked file never
/// stops a run, it only costs one failed call.
/// </summary>
public sealed class FileModelQuarantine(string path) : IModelQuarantine
{
    private sealed record Entry(string Provider, string Model, DateTimeOffset Until, string Reason);

    private readonly Lock _gate = new();
    private Dictionary<string, Entry>? _entries;

    public bool IsQuarantined(string provider, string model, DateTimeOffset now)
    {
        lock (_gate)
            return Entries().TryGetValue(Key(provider, model), out var entry) && entry.Until > now;
    }

    public void Quarantine(string provider, string model, TimeSpan duration, string reason, DateTimeOffset now)
    {
        lock (_gate)
        {
            var entries = Entries();
            foreach (var expired in entries.Where(e => e.Value.Until <= now).Select(e => e.Key).ToList())
                entries.Remove(expired);
            entries[Key(provider, model)] = new Entry(provider, model, now + duration, reason);
            Save(entries);
        }
    }

    public void Clear(string provider, string model)
    {
        lock (_gate)
            if (Entries().Remove(Key(provider, model)))
                Save(Entries());
    }

    public IReadOnlyList<QuarantinedModel> Active(DateTimeOffset now)
    {
        lock (_gate)
            return [.. Entries().Values.Where(e => e.Until > now).OrderBy(e => e.Until)
                .Select(e => new QuarantinedModel(e.Provider, e.Model, e.Until, e.Reason))];
    }

    private static string Key(string provider, string model) =>
        $"{provider.Trim()}|{model.Trim()}".ToLowerInvariant();

    private Dictionary<string, Entry> Entries()
    {
        if (_entries is not null)
            return _entries;
        try
        {
            var saved = File.Exists(path)
                ? JsonSerializer.Deserialize<List<Entry?>>(File.ReadAllText(path), CapatazJson.Options) : null;
            _entries = [];
            foreach (var entry in saved ?? [])
                if (entry is { Provider: not null, Model: not null })
                    _entries[Key(entry.Provider, entry.Model)] = entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _entries = [];
        }
        return _entries;
    }

    private void Save(Dictionary<string, Entry> entries)
    {
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(entries.Values, CapatazJson.Options));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing it only costs one failed call after the next restart.
        }
    }
}
