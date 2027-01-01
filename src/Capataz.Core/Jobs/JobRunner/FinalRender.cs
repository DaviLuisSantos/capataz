using System.Collections.Concurrent;
using System.Diagnostics;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Runs the final stages on the accepted commit and inspects the videos they made, repairing once. The repaired commit must also
/// pass the job's test command; one that renders worse than the accepted commit is taken off the branch.
/// </summary>
public sealed class FinalRender(CheckPipeline pipeline, MediaProbe probe, ArtifactStore artifacts, IStageRunner runner, IEventStore store,
    BranchRepairs repairs, RepairUndo undo, IOptions<CapatazOptions> options)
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

        var repairing = false;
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
            var request = new RepairRequest(
                jobId, null, RepairKind.CheckFindings, job.RepoPath, branch, delivery.OriginalPrompt, delivery.DefaultWorker, "",
                [], render.Problems, [], null, BaseCommit: job.BaseCommit);
            var mark = await undo.MarkAsync(jobId, ct).ConfigureAwait(false);
            repairing = true;
            var outcome = await repairs.Repair(request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!IntegrationRepair.Succeeded(outcome) || string.Equals(outcome.Commit, commit, StringComparison.OrdinalIgnoreCase))
            {
                await repairs.RollBack(job.RepoPath, branch, commit, null).ConfigureAwait(false);
                return Failed(outcome.LastOutput.Count > 0 ? outcome.LastOutput : render.Problems, outcome.Cause);
            }

            var repaired = outcome.Commit!;
            var again = await RenderAsync(jobId, job, repaired, ct).ConfigureAwait(false);
            if (again.Cancelled)
                return await UndoneAsync().ConfigureAwait(false);
            if (again.Problems is not null)
            {
                if (CheckScore.Of(again.Run).CompareTo(CheckScore.Of(render.Run)) < 0
                    && await repairs.RollBack(job.RepoPath, branch, commit, repaired).ConfigureAwait(false))
                {
                    await undo.RestoreAsync(jobId, mark, commit, render.Run.Stages).ConfigureAwait(false);
                    return Failed(render.Problems);
                }
                return Failed(again.Problems);
            }

            var test = await repairs.Test(delivery, RepairedCommit.Of(job, request, outcome), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (test is { Cancelled: true })
                return await UndoneAsync().ConfigureAwait(false);
            // The only repair of this step is spent.
            return test is { Passed: false }
                ? new CheckStepResult(null, false, CheckStep.TestsFailed, test.OutputTail)
                : Accepted(jobId, repaired);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await UndoneAsync().ConfigureAwait(false);
        }

        // A repair cut short was not judged: the branch goes back to the accepted commit.
        async Task<CheckStepResult> UndoneAsync()
        {
            if (repairing)
                await repairs.RollBack(job.RepoPath, branch, commit, null).ConfigureAwait(false);
            return Cancelled();
        }
    }

    private async Task<Render> RenderAsync(string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        var run = await pipeline.RunAsync(jobId, job, FinalStage, commit, ct).ConfigureAwait(false);
        if (run.Cancelled || ct.IsCancellationRequested)
            return new Render(true, null, run);

        if (!run.Passed)
        {
            var failed = run.Stages.Last(s => !s.Passed);
            var blocking = Blocking(failed.Findings);
            return new Render(false, blocking.Count > 0 ? CheckFindings.Format(blocking) : failed.OutputTail, run);
        }

        if (await InspectAsync(jobId, job, commit, run, ct).ConfigureAwait(false) is not { } media)
            return new Render(false, null, run);
        return new Render(false, media.Passed ? null : CheckFindings.Format(Blocking(media.Findings)),
            new CheckRun(media.Passed, false, [.. run.Stages, media]));
    }

    /// <summary>Inspects the final videos of the run against the timeline of the commit, and writes what it found; null when there was nothing to compare.</summary>
    private async Task<CheckFinished?> InspectAsync(string jobId, JobCreated job, string commit, CheckRun run,
        CancellationToken ct)
    {
        var collected = run.Stages.SelectMany(s => s.Artifacts ?? []).ToHashSet(StringComparer.Ordinal);
        var videos = (await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false))
            .Where(e => e.Type == JobEventTypes.ArtifactStored)
            .Select(e => e.GetPayload<ArtifactStored>())
            .Where(a => collected.Contains(a.Id) && a.Role == ArtifactRoles.Final && a.Mime is "video/mp4" or "video/webm")
            .ToList();
        if (videos.Count == 0 || await ExpectationAsync(jobId, job, commit, ct).ConfigureAwait(false) is not { } expected)
            return null;

        var clock = Stopwatch.StartNew();
        var findings = new List<CheckFinding>();
        var inspected = new List<string>();
        foreach (var video in videos)
        {
            if (artifacts.PathOf(video.Sha256) is not { } path)
                continue;
            var found = await probe.InspectAsync(path, expected, ct).ConfigureAwait(false);
            var kept = video;
            if (found.Any(f => f.Rule == MediaProbe.LoudnessRule) && !found.Any(f => f.Severity == "blocking")
                && await LevelAsync(jobId, video, path, ct).ConfigureAwait(false) is { } leveled)
                (kept, found) = (leveled, await probe.InspectAsync(artifacts.PathOf(leveled.Sha256)!, expected, ct).ConfigureAwait(false));
            findings.AddRange(found.Select(f => f with { File = kept.Name }));
            inspected.Add(kept.Id);
        }

        ct.ThrowIfCancellationRequested();
        var passed = Blocking(findings).Count == 0;
        var check = new CheckFinished(MediaStage, passed, passed ? 0 : 1, false, clock.ElapsedMilliseconds, findings, [], inspected);
        await store.AppendAsync(jobId, JobEventTypes.CheckFinished, check,
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return check;
    }

    /// <summary>
    /// Keeps the video again, as its next version, with the sound at the expected loudness: it takes a gain, not a model. Null when it
    /// could not be done, and the video stays as it was rendered.
    /// </summary>
    private async Task<ArtifactStored?> LevelAsync(string jobId, ArtifactStored video, string path, CancellationToken ct)
    {
        var output = Path.Combine(Path.GetTempPath(), $"capataz-level-{Guid.NewGuid():N}{Path.GetExtension(video.Name)}");
        try
        {
            return await probe.LevelAsync(path, output, ct).ConfigureAwait(false)
                ? await artifacts.StoreAsync(jobId, output, video.Name, video.Role, null, MediaStage, video.Meta, ct).ConfigureAwait(false)
                : null;
        }
        finally
        {
            File.Delete(output);
        }
    }

    /// <summary>What the timeline of the commit promises; null when there is no readable one to compare with.</summary>
    private async Task<MediaExpectation?> ExpectationAsync(string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        if (await runner.ReadFileAsync(job.RepoPath, commit, "timeline.json", ct).ConfigureAwait(false) is not { } json)
            return null;
        try
        {
            var timeline = TimelineFile.Parse(json);
            return new MediaExpectation(timeline.DurationSeconds, timeline.Width, timeline.Height, timeline.Fps,
                await ContractPreparer.SpokeAsync(store, jobId, ct).ConfigureAwait(false));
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

    /// <summary>One render of a commit: <paramref name="Problems"/> is null when it is good. <paramref name="Run"/> includes the media check.</summary>
    private sealed record Render(bool Cancelled, IReadOnlyList<string>? Problems, CheckRun Run);
}
