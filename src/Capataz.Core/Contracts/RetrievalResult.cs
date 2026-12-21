namespace Capataz.Core.Contracts;

/// <summary>
/// One thing the memory search found. <paramref name="Source"/> is memory, episode or document; <paramref name="Id"/> of a
/// memory is <c>m&lt;Id&gt;</c>, of an episode <c>e:&lt;jobId&gt;</c>. <paramref name="Why"/> says what made it match.
/// </summary>
public sealed record RetrievalResult(string Source, string Id, string Text, double Score, string Kind,
    DateTimeOffset At, string Status, string? Commit, string Why);

/// <summary>What a worker said about a memory it was given: <paramref name="Id"/> as in <see cref="RetrievalResult"/>.</summary>
public sealed record MemoryVote(string Id, bool Useful);
