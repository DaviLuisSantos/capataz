using System.Text;

namespace Capataz.Core.Memory;

public static class MemoryKinds
{
    public const string Fact = "fact", Decision = "decision", Pitfall = "pitfall";
}

public static class MemoryStatuses
{
    public const string Candidate = "candidate", Active = "active", Superseded = "superseded", Rejected = "rejected";
}

/// <summary>Evidence of a memory: a file of the repository, optionally a symbol in it and the blob it had then.</summary>
public sealed record MemoryCitation(string Path, string? Symbol = null, string? Blob = null);

/// <summary>One lesson learned about a repository. Polarity is "positive" or "negative".</summary>
/// <param name="Id">Row id in the store; 0 for an item not stored yet.</param>
/// <param name="Kind">One of <see cref="MemoryKinds"/>.</param>
/// <param name="Status">One of <see cref="MemoryStatuses"/>.</param>
public sealed record RepoMemoryItem(
    string RepoKey,
    string Polarity,
    string Text,
    IReadOnlyList<string> Files,
    string SourceJobId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string? WorkspaceId = null,
    long Id = 0,
    string Kind = MemoryKinds.Pitfall,
    string? Reason = null,
    IReadOnlyList<MemoryCitation>? Citations = null,
    string Status = MemoryStatuses.Active,
    long? SupersededBy = null,
    string? Origin = null,
    int Helpful = 0,
    int Harmful = 0,
    DateTimeOffset? LastConfirmedAt = null);

public sealed record MemoryQuery(string? RepoKey = null, string? WorkspaceId = null, string? Status = null, int Max = 200);

/// <summary>A change to a stored memory; a null field stays as it is.</summary>
public sealed record MemoryPatch(string? Text = null, string? Reason = null, string? Kind = null, string? Status = null);

public interface IRepoMemoryStore
{
    Task AddAsync(RepoMemoryItem item, CancellationToken ct);

    Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
        string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Overload with workspace isolation support. Default implementation delegates to the base method.
    /// </summary>
    Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
        string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now,
        string? workspaceId, string memoryMode, CancellationToken ct)
        => RelevantAsync(repoKey, prompt, files, max, now, ct);

    // The members below default to "nothing stored", so stores that only add and search keep compiling.

    Task<IReadOnlyList<RepoMemoryItem>> RecentAsync(
        string repoKey, int max, DateTimeOffset now, string? workspaceId, string memoryMode, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RepoMemoryItem>>([]);

    Task<RepoMemoryItem?> GetAsync(long id, CancellationToken ct) => Task.FromResult<RepoMemoryItem?>(null);

    Task<IReadOnlyList<RepoMemoryItem>> ListAsync(MemoryQuery query, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RepoMemoryItem>>([]);

    Task<RepoMemoryItem?> UpdateAsync(long id, MemoryPatch patch, DateTimeOffset now, CancellationToken ct)
        => Task.FromResult<RepoMemoryItem?>(null);

    Task<bool> DeleteAsync(long id, CancellationToken ct) => Task.FromResult(false);

    Task FeedbackAsync(long id, bool useful, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;

    Task<int> RejectBySourceJobAsync(string jobId, CancellationToken ct) => Task.FromResult(0);
}

public static class RepoMemoryFormat
{
    /// <summary>Lines "- evite: ..." / "- confirmado: ...", or null when there is nothing to show.</summary>
    public static string? Render(IReadOnlyList<RepoMemoryItem> items)
    {
        if (items is null || items.Count == 0) return null;
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            var label = string.Equals(item.Polarity, "negative", StringComparison.OrdinalIgnoreCase) ? "evite" : "confirmado";
            sb.Append("- ").Append(label).Append(": ").Append(item.Text.Trim()).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }
}
