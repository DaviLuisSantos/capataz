using System.Text.Json;
using Capataz.Core.Persistence;

namespace Capataz.Core.Fleet;

/// <summary>Who sends events: the id never changes, the name is for people.</summary>
public sealed record Installation(string Id, string Name, string Version);

/// <summary>
/// The id of this installation, kept in <c>&lt;data&gt;/installation.json</c> and created on first use. It belongs to the
/// data directory, not to the machine: one machine may run two servers.
/// </summary>
public static class InstallationIdentity
{
    public const string FileName = "installation.json";
    public const int MaxNameLength = 60;

    private sealed record Stored(string? Id);

    public static Installation Load(string dataDirectory, string? name)
    {
        var shown = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim();
        return new Installation(ReadOrCreateId(Path.Combine(dataDirectory, FileName)),
            shown.Length <= MaxNameLength ? shown : shown[..MaxNameLength], DatabaseBackup.CurrentVersion());
    }

    private static string ReadOrCreateId(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                if (JsonSerializer.Deserialize<Stored>(File.ReadAllText(path), CapatazJson.Options)?.Id is { } id && IsId(id))
                    return id;
            }
            catch (JsonException)
            {
                // Damaged: a new id below. The central one shows it as another installation.
            }
        }

        var created = Guid.NewGuid().ToString("N");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Stored(created), CapatazJson.Options));
        File.Move(temp, path, overwrite: true);
        return created;
    }

    public static bool IsId(string? id) => Guid.TryParseExact(id, "N", out _);
}
