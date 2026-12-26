using Capataz.Core.Workers;

namespace Capataz.Core.Routing;

/// <summary>Strength of a model within its provider, from the cheapest to the most capable.</summary>
public enum ModelTier { Fast, Balanced, Strong }

/// <summary>What the model is asked to do.</summary>
public enum ModelTaskKind
{
    ShortText, // router, titles, memory, instructions
    Chat,
    Answer,
    Direct,
    Subtask,
    Plan,
    Review,
    RepairRung1,
    RepairRung2
}

/// <summary>The model a provider uses for each tier.</summary>
public sealed record ProviderTierModels(string Fast, string Balanced, string Strong)
{
    public string For(ModelTier tier) => tier switch
    {
        ModelTier.Fast => Fast,
        ModelTier.Balanced => Balanced,
        _ => Strong
    };
}

/// <summary>The tier picked for a task. Model null = the provider has no tiers; Effort null = the provider's default.</summary>
public sealed record TierChoice(ModelTier Tier, string? Model, string? Effort);

/// <summary>Picks a tier (model and effort) by the kind of task, its complexity and the attempt, for any provider.</summary>
public static class ModelTiers
{
    /// <summary>A review up to this size may use the fast tier when the task is known to be trivial or simple.</summary>
    private const int SmallDiffChars = 4000;

    /// <summary>A review up to this size may use the fast tier when the complexity is unknown.</summary>
    private const int TinyDiffChars = 2000;

    /// <summary>A review above this size uses the strong tier.</summary>
    private const int LargeDiffChars = 16000;

    /// <summary>The models of the provider's tiers; null for a provider without tiers.</summary>
    public static ProviderTierModels? ModelsFor(string? provider, CapatazOptions options) =>
        provider?.Trim().ToLowerInvariant() switch
        {
            AnthropicOptions.ProviderName => new(options.Anthropic.EffectiveFastModel(),
                options.Anthropic.EffectiveBalancedModel(), options.Anthropic.EffectiveStrongModel()),
            "claude" => new("haiku", "sonnet", "opus"),
            "gemini" => Gemini(options.Gemini),
            "codex" => FromWorker("codex", options, new("gpt-6-luna", "gpt-6-luna", "gpt-5.6-terra")),
            "dsh" => FromWorker("dsh", options, new("deepseek-flash", "deepseek-flash", "deepseek-v4-pro")),
            _ => null
        };

    private static ProviderTierModels Gemini(GeminiOptions gemini)
    {
        var balanced = WorkerValues.Clean(gemini.Model) ?? "gemini-4-hydrogen";
        return new(WorkerValues.Clean(gemini.ChatModel) ?? "gemini-3.5-flash-lite", balanced,
            gemini.FreeTierOnly ? balanced : "gemini-4-carbon");
    }

    /// <summary>The worker's first model for fast and balanced and its last one for strong; the fallback when it lists none.</summary>
    private static ProviderTierModels FromWorker(string worker, CapatazOptions options, ProviderTierModels fallback)
    {
        var models = WorkerDefaults.Resolve(worker, options).Models;
        return models.Count > 0 ? new(models[0], models[0], models[^1]) : fallback;
    }

    /// <summary>
    /// Whether the model follows the task: for Anthropic, its own automatic choice is on; for the others,
    /// <see cref="RouterOptions.AutoSelectModel"/> is on and the provider has tiers.
    /// </summary>
    public static bool IsAutoEnabled(string? provider, CapatazOptions options) =>
        IsAnthropic(provider)
            ? options.Anthropic.AutoSelectModel
            : options.Router.AutoSelectModel && ModelsFor(provider, options) is not null;

