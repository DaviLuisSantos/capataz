namespace Capataz.Core.Completions;

/// <summary>Finds the JSON in the text a model wrote.</summary>
public static class JsonText
{
    /// <summary>The JSON object in the answer: fences are stripped, and text around the outermost braces is dropped.</summary>
    public static string Extract(string text)
    {
        var t = StripFences(text);
        var start = t.IndexOf('{');
        var end = t.LastIndexOf('}');
        return start >= 0 && end > start ? t[start..(end + 1)] : t;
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
