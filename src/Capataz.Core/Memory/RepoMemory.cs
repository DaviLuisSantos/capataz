using System.Text;

namespace Capataz.Core.Memory;

/// <summary>One lesson learned about a repository. Polarity is "positive" or "negative".</summary>
public sealed record RepoMemoryItem(
    string RepoKey,
    string Polarity,
    string Text,
    IReadOnlyList<string> Files,
    string SourceJobId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string? WorkspaceId = null);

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
