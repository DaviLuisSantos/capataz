using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Contracts;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Core.Memory;

/// <summary>
/// Search over memories and job episodes. Scope and state are filtered by SQL before anything is ranked; the candidates
/// come from cited files, search_text (bm25) and, for identifiers, search_trigram, fused by reciprocal rank. An item
/// whose file the request cites always comes first; without one it needs two distinct terms or an identifier.
/// </summary>
public sealed partial class SqliteMemorySearch(IDbContextFactory<CapatazDbContext> factory) : IMemorySearch
{
    private const string MemorySource = "memory";
    private const string EpisodeSource = "episode";
    private const string TextTable = "search_text";
    private const string TrigramTable = "search_trigram";
    private const int RankConstant = 60;
    private const int MinTermMatches = 2;
    private const int MaxTerms = 200; // one lookup per term, to say which ones matched
    private const int MinFileNameLength = 4;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private sealed class Candidate
    {
        public required string Source { get; init; }
        public required string Id { get; init; }
        public required string Text { get; init; }
        public required string Kind { get; init; }
        public required string Status { get; init; }
        public required DateTimeOffset At { get; init; }
        public string? Commit { get; init; }
        public required IReadOnlyList<string> Files { get; init; }
        public List<string> CitedFiles { get; } = [];
        public HashSet<string> Terms { get; } = new(StringComparer.Ordinal);
        public double Score { get; set; }
    }

    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(MemorySearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Max <= 0 || string.IsNullOrWhiteSpace(request.RepoKey))
            return [];

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var connection = (SqliteConnection)db.Database.GetDbConnection();

        // Keyed as the search tables are: (source, ref).
        var candidates = new Dictionary<(string Source, string Ref), Candidate>();
        if (Wants(request, MemorySource))
            await LoadMemoriesAsync(connection, request, candidates, ct).ConfigureAwait(false);
        if (Wants(request, EpisodeSource))
            await LoadEpisodesAsync(connection, request, candidates, ct).ConfigureAwait(false);
        if (candidates.Count == 0)
            return [];

        CiteFiles(request, candidates.Values);
        Fuse(candidates.Values
            .Where(c => c.CitedFiles.Count > 0)
            .OrderByDescending(c => c.CitedFiles.Count)
            .ThenByDescending(c => c.At));

        var (terms, identifiers) = QueryTerms(request.Text, request.RepoKey);
        await MatchAsync(connection, TextTable, terms, candidates, ct).ConfigureAwait(false);
        await MatchAsync(connection, TrigramTable, terms.Where(identifiers.Contains).ToList(), candidates, ct)
            .ConfigureAwait(false);

