using System.Text.Json.Nodes;

namespace Capataz.Core.Config;

/// <summary>Merges JSON config layers: objects merge by key (case-insensitive), arrays and scalars replace, explicit null removes.</summary>
public static class ConfigLayers
{
    /// <summary>Returns a new object with <paramref name="upper"/> applied over <paramref name="lower"/>; neither input is mutated.</summary>
    public static JsonObject Merge(JsonObject lower, JsonObject? upper)
    {
        var result = (JsonObject)lower.DeepClone();
        if (upper is null) return result;

        foreach (var (key, value) in upper)
        {
            var existing = result.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Key;

            if (value is null)
            {
                if (existing is not null) result.Remove(existing);
                continue;
            }

            JsonNode next = value is JsonObject upperObj && existing is not null && result[existing] is JsonObject lowerObj
                ? Merge(lowerObj, upperObj)
                : value.DeepClone();

            if (existing is not null) result.Remove(existing);
            result[key] = next;
        }
        return result;
    }
}
