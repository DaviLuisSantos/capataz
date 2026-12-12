using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace Capataz.Core.Config;

/// <summary>One effective configuration value and the layer that defines it.</summary>
public sealed record EffectiveEntry(string Path, string? Value, string Origin);

/// <summary>Flattens the layers into the effective value of every key, with the highest layer that defines it.</summary>
public static class EffectiveConfig
{
    private const string Masked = "***";

    public static IReadOnlyList<EffectiveEntry> Build(JsonObject code, LayerSnapshot layers,
        IConfiguration env, IConfiguration cli, Func<string, bool> isSecret)
    {
        // Lowest to highest; later layers overwrite earlier ones.
        var ordered = new (string Origin, Dictionary<string, string?> Leaves)[]
        {
            ("code", FromJson(code)),
            ("base", FromJson(layers.Base)),
            ("detected", FromJson(layers.Detected)),
            ("machine", FromJson(layers.Machine)),
            ("env", FromConfiguration(env)),
            ("cli", FromConfiguration(cli)),
        };

        var result = new Dictionary<string, (string Path, string? Value, string Origin)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (origin, leaves) in ordered)
            foreach (var (path, value) in leaves)
                result[path] = result.TryGetValue(path, out var prev) ? (prev.Path, value, origin) : (path, value, origin);

        return result.Values
            .OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .Select(e => new EffectiveEntry(e.Path, e.Value is not null && isSecret(e.Path) ? Masked : e.Value, e.Origin))
            .ToList();
    }

    private static Dictionary<string, string?> FromJson(JsonObject root)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Walk(root, "", map);
        return map;
    }

    private static void Walk(JsonNode? node, string path, Dictionary<string, string?> map)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                    Walk(child, path.Length == 0 ? key : $"{path}:{key}", map);
                break;
            case JsonArray arr:
                map[path] = arr.ToJsonString();
                break;
            case JsonValue v:
                map[path] = v.TryGetValue<string>(out var s) ? s : v.ToJsonString();
                break;
            default:
                if (path.Length > 0)
                    map[path] = null;
                break;
        }
    }

    private static Dictionary<string, string?> FromConfiguration(IConfiguration config)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in config.GetChildren())
            Walk(child, map);
        return map;
    }

    private static void Walk(IConfigurationSection section, Dictionary<string, string?> map)
    {
        var children = section.GetChildren().ToList();
        if (children.Count == 0)
        {
            if (section.Value is not null)
                map[section.Path] = section.Value;
            return;
        }
        if (children.All(c => int.TryParse(c.Key, out _)))
        {
            var items = children.OrderBy(c => int.Parse(c.Key)).Select(c => (JsonNode?)c.Value).ToArray();
            map[section.Path] = new JsonArray(items).ToJsonString();
            return;
        }
        foreach (var c in children)
            Walk(c, map);
    }
}
