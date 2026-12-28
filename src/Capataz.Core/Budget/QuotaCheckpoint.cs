using System.Text.Json;

namespace Capataz.Core.Budget;

public sealed record QuotaCheckpoint(string Step, string Diff, string PendingTest, DateTimeOffset? ResumeAt)
{
    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, CapatazJson.Options));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static QuotaCheckpoint? Load(string path)
    {
        if (!File.Exists(path))
            return null;
        return JsonSerializer.Deserialize<QuotaCheckpoint>(File.ReadAllText(path), CapatazJson.Options);
    }
}