    /// <summary>The effort as the provider's worker lists it (case-insensitive match); null when it is blank or not supported.</summary>
    public static string? SupportedEffort(string? provider, string? effort, CapatazOptions options)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(effort))
            return null;
        var wanted = effort.Trim();
        return WorkerDefaults.Resolve(provider.Trim(), options).Efforts
            .FirstOrDefault(e => string.Equals(e, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The tier for a task. An unknown complexity counts as moderate, except in a review, where a tiny diff without
    /// one is enough for the fast tier. With the automatic choice off, Anthropic always gets its main model and the
    /// other providers get the balanced tier without a model or effort, as does a provider without tiers. An effort
    /// the provider does not support becomes null.
    /// </summary>
    /// <param name="attempt">1 for the first try; from the second one, code and plans go to a stronger tier.</param>
    /// <param name="diffChars">Size of the diff under review; null = unknown.</param>
    public static TierChoice Pick(string? provider, ModelTaskKind kind, string? complexity, int attempt,
        CapatazOptions options, int? diffChars = null)
    {
        if (IsAnthropic(provider) && !options.Anthropic.AutoSelectModel)
            return new TierChoice(ModelTier.Strong, options.Anthropic.Model, null);
        if (!IsAutoEnabled(provider, options))
            return new TierChoice(ModelTier.Balanced, null, null);

        var level = WorkerValues.Clean(complexity)?.ToLowerInvariant();
        var (tier, effort) = kind switch
        {
            ModelTaskKind.ShortText => (ModelTier.Fast, null),
            ModelTaskKind.Chat => (ModelTier.Balanced, "low"),
            ModelTaskKind.Answer => Answer(level),
            ModelTaskKind.Direct or ModelTaskKind.Subtask => Code(level, attempt),
            ModelTaskKind.Plan => Plan(level, attempt),
            ModelTaskKind.Review => Review(level, diffChars),
            ModelTaskKind.RepairRung1 => (ModelTier.Balanced, "low"),
            ModelTaskKind.RepairRung2 => (ModelTier.Strong, "high"),
            _ => ((ModelTier, string?))(ModelTier.Balanced, "medium")
        };
        if (IsAnthropic(provider) && kind != ModelTaskKind.Plan && tier == ModelTier.Strong)
            tier = ModelTier.Balanced;
        return new TierChoice(tier, ModelsFor(provider, options)?.For(tier),
            SupportedEffort(provider, effort, options));
    }

    private static (ModelTier, string?) Answer(string? complexity) => complexity switch
    {
        Complexities.Trivial => (ModelTier.Fast, "low"),
        Complexities.Simple => (ModelTier.Fast, "medium"),
        Complexities.Complex => (ModelTier.Balanced, "medium"),
        _ => (ModelTier.Balanced, "low")
    };

    private static (ModelTier, string?) Code(string? complexity, int attempt)
    {
        (ModelTier Tier, string? Effort) first = complexity switch
        {
            Complexities.Trivial => (ModelTier.Fast, "low"),
            Complexities.Simple => (ModelTier.Balanced, "low"),
            Complexities.Complex => (ModelTier.Strong, "high"),
            _ => (ModelTier.Balanced, "medium")
        };
        if (attempt < 2)
            return first;
        return first.Tier == ModelTier.Fast ? (ModelTier.Balanced, "medium") : (ModelTier.Strong, "high");
    }

    private static (ModelTier, string?) Plan(string? complexity, int attempt)
    {
        if (attempt >= 2)
            return (ModelTier.Strong, "high");
        return complexity switch
        {
            Complexities.Trivial or Complexities.Simple => (ModelTier.Balanced, "low"),
            Complexities.Complex => (ModelTier.Strong, "high"),
            _ => (ModelTier.Balanced, "medium")
        };
    }

    private static (ModelTier, string?) Review(string? complexity, int? diffChars)
    {
        if (diffChars > LargeDiffChars || complexity == Complexities.Complex)
            return (ModelTier.Strong, "high");
        var small = complexity switch
        {
            Complexities.Trivial or Complexities.Simple => diffChars <= SmallDiffChars,
            null => diffChars <= TinyDiffChars,
            _ => false
        };
        return small ? (ModelTier.Fast, "low") : (ModelTier.Balanced, "medium");
    }

    private static bool IsAnthropic(string? provider) =>
        string.Equals(provider?.Trim(), AnthropicOptions.ProviderName, StringComparison.OrdinalIgnoreCase);
}
