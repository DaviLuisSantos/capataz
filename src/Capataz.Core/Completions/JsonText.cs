using System.Text;
using System.Text.Json;

namespace Capataz.Core.Completions;

/// <summary>Finds the JSON in the text a model wrote.</summary>
public static class JsonText
{
    /// <summary>
    /// The JSON object in the answer: fences are stripped, and text around the outermost braces is dropped. A model that
    /// writes its answer more than once in a row is taken at its last word.
    /// </summary>
    public static string Extract(string text)
    {
        var t = StripFences(text);
        var start = t.IndexOf('{');
        var end = t.LastIndexOf('}');
        return start >= 0 && end > start ? LastObject(t[start..(end + 1)]) : t;
    }

    /// <summary>The last of several objects in a row; the text as it is when it is not only that.</summary>
    private static string LastObject(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            AllowMultipleValues = true, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip,
        });
        var last = 0;
        try
        {
            while (reader.Read())
            {
                last = (int)reader.TokenStartIndex;
                reader.Skip();
            }
        }
        catch (JsonException)
        {
            return json;
        }
        return last == 0 ? json : Encoding.UTF8.GetString(bytes, last, bytes.Length - last);
    }

    public static string StripFences(string text)
    {
        var t = text.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;
        var nl = t.IndexOf('\n');
        if (nl < 0) return t;
        t = t[(nl + 1)..];
        var end = t.LastIndexOf("```", StringComparison.Ordinal);
        if (end >= 0) t = t[..end];
        return t.Trim();
    }

    /// <summary>The prompt for a provider without an output schema: the schema goes in the text.</summary>
    internal static string WithSchema(string prompt, string schema) =>
        $"{prompt}{Environment.NewLine}Respond ONLY with a single JSON object matching this schema:{Environment.NewLine}{schema}{Environment.NewLine}";
}
