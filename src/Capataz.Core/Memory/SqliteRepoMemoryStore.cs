using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Core.Memory;

/// <summary>Repo memories in the repo_memories table (SQLite).</summary>
public sealed partial class SqliteRepoMemoryStore(IDbContextFactory<CapatazDbContext> factory) : IRepoMemoryStore, IAsyncDisposable
{
    private const int FileScore = 6; // above MaxTermHits: one shared file outweighs any number of terms
    private const int MentionedFileScore = 2;
    private const int MaxTermHits = 5;
    private const int MinTermLength = 4;

    // SQLite has a single writer; one lock keeps the duplicate check and the insert together.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>
    /// Stores the item. A job contributes at most one item per polarity: when the source job already has one with the
    /// same polarity, the call does nothing. Items of the repo that already expired at the item's creation are removed.
    /// </summary>
    public async Task AddAsync(RepoMemoryItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var rows = await db.RepoMemories
                .Where(x => x.RepoKey == item.RepoKey)
                .ToListAsync(ct).ConfigureAwait(false);

            var expired = rows.Where(x => x.ExpiresAt <= item.CreatedAt).ToList();
            if (expired.Count > 0)
                db.RepoMemories.RemoveRange(expired);

            var duplicate = rows.Any(x =>
                string.Equals(x.SourceJobId, item.SourceJobId, StringComparison.Ordinal)
                && string.Equals(x.Polarity, item.Polarity, StringComparison.OrdinalIgnoreCase));
            if (!duplicate)
            {
                db.RepoMemories.Add(new RepoMemoryRecord
                {
                    RepoKey = item.RepoKey,
                    Polarity = item.Polarity,
                    Text = item.Text,
                    FilesJson = JsonSerializer.Serialize(item.Files ?? []),
                    SourceJobId = item.SourceJobId,
                    CreatedAt = item.CreatedAt,
                    ExpiresAt = item.ExpiresAt,
                    WorkspaceId = item.WorkspaceId,
                });
            }

            if (expired.Count > 0 || !duplicate)
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Unexpired items of the repo that share a file with <paramref name="files"/> or whose text mentions terms of the prompt,
    /// best first (file overlap weighs more than terms). Items with no overlap at all are not returned.
    /// </summary>
    public async Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
        string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct)
    {
        return await RelevantAsync(repoKey, prompt, files, max, now, null, WorkspaceMemoryModes.Inherit, ct);
    }

    public async Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
        string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now,
        string? workspaceId, string memoryMode, CancellationToken ct)
    {
        if (max <= 0)
            return [];

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.RepoMemories.AsNoTracking().Where(x => x.RepoKey == repoKey);

        // Apply workspace filtering based on memory mode
        if (workspaceId is not null)
        {
            if (string.Equals(memoryMode, WorkspaceMemoryModes.ProjectOnly, StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(x => x.WorkspaceId == workspaceId);
            }
            else // inherit (default)
            {
                query = query.Where(x => x.WorkspaceId == null || x.WorkspaceId == workspaceId);
            }
        }
        else
        {
            // No workspace: only global memories (WorkspaceId == null)
            query = query.Where(x => x.WorkspaceId == null);
        }

        var rows = await query.ToListAsync(ct).ConfigureAwait(false);

        var wanted = new HashSet<string>((files ?? []).Select(NormalizePath).Where(p => p.Length > 0), StringComparer.OrdinalIgnoreCase);
        var terms = Terms(prompt);
        var promptLower = prompt?.ToLowerInvariant() ?? "";

        return rows
            .Where(r => r.ExpiresAt > now)
            .Select(r => ToItem(r))
            .Select(item => (Item: item, Score: Score(item, wanted, terms, promptLower)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Item.CreatedAt)
            .Take(max)
            .Select(x => x.Item)
            .ToList();
    }

    private static int Score(RepoMemoryItem item, HashSet<string> wanted, IReadOnlyList<string> terms, string promptLower)
    {
        var score = 0;
        foreach (var file in item.Files)
        {
            var normalized = NormalizePath(file);
            if (normalized.Length == 0)
                continue;
            if (wanted.Contains(normalized))
                score += FileScore;
            else if (promptLower.Length > 0)
            {
                var name = BaseName(normalized).ToLowerInvariant();
                if (name.Length >= MinTermLength && promptLower.Contains(name, StringComparison.Ordinal))
                    score += MentionedFileScore;
            }
        }

        var hits = 0;
        foreach (var term in terms)
            if (item.Text.Contains(term, StringComparison.OrdinalIgnoreCase))
                hits++;
        return score + Math.Min(hits, MaxTermHits);
    }

    private static RepoMemoryItem ToItem(RepoMemoryRecord r)
    {
        IReadOnlyList<string> files;
        try
        {
            files = JsonSerializer.Deserialize<List<string>>(r.FilesJson) ?? [];
        }
        catch (JsonException)
        {
            files = [];
        }
        return new RepoMemoryItem(r.RepoKey, r.Polarity, r.Text, files, r.SourceJobId, r.CreatedAt, r.ExpiresAt, r.WorkspaceId);
    }

    private static IReadOnlyList<string> Terms(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return [];
        return WordRegex().Matches(prompt)
            .Select(m => m.Value.ToLowerInvariant())
            .Where(w => w.Length >= MinTermLength)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p.TrimStart('/');
    }

    private static string BaseName(string normalizedPath)
    {
        var i = normalizedPath.LastIndexOf('/');
        return i < 0 ? normalizedPath : normalizedPath[(i + 1)..];
    }

    [GeneratedRegex(@"[\p{L}\p{N}_]+")]
    private static partial Regex WordRegex();

    public async ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
    }
}
