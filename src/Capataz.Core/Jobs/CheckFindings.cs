using System.Globalization;
using System.Text.Json;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;

namespace Capataz.Core.Jobs;

/// <summary>Achados de um estágio de verificação: leitura da saída e texto para o reparo.</summary>
public static class CheckFindings
{
    private const int TailLines = 20;

    /// <summary>The rule of the finding that stands for an output with no report in it.</summary>
    internal const string UnreadableRule = "output";

    /// <summary>The check could not measure (a scene that breaks while it is drawn): what is wrong beyond it is not known yet.</summary>
    internal const string SetupRule = "setup";

    /// <summary>The findings of a stage: the warnings of the rules it promotes (<see cref="Kinds.CheckStage.PromoteWarnings"/>) block.</summary>
    public static IReadOnlyList<CheckFinding> Parse(string stdout, IReadOnlyList<string>? promoteWarnings)
    {
        var findings = Parse(stdout);
        return promoteWarnings is not { Count: > 0 }
            ? findings
            : findings.Select(f => f.Severity == "warning" && promoteWarnings.Contains(f.Rule, StringComparer.OrdinalIgnoreCase)
                ? f with { Severity = "blocking" }
                : f).ToList();
    }

    /// <summary>
    /// What <c>hyperframes check</c> reported, corrected and completed from the source of the film, and whether the stage passed:
    /// the command exits with an error for a finding that turned out not to block.
    /// </summary>
    /// <param name="narrated">Whether the plan of the job generated a voice (<see cref="ContractPreparer.SpokeAsync"/>).</param>
    internal static async Task<(IReadOnlyList<CheckFinding> Findings, bool Passed)> ParseHyperFramesAsync(string stdout,
        IReadOnlyList<string>? promoteWarnings, Func<string, Task<string?>> readFile, bool passed, bool timedOut, bool narrated)
    {
        var reported = Parse(stdout, promoteWarnings);
        var findings = HyperFramesFindings.Refine(reported, await ScenePages.ReadAsync(readFile).ConfigureAwait(false),
            narrated);
        var excused = !timedOut && reported.Any(f => f.Severity == "blocking") && findings.All(f => f.Severity != "blocking");
        return (findings, passed || excused);
    }

    /// <summary>
    /// What <c>typst compile</c> reported; null when it ended without an error of Typst (timed out, no program): its output tells then.
    /// </summary>
    internal static IReadOnlyList<CheckFinding>? ParseTypst(string stdout, IReadOnlyList<string> files, bool passed, bool timedOut)
    {
        var found = TypstDiagnostics.Parse(stdout, files);
        return passed || (!timedOut && found.Any(f => f.Severity == "blocking")) ? found : null;
    }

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

        return json ? findings : [new CheckFinding("blocking", UnreadableRule, string.Join('\n', lines.TakeLast(TailLines)))];
    }

    public static IReadOnlyList<string> Format(IEnumerable<CheckFinding> findings) => findings.Select(Format).ToList();

    /// <summary>
    /// What a repair reads: what blocks first, then the warnings (a strict check fails on them too); the output when there is neither.
    /// </summary>
    public static IReadOnlyList<string> ForRepair(IEnumerable<CheckFinding> findings, IReadOnlyList<string> output)
    {
        var found = findings.Where(f => f.Severity is "blocking" or "warning").OrderBy(f => f.Severity == "warning").ToList();
        return found.Count > 0 ? Format(found) : output;
    }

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
                else if (Sections(root) is { Count: > 0 } sections)
                {
                    sections.ForEach(section => Add(section, findings));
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

    /// <summary>The lists of a report with one section per kind of check, as in <c>hyperframes check --json</c>.</summary>
    private static List<JsonElement> Sections(JsonElement root) => root.EnumerateObject()
        .Where(p => p.Value.ValueKind == JsonValueKind.Object)
        .Select(p => Property(p.Value, "findings"))
        .OfType<JsonElement>()
        .Where(list => list.ValueKind == JsonValueKind.Array)
        .ToList();

    // The second name of each field is the one hyperframes uses.
    private static CheckFinding Read(JsonElement item)
    {
        var message = Text(item, "message") ?? "";
        if (Text(item, "fixHint") is { Length: > 0 } hint)
        {
            message = $"{message} {hint}".Trim();
        }

        var file = Text(item, "file") ?? Text(item, "sourceFile");
        var box = item;
        if (Property(item, "rect") is { ValueKind: JsonValueKind.Object } rect)
        {
            box = rect;
        }

        return new CheckFinding(
            Text(item, "severity")?.ToLowerInvariant() switch
            {
                "blocking" or "error" => "blocking",
                "warning" => "warning",
                _ => "note",
            },
            Text(item, "rule") ?? Text(item, "code") ?? "",
            message,
            // A full path is in the worktree of the check, which is gone when somebody reads the finding.
            file is not null && Path.IsPathRooted(file) ? Path.GetFileName(file) : file,
            Text(item, "selector"),
            Number(item, "timeSeconds") ?? Number(item, "time"),
            Integer(box, "x") ?? Integer(box, "left"),
            Integer(box, "y") ?? Integer(box, "top"),
            Integer(box, "width"),
            Integer(box, "height"));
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
