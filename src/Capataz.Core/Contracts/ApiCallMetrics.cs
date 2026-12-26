namespace Capataz.Core.Contracts;

public sealed record ApiCallMetrics(int Requests, int Retries = 0, int RateLimitHits = 0, int Errors = 0)
{
    public static ApiCallMetrics Zero { get; } = new(0);

    public ApiCallMetrics Add(ApiCallMetrics? other) => other is null ? this : new(
        Requests + other.Requests,
        Retries + other.Retries,
        RateLimitHits + other.RateLimitHits,
        Errors + other.Errors);
}
