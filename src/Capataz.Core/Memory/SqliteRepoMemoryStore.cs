using System.Globalization;
using System.Text.Json;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Core.Memory;

/// <summary>Repo memories in the repo_memories table (SQLite), kept in the full-text indexes under source "memory".</summary>
public sealed class SqliteRepoMemoryStore(IDbContextFactory<CapatazDbContext> factory) : IRepoMemoryStore, IAsyncDisposable
{
    private const int FileScore = 6; // above MaxTermHits: one shared file outweighs any number of terms
    private const int MentionedFileScore = 2;
    private const int MaxTermHits = 5;
    private const int MinTermLength = 4;
    private const double DuplicateSimilarity = 0.8;
    private const double OppositeSimilarity = 0.6;
    private const int HarmfulLimit = 2;
    private const string IndexSource = "memory";

    // SQLite has a single writer; one lock keeps the duplicate check and the insert together.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>
    /// Stores the item. A job contributes at most one item per polarity: when the source job already has one with the
    /// same polarity, the call does nothing. An item of the same repo and workspace that shares a file and says nearly
    /// the same thing absorbs the new one (citations united, validity renewed, status untouched); an active one of the
    /// opposite polarity about the same thing is marked superseded when the new item is active too (a candidate does that
    /// only when approved). Nothing is removed for having expired.
    /// </summary>
    public async Task AddAsync(RepoMemoryItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        await WriteAsync(async db =>
        {
            var rows = await db.RepoMemories
                .Where(x => x.RepoKey == item.RepoKey)
                .ToListAsync(ct).ConfigureAwait(false);

            if (rows.Any(x => string.Equals(x.SourceJobId, item.SourceJobId, StringComparison.Ordinal)
                && SamePolarity(x.Polarity, item.Polarity)))
                return false;

            var row = ToRecord(item);
            var neighbours = Neighbours(rows, row);

            var duplicate = neighbours
                .Where(x => SamePolarity(x.Row.Polarity, item.Polarity) && x.Similarity >= DuplicateSimilarity)
                .OrderBy(x => x.Row.Status == MemoryStatuses.Active ? 0 : x.Row.Status == MemoryStatuses.Candidate ? 1 : 2)
                .ThenByDescending(x => x.Similarity)
                .Select(x => x.Row)
                .FirstOrDefault();
            if (duplicate is not null)
            {
                Absorb(duplicate, item);
                await IndexAsync(db, duplicate, ct).ConfigureAwait(false);
                return true;
            }

            db.RepoMemories.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false); // assigns the id
            await IndexAsync(db, row, ct).ConfigureAwait(false);

            if (row.Status == MemoryStatuses.Active)
                await SupersedeOppositesAsync(db, row, neighbours, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Active, unexpired items of the repo that share a file with <paramref name="files"/> or whose text mentions terms of
    /// the prompt, best first (file overlap weighs more than terms). Items with no overlap at all are not returned.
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
        var rows = await Usable(db, repoKey, workspaceId, memoryMode).ToListAsync(ct).ConfigureAwait(false);

        var wanted = FileSet(files);
        var terms = SearchText.Terms(prompt, repoKey);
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

    /// <summary>Active, unexpired items of the repo, last confirmed (or created) first.</summary>
    public async Task<IReadOnlyList<RepoMemoryItem>> RecentAsync(
        string repoKey, int max, DateTimeOffset now, string? workspaceId, string memoryMode, CancellationToken ct)
    {
        if (max <= 0)
            return [];

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await Usable(db, repoKey, workspaceId, memoryMode).ToListAsync(ct).ConfigureAwait(false);

        // Sorted here: SQLite cannot order by DateTimeOffset.
        return rows
            .Where(r => r.ExpiresAt > now)
            .OrderByDescending(r => r.LastConfirmedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Take(max)
            .Select(ToItem)
            .ToList();
    }

    public async Task<RepoMemoryItem?> GetAsync(long id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.RepoMemories.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        return row is null ? null : ToItem(row);
    }

    /// <summary>Items of any status, expired ones included, last confirmed (or created) first.</summary>
    public async Task<IReadOnlyList<RepoMemoryItem>> ListAsync(MemoryQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Max <= 0)
            return [];

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = db.RepoMemories.AsNoTracking();
        if (query.RepoKey is not null)
            rows = rows.Where(x => x.RepoKey == query.RepoKey);
        if (query.WorkspaceId is not null)
            rows = rows.Where(x => x.WorkspaceId == query.WorkspaceId);
        if (query.Status is not null)
            rows = rows.Where(x => x.Status == query.Status);

        return (await rows.ToListAsync(ct).ConfigureAwait(false))
            .OrderByDescending(r => r.LastConfirmedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Take(query.Max)
            .Select(ToItem)
            .ToList();
    }

    /// <summary>
    /// Applies the patch; setting the status to active also renews the validity and, for a candidate being approved,
    /// supersedes its active opposites. Null when there is no such item.
    /// </summary>
    public async Task<RepoMemoryItem?> UpdateAsync(long id, MemoryPatch patch, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(patch);
        return await WriteAsync(async db =>
        {
            var row = await db.RepoMemories.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row is null)
                return null;

            var approved = row.Status == MemoryStatuses.Candidate && patch.Status == MemoryStatuses.Active;
            if (patch.Text is not null)
                row.Text = patch.Text;
            if (patch.Reason is not null)
                row.Reason = string.IsNullOrWhiteSpace(patch.Reason) ? null : patch.Reason;
            if (patch.Kind is not null)
                row.Kind = patch.Kind;
            if (patch.Status is not null)
                row.Status = patch.Status;
            if (patch.Status == MemoryStatuses.Active)
            {
                row.SupersededBy = null;
                Renew(row, now);
            }

            await IndexAsync(db, row, ct).ConfigureAwait(false);
            if (approved)
            {
                var others = await db.RepoMemories
                    .Where(x => x.RepoKey == row.RepoKey && x.Id != row.Id)
                    .ToListAsync(ct).ConfigureAwait(false);
                await SupersedeOppositesAsync(db, row, Neighbours(others, row), ct).ConfigureAwait(false);
            }
            return ToItem(row);
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct)
    {
        return await WriteAsync(async db =>
        {
            var row = await db.RepoMemories.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row is null)
                return false;
            db.RepoMemories.Remove(row);
            await SearchIndexWriter.RemoveAsync(db, IndexSource, RefId(id), ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>A useful vote renews the item for its original term; the second wrong one rejects it.</summary>
    public async Task FeedbackAsync(long id, bool useful, DateTimeOffset now, CancellationToken ct)
    {
        await WriteAsync(async db =>
        {
            var row = await db.RepoMemories.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row is null)
                return false;

            if (useful)
            {
                row.Helpful++;
                Renew(row, now);
            }
            else if (++row.Harmful >= HarmfulLimit)
            {
                row.Status = MemoryStatuses.Rejected;
            }

            await IndexAsync(db, row, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Rejects the items learned from the job and brings back the ones they had superseded; returns how many were
    /// rejected.
    /// </summary>
    public async Task<int> RejectBySourceJobAsync(string jobId, CancellationToken ct)
    {
        return await WriteAsync(async db =>
        {
            var rows = await db.RepoMemories
                .Where(x => x.SourceJobId == jobId && x.Status != MemoryStatuses.Rejected)
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                row.Status = MemoryStatuses.Rejected;
                await IndexAsync(db, row, ct).ConfigureAwait(false);
            }

            // Saved first, so that an item of this same job that was superseded is no longer seen as such.
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var rejected = rows.Select(x => (long?)x.Id).ToList();
            var superseded = await db.RepoMemories
                .Where(x => x.Status == MemoryStatuses.Superseded && rejected.Contains(x.SupersededBy))
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var row in superseded)
            {
                row.Status = MemoryStatuses.Active;
                row.SupersededBy = null;
                await IndexAsync(db, row, ct).ConfigureAwait(false);
            }
            return rows.Count;
        }, ct).ConfigureAwait(false);
    }

    // One writer at a time, and the rows and their index entries change together or not at all.
    private async Task<T> WriteAsync<T>(Func<CapatazDbContext, Task<T>> write, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var result = await write(db).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // Items of the same workspace that share a file, with how alike their text is. A superseded one is left out: it
    // neither absorbs nor is superseded again, so what it said may be learned anew.
    private static List<(RepoMemoryRecord Row, double Similarity)> Neighbours(
        IReadOnlyList<RepoMemoryRecord> rows, RepoMemoryRecord current)
    {
        var files = FileSet(ReadFiles(current));
        var terms = TermSet(current.Text, current.RepoKey);
        return rows
            .Where(x => string.Equals(x.WorkspaceId, current.WorkspaceId, StringComparison.Ordinal)
                && x.Status != MemoryStatuses.Superseded
                && files.Overlaps(FileSet(ReadFiles(x))))
            .Select(x => (Row: x, Similarity: Similarity(terms, TermSet(x.Text, x.RepoKey))))
            .ToList();
    }

    // Only active items are superseded, so bringing one back never activates something that was not approved.
    private static async Task SupersedeOppositesAsync(
        CapatazDbContext db, RepoMemoryRecord current, List<(RepoMemoryRecord Row, double Similarity)> neighbours,
        CancellationToken ct)
    {
        foreach (var (old, similarity) in neighbours)
        {
            if (old.Status != MemoryStatuses.Active || SamePolarity(old.Polarity, current.Polarity)
                || similarity < OppositeSimilarity)
                continue;
            old.Status = MemoryStatuses.Superseded;
            old.SupersededBy = current.Id;
            await IndexAsync(db, old, ct).ConfigureAwait(false);
        }
    }

    private static Task IndexAsync(CapatazDbContext db, RepoMemoryRecord row, CancellationToken ct) =>
        SearchIndexWriter.ReplaceAsync(
            db, IndexSource, RefId(row.Id),
            SearchText.Expand(string.Join('\n', row.Text, row.Reason ?? "", string.Join(' ', ReadFiles(row)))), ct);

    private static string RefId(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static IQueryable<RepoMemoryRecord> Usable(CapatazDbContext db, string repoKey, string? workspaceId, string memoryMode)
    {
        var query = db.RepoMemories.AsNoTracking()
            .Where(x => x.RepoKey == repoKey && x.Status == MemoryStatuses.Active);

        // No workspace: only global memories (WorkspaceId == null)
        if (workspaceId is null)
            return query.Where(x => x.WorkspaceId == null);

        return string.Equals(memoryMode, WorkspaceMemoryModes.ProjectOnly, StringComparison.OrdinalIgnoreCase)
            ? query.Where(x => x.WorkspaceId == workspaceId)
            : query.Where(x => x.WorkspaceId == null || x.WorkspaceId == workspaceId); // inherit (default)
    }

    // The same lesson learned again: it keeps its row, gains the new evidence and lives longer.
    private static void Absorb(RepoMemoryRecord row, RepoMemoryItem item)
    {
        var term = Term(row);
        var confirmed = Later(item.LastConfirmedAt ?? item.CreatedAt, row.LastConfirmedAt ?? row.CreatedAt);
        row.ExpiresAt = Later(item.ExpiresAt, confirmed + term);
        row.LastConfirmedAt = confirmed;

        // New citations first, so that their blobs replace the stored ones.
        var citations = (item.Citations ?? [])
            .Concat(ReadCitations(row) ?? [])
            .DistinctBy(c => (NormalizePath(c.Path).ToLowerInvariant(), c.Symbol))
            .ToList();
        row.CitationsJson = WriteCitations(citations);
    }

    private static void Renew(RepoMemoryRecord row, DateTimeOffset now)
    {
        row.ExpiresAt = now + Term(row);
        row.LastConfirmedAt = now;
    }

    // The original validity period: every renewal sets ExpiresAt to LastConfirmedAt plus it.
    private static TimeSpan Term(RepoMemoryRecord row)
    {
        var term = row.ExpiresAt - (row.LastConfirmedAt ?? row.CreatedAt);
        return term > TimeSpan.Zero ? term : row.ExpiresAt - row.CreatedAt;
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static bool SamePolarity(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> FileSet(IReadOnlyList<string>? files) =>
        new((files ?? []).Select(NormalizePath).Where(p => p.Length > 0), StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> TermSet(string text, string repoKey) =>
        new(SearchText.Terms(text, repoKey), StringComparer.Ordinal);

    // Jaccard index of the two term sets.
    private static double Similarity(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return 0;
        var common = a.Count(b.Contains);
        return (double)common / (a.Count + b.Count - common);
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

    private static RepoMemoryRecord ToRecord(RepoMemoryItem item) => new()
    {
        RepoKey = item.RepoKey,
        Polarity = item.Polarity,
        Text = item.Text,
        FilesJson = JsonSerializer.Serialize(item.Files ?? []),
        SourceJobId = item.SourceJobId,
        CreatedAt = item.CreatedAt,
        ExpiresAt = item.ExpiresAt,
        WorkspaceId = item.WorkspaceId,
        Kind = item.Kind,
        Status = item.Status,
        Reason = item.Reason,
        CitationsJson = WriteCitations(item.Citations),
        SupersededBy = item.SupersededBy,
        Origin = item.Origin,
        Helpful = item.Helpful,
        Harmful = item.Harmful,
        LastConfirmedAt = item.LastConfirmedAt,
    };

    private static RepoMemoryItem ToItem(RepoMemoryRecord r) =>
        new(r.RepoKey, r.Polarity, r.Text, ReadFiles(r), r.SourceJobId, r.CreatedAt, r.ExpiresAt, r.WorkspaceId,
            r.Id, r.Kind, r.Reason, ReadCitations(r), r.Status, r.SupersededBy, r.Origin, r.Helpful, r.Harmful,
            r.LastConfirmedAt);

    private static IReadOnlyList<string> ReadFiles(RepoMemoryRecord r)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(r.FilesJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<MemoryCitation>? ReadCitations(RepoMemoryRecord r)
    {
        if (string.IsNullOrWhiteSpace(r.CitationsJson))
            return null;
        try
        {
            return JsonSerializer.Deserialize<List<MemoryCitation>>(r.CitationsJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? WriteCitations(IReadOnlyList<MemoryCitation>? citations) =>
        citations is { Count: > 0 } ? JsonSerializer.Serialize(citations) : null;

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

    public async ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
    }
}
