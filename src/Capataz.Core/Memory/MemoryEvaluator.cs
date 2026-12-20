using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;

namespace Capataz.Core.Memory;

/// <summary>
/// One question of the evaluation. <see cref="Set"/> is <c>files</c> (<see cref="Expected"/> holds file paths) or
/// <c>memory</c> (it holds ids, <c>m12</c> or <c>e:job</c>).
/// </summary>
public sealed record MemoryEvalCase(string Id, string Set, string Category, string Repo, string Query, IReadOnlyList<string> Expected, string? SourceJob = null, DateTimeOffset? At = null);

public sealed record MemoryEvalSet(IReadOnlyList<MemoryEvalCase> Cases, DateTimeOffset? CreatedAt = null);

/// <summary>What <c>init</c> wrote, and where.</summary>
public sealed record MemoryEvalInitResult(string Path, MemoryEvalSet Set);

/// <summary>One method on the cases of one category. <see cref="EmptyRate"/> is the fraction of empty answers.</summary>
public sealed record MemoryEvalRow(string Set, string Category, string Method, int Cases, double RecallAt5, double RecallAt10, double RecallAt20, double EmptyRate);

public sealed record MemoryEvalReport(IReadOnlyList<MemoryEvalRow> Rows);

/// <summary>Measures what the memory search finds, against the history of the jobs and examples written by a person.</summary>
public sealed partial class MemoryEvaluator(IEventStore store, IRepoMemoryStore memory, IMemorySearch search, IEpisodeStore episodes, DataPaths paths, TimeProvider time)
{
    private const string FilesSet = "files";
    private const string MemorySet = "memory";
    private const int Depth = 20;
    private const int RankConstant = 60;
    private const double NearDuplicate = 0.8;

    private static readonly string[] MemoryCategories =
        ["exact_term", "concept", "current_decision", "history", "multi_step", "no_answer"];

    private static readonly string[] Methods = ["cited", "history", "fused", "current", "fts"];

    public string FilePath => Path.Combine(paths.Root, "memory-eval.json");

    /// <summary>Writes the set to the file; null when it exists and <paramref name="force"/> is false.</summary>
    public async Task<MemoryEvalInitResult?> InitAsync(bool force, CancellationToken ct)
    {
        if (File.Exists(FilePath) && !force)
            return null;

        var cases = await FileCasesAsync(ct).ConfigureAwait(false);
        cases.AddRange(MemoryCategories.Select(c => new MemoryEvalCase("mem-" + c, MemorySet, c, "", "", [])));
        var set = new MemoryEvalSet(cases, time.GetUtcNow());
        await File.WriteAllTextAsync(FilePath,
            JsonSerializer.Serialize(set, new JsonSerializerOptions(CapatazJson.Options) { WriteIndented = true }), ct)
            .ConfigureAwait(false);
        return new MemoryEvalInitResult(FilePath, set);
    }

    /// <summary>Runs every case with a query through the methods of its set; null when there is no file.</summary>
    public async Task<MemoryEvalReport?> RunAsync(CancellationToken ct)
    {
        if (!File.Exists(FilePath))
            return null;
        var set = JsonSerializer.Deserialize<MemoryEvalSet>(
            await File.ReadAllTextAsync(FilePath, ct).ConfigureAwait(false), CapatazJson.Options);

        var scores = new List<Score>();
        foreach (var c in set?.Cases ?? [])
        {
            if (string.IsNullOrWhiteSpace(c.Query))
                continue;
            if (c.Set == FilesSet)
                await RunFilesAsync(c, scores, ct).ConfigureAwait(false);
            else if (c.Set == MemorySet)
                await RunMemoryAsync(c, scores, ct).ConfigureAwait(false);
        }

        var rows = scores
            .GroupBy(s => (s.Set, s.Category, s.Method))
            .OrderBy(g => g.Key.Set, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Category, StringComparer.Ordinal)
            .ThenBy(g => Array.IndexOf(Methods, g.Key.Method))
            .Select(g =>
            {
                // Recall only counts the cases that expect something; an unanswerable one is judged by EmptyRate.
                var answerable = g.Where(s => s.Recall is not null).Select(s => s.Recall!.Value).ToList();
                double Mean(Func<(double At5, double At10, double At20), double> at) =>
                    answerable.Count == 0 ? 0 : answerable.Average(at);
                return new MemoryEvalRow(g.Key.Set, g.Key.Category, g.Key.Method, g.Count(),
                    Mean(r => r.At5), Mean(r => r.At10), Mean(r => r.At20), (double)g.Count(s => s.Empty) / g.Count());
            })
            .ToList();
        return new MemoryEvalReport(rows);
    }

    private sealed record Score(string Set, string Category, string Method, (double At5, double At10, double At20)? Recall, bool Empty);

