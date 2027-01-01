using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;

namespace Capataz.Core.Config;

/// <summary>One configurable key: its value in each layer, the value in use and the layer that decides it.</summary>
/// <param name="Path">Dotted path below <c>Capataz</c> (e.g. <c>Router.Providers</c>).</param>
/// <param name="Type">bool, int, number, string, list, map or object.</param>
/// <param name="Description">The summary of the option, plus whether an API key variable is set (never its value).</param>
/// <param name="Choices">The values the key accepts, when it has a fixed set.</param>
/// <param name="Default">The value of a new <see cref="CapatazOptions"/>.</param>
/// <param name="Base">The value in the versioned base.</param>
/// <param name="Detected">The value the machine detection sets.</param>
/// <param name="Machine">The value in this machine's exceptions file.</param>
/// <param name="Effective">The value the running server uses.</param>
/// <param name="Origin">default, base, detected, machine, env or cli: what decides <paramref name="Effective"/>.</param>
/// <param name="Nullable">True when the option accepts <c>null</c> (for example, an optional cap or override).</param>
/// <param name="Secret">True when values are redacted on read and only accepted write-only.</param>
public sealed record ConfigField(
    string Path, string Type, string? Description, string[]? Choices,
    JsonNode? Default, JsonNode? Base, JsonNode? Detected, JsonNode? Machine, JsonNode? Effective, string Origin,
    bool Nullable = false, bool Secret = false);

/// <summary>The configuration screen's data: every field plus where the base came from.</summary>
public sealed record ConfigView(
    IReadOnlyList<ConfigField> Fields, string? BasePath, string BaseOrigin, string? BaseError, bool BaseDirty, bool PendingRestart,
    string? DataDirectory = null, string? MachinePath = null);

/// <summary>Changes to one layer file: values to set and paths to remove (dotted, below <c>Capataz</c>).</summary>
public sealed record ConfigPatch(Dictionary<string, JsonNode?> Set, List<string> Remove);

/// <summary>Describes <see cref="CapatazOptions"/> as a list of fields, by reflection, with the value each layer gives.</summary>
public static class ConfigSchema
{
    /// <summary>The provider names a provider list accepts.</summary>
    public static readonly IReadOnlyList<string> ProviderChoices = ["claude", "codex", "dsh", "ollama", "gemini", "openrouter", "cerebras", "groq", "nvidia", "opencode", "copilot", "antigravity", "anthropic", "custom"];

    /// <summary>Paths of the lists whose items must be one of <see cref="ProviderChoices"/>.</summary>
    public static readonly IReadOnlyList<string> ProviderListPaths = ["Router.Providers", "Memory.Providers"];

