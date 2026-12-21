using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Capataz.Client.I18n;

/// <summary>
/// Interface texts of the CLI and the desktop app, one embedded catalog per area and language
/// (<c>I18n/&lt;area&gt;.&lt;language&gt;.json</c>, a flat key → text object). No .resx and no <see cref="CultureInfo"/>:
/// the binaries run with InvariantGlobalization. A new language is its catalogs plus its id in <see cref="Languages"/>.
/// </summary>
public static class Texts
{
    // Static initializers run in this order: the list, then what reads it.
    public static IReadOnlyList<string> Languages { get; } = ["pt", "en"];

    private static readonly IReadOnlyDictionary<string, Dictionary<string, string>> Catalogs = Load();

    private static readonly Regex Placeholder = new(@"\{([A-Za-z][A-Za-z0-9_]*)\}", RegexOptions.Compiled);

    public static string Language { get; private set; } = Detect();

    /// <summary>Picks the language; null, "auto" or one that has no catalog means <see cref="Detect"/>.</summary>
    public static void Use(string? language) => Language = Supported(language) ?? Detect();

    /// <summary>CAPATAZ_LANG, else the language of the operating system, else English.</summary>
    public static string Detect() =>
        Supported(Environment.GetEnvironmentVariable("CAPATAZ_LANG")) ?? Supported(OsLanguage.Current()) ?? "en";

    public static string T(string key, params (string Name, object? Value)[] args) =>
        Fill(Lookup(Catalogs, Language, key), args);

    /// <summary><c>key.one</c> when <paramref name="n"/> is 1, else <c>key.other</c>; <c>{n}</c> is available.</summary>
    public static string Plural(string key, long n, params (string Name, object? Value)[] args) =>
        T(n == 1 ? $"{key}.one" : $"{key}.other", [.. args, ("n", n)]);

    /// <summary>The text in the language, else in English, else in Portuguese, else the key itself.</summary>
    internal static string Lookup(IReadOnlyDictionary<string, Dictionary<string, string>> catalogs, string language, string key)
    {
        foreach (var candidate in (string[])[language, "en", "pt"])
            if (catalogs.TryGetValue(candidate, out var catalog) && catalog.TryGetValue(key, out var text))
                return text;
        return key;
    }

    /// <summary>The language a tag such as <c>pt-BR</c> or <c>en_US.UTF-8</c> belongs to; null when there is none.</summary>
    private static string? Supported(string? tag) =>
        tag is null ? null : Languages.FirstOrDefault(id => tag.Trim().StartsWith(id, StringComparison.OrdinalIgnoreCase));

    // One pass, so braces inside a value are never read as another variable.
    private static string Fill(string text, (string Name, object? Value)[] args) =>
        args.Length == 0
            ? text
            : Placeholder.Replace(text, match =>
            {
                foreach (var (name, value) in args)
                    if (name == match.Groups[1].Value)
                        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                return match.Value;
            });

    private static Dictionary<string, Dictionary<string, string>> Load()
    {
        const string prefix = "Capataz.Client.I18n.";
        const string suffix = ".json";
        var assembly = typeof(Texts).Assembly;
        var catalogs = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(prefix, StringComparison.Ordinal) || !resource.EndsWith(suffix, StringComparison.Ordinal))
                continue;
            var name = resource[prefix.Length..^suffix.Length];
            var language = name[(name.LastIndexOf('.') + 1)..];
            if (!catalogs.TryGetValue(language, out var catalog))
                catalogs[language] = catalog = new Dictionary<string, string>(StringComparer.Ordinal);
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var document = JsonDocument.Parse(stream);
            foreach (var entry in document.RootElement.EnumerateObject())
                catalog[entry.Name] = entry.Value.GetString()!;
        }
        return catalogs;
    }
}
