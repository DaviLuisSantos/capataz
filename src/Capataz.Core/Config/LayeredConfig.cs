using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace Capataz.Core.Config;

/// <summary>The JSON layers that made up the configuration at startup (each as <c>{"Capataz": {...}}</c>).</summary>
public sealed record LayerSnapshot(JsonObject Base, JsonObject Detected, JsonObject Machine, BaseConfigSource BaseSource);

/// <summary>
/// Pre-merges base → detected → machine (<c>&lt;DataDirectory&gt;/config.json</c>) as JSON documents, so arrays replace
/// instead of merging by index; the result goes into the configuration as one source, under environment and command line.
/// </summary>
public static class LayeredConfig
{
    public const string MachineFileName = "config.json";

    /// <summary>Uses the base of the repo recorded at build time (or <c>Capataz:BaseConfigPath</c>), else the embedded copy.</summary>
    public static (Stream Merged, LayerSnapshot Layers) Build(string dataDirectory, JsonObject detected) =>
        Build(dataDirectory, (_, _) => detected);

    /// <summary>
    /// As above, with the detected layer computed from the loaded base and machine layers (each <c>{"Capataz": {...}}</c>),
    /// for example <c>(b, m) =&gt; DetectedLayer.Build(b, m, caps)</c>.
    /// </summary>
    public static (Stream Merged, LayerSnapshot Layers) Build(string dataDirectory, Func<JsonObject, JsonObject, JsonObject> detect)
    {
        var machine = ReadMachine(dataDirectory);
        // The environment is a higher layer than the machine file, so its path wins.
        var overridePath = Environment.GetEnvironmentVariable($"{CapatazOptions.Section}__{BaseConfig.OverrideKey}")
            ?? Environment.GetEnvironmentVariable($"{CapatazOptions.Section}:{BaseConfig.OverrideKey}")
            ?? MachineOverride(machine);
        var located = BaseConfig.Locate(overridePath, BaseConfig.BuildRepoRoot(), File.Exists);
        return Build(detect, located, EmbeddedBase, machine);
    }

    /// <summary>As <see cref="Build(string, JsonObject)"/> with the base location and embedded copy given.</summary>
    public static (Stream Merged, LayerSnapshot Layers) Build(
        string dataDirectory, JsonObject detected, BaseConfigSource located, Func<Stream?> embedded) =>
        Build((_, _) => detected, located, embedded, ReadMachine(dataDirectory));

    private static (Stream Merged, LayerSnapshot Layers) Build(
        Func<JsonObject, JsonObject, JsonObject> detect, BaseConfigSource located, Func<Stream?> embedded, JsonObject machine)
    {
        var (baseJson, source) = BaseConfig.Load(located, embedded);
        var detected = detect(baseJson, machine);
        var merged = ConfigLayers.Merge(ConfigLayers.Merge(baseJson, detected), machine);
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(merged.ToJsonString()));
        return (stream, new LayerSnapshot(baseJson, (JsonObject)detected.DeepClone(), machine, source));
    }

    /// <summary>The machine layer; empty when the file does not exist. An invalid file fails startup, as before.</summary>
    private static JsonObject ReadMachine(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, MachineFileName);
        if (!File.Exists(path))
            return new JsonObject();
        try
        {
            return BaseConfig.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"{path}: {ex.Message}", ex);
        }
    }

    private static string? MachineOverride(JsonObject machine)
    {
        var section = Child(machine, CapatazOptions.Section) as JsonObject;
        return section is null ? null : Child(section, BaseConfig.OverrideKey) is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    private static JsonNode? Child(JsonObject obj, string key) =>
        obj.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static Stream? EmbeddedBase() =>
        Assembly.GetEntryAssembly()?.GetManifestResourceStream(BaseConfig.EmbeddedResourceName);
}
