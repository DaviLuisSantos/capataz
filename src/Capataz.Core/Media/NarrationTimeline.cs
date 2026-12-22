using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Capataz.Core.Media;

/// <summary>One word of the narration as measured in the audio, with times in seconds.</summary>
public sealed record SpokenWord(string Text, double Start, double End);

/// <summary>One sentence of the narration script and the anchor the timeline refers to it by.</summary>
public sealed record ScriptLine(string Anchor, string Text);

/// <summary>Ties the scenes of a draft timeline to the times its narration was actually spoken.</summary>
public static class NarrationTimeline
{
    /// <summary>One sentence per line, <c>[anchor] Text.</c>; empty lines and lines starting with # are skipped.</summary>
    public static IReadOnlyList<ScriptLine> ParseScript(string markdown)
    {
        var lines = new List<ScriptLine>();
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in markdown.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var match = Regex.Match(line, @"^\[([^\]]+)\]\s*(\S.*)$");
            if (!match.Success)
                throw new InvalidDataException($"Every script line needs the form [anchor] sentence: '{line}'.");

            var anchor = match.Groups[1].Value.Trim();
            if (!anchors.Add(anchor))
                throw new InvalidDataException($"Duplicate anchor '{anchor}' in the script.");
            lines.Add(new ScriptLine(anchor, match.Groups[2].Value));
        }

        return lines;
    }

    /// <summary>Reads a list of words, bare or inside <c>words</c> or <c>segments[].words</c>.</summary>
    public static IReadOnlyList<SpokenWord> ParseWords(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.TrimStart('\uFEFF'));
            var words = new List<SpokenWord>();
            foreach (var element in WordElements(document.RootElement))
            {
                var text = element.TryGetProperty("word", out var word) ? word : element.GetProperty("text");
                words.Add(new SpokenWord(text.GetString() ?? "", element.GetProperty("start").GetDouble(),
                    element.GetProperty("end").GetDouble()));
            }

            return words;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException($"Invalid words JSON: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The draft with its times: the first scene starts at 0, each one ends where the next one's narration starts
    /// and the last one ends with the audio, all on whole frames.
    /// </summary>
    public static Timeline Bind(Timeline draft, IReadOnlyList<ScriptLine> script, IReadOnlyList<SpokenWord> words)
    {
        CheckAnchors(draft, script);
        var starts = SentenceStarts(script, words);

        long Frame(double seconds) => (long)Math.Round(seconds * draft.Fps, MidpointRounding.AwayFromZero);

        var frames = new long[draft.Scenes.Count + 1];
        for (var i = 1; i < draft.Scenes.Count; i++)
            frames[i] = Frame(starts[draft.Scenes[i].Anchors![0]]);
        frames[^1] = Frame(words.Max(w => w.End));

        var scenes = draft.Scenes.Select((scene, i) =>
        {
            if (frames[i + 1] <= frames[i])
                throw new InvalidDataException($"Scene '{scene.Id}' gets no frame from the narration.");
            return scene with { Start = frames[i] / draft.Fps, Duration = (frames[i + 1] - frames[i]) / draft.Fps };
        }).ToList();

        return draft with { Scenes = scenes };
    }

    /// <summary>The timeline file with the start and duration of every scene filled in and everything else kept.</summary>
    public static string Write(string timelineJson, Timeline bound)
    {
        var root = JsonNode.Parse(timelineJson.TrimStart('\uFEFF'), new JsonNodeOptions { PropertyNameCaseInsensitive = true })!;
        var times = bound.Scenes.ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var node in root["scenes"]!.AsArray())
        {
            var scene = times[node!["id"]!.GetValue<string>()];
            node["start"] = scene.Start;
            node["duration"] = scene.Duration;
        }

        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private static IEnumerable<JsonElement> WordElements(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray();
        if (root.TryGetProperty("words", out var words)) return words.EnumerateArray();
        return root.GetProperty("segments").EnumerateArray().SelectMany(s => s.GetProperty("words").EnumerateArray());
    }

    /// <summary>The scenes must cover every anchor of the script exactly once, in the script's order.</summary>
    private static void CheckAnchors(Timeline draft, IReadOnlyList<ScriptLine> script)
    {
        var known = script.Select(l => l.Anchor).ToHashSet(StringComparer.Ordinal);
        var covered = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scene in draft.Scenes)
        {
            if (scene.Anchors is not { Count: > 0 })
                throw new InvalidDataException($"Scene '{scene.Id}' needs anchors.");
            foreach (var anchor in scene.Anchors)
            {
                if (!known.Contains(anchor))
                    throw new InvalidDataException($"Scene '{scene.Id}' names anchor '{anchor}', which the script does not have.");
                if (!seen.Add(anchor))
                    throw new InvalidDataException($"Anchor '{anchor}' is covered more than once.");
                covered.Add(anchor);
            }
        }

        var missing = script.FirstOrDefault(l => !seen.Contains(l.Anchor));
        if (missing is not null)
            throw new InvalidDataException($"Anchor '{missing.Anchor}' is covered by no scene.");

        for (var i = 0; i < covered.Count; i++)
        {
            if (covered[i] != script[i].Anchor)
                throw new InvalidDataException($"Anchor '{covered[i]}' is out of the script's order.");
        }
    }

    /// <summary>
    /// Matches the sentences against the measured words in sequence. Letters and digits are compared, so the
    /// audio tool may split a word differently from the script.
    /// </summary>
    private static Dictionary<string, double> SentenceStarts(IReadOnlyList<ScriptLine> script, IReadOnlyList<SpokenWord> words)
    {
        var starts = new Dictionary<string, double>(StringComparer.Ordinal);
        var next = 0;
        foreach (var line in script)
        {
            var expected = Letters(line.Text);
            var heard = "";
            double? start = null;
            while (heard.Length < expected.Length && next < words.Count)
            {
                var word = words[next++];
                var letters = Letters(word.Text);
                if (letters.Length == 0) continue;
                start ??= word.Start;
                heard += letters;
                if (!expected.StartsWith(heard, StringComparison.Ordinal)) break;
            }

            if (start is null || heard != expected)
                throw new InvalidDataException($"The audio does not match the sentence '{line.Text}'.");
            starts[line.Anchor] = start.Value;
        }

        return starts;
    }

    /// <summary>Lower case letters and digits, without accents.</summary>
    private static string Letters(string text)
    {
        var letters = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || !char.IsLetterOrDigit(c)) continue;
            var lower = char.ToLowerInvariant(c);
            var at = Accented.IndexOf(lower);
            letters.Append(at < 0 ? lower : Plain[at]);
        }

        return letters.ToString();
    }

    // The binaries run with InvariantGlobalization, where Normalize leaves a precomposed letter as it is.
    private const string Accented = "\u00E1\u00E0\u00E2\u00E3\u00E4\u00E5\u00E7\u00E9\u00E8\u00EA\u00EB\u00ED\u00EC\u00EE\u00EF\u00F1\u00F3\u00F2\u00F4\u00F5\u00F6\u00FA\u00F9\u00FB\u00FC\u00FD\u00FF";
    private const string Plain = "aaaaaaceeeeiiiinooooouuuuyy";
}
