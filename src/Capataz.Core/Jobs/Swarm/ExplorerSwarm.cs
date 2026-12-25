using System.Diagnostics;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Several read-only explorers at the same time, each looking at the repository for one thing. Whoever does not finish in
/// time, or takes much longer than the others, is left out, and what the others found is put together without a model (<see cref="HandoffMerger"/>).
/// </summary>
internal sealed class ExplorerSwarm(ILeadExplorer explorer, IWorkerCatalog? catalog, IOptions<CapatazOptions> options, ILogger logger)
{
    public const int MaxExplorers = 8;

    /// <summary>Longest text of a focus taken from a subtask the lead wrote.</summary>
    private const int MaxFocusChars = 600;

    // The most useful first: Swarm:Explorers takes them in this order.
    private static readonly string[] Focuses =
    [
        "where the change happens: the files, types and methods to edit or create",
        "who uses what will change: callers, implementations, other entry points and the screens or commands on top of them",
        "tests and commands: which tests cover this part, which must change, and the exact commands that build and run them",
        "risks and central files: registration, configuration and shared files that must change together, and traps",
        "an example to follow: the existing feature most like this one, file by file",
        "documents, configuration and visible texts that describe this behaviour",
        "data: what is stored or sent, its formats, null and empty values, and what must stay compatible",
        "errors and limits: failures, timeouts, concurrency and permissions of this part",
    ];

    // The short name of each of Focuses, in the same order.
    private static readonly string[] FocusKeys = ["change", "usage", "tests", "risks", "example", "docs", "data", "errors"];

    /// <summary>The first <paramref name="count"/> focuses, for a job nobody has looked at.</summary>
    internal static IReadOnlyList<string> DefaultFocuses(int count) => Focuses[..Math.Clamp(count, 1, MaxExplorers)];

    /// <summary>The focuses of a plan that only explores: what its lead wanted to know.</summary>
    internal static IReadOnlyList<string> FocusesOf(IReadOnlyList<Subtask> exploration, int count) =>
        [.. exploration.Take(Math.Clamp(count, 1, MaxExplorers)).Select(s =>
        {
            var text = $"{s.Title}: {s.Description}".Trim(' ', ':');
            return text.Length <= MaxFocusChars ? text : text[..MaxFocusChars] + "...";
        })];

    /// <summary>
    /// The workers that explore, one per quota: <paramref name="configured"/> first, then the free ones of the job; the
    /// cheapest of the others only when there is nobody else. Only a worker that answers in the repository folder can.
    /// </summary>
    internal static IReadOnlyList<string> Workers(string? configured, IReadOnlyList<string> allowed, IWorkerCatalog? catalog)
    {
        var chosen = string.IsNullOrWhiteSpace(configured) ? [] : new List<string> { configured.Trim() };
        if (catalog is null)
            return chosen;
        var able = allowed.Distinct(StringComparer.OrdinalIgnoreCase).Select(catalog.Get)
            .Where(e => e.Enabled && e.AnswersInPlace && !chosen.Contains(e.Name, StringComparer.OrdinalIgnoreCase))
            .OrderBy(e => e.CostRank).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        chosen.AddRange(able.Where(e => e.Billing == WorkerBilling.Free)
            .DistinctBy(e => e.QuotaScope ?? e.QuotaSource ?? e.Name, StringComparer.OrdinalIgnoreCase).Select(e => e.Name));
        if (chosen.Count == 0 && able.Count > 0)
            chosen.Add(able[0].Name);
        return chosen;
    }

    /// <summary>Null for a focus that is not one of <see cref="Focuses"/>, as those of a plan.</summary>
    private static string? KeyOf(string focus) =>
        Array.IndexOf(Focuses, focus) is var i and >= 0 ? FocusKeys[i] : null;

    /// <summary>Null when nobody can explore or nothing useful came back in time.</summary>
    internal async Task<ExplorerHandoff?> ExploreAsync(
        string jobId, JobCreated job, string directory, string? configured, IReadOnlyList<string> focuses, string? repoMap, CancellationToken ct)
    {
        var workers = Workers(configured, job.AllowedWorkers, catalog);
        if (workers.Count == 0)
            return null;

        // Counts the wait for a free slot too: the lead never waits longer than this.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var longest = TimeSpan.FromSeconds(Math.Max(5, options.Value.Lead.ExplorerTimeoutSeconds));
        limit.CancelAfter(longest);
        var clock = Stopwatch.StartNew();
        var useful = 0;
        var stopAt = longest;
        var gate = new Lock();
        var handoffs = await Task.WhenAll(focuses.Select((focus, i) => OneAsync(i, focus))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return HandoffMerger.Merge([.. handoffs.OfType<ExplorerHandoff>()], path => ReferencedFilesReader.Exists(directory, path));

        async Task<ExplorerHandoff?> OneAsync(int index, string focus)
        {
            try
            {
                var handoff = await explorer.ExploreAsync(
                    jobId, job, directory, workers[index % workers.Count], repoMap, limit.Token,
                    new ExplorerFocus(Scout.ExplorerId(index), focus, KeyOf(focus))).ConfigureAwait(false);
                if (handoff is not null)
                {
                    lock (gate)
                    {
                        stopAt = ExplorerPace.StopAt(clock.Elapsed, ++useful, focuses.Count, stopAt);
                        var left = stopAt - clock.Elapsed;
                        limit.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                    }
                }
                return handoff;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Job {JobId}: explorer {Index} failed; the others go on", jobId, index + 1);
                return null;
            }
        }
    }
}
