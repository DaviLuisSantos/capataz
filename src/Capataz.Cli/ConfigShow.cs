using System.Text.Json;

namespace Capataz.Cli;

/// <summary>Formats the response of GET /config/effective as "key = value" lines.</summary>
public static class ConfigShow
{
    public static void Write(TextWriter output, string json, string? prefix, bool withOrigin)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            return;

        foreach (var e in entries.EnumerateArray())
        {
            var path = Str(e, "path");
            if (!Matches(path, prefix)) continue;
            var value = Str(e, "value");
            output.WriteLine(withOrigin ? $"{path} = {value}   [{Label(Str(e, "origin"))}]" : $"{path} = {value}");
        }
    }

    /// <summary>Prefix matches on whole segments, case-insensitive, with or without the leading "Capataz:".</summary>
    private static bool Matches(string path, string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return true;
        var p = prefix.Replace('.', ':').Trim(':');
        return StartsWithSegments(path, p) || StartsWithSegments(path, "Capataz:" + p);
    }

    private static bool StartsWithSegments(string path, string p) =>
        path.Equals(p, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(p + ":", StringComparison.OrdinalIgnoreCase);

    private static string Label(string origin) => origin switch
    {
        "code" => "código",
        "base" => "base",
        "detected" => "detectada",
        "machine" => "máquina",
        "env" => "env",
        "cli" => "cli",
        _ => origin,
    };

    private static string Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
