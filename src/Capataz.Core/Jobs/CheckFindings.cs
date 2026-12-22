using System.Globalization;
using System.Text.Json;
using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>Achados de um estágio de verificação: leitura da saída e texto para o reparo.</summary>
public static class CheckFindings
{
    private const int TailLines = 20;

    public static IReadOnlyList<CheckFinding> Parse(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return [];
        }

        var findings = new List<CheckFinding>();
        if (TryRead(stdout, findings))
        {
            return findings;
        }

        var lines = stdout.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var json = false;
        foreach (var line in lines)
        {
            json |= TryRead(line, findings);
        }

        return json ? findings : [new CheckFinding("blocking", "output", string.Join('\n', lines.TakeLast(TailLines)))];
    }

    public static IReadOnlyList<string> Format(IEnumerable<CheckFinding> findings) => findings.Select(Format).ToList();

    private static string Format(CheckFinding finding)
    {
        var text = $"[{finding.Rule}]";
        if (!string.IsNullOrEmpty(finding.Selector))
        {
            text += $" {finding.Selector}";
        }

        if (finding.TimeSeconds is { } time)
        {
            text += $" @ {time.ToString("0.###", CultureInfo.InvariantCulture)}s";
        }

        return $"{text}: {finding.Message}";
    }

    // Verdadeiro se o texto é um JSON reconhecível: objeto, ou lista vazia ou com objetos ("[1]" de um log não conta).
    private static bool TryRead(string text, List<CheckFinding> findings)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (Property(root, "findings") is { ValueKind: JsonValueKind.Array } list)
                {
                    Add(list, findings);
                }
                else if (Property(root, "message") is not null || Property(root, "rule") is not null
                    || Property(root, "severity") is not null)
                {
                    findings.Add(Read(root));
                }

                return true;
            }

            if (root.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            Add(root, findings);
            return root.GetArrayLength() == 0 || root.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void Add(JsonElement list, List<CheckFinding> findings) =>
        findings.AddRange(list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).Select(Read));

    private static CheckFinding Read(JsonElement item)
    {
        var severity = Text(item, "severity")?.ToLowerInvariant();
        return new CheckFinding(
            severity is "blocking" or "warning" ? severity : "note",
            Text(item, "rule") ?? "",
            Text(item, "message") ?? "",
            Text(item, "file"),
            Text(item, "selector"),
            Number(item, "timeSeconds"),
            Integer(item, "x"),
            Integer(item, "y"),
            Integer(item, "width"),
            Integer(item, "height"));
    }

    private static JsonElement? Property(JsonElement item, string name)
    {
        foreach (var property in item.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static string? Text(JsonElement item, string name) =>
        Property(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static double? Number(JsonElement item, string name) =>
        Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;

    private static int? Integer(JsonElement item, string name) =>
        Number(item, name) is { } number && number is >= int.MinValue and <= int.MaxValue ? (int)Math.Round(number) : null;
}