    private static readonly string[] SecretSuffixes = ["Token", "Secret", "Password", "Headers", "Environment", "ApiKey", "Env"];
    private static readonly string[] BuiltinWorkerChoices = ["claude", "codex", "dsh", "gemini", "opencode", "free-http", "copilot", "antigravity", "anthropic"];
    private static readonly string[] HarnessProfileChoices = [HarnessProfiles.CompactAnchored, HarnessProfiles.Frontier];
    private static readonly string[] LeadProviderChoices = ["claude", "codex", "dsh", "gemini", "openrouter", "anthropic"];
    private static readonly string[] CriticProviderChoices = ["codex", "claude", "gemini", "ollama", "openrouter", "dsh", "anthropic"];
    // The providers that can be given images; the OpenAI-compatible ones are added by name.
    private static readonly string[] VisualCriticProviderChoices = ["gemini", "openrouter", "codex", "claude", "anthropic"];
    private static readonly string[] TextCriticProviderChoices = ["gemini", "openrouter", "codex", "claude", "ollama", "dsh", "anthropic"];
    private static readonly string[] EffortChoices = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];
    private static readonly string[] GeminiEffortChoices = ["low", "medium", "high"];
    private static readonly string[] ProfileChoices = [Profiles.Auto, Profiles.Multi, Profiles.ClaudeOnly];
    private static readonly string[] AdvisorChoices = ["off", "shadow", "hybrid", "on", "bandit"];
    private static readonly string[] MultidimensionalModeChoices = [Routing.RoutingModes.Legacy, Routing.RoutingModes.Shadow, Routing.RoutingModes.Active];
    private static readonly string[] QuotaWeightsChoices = ["off", "fitted"];
    private static readonly string[] AuditSeverityChoices = ["blocking", "warning", "off"];
    private static readonly string[] ReproModeChoices = ["auto", "off"];
    private static readonly string[] OtlpProtocolChoices = ["grpc", "http"];
    private static readonly string[] SandboxModeChoices = ["off", "os"];
    private static readonly string[] UpdateChannelChoices = ["stable", "beta"];
    private static readonly string[] McpTypeChoices = ["http", "sse", "stdio"];
    private const int MaxDepth = 10;

    /// <summary>
    /// The fields. <paramref name="layers"/> are the layers as they are now (files); <paramref name="startup"/> are the layers
    /// the running server started with (default: <paramref name="layers"/>), used to tell a value set by the environment or
    /// command line from one that is only waiting for a restart.
    /// </summary>
    public static IReadOnlyList<ConfigField> Describe(
        LayerSnapshot layers, IConfiguration effective, LayerSnapshot? startup = null,
        IConfiguration? envSource = null, IConfiguration? cliSource = null) =>
        Describe(layers, effective, startup, Environment.GetEnvironmentVariable, envSource, cliSource);

    /// <summary>
    /// As above, reading environment variables through <paramref name="env"/> (only to say whether a key variable is set).
    /// <paramref name="envSource"/> and <paramref name="cliSource"/>, when given, tell the origin <c>env</c> from <c>cli</c>.
    /// </summary>
    public static IReadOnlyList<ConfigField> Describe(
        LayerSnapshot layers, IConfiguration effective, LayerSnapshot? startup, Func<string, string?> env,
        IConfiguration? envSource = null, IConfiguration? cliSource = null)
    {
        var run = new Run(layers, effective, startup ?? layers, env, envSource, cliSource);
        run.Walk(typeof(CapatazOptions), new CapatazOptions(), [], 0);
        return run.Fields;
    }

    /// <summary>
    /// Why <paramref name="value"/> does not fit the key at <paramref name="path"/> (dotted, below <c>Capataz</c>); null when it does.
    /// </summary>
    public static string? CheckValue(string path, JsonNode? value)
    {
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
            return "Caminho vazio.";
        var type = TypeOf(segments);
        if (type is null)
            return "Campo desconhecido.";
        return value is null ? null : Check(type, value);
    }

    /// <summary>True when both values mean the same (numbers by value, text without regard to case, lists in order).</summary>
    internal static bool Same(JsonNode? a, JsonNode? b) => Canon(a) == Canon(b);

    // ---- types ----

    private static Type? TypeOf(IReadOnlyList<string> segments)
    {
        var type = typeof(CapatazOptions);
        foreach (var segment in segments)
        {
            if (TryDictionary(type, out var valueType))
            {
                type = valueType;
                continue;
            }
            var property = type.GetProperty(segment, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (property is null)
                return null;
            type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        }
        return type;
    }

    private static string? Check(Type type, JsonNode value)
    {
        var kind = value.GetValueKind();
        var raw = value.ToJsonString();
        var text = kind == JsonValueKind.String ? value.GetValue<string>() : null;

        if (type == typeof(bool))
            return kind is JsonValueKind.True or JsonValueKind.False || (text is not null && bool.TryParse(text, out _))
                ? null : "Esperado verdadeiro ou falso.";
        if (IsInteger(type))
            return (kind == JsonValueKind.Number && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                   || (text is not null && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                ? null : "Esperado número inteiro.";
        if (IsFloating(type))
            return kind == JsonValueKind.Number
                   || (text is not null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                ? null : "Esperado número.";
        if (type.IsEnum)
            return text is not null && Enum.TryParse(type, text, ignoreCase: true, out _)
                ? null : $"Valor inválido; opções: {string.Join(", ", Enum.GetNames(type))}.";
        if (type == typeof(string))
            return kind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
                ? null : "Esperado texto.";
        if (TryDictionary(type, out _) || IsOptionsType(type))
            return kind == JsonValueKind.Object ? null : "Esperado objeto.";
        if (TryList(type, out var elementType))
        {
            if (value is not JsonArray array)
                return "Esperado lista.";
            foreach (var item in array)
            {
                if (item is null)
                    return "A lista não aceita itens vazios.";
                if (Check(elementType, item) is { } problem)
                    return $"Item {item.ToJsonString()}: {problem}";
            }
        }
        return null;
    }

    private static bool IsInteger(Type t) =>
        t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte)
        || t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort) || t == typeof(sbyte);

    private static bool IsFloating(Type t) => t == typeof(double) || t == typeof(float) || t == typeof(decimal);

    private static bool IsScalar(Type t) => t.IsPrimitive || t == typeof(string) || t == typeof(decimal) || t.IsEnum;

    private static bool IsOptionsType(Type t) =>
        t.IsClass && t != typeof(string) && t.Namespace?.StartsWith("Capataz", StringComparison.Ordinal) == true
        && t.GetConstructor(Type.EmptyTypes) is not null;

    private static bool TryDictionary(Type t, out Type valueType)
    {
        var dictionary = t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IDictionary<,>)
            ? t
            : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));
        if (dictionary is not null && dictionary.GetGenericArguments()[0] == typeof(string))
        {
            valueType = dictionary.GetGenericArguments()[1];
            return true;
        }
        valueType = typeof(object);
        return false;
    }

    private static bool TryList(Type t, out Type elementType)
    {
        elementType = typeof(object);
        if (t == typeof(string) || TryDictionary(t, out _))
            return false;
        if (t.IsArray)
        {
            elementType = t.GetElementType()!;
            return true;
        }
        var enumerable = t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            ? t
            : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        if (enumerable is null)
            return false;
        elementType = enumerable.GetGenericArguments()[0];
        return true;
    }

    private static string KindOf(Type t) =>
        t == typeof(bool) ? "bool" : IsInteger(t) ? "int" : IsFloating(t) ? "number" : "string";

    /// <summary>True when any segment of the config path (separated by <c>:</c> or <c>.</c>) names a credential.</summary>
    public static bool IsSecretPath(string path) =>
        path.Split([':', '.'], StringSplitOptions.RemoveEmptyEntries).Any(IsSecret);

    private static bool IsSecret(string name) =>
        !name.EndsWith("ApiKeyVariable", StringComparison.OrdinalIgnoreCase)
        // Ratios such as CharsPerToken count tokens, they do not hold one.
        && !name.EndsWith("PerToken", StringComparison.OrdinalIgnoreCase)
        && SecretSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    // ---- values ----

    private static JsonNode? ToNode(object? value)
    {
        if (value is null)
            return null;
        var type = value.GetType();
        if (value is bool b)
            return JsonValue.Create(b);
        if (value is string s)
            return JsonValue.Create(s);
        if (type.IsEnum)
            return JsonValue.Create(value.ToString());
        if (value is decimal m)
            return JsonValue.Create(m);
        if (type.IsPrimitive)
            return IsInteger(type) ? JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture))
                : JsonValue.Create(Convert.ToDouble(value, CultureInfo.InvariantCulture));
        return JsonSerializer.SerializeToNode(value, type, CapatazJson.Options);
    }

    private static bool TryConvert(string raw, Type type, out JsonNode? node)
    {
        node = null;
        if (type == typeof(string))
            node = JsonValue.Create(raw);
        else if (type == typeof(bool) && bool.TryParse(raw, out var b))
            node = JsonValue.Create(b);
        else if (IsInteger(type) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
            node = JsonValue.Create(l);
        else if (type == typeof(decimal) && decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var m))
            node = JsonValue.Create(m);
        else if (IsFloating(type) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            node = JsonValue.Create(d);
        else if (type.IsEnum && Enum.TryParse(type, raw, ignoreCase: true, out var e))
            node = JsonValue.Create(e!.ToString());
        return node is not null;
    }

    private static string Canon(JsonNode? node) => node switch
    {
        null => "null",
        JsonArray array => "[" + string.Join(",", array.Select(Canon)) + "]",
        JsonObject obj => "{" + string.Join(",",
            obj.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => p.Key.ToLowerInvariant() + ":" + Canon(p.Value))) + "}",
        JsonValue value => CanonValue(value),
        _ => node.ToJsonString(),
    };

    private static string CanonValue(JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.True:
                return "true";
            case JsonValueKind.False:
                return "false";
            case JsonValueKind.Number:
                return double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    ? number.ToString("R", CultureInfo.InvariantCulture) : value.ToJsonString();
            case JsonValueKind.String:
                var text = value.GetValue<string>();
                if (bool.TryParse(text, out var flag))
                    return flag ? "true" : "false";
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                    return parsed.ToString("R", CultureInfo.InvariantCulture);
                return text.ToLowerInvariant();
            default:
                return value.ToJsonString();
        }
    }

    // ---- XML documentation (descriptions) ----

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Docs = new(LoadDocs);

    private static IReadOnlyDictionary<string, string> LoadDocs()
    {
        var docs = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var assembly = typeof(CapatazOptions).Assembly;
            using var stream = OpenDocs(assembly);
            if (stream is null)
                return docs;
            var document = XDocument.Load(stream);
            foreach (var member in document.Descendants("member"))
            {
                var name = member.Attribute("name")?.Value;
                if (name is null || !name.StartsWith("P:", StringComparison.Ordinal) || member.Element("summary") is not { } summary)
                    continue;
                var text = Regex.Replace(Flatten(summary), @"\s+", " ").Trim();
                if (text.Length > 0)
                    docs[name] = text;
            }
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            // Without the documentation file the fields just have no description.
        }
        return docs;
    }

    /// <summary>The documentation embedded in the assembly, else the file the build puts beside it.</summary>
    private static Stream? OpenDocs(Assembly assembly)
    {
        if (assembly.GetManifestResourceStream("Capataz.Core.xml") is { } embedded)
            return embedded;
        var directories = new List<string>();
        if (!string.IsNullOrEmpty(assembly.Location) && Path.GetDirectoryName(assembly.Location) is { Length: > 0 } own)
            directories.Add(own);
        directories.Add(AppContext.BaseDirectory);
        foreach (var directory in directories)
        {
            var file = Path.Combine(directory, "Capataz.Core.xml");
            if (File.Exists(file))
                return File.OpenRead(file);
        }
        return null;
    }

    private static string Flatten(XElement element)
    {
        var text = new StringBuilder();
        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XText t:
                    text.Append(t.Value);
                    break;
                case XElement e when e.Name == "see" || e.Name == "seealso":
                    var target = e.Attribute("cref")?.Value ?? e.Attribute("langword")?.Value;
                    text.Append(target is null ? Flatten(e) : target[(target.LastIndexOf('.') + 1)..]);
                    break;
                case XElement e when e.Name == "paramref":
                    text.Append(e.Attribute("name")?.Value);
                    break;
                case XElement e:
                    text.Append(Flatten(e));
                    break;
            }
        }
        return text.ToString();
    }

    private static string? DocOf(PropertyInfo property) =>
        property.DeclaringType?.FullName is { } owner
        && Docs.Value.TryGetValue($"P:{owner.Replace('+', '.')}.{property.Name}", out var text)
            ? text : null;

    // ---- the walk ----

    private sealed class Run(
        LayerSnapshot layers, IConfiguration config, LayerSnapshot startup, Func<string, string?> env,
        IConfiguration? envSource, IConfiguration? cliSource)
    {
        private static bool Defines(IConfiguration? source, string key) =>
            source is not null && source.GetSection(key) is var s && (s.Value is not null || s.GetChildren().Any());

        private readonly JsonObject _startupLayered =
            ConfigLayers.Merge(ConfigLayers.Merge(startup.Base, startup.Detected), startup.Machine);

        // One per run: it is not safe for two threads, and two requests may read the configuration at once.
        private readonly NullabilityInfoContext _nullability = new();

        public List<ConfigField> Fields { get; } = [];

        public void Walk(Type type, object defaults, List<string> path, int depth)
        {
            if (depth > MaxDepth)
                return;
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead || property.GetIndexParameters().Length > 0)
                    continue;
                if (path.Count == 0 && property.Name == nameof(CapatazOptions.DataDirectory))
                    continue; // where the layers themselves live: it cannot come from them
                List<string> segments = [.. path, property.Name];
                var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                var value = property.GetValue(defaults);

                if (IsScalar(propertyType))
                {
                    if (property.CanWrite)
                        Leaf(property, segments, propertyType, KindOf(propertyType), value);
                }
                else if (TryDictionary(propertyType, out var valueType))
                {
                    if (!IsOptionsType(valueType))
                    {
                        if (property.CanWrite)
                            Leaf(property, segments, propertyType, "map", value);
                        continue;
                    }
                    var defaultEntries = value as IDictionary;
                    foreach (var key in DictionaryKeys(segments, defaultEntries))
                    {
                        var entry = defaultEntries is not null && defaultEntries.Contains(key)
                            ? defaultEntries[key] : null;
                        Walk(valueType, entry ?? Activator.CreateInstance(valueType)!, [.. segments, key], depth + 1);
                    }
                }
                else if (TryList(propertyType, out _))
                {
                    if (property.CanWrite)
                        Leaf(property, segments, propertyType, "list", value);
                }
                else if (IsOptionsType(propertyType))
                {
                    Walk(propertyType, value ?? Activator.CreateInstance(propertyType)!, segments, depth + 1);
                }
            }
        }

        private List<string> DictionaryKeys(List<string> segments, IDictionary? defaults)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var keys = new List<string>();
            void Add(string key)
            {
                if (seen.Add(key))
                    keys.Add(key);
            }

            if (defaults is not null)
                foreach (var key in defaults.Keys.OfType<string>())
                    Add(key);
            foreach (var child in config.GetSection(string.Join(':', Full(segments))).GetChildren())
                Add(child.Key);
            foreach (var layer in new[] { layers.Base, layers.Detected, layers.Machine, startup.Base, startup.Detected, startup.Machine })
                if (DetectedLayer.Find(layer, Full(segments)) is JsonObject entries)
                    foreach (var entry in entries)
                        Add(entry.Key);
            return keys;
        }

        private void Leaf(PropertyInfo property, List<string> segments, Type type, string kind, object? defaultValue)
        {
            var path = string.Join('.', segments);
            var full = Full(segments);
            var nullable = Nullable.GetUnderlyingType(property.PropertyType) is not null
                || _nullability.Create(property).WriteState == NullabilityState.Nullable;
            // Names that hold credentials, and lists of objects containing URLs/headers (webhooks): the values never leave the server.
            var isObjectList = kind == "list" && TryList(type, out var element) && !IsScalar(element);
            var secret = IsSecret(property.Name)
                || (isObjectList && !string.Equals(path, "DependencySync.Rules", StringComparison.OrdinalIgnoreCase));

            var defaultNode = secret ? null : ToNode(defaultValue);
            var effective = secret ? null : Effective(full, type, kind, defaultNode);
            var baseNode = secret ? null : Clone(DetectedLayer.Find(layers.Base, full));
            var detected = secret ? null : Clone(DetectedLayer.Find(layers.Detected, full));
            var machine = secret ? null : Clone(DetectedLayer.Find(layers.Machine, full));

            var origin = DetectedLayer.Find(layers.Machine, full) is not null ? "machine"
                : DetectedLayer.Find(layers.Detected, full) is not null ? "detected"
                : DetectedLayer.Find(layers.Base, full) is not null ? "base"
                : "default";
            if (!secret && kind != "map")
            {
                // What the files said when the server started, against what it uses: a difference is the environment or command line.
                var expected = DetectedLayer.Find(_startupLayered, full) ?? defaultNode;
                if (!Same(expected, effective))
                    origin = "env";
                // The command line wins over the environment; each is checked on its own when the server hands them over.
                var key = string.Join(':', full);
                if (Defines(cliSource, key))
                    origin = "cli";
                else if (Defines(envSource, key))
                    origin = "env";
            }

            var description = DocOf(property);
            if (secret)
                description = $"{description} (valor oculto)".Trim();
            else if (property.Name.EndsWith("ApiKeyVariable", StringComparison.OrdinalIgnoreCase)
                     && effective is JsonValue name && name.TryGetValue<string>(out var variable) && variable.Length > 0)
                description = $"{description} (variável {variable}: {(string.IsNullOrWhiteSpace(env(variable)) ? "ausente" : "definida")})".Trim();

            Fields.Add(new ConfigField(
                path, kind, description, ChoicesFor(path, segments, type), Clone(defaultNode), baseNode, detected, machine, effective, origin, nullable, secret));
        }

        private JsonNode? Effective(List<string> full, Type type, string kind, JsonNode? defaultNode)
        {
            var section = config.GetSection(string.Join(':', full));
            switch (kind)
            {
                case "list":
                    var items = section.GetChildren().ToList();
                    if (items.Count > 0)
                    {
                        if (items.Any(c => !int.TryParse(c.Key, out _)))
                            return defaultNode;
                        if (TryList(type, out var elementType) && !IsScalar(elementType))
                        {
                            return new JsonArray(items.OrderBy(c => int.Parse(c.Key))
                                .Select(c => (JsonNode?)(ToObject(c) ?? new JsonObject())).ToArray());
                        }
                        if (items.Any(c => c.Value is null))
                            return defaultNode;
                        return new JsonArray(items.OrderBy(c => int.Parse(c.Key))
                            .Select(c => (JsonNode?)JsonValue.Create(c.Value)).ToArray());
                    }
                    return section.Value is "" ? new JsonArray() : defaultNode;
                case "map":
                    var configured = ToObject(section);
                    if (configured is null)
                        return defaultNode;
                    return defaultNode is JsonObject defaults ? ConfigLayers.Merge(defaults, configured) : configured;
                default:
                    return section.Value is { } raw && TryConvert(raw, type, out var node) ? node : defaultNode;
            }
        }

        private static JsonObject? ToObject(IConfigurationSection section)
        {
            var children = section.GetChildren().ToList();
            if (children.Count == 0)
                return null;
            var result = new JsonObject();
            foreach (var child in children)
            {
                JsonNode? node;
                if (ToObject(child) is { } nested)
                    node = nested;
                else if (child.Value is null)
                    node = null;
                else if (bool.TryParse(child.Value, out var flag))
                    node = JsonValue.Create(flag);
                else if (double.TryParse(child.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    node = JsonValue.Create(number);
                else
                    node = JsonValue.Create(child.Value);
                result[child.Key] = node;
            }
            return result;
        }

        private string[] WithOpenAiCompatible(string[] providers) =>
            [.. providers.Concat(DictionaryKeys(["OpenAiCompatible"], new CapatazOptions().OpenAiCompatible)).Distinct(StringComparer.OrdinalIgnoreCase)];

        private string[]? ChoicesFor(string path, IReadOnlyList<string> segments, Type type)
        {
            if (ProviderListPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                return [.. ProviderChoices];
            if (string.Equals(path, "Profile", StringComparison.OrdinalIgnoreCase))
                return [.. ProfileChoices];
            if (string.Equals(path, "Lead.Provider", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Lead.Fallback", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Lead.EscalationProvider", StringComparison.OrdinalIgnoreCase))
                return MergeWithAcpChoices(LeadProviderChoices);
            if (string.Equals(path, "Gemini.RouterEffort", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Gemini.CriticEffort", StringComparison.OrdinalIgnoreCase))
                return [.. GeminiEffortChoices];
            if (string.Equals(path, "Lead.Effort", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Repair.ClaudeRung1Effort", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Repair.ClaudeRung2Effort", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".Effort", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".DefaultEffort", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".MaxEffort", StringComparison.OrdinalIgnoreCase))
                return [.. EffortChoices];
            if (string.Equals(path, "Critic.Provider", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Critic.FallbackProvider", StringComparison.OrdinalIgnoreCase))
                return MergeWithAcpChoices(CriticProviderChoices);
            if (string.Equals(path, "VisualCritic.Provider", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "VisualCritic.FallbackProvider", StringComparison.OrdinalIgnoreCase))
                return WithOpenAiCompatible(VisualCriticProviderChoices);
            if (string.Equals(path, "TextCritic.Provider", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "TextCritic.FallbackProvider", StringComparison.OrdinalIgnoreCase))
                return WithOpenAiCompatible(TextCriticProviderChoices);
            if (string.Equals(path, "Checks.FactualAudit.Contacts", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Checks.FactualAudit.DatesAndNumbers", StringComparison.OrdinalIgnoreCase))
                return [.. AuditSeverityChoices];
            if (path.StartsWith("Kinds.", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".CommandPolicy", StringComparison.OrdinalIgnoreCase))
                return [KindOptions.Allowlist, KindOptions.Open];
            if (string.Equals(path, "Router.Provider", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Router.Fallback", StringComparison.OrdinalIgnoreCase))
                return [.. ProviderChoices];
            if (string.Equals(path, "Router.Advisor", StringComparison.OrdinalIgnoreCase))
                return [.. AdvisorChoices];
            if (string.Equals(path, "FreeHttp.HarnessProfile", StringComparison.OrdinalIgnoreCase))
                return [.. HarnessProfileChoices];
            if (string.Equals(path, "Router.Multidimensional.Mode", StringComparison.OrdinalIgnoreCase))
                return [.. MultidimensionalModeChoices];
            if (string.Equals(path, "Router.Multidimensional.ActiveActions", StringComparison.OrdinalIgnoreCase))
                return Enum.GetNames<Routing.RouteAction>();
            if (string.Equals(path, "Budget.QuotaWeights", StringComparison.OrdinalIgnoreCase))
                return [.. QuotaWeightsChoices];
            if (string.Equals(path, "Repro.Mode", StringComparison.OrdinalIgnoreCase))
                return [.. ReproModeChoices];
            if (string.Equals(path, "Swarm.Mode", StringComparison.OrdinalIgnoreCase))
                return [.. SwarmModes.All];
            if (string.Equals(path, "Swarm.Approval", StringComparison.OrdinalIgnoreCase))
                return ["automatic", "staged"];
            if (string.Equals(path, "Swarm.OutOfScope", StringComparison.OrdinalIgnoreCase))
                return [SwarmOutOfScope.Warn, SwarmOutOfScope.Replan];
            if (string.Equals(path, "Privacy.Default", StringComparison.OrdinalIgnoreCase))
                return [Privacy.PrivacyLevels.Any, Privacy.PrivacyLevels.NoTraining, Privacy.PrivacyLevels.Local];
            if (string.Equals(path, "Sandbox.Mode", StringComparison.OrdinalIgnoreCase))
                return [.. SandboxModeChoices];
            if (string.Equals(path, "Update.Channel", StringComparison.OrdinalIgnoreCase))
                return [.. UpdateChannelChoices];
            if (string.Equals(path, "Telemetry.Otlp.Protocol", StringComparison.OrdinalIgnoreCase))
                return [.. OtlpProtocolChoices];
            if (segments.Count == 3
                && string.Equals(segments[0], "McpServers", StringComparison.OrdinalIgnoreCase)
                && string.Equals(segments[2], "Type", StringComparison.OrdinalIgnoreCase))
                return [.. McpTypeChoices];
            if (string.Equals(path, "Lead.Explorer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Scout.Worker", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Repair.Rung1Worker", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Router.PlanForWorkers", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Router.ComplexOnly", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Budget.MoneyWorkers", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "Budget.SubscriptionWorkers", StringComparison.OrdinalIgnoreCase))
                return WorkerChoices();
            return type.IsEnum ? Enum.GetNames(type) : null;
        }

        private string[] MergeWithAcpChoices(IEnumerable<string> baseChoices)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            void Add(string name)
            {
                if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                    list.Add(name);
            }
            foreach (var name in baseChoices)
                Add(name);
            foreach (var name in DictionaryKeys(["Antigravity", "Profiles"], null))
                Add(name);
            foreach (var name in DictionaryKeys(["AcpWorkers"], null))
                Add(name);
            return [.. list];
        }

        private string[] WorkerChoices() => MergeWithAcpChoices(BuiltinWorkerChoices);

        private static List<string> Full(List<string> segments) => [CapatazOptions.Section, .. segments];

        private static JsonNode? Clone(JsonNode? node) => node?.DeepClone();
    }
}
