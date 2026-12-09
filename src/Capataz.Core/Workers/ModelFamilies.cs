namespace Capataz.Core.Workers;

/// <summary>Who makes a model, so that a repair or a review can pick a different one.</summary>
public static class ModelFamilies
{
    private static readonly (string Prefix, string Family)[] Prefixes =
    [
        // Aliases ("sonnet") and full ids ("claude-sonnet-5-5", "anthropic/claude-...") alike.
        ("claude", "anthropic"), ("sonnet", "anthropic"), ("opus", "anthropic"), ("haiku", "anthropic"), ("fable", "anthropic"),
        ("anthropic", "anthropic"),
        ("gpt", "openai"), ("o1", "openai"), ("o3", "openai"), ("o4", "openai"), ("codex", "openai"),
        ("gemini", "google"),
        ("deepseek", "deepseek"),
        ("qwen", "qwen"),
    ];

    /// <summary>The family of the model by its prefix; null when no prefix matches.</summary>
    public static string? FromModel(string? model)
    {
        var name = model?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        foreach (var (prefix, family) in Prefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return family;
        }

        return null;
    }

    /// <summary>By the model's prefix; without a match, the entry's family or else its name (lower case).</summary>
    public static string Of(WorkerEntry entry, string? model)
    {
        var name = model?.Trim();
        if (!string.IsNullOrEmpty(name))
        {
            foreach (var (prefix, family) in Prefixes)
            {
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return family;
            }
        }

        return (entry.ModelFamily ?? entry.Name).ToLowerInvariant();
    }
}
