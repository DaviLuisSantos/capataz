namespace Capataz.Core.Contracts;

/// <param name="Stalls">Answers cut because the model went silent; each one is also in <paramref name="Errors"/>.</param>
public sealed record ApiCallMetrics(int Requests, int Retries = 0, int RateLimitHits = 0, int Errors = 0, int Stalls = 0)
{
    public static ApiCallMetrics Zero { get; } = new(0);

    public ApiCallMetrics Add(ApiCallMetrics? other) => other is null ? this : new(
        Requests + other.Requests,
        Retries + other.Retries,
        RateLimitHits + other.RateLimitHits,
        Errors + other.Errors,
        Stalls + other.Stalls);
}
