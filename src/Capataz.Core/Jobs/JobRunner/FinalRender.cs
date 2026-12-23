using System.Collections.Concurrent;
using System.Diagnostics;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Runs the final stages on the accepted commit and inspects the videos they made, repairing once.</summary>
public sealed class FinalRender(CheckPipeline pipeline, MediaProbe probe, ArtifactStore artifacts, IStageRunner runner, IEventStore store,
    Func<RepairRequest, CancellationToken, Task<RepairOutcome>> repair, IOptions<CapatazOptions> options)
{
    private const string FinalStage = "final";
    private const string MediaStage = "media";

    // The last commit of each job that rendered well: it is not rendered again.
    private readonly ConcurrentDictionary<string, string> _rendered = new(StringComparer.Ordinal);

    public async Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, string commit, CancellationToken ct)
    {
        var (jobId, job) = (delivery.JobId, delivery.Job);
        if (_rendered.TryGetValue(jobId, out var last) && string.Equals(last, commit, StringComparison.OrdinalIgnoreCase))
            return new CheckStepResult(commit, false, null, []);

        try
        {
            if ((await pipeline.StagesAsync(job, FinalStage, commit, ct).ConfigureAwait(false)).Count == 0)
                return new CheckStepResult(commit, false, null, []);

            var render = await RenderAsync(jobId, job, commit, ct).ConfigureAwait(false);
            if (render.Cancelled)
                return Cancelled();
            if (render.Problems is null)
                return Accepted(jobId, commit);
            if (options.Value.Checks.MaxRepairRounds <= 0)
                return Failed(render.Problems);

            // No verify command: rendering again here is the verification, and the repair would only render twice.
            var outcome = await repair(new RepairRequest(
                jobId, null, RepairKind.CheckFindings, job.RepoPath, branch, delivery.OriginalPrompt, delivery.DefaultWorker, "",
                [], render.Problems, [], null, BaseCommit: job.BaseCommit), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!IntegrationRepair.Succeeded(outcome) || string.Equals(outcome.Commit, commit, StringComparison.OrdinalIgnoreCase))
                return Failed(outcome.LastOutput.Count > 0 ? outcome.LastOutput : render.Problems, outcome.Cause);

            var repaired = outcome.Commit!;
            var again = await RenderAsync(jobId, job, repaired, ct).ConfigureAwait(false);
            if (again.Cancelled)
                return Cancelled();
            return again.Problems is null ? Accepted(jobId, repaired) : Failed(again.Problems);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled();
        }
    }

    private async Task<Render> RenderAsync(string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        var run = await pipeline.RunAsync(jobId, job, FinalStage, commit, ct).ConfigureAwait(false);
        if (run.Cancelled || ct.IsCancellationRequested)
            return new Render(true, null);

        if (!run.Passed)
        {
            var failed = run.Stages.Last(s => !s.Passed);
            var blocking = Blocking(failed.Findings);
            return new Render(false, blocking.Count > 0 ? CheckFindings.Format(blocking) : failed.OutputTail);
        }

        var media = Blocking(await InspectAsync(jobId, job, commit, run, ct).ConfigureAwait(false));
        return new Render(false, media.Count > 0 ? CheckFindings.Format(media) : null);
    }

    /// <summary>Inspects the final videos of the run against the timeline of the commit, and writes what it found.</summary>
    private async Task<IReadOnlyList<CheckFinding>> InspectAsync(string jobId, JobCreated job, string commit, CheckRun run,
        CancellationToken ct)
    {
        var collected = run.Stages.SelectMany(s => s.Artifacts ?? []).ToHashSet(StringComparer.Ordinal);
        var videos = (await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false))
            .Where(e => e.Type == JobEventTypes.ArtifactStored)
            .Select(e => e.GetPayload<ArtifactStored>())
            .Where(a => collected.Contains(a.Id) && a.Role == ArtifactRoles.Final && a.Mime is "video/mp4" or "video/webm")
            .ToList();
        if (videos.Count == 0 || await ExpectationAsync(job, commit, ct).ConfigureAwait(false) is not { } expected)
            return [];

        var clock = Stopwatch.StartNew();
        var findings = new List<CheckFinding>();
        var inspected = new List<string>();
        foreach (var video in videos)
        {
            if (artifacts.PathOf(video.Sha256) is not { } path)
                continue;
            var found = await probe.InspectAsync(path, expected, ct).ConfigureAwait(false);
            findings.AddRange(found.Select(f => f with { File = video.Name }));
            inspected.Add(video.Id);
        }

        ct.ThrowIfCancellationRequested();
        var passed = Blocking(findings).Count == 0;
        await store.AppendAsync(jobId, JobEventTypes.CheckFinished,
            new CheckFinished(MediaStage, passed, passed ? 0 : 1, false, clock.ElapsedMilliseconds, findings, [], inspected),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return findings;
    }

    /// <summary>What the timeline of the commit promises; null when there is no readable one to compare with.</summary>
    private async Task<MediaExpectation?> ExpectationAsync(JobCreated job, string commit, CancellationToken ct)
    {
        if (await runner.ReadFileAsync(job.RepoPath, commit, "timeline.json", ct).ConfigureAwait(false) is not { } json)
            return null;
        try
        {
            var timeline = TimelineFile.Parse(json);
            return new MediaExpectation(timeline.DurationSeconds, timeline.Width, timeline.Height, timeline.Fps, HasNarration: false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private CheckStepResult Accepted(string jobId, string commit)
    {
        _rendered[jobId] = commit;
        return new CheckStepResult(commit, false, null, []);
    }

    private static CheckStepResult Failed(IReadOnlyList<string> lastOutput, string? cause = null) =>
        new(null, false, "the final render failed and could not be repaired", lastOutput, Cause: cause);

    private static CheckStepResult Cancelled() => new(null, true, null, []);

    private static List<CheckFinding> Blocking(IEnumerable<CheckFinding> findings) =>
        findings.Where(f => f.Severity == "blocking").ToList();

    /// <summary>One render of a commit: <paramref name="Problems"/> is null when it is good.</summary>
    private sealed record Render(bool Cancelled, IReadOnlyList<string>? Problems);
}
