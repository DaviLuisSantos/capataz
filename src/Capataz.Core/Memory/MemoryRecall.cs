using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Memory;

/// <summary>
/// What of the memory of a repository goes into a job: the lessons for its prompt and, when a repair starts, what
/// happened in a similar job. Every inclusion is recorded as <c>memory.injected</c>. A job drawn for
/// <c>Memory:HoldoutPercent</c> gets the event and no text, to be compared with the others. A failure here is only logged.
/// </summary>
public sealed partial class MemoryRecall(
    IRepoMemoryStore store,
    IMemorySearch search,
    IEpisodeStore episodes,
    IWorkspaceStore workspaces,
    IEventStore events,
    IOptions<CapatazOptions> options,
    TimeProvider time,
    ILogger<MemoryRecall> logger)
{
    private const string MemorySource = "memory";
    private const string EpisodeSource = "episode";
    private const string EpisodePrefix = "e:";
    private const string PromptTarget = "prompt";
    private const string RepairTarget = "repair";
    private const string ChangedWarning = "o arquivo mudou desde então, confira";

    // One episode is returned, but a job without repairs or failures has no detail: the first that has one is used.
    private const int RepairCandidates = 5;

    private readonly GitClient _git = new();

    /// <summary>One line per lesson for the prompt of the job, within <c>Memory:MaxChars</c>; null when there is none.</summary>
    public async Task<string?> ForJobAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        try
        {
            var memory = options.Value.Memory;
            // A paired run would get what an earlier run of the same task learned.
            if (!memory.Enabled || job.Paired is not null || ArmStatistics.RepoKey(job.RepoPath) is not { Length: > 0 } repoKey)
                return null;

            var mode = await MemoryModeAsync(job.WorkspaceId, ct).ConfigureAwait(false);
            var results = await search.SearchAsync(new MemorySearchRequest(
                repoKey, job.Prompt, time.GetUtcNow(), job.WorkspaceId, mode,
                Sources: [MemorySource], Max: memory.MaxItems), ct).ConfigureAwait(false);

            var found = new List<(RetrievalResult Result, RepoMemoryItem Item)>();
            foreach (var result in results)
            {
                if (long.TryParse(result.Id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    && await store.GetAsync(id, ct).ConfigureAwait(false) is { } item)
                    found.Add((result, item));
            }

            var blobs = await MemoryCitations.BlobsAsync(_git, job.RepoPath, job.BaseCommit,
                [.. found.SelectMany(f => f.Item.Citations ?? []).Select(c => c.Path)], ct).ConfigureAwait(false);

            var text = new StringBuilder();
            var injected = new List<MemoryInjectedItem>();
            foreach (var (result, item) in found)
            {
                var state = MemoryCitations.Check(item.Citations ?? [], blobs);
                if (state == CitationState.Missing)
                    continue;

                var warning = state == CitationState.Changed ? ChangedWarning : null;
                var line = Line(result.Id, item, warning);
                var separator = text.Length == 0 ? 0 : 1;
                if (text.Length + separator + line.Length > memory.MaxChars)
                    continue;
                if (separator > 0)
                    text.Append('\n');
                text.Append(line);
                injected.Add(new MemoryInjectedItem(result.Id, result.Source, result.Score, result.Why, warning));
            }

            if (injected.Count == 0)
                return null;
            return await RecordAsync(jobId, injected, PromptTarget, ct).ConfigureAwait(false) ? text.ToString() : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not recall the memory of {Repo} for job {Job}", job.RepoPath, jobId);
            return null;
        }
    }

    /// <summary>
    /// What fixed and what failed in the past job most like this failure; null when there is none.
    /// </summary>
    public async Task<string?> ForRepairAsync(string jobId, string repoPath, string failure, CancellationToken ct)
    {
        try
        {
            if (!options.Value.Memory.Enabled || ArmStatistics.RepoKey(repoPath) is not { Length: > 0 } repoKey)
                return null;

            var created = (await events.ReadAsync(jobId, 0, ct).ConfigureAwait(false))
                .FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)
                ?.GetPayload<JobCreated>();
            if (created?.Paired is not null)
                return null;
            var mode = await MemoryModeAsync(created?.WorkspaceId, ct).ConfigureAwait(false);
            var results = await search.SearchAsync(new MemorySearchRequest(
                repoKey, failure + "\n" + created?.Prompt, time.GetUtcNow(), created?.WorkspaceId, mode,
                Sources: [EpisodeSource], Max: RepairCandidates, ExcludeJobId: jobId), ct).ConfigureAwait(false);

            foreach (var result in results)
            {
                if (!result.Id.StartsWith(EpisodePrefix, StringComparison.Ordinal))
                    continue;
                var episode = await episodes.GetAsync(result.Id[EpisodePrefix.Length..], ct).ConfigureAwait(false);
                if (episode?.Detail is not { } detail || string.IsNullOrWhiteSpace(detail))
                    continue;

                var item = new MemoryInjectedItem(result.Id, result.Source, result.Score, result.Why);
                return await RecordAsync(jobId, [item], RepairTarget, ct).ConfigureAwait(false) ? detail : null;
            }

            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not recall a past job of {Repo} for the repair of job {Job}", repoPath, jobId);
            return null;
        }
    }

    private async Task<string> MemoryModeAsync(string? workspaceId, CancellationToken ct) =>
        workspaceId is null
            ? WorkspaceMemoryModes.Inherit
            : (await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false))?.Workspace.MemoryMode
                ?? WorkspaceMemoryModes.Inherit;

    /// <summary>Records what was picked for the job; false when the job is held out and must not receive it.</summary>
    private async Task<bool> RecordAsync(
        string jobId, IReadOnlyList<MemoryInjectedItem> items, string target, CancellationToken ct)
    {
        // Stable across processes and resumes, so a job is always on the same side.
        var heldOut = BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(jobId))) % 100
            < options.Value.Memory.HoldoutPercent;
        await events.AppendAsync(jobId, JobEventTypes.MemoryInjected,
            new MemoryInjected(items, heldOut, target), new EventScope(jobId, null), ct).ConfigureAwait(false);
        return !heldOut;
    }

    private static string Line(string id, RepoMemoryItem item, string? warning)
    {
        var label = string.Equals(item.Polarity, "negative", StringComparison.OrdinalIgnoreCase) ? "evite" : "confirmado";
        var files = item.Citations is { Count: > 0 } citations
            ? citations.Select(c => c.Path).Distinct(StringComparer.Ordinal).ToList()
            : item.Files;

        var notes = new List<string>(3);
        if (files.Count > 0)
            notes.Add("arquivos: " + string.Join(", ", files));
        if (item.SourceJobId.Length > 0)
            notes.Add("origem: job " + item.SourceJobId);
        if (warning is not null)
            notes.Add(warning);

        var line = $"- [{id}] {label}: {OneLine(item.Text)}";
        return notes.Count == 0 ? line : $"{line} ({string.Join("; ", notes)})";
    }

    /// <summary>A stored text cannot open a new line or a heading of the prompt it goes into.</summary>
    internal static string OneLine(string text) =>
        SpaceRegex().Replace(HeadingRegex().Replace(text.ReplaceLineEndings("\n"), ""), " ").Trim();

    [GeneratedRegex(@"^[ \t]*#+(?=\s|$)", RegexOptions.Multiline)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();
}
