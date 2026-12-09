namespace Capataz.Core.Workers;

/// <summary>A quota or rate-limit notice read from a worker's output. <paramref name="ResetsAt"/> is when the window renews, when known.</summary>
public sealed record QuotaFailureSignal(FailureClass Class, string Reason, TimeSpan? RetryAfter, DateTimeOffset? ResetsAt);