    // One case per job that committed something: the request against the files it changed. Of two nearly equal
    // requests on a repository, the newest stays.
    private async Task<List<MemoryEvalCase>> FileCasesAsync(CancellationToken ct)
    {
        var events = await store.ReadByTypesAsync(
            [JobEventTypes.JobCreated, EventTypes.ChangesCommitted], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);

        var changed = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var e in events.Where(e => e.Type == EventTypes.ChangesCommitted).OrderBy(e => e.Id))
        {
            var jobId = e.JobId ?? e.TaskId;
            if (!changed.TryGetValue(jobId, out var files))
                changed[jobId] = files = [];
            files.AddRange(e.GetPayload<ChangesCommitted>().Files
                .Select(Normalize)
                .Where(f => f.Length > 0 && !files.Contains(f, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList());
        }

        var cases = new List<MemoryEvalCase>();
        var seen = new List<(string Repo, string Prompt, HashSet<string> Terms)>();
        foreach (var e in events.Where(e => e.Type == JobEventTypes.JobCreated).OrderByDescending(e => e.Id))
        {
            var jobId = e.JobId ?? e.TaskId;
            if (!changed.TryGetValue(jobId, out var files) || files.Count == 0)
                continue;
            var job = e.GetPayload<JobCreated>();
            var repoKey = ArmStatistics.RepoKey(job.RepoPath);
            var prompt = job.Prompt.Trim();
            if (job.Chat || repoKey.Length == 0 || prompt.Length == 0)
                continue;

            var terms = new HashSet<string>(SearchText.Terms(prompt, repoKey), StringComparer.Ordinal);
            if (seen.Any(s => s.Repo == repoKey && (s.Prompt == prompt || Jaccard(s.Terms, terms) >= NearDuplicate)))
                continue;
            seen.Add((repoKey, prompt, terms));

            var named = NamedFiles(prompt);
            var cited = files.Count(f => named.Any(n => Names(n, f)));
            var category = cited == 0 ? "none_cited" : cited == files.Count ? "all_cited" : "some_cited";
            cases.Add(new MemoryEvalCase("", FilesSet, category, job.RepoPath, prompt, files, jobId, e.OccurredAt));
        }

        return cases.Select((c, i) => c with { Id = "f" + (i + 1).ToString("000", CultureInfo.InvariantCulture) }).ToList();
    }

    private async Task RunFilesAsync(MemoryEvalCase c, List<Score> scores, CancellationToken ct)
    {
        var cited = NamedFiles(c.Query);
        var history = await HistoryAsync(c, ct).ConfigureAwait(false);

        // Reciprocal rank fusion; a file both lists hold keeps the path of the history, which is the full one.
        var fused = new List<(string File, double Score)>();
        foreach (var list in new[] { history, cited })
            for (var i = 0; i < list.Count; i++)
            {
                var gain = 1.0 / (RankConstant + i + 1);
                var at = fused.FindIndex(f => Names(list[i], f.File));
                if (at < 0)
                    fused.Add((list[i], gain));
                else
                    fused[at] = (fused[at].File, fused[at].Score + gain);
            }

        scores.Add(Measure(c, "cited", cited, Names));
        scores.Add(Measure(c, "history", history, Names));
        scores.Add(Measure(c, "fused", fused.OrderByDescending(f => f.Score).Select(f => f.File).ToList(), Names));
    }

    // The files of the earlier jobs that look like this one, in the order of the jobs.
    private async Task<List<string>> HistoryAsync(MemoryEvalCase c, CancellationToken ct)
    {
        var source = c.SourceJob is null ? null : await episodes.GetAsync(c.SourceJob, ct).ConfigureAwait(false);
        var found = await search.SearchAsync(new MemorySearchRequest(
            ArmStatistics.RepoKey(c.Repo), c.Query, time.GetUtcNow(), source?.WorkspaceId, Sources: ["episode"],
            Max: Depth, ExcludeJobId: c.SourceJob, Before: c.At), ct).ConfigureAwait(false);

        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in found)
        {
            var episode = await episodes.GetAsync(result.Id["e:".Length..], ct).ConfigureAwait(false);
            files.AddRange((episode?.Files ?? []).Select(Normalize).Where(f => f.Length > 0 && seen.Add(f)));
        }

        return files;
    }

    private async Task RunMemoryAsync(MemoryEvalCase c, List<Score> scores, CancellationToken ct)
    {
        var repoKey = ArmStatistics.RepoKey(c.Repo);
        var now = time.GetUtcNow();
        var current = await memory.RelevantAsync(repoKey, c.Query, [], Depth, now, ct).ConfigureAwait(false);
        var fts = await search.SearchAsync(new MemorySearchRequest(
            repoKey, c.Query, now, Max: Depth, ExcludeJobId: c.SourceJob, Before: c.At), ct).ConfigureAwait(false);

        static bool Same(string found, string expected) => string.Equals(found, expected, StringComparison.OrdinalIgnoreCase);
        scores.Add(Measure(c, "current",
            current.Select(m => "m" + m.Id.ToString(CultureInfo.InvariantCulture)).ToList(), Same));
        scores.Add(Measure(c, "fts", fts.Select(r => r.Id).ToList(), Same));
    }

    private static Score Measure(MemoryEvalCase c, string method, IReadOnlyList<string> found, Func<string, string, bool> matches)
    {
        var expected = c.Expected ?? [];
        double At(int k) => (double)expected.Count(e => found.Take(k).Any(f => matches(f, e))) / expected.Count;
        return new Score(c.Set, c.Category, method, expected.Count == 0 ? null : (At(5), At(10), At(20)), found.Count == 0);
    }

    private static List<string> NamedFiles(string text) => FileRegex().Matches(text.Replace('\\', '/'))
        .Select(m => Normalize(m.Value))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    // A named file stands for a path when it is the path or its ending, from a folder boundary.
    private static bool Names(string named, string path)
    {
        var full = Normalize(path);
        return full.Equals(named, StringComparison.OrdinalIgnoreCase)
            || full.EndsWith("/" + named, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path)
    {
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p.TrimStart('/');
    }

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return 0;
        var common = a.Count(b.Contains);
        return (double)common / (a.Count + b.Count - common);
    }

    // Something with an extension: "Frete.cs", "src/web/app.test.ts".
    [GeneratedRegex(@"[\p{L}\p{N}_./@-]*[\p{L}\p{N}_-]\.\p{L}[\p{L}\p{N}]*")]
    private static partial Regex FileRegex();
}
