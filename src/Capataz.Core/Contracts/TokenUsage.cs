namespace Capataz.Core.Contracts;

/// <param name="CacheWrite5mInputTokens">Part of <paramref name="CacheWriteInputTokens"/> written with the 5-minute TTL; null when the provider does not say.</param>
/// <param name="CacheWrite1hInputTokens">Part of <paramref name="CacheWriteInputTokens"/> written with the 1-hour TTL (priced higher); null when the provider does not say.</param>
public sealed record TokenUsage(
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long? CacheWrite5mInputTokens = null,
    long? CacheWrite1hInputTokens = null)
{
    public long TotalTokens => InputTokens + OutputTokens;

    public TokenUsage Add(TokenUsage other) => new(
        InputTokens + other.InputTokens,
        CachedInputTokens + other.CachedInputTokens,
        CacheWriteInputTokens + other.CacheWriteInputTokens,
        OutputTokens + other.OutputTokens,
        ReasoningOutputTokens + other.ReasoningOutputTokens,
        Sum(CacheWrite5mInputTokens, other.CacheWrite5mInputTokens),
        Sum(CacheWrite1hInputTokens, other.CacheWrite1hInputTokens));

    private static long? Sum(long? a, long? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
}
