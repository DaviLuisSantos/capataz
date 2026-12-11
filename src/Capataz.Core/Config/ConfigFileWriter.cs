using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capataz.Core.Config;

/// <summary>Edits a config layer (<c>{"Capataz": {...}}</c>) and writes it to disk without losing the previous file.</summary>
public static class ConfigFileWriter
{
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The layer in the file at <paramref name="path"/>; empty when there is no file. Comments and trailing commas are accepted.</summary>
    public static JsonObject ReadLayer(string path)
    {
        if (!File.Exists(path))
            return new JsonObject();
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        return JsonNode.Parse(File.ReadAllText(path), documentOptions: options) as JsonObject
            ?? throw new InvalidDataException($"{path}: the document is not a JSON object");
    }

    /// <summary>
    /// A copy of <paramref name="layer"/> with the patch applied: paths in <see cref="ConfigPatch.Remove"/> are deleted (and the
    /// objects they leave empty), then each entry of <see cref="ConfigPatch.Set"/> is written, creating the objects on its way.
    /// A null value is written as an explicit null, which switches the key off in the layers below.
    /// </summary>
    public static JsonObject ApplyPatch(JsonObject layer, ConfigPatch patch)
    {
        var result = (JsonObject)layer.DeepClone();
        var section = Section(result);

        if (patch.Remove is not null)
            foreach (var path in patch.Remove)
                Remove(section, Segments(path));
        if (patch.Set is not null)
            foreach (var (path, value) in patch.Set)
                Set(section, Segments(path), value?.DeepClone());
        return result;
    }

    /// <summary>
    /// Backs up the current file as <c>&lt;path&gt;.bak-yyyyMMdd-HHmmss</c> (unless <paramref name="backup"/> is false, for a file
    /// git already versions), then writes through a temporary file so a crash never leaves half of it.
    /// </summary>
    public static void Write(string path, JsonObject layer, TimeProvider time, bool backup = true)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (backup && File.Exists(full))
            File.Copy(full, $"{full}.bak-{time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}", overwrite: true);

        var temporary = full + ".tmp";
        File.WriteAllText(temporary, layer.ToJsonString(Indented) + Environment.NewLine, new UTF8Encoding(false));
        File.Move(temporary, full, overwrite: true);
    }

    /// <summary>
    /// Takes out of <paramref name="machine"/> the keys whose value equals the one the layers below give
    /// (<paramref name="lower"/>, base plus detected). Returns the pruned copy and the dotted paths removed.
    /// </summary>
    public static (JsonObject Pruned, IReadOnlyList<string> Removed) Prune(JsonObject machine, JsonObject lower)
    {
        var pruned = (JsonObject)machine.DeepClone();
        var removed = new List<string>();
        if (Child(pruned, CapatazOptions.Section) is JsonObject section)
            PruneObject(section, Child(lower, CapatazOptions.Section) as JsonObject, "", removed);
        return (pruned, removed);
    }

    private static void PruneObject(JsonObject obj, JsonObject? lower, string prefix, List<string> removed)
    {
        foreach (var key in obj.Select(p => p.Key).ToList())
        {
            var value = obj[key];
            var lowerValue = lower is null ? null : Child(lower, key);

            if (value is JsonObject child)
            {
                var before = removed.Count;
                PruneObject(child, lowerValue as JsonObject, prefix + key + ".", removed);
                if (child.Count == 0 && removed.Count > before)
                    obj.Remove(key);
            }
            else if (value is null ? lowerValue is null : lowerValue is not null && ConfigSchema.Same(value, lowerValue))
            {
                obj.Remove(key);
                removed.Add(prefix + key);
            }
        }
    }

    private static string[] Segments(string path) =>
        path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static JsonObject Section(JsonObject root)
    {
        var key = KeyOf(root, CapatazOptions.Section) ?? CapatazOptions.Section;
        if (root[key] is JsonObject existing)
            return existing;
        var created = new JsonObject();
        root[key] = created;
        return created;
    }

    private static void Set(JsonObject section, string[] segments, JsonNode? value)
    {
        if (segments.Length == 0)
            return;
        var node = section;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var key = KeyOf(node, segments[i]) ?? segments[i];
            if (node[key] is not JsonObject next)
                node[key] = next = new JsonObject();
            node = next;
        }
        node[KeyOf(node, segments[^1]) ?? segments[^1]] = value;
    }

    private static void Remove(JsonObject section, string[] segments)
    {
        if (segments.Length == 0)
            return;
        var trail = new List<(JsonObject Owner, string Key)>();
        var node = section;
        for (var i = 0; i < segments.Length; i++)
        {
            var key = KeyOf(node, segments[i]);
            if (key is null)
                return;
            trail.Add((node, key));
            if (i == segments.Length - 1)
                break;
            if (node[key] is not JsonObject next)
                return;
            node = next;
        }

        trail[^1].Owner.Remove(trail[^1].Key);
        // The objects the removal left empty go too, up to the section itself.
        for (var i = trail.Count - 1; i > 0; i--)
        {
            var (owner, key) = trail[i - 1];
            if (owner[key] is JsonObject { Count: 0 })
                owner.Remove(key);
            else
                break;
        }
    }

    private static string? KeyOf(JsonObject obj, string key) =>
        obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));

    private static JsonNode? Child(JsonObject obj, string key) => KeyOf(obj, key) is { } k ? obj[k] : null;
}