        return candidates.Values
            .Where(c => c.CitedFiles.Count > 0 || c.Terms.Count >= MinTermMatches || c.Terms.Overlaps(identifiers))
            .OrderByDescending(c => c.CitedFiles.Count > 0)
            .ThenByDescending(c => c.Score)
            .ThenByDescending(c => c.At)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .Take(request.Max)
            .Select(c => new RetrievalResult(
                c.Source, c.Id, c.Text, c.Score, c.Kind, c.At, c.Status, c.Commit, Why(c, terms)))
            .ToList();
    }

    private static bool Wants(MemorySearchRequest request, string source) =>
        request.Sources is not { Count: > 0 } || request.Sources.Contains(source, StringComparer.OrdinalIgnoreCase);

    private static async Task LoadMemoriesAsync(
        SqliteConnection connection, MemorySearchRequest request,
        Dictionary<(string, string), Candidate> candidates, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        var sql = new StringBuilder(
            "SELECT Id, Text, FilesJson, CitationsJson, Kind, Status, CreatedAt, LastConfirmedAt FROM repo_memories "
            + "WHERE Status = $status AND julianday(ExpiresAt) > julianday($now)");
        command.Parameters.Add(new SqliteParameter("$status", MemoryStatuses.Active));
        command.Parameters.Add(new SqliteParameter("$now", request.Now));
        AppendScope(command, sql, request, jobColumn: "SourceJobId", dateColumn: "CreatedAt");
        command.CommandText = sql.ToString();

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture);
            var cited = reader.IsDBNull(3) ? [] : Read<MemoryCitation>(reader.GetString(3)).Select(c => c.Path);
            candidates[(MemorySource, id)] = new Candidate
            {
                Source = MemorySource,
                Id = "m" + id,
                Text = reader.GetString(1),
                Files = [.. Read<string>(reader.GetString(2)), .. cited],
                Kind = reader.GetString(4),
                Status = reader.GetString(5),
                At = reader.GetDateTimeOffset(reader.IsDBNull(7) ? 6 : 7),
            };
        }
    }

    private static async Task LoadEpisodesAsync(
        SqliteConnection connection, MemorySearchRequest request,
        Dictionary<(string, string), Candidate> candidates, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        var sql = new StringBuilder(
            "SELECT JobId, Request, FilesJson, RepairsJson, Outcome, \"Commit\", FinishedAt FROM job_episodes WHERE 1 = 1");
        AppendScope(command, sql, request, jobColumn: "JobId", dateColumn: "FinishedAt");
        command.CommandText = sql.ToString();

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var jobId = reader.GetString(0);
            candidates[(EpisodeSource, jobId)] = new Candidate
            {
                Source = EpisodeSource,
                Id = "e:" + jobId,
                // The request followed by one line per repair.
                Text = string.Join('\n', Read<string>(reader.GetString(3)).Prepend(reader.GetString(1))),
                Files = Read<string>(reader.GetString(2)),
                Kind = EpisodeSource,
                Status = reader.GetString(4),
                Commit = reader.IsDBNull(5) ? null : reader.GetString(5),
                At = reader.GetDateTimeOffset(6),
            };
        }
    }

    /// <summary>Repository, project (by memory mode), excluded job and cut-off date, the same for both sources.</summary>
    private static void AppendScope(
        SqliteCommand command, StringBuilder sql, MemorySearchRequest request, string jobColumn, string dateColumn)
    {
        sql.Append(" AND RepoKey = $repo");
        command.Parameters.Add(new SqliteParameter("$repo", request.RepoKey));

        if (request.WorkspaceId is null)
            sql.Append(" AND WorkspaceId IS NULL");
        else
        {
            var projectOnly = string.Equals(
                request.MemoryMode, WorkspaceMemoryModes.ProjectOnly, StringComparison.OrdinalIgnoreCase);
            sql.Append(projectOnly ? " AND WorkspaceId = $workspace" : " AND (WorkspaceId IS NULL OR WorkspaceId = $workspace)");
            command.Parameters.Add(new SqliteParameter("$workspace", request.WorkspaceId));
        }

        if (request.ExcludeJobId is not null)
        {
            sql.Append(" AND ").Append(jobColumn).Append(" <> $excluded");
            command.Parameters.Add(new SqliteParameter("$excluded", request.ExcludeJobId));
        }

        if (request.Before is { } before)
        {
            sql.Append(" AND julianday(").Append(dateColumn).Append(") < julianday($before)");
            command.Parameters.Add(new SqliteParameter("$before", before));
        }
    }

    /// <summary>Adds the ranking of one full-text table to the scores and records which terms matched each candidate.</summary>
    private static async Task MatchAsync(
        SqliteConnection connection, string table, IReadOnlyList<string> terms,
        Dictionary<(string, string), Candidate> candidates, CancellationToken ct)
    {
        if (SearchText.MatchAny(terms) is not { } any)
            return;

        Fuse(await FindAsync(connection, table, any, $" ORDER BY bm25({table}), source, ref", candidates, ct)
            .ConfigureAwait(false));

        foreach (var term in terms)
            if (SearchText.MatchAny([term]) is { } one)
                foreach (var candidate in await FindAsync(connection, table, one, "", candidates, ct).ConfigureAwait(false))
                    candidate.Terms.Add(term);
    }

    private static async Task<List<Candidate>> FindAsync(
        SqliteConnection connection, string table, string match, string order,
        Dictionary<(string, string), Candidate> candidates, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        // table and order are constants of this class; what the user wrote only goes in the parameter.
        command.CommandText = $"SELECT source, ref FROM {table} WHERE {table} MATCH $match{order}";
        command.Parameters.Add(new SqliteParameter("$match", match));

        var found = new List<Candidate>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            if (candidates.TryGetValue((reader.GetString(0), reader.GetString(1)), out var candidate))
                found.Add(candidate);
        return found;
    }

    /// <summary>Reciprocal rank fusion: each list adds 1 / (k + position) to what it holds.</summary>
    private static void Fuse(IEnumerable<Candidate> ranked)
    {
        var rank = 0;
        foreach (var candidate in ranked)
            candidate.Score += 1.0 / (RankConstant + ++rank);
    }

    /// <summary>The terms of the request (identifiers first) and which of them look like identifiers.</summary>
    private static (IReadOnlyList<string> Terms, HashSet<string> Identifiers) QueryTerms(string? text, string repoKey)
    {
        var identifiers = new HashSet<string>(
            WordRegex().Matches(text ?? "")
                .Select(m => m.Value)
                .Where(w => w.Any(char.IsLetter) && IdentifierRegex().IsMatch(w))
                .Select(w => w.ToLowerInvariant()),
            StringComparer.Ordinal);

        // "validação" and "validacao" are one token in the index: counting both would pass the threshold with one word.
        var terms = SearchText.Terms(text, repoKey)
            .DistinctBy(Fold)
            .OrderByDescending(identifiers.Contains)
            .Take(MaxTerms)
            .ToList();
        identifiers.IntersectWith(terms);
        return (terms, identifiers);
    }

    private static string Fold(string term) => string.Concat(term.Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));

    private static void CiteFiles(MemorySearchRequest request, IEnumerable<Candidate> candidates)
    {
        var wanted = new HashSet<string>(
            (request.Files ?? []).Select(NormalizePath).Where(p => p.Length > 0), StringComparer.OrdinalIgnoreCase);
        var text = (request.Text ?? "").Replace('\\', '/');

        foreach (var candidate in candidates)
            foreach (var path in candidate.Files.Select(NormalizePath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (path.Length == 0)
                    continue;
                var name = path[(path.LastIndexOf('/') + 1)..];
                if (wanted.Contains(path) || Mentions(text, path)
                    || (name.Length >= MinFileNameLength && Mentions(text, name)))
                    candidate.CitedFiles.Add(path);
            }
    }

    /// <summary>Whether the value appears in the text on its own, not inside a longer word.</summary>
    private static bool Mentions(string text, string value)
    {
        for (var i = text.IndexOf(value, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = text.IndexOf(value, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = i + value.Length;
            if ((i == 0 || !IsWordChar(text[i - 1])) && (end == text.Length || !IsWordChar(text[end])))
                return true;
        }

        return false;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static string Why(Candidate candidate, IReadOnlyList<string> terms)
    {
        var parts = new List<string>(2);
        if (candidate.CitedFiles.Count > 0)
            parts.Add("cited file: " + string.Join(", ", candidate.CitedFiles));
        if (candidate.Terms.Count > 0)
            parts.Add("terms: " + string.Join(", ", terms.Where(candidate.Terms.Contains)));
        return string.Join("; ", parts);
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

    private static List<T> Read<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<T>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    [GeneratedRegex(@"[\p{L}\p{N}_]+")]
    private static partial Regex WordRegex();

    // snake_case, camelCase or PascalCase with an acronym. "APIs" and a lone "_italic_" are not identifiers.
    [GeneratedRegex(@"[\p{L}\p{N}]_+[\p{L}\p{N}]|\p{Ll}\p{Lu}|\p{Lu}{2}\p{Ll}{2}")]
    private static partial Regex IdentifierRegex();
}
