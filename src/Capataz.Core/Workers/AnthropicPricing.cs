using System.Text.Json;

namespace Capataz.Core.Workers;

/// <summary>
/// List prices of the Anthropic API in US$ per million tokens (as of 2026-12). A model that is not listed counts at the
/// highest price here, so that the spend limit errs on the safe side.
/// </summary>
public static class AnthropicPricing
{
    private readonly record struct Price(decimal Input, decimal Output, decimal CacheRead);

    // By prefix, the longer ones first.
    private static readonly (string Prefix, Price Price)[] Prices =
    [
        ("claude-fable-5-2", new(8, 40, 0.20m)), ("claude-mythos-5-2", new(8, 40, 0.20m)),
        ("claude-opus-5-6", new(4, 20, 0.20m)), ("claude-opus-5-5", new(4, 20, 0.40m)),
        ("claude-opus-5", new(5, 25, 0.50m)), ("claude-opus-4", new(5, 25, 0.50m)),
        ("claude-sonnet-5-6", new(2, 10, 0.10m)), ("claude-sonnet-5", new(2, 10, 0.20m)),
        ("claude-sonnet-4", new(3, 15, 0.30m)),
        ("claude-haiku-4", new(1, 5, 0.10m)),
    ];

    private static readonly Price Unknown = new(10, 50, 1);

    /// <summary>The full id of the short names the Claude CLI takes; any other name as it is.</summary>
    public static string ModelId(string model) => model.Trim().ToLowerInvariant() switch
    {
        "opus" => "claude-opus-5-6",
        "sonnet" => "claude-sonnet-5-6",
        "haiku" => "claude-haiku-5-5",
        "fable" => "claude-fable-5-2",
        var id => id,
    };

    public static decimal Cost(string model, TokenUsage tokens)
    {
        var price = PriceOf(ModelId(model), tokens.InputTokens);
        var fresh = Math.Max(0, tokens.InputTokens - tokens.CachedInputTokens - tokens.CacheWriteInputTokens);
        var longWrite = Math.Min(tokens.CacheWrite1hInputTokens ?? 0, tokens.CacheWriteInputTokens);
        return (fresh * price.Input
                + (tokens.CacheWriteInputTokens - longWrite) * price.Input * 1.25m
                + longWrite * price.Input * 2
                + tokens.CachedInputTokens * price.CacheRead
                + tokens.OutputTokens * price.Output) / 1_000_000m;
    }

    private static Price PriceOf(string model, long inputTokens)
    {
        // The price of Haiku 5.5 goes up when the prompt passes 100K tokens.
        if (model.StartsWith("claude-haiku-5-5", StringComparison.Ordinal))
            return inputTokens > 100_000 ? new(0.50m, 2.50m, 0.05m) : new(0.10m, 0.50m, 0.01m);
        foreach (var (prefix, price) in Prices)
            if (model.StartsWith(prefix, StringComparison.Ordinal))
                return price;
        return Unknown;
    }

    /// <summary>The tokens of a <c>usage</c> object of the API; <see cref="TokenUsage.InputTokens"/> includes the cache.</summary>
    public static TokenUsage Tokens(JsonElement usage)
    {
        long Read(string name) =>
            usage.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
        var (cached, written) = (Read("cache_read_input_tokens"), Read("cache_creation_input_tokens"));
        long? longWrite = usage.TryGetProperty("cache_creation", out var c) && c.ValueKind == JsonValueKind.Object
            && c.TryGetProperty("ephemeral_1h_input_tokens", out var h) && h.TryGetInt64(out var hour) ? hour : null;
        return new TokenUsage(Read("input_tokens") + cached + written, cached, written, Read("output_tokens"), 0,
            CacheWrite1hInputTokens: longWrite);
    }
}
