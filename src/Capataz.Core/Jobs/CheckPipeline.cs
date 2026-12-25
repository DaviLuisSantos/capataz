using System.Globalization;
using Capataz.Core.Artifacts;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Runs the verification stages a job's kind asks for on a commit, writing the <c>check.*</c> events.</summary>
public sealed class CheckPipeline(IKindRegistry kinds, IStageSource source, IStageRunner runner, ArtifactCollector collector,
    IEventStore store, FactualAuditStep facts, BrowserCheckStep browser, IOptions<CapatazOptions> options)
{
    private readonly OutputsCheckStep _outputs = new(runner, collector, facts.RequestAsync);

    /// <summary>
    /// Runs the stages of <paramref name="when"/> in order, stopping at the first blocking one that fails. A cancelled run
    /// writes nothing more.
    /// </summary>
    public async Task<CheckRun> RunAsync(string jobId, JobCreated job, string when, string commit, CancellationToken ct)
    {
        var finished = new List<CheckFinished>();
        var passed = true;
        try
        {
            var scope = new EventScope(jobId, null);
            foreach (var stage in await StagesAsync(job, when, commit, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                await store.AppendAsync(jobId, JobEventTypes.CheckStarted, new CheckStarted(stage.Id, stage.Command, commit), scope, ct)
                    .ConfigureAwait(false);

                if (stage.Parse is CheckStage.FactsParse or CheckStage.OutputsParse)
                {
                    var audit = stage.Parse == CheckStage.FactsParse
                        ? await facts.RunAsync(jobId, job, stage, commit, Kind(job).Kind, ct).ConfigureAwait(false)
                        : await _outputs.RunAsync(jobId, job, stage, commit, Kind(job).Kind, ct).ConfigureAwait(false);
                    await store.AppendAsync(jobId, JobEventTypes.CheckFinished, audit, scope, CancellationToken.None).ConfigureAwait(false);
                    finished.Add(audit);
                    // An audit that could not run did not pass, and is no reason to refuse the delivery.
                    if (audit.Findings.Any(f => f.Severity == "blocking"))
                    {
                        passed = false;
                        break;
                    }
                    continue;
                }

                if (stage.Parse == CheckStage.BrowserParse)
                {
                    if (await browser.RunAsync(jobId, job, stage, commit, ct).ConfigureAwait(false) is not { } looked)
                        return new CheckRun(false, true, finished);
                    await store.AppendAsync(jobId, JobEventTypes.CheckFinished, looked, scope, CancellationToken.None).ConfigureAwait(false);
                    finished.Add(looked);
                    if (!looked.Passed)
                    {
                        passed = false;
                        break;
                    }
                    continue;
                }

                var artifacts = new List<string>();
                var timeout = TimeSpan.FromSeconds(stage.TimeoutSeconds ?? options.Value.Checks.StageTimeoutSeconds);
                var run = await runner.RunAsync(job.RepoPath, commit, stage, timeout, Collection(jobId, stage, artifacts), ct)
                    .ConfigureAwait(false);
                if (run.Cancelled || ct.IsCancellationRequested)
                    return new CheckRun(false, true, finished);

                var (findings, ran) = await FindingsAsync(jobId, job, stage, commit, run, ct).ConfigureAwait(false);
                var check = new CheckFinished(stage.Id, ran && findings.All(f => f.Severity != "blocking"), run.ExitCode,
                    run.TimedOut, (long)run.Duration.TotalMilliseconds, findings, run.OutputTail,
                    artifacts.Count > 0 ? artifacts : null);
                await store.AppendAsync(jobId, JobEventTypes.CheckFinished, check, scope, CancellationToken.None).ConfigureAwait(false);
                finished.Add(check);

                if (!check.Passed && stage.Blocking)
                {
                    passed = false;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new CheckRun(false, true, finished);
        }

        return new CheckRun(passed, false, finished);
    }

    /// <summary>
    /// The stages of <paramref name="when"/> for the job at a commit; a code job has none, unless it is checked in a browser.
    /// </summary>
    public async Task<IReadOnlyList<CheckStage>> StagesAsync(JobCreated job, string when, string commit, CancellationToken ct)
    {
        var code = JobKinds.Normalize(job.Kind) == JobKinds.Code;
        if (code && !options.Value.BrowserChecks.Enabled)
            return [];

        var (repo, kind) = Kind(job);
        if (code && !KindStageSource.ChecksInBrowser(options.Value, repo))
            return [];

        var stages = await source.StagesAsync(kind, repo,
            (path, token) => runner.ReadFileAsync(job.RepoPath, commit, path, token), ct,
            token => runner.ListFilesAsync(job.RepoPath, commit, token)).ConfigureAwait(false);
        return stages.Where(s => s.When == when).ToList();
    }

    private (RepoConfig? Repo, KindDefinition Kind) Kind(JobCreated job)
    {
        var name = JobKinds.Normalize(job.Kind);
        try
        {
            var repo = RepoConfig.Load(job.RepoPath);
            return (repo, kinds.Resolve(name, repo));
        }
        catch (InvalidDataException)
        {
            return (null, kinds.Resolve(name, null));
        }
    }

    /// <summary>Keeps the files the stage asks for while its worktree still exists; null when it asks for none.</summary>
    private Func<string, CancellationToken, Task>? Collection(string jobId, CheckStage stage, List<string> artifacts)
    {
        if (stage.Collect is not { Count: > 0 } globs)
            return null;

        var role = stage.When == "final" ? ArtifactRoles.Final : ArtifactRoles.Preview;
        var outputs = globs.Select(glob => new OutputSpec(glob, role)).ToList();
        return async (worktree, token) =>
        {
            var meta = stage.Frames is { } frames ? FrameMeta(frames, collector.List(worktree, outputs)) : null;
            var stored = await collector.CollectAsync(jobId, worktree, outputs, null, stage.Id, token, meta).ConfigureAwait(false);
            artifacts.AddRange(stored.Select(a => a.Id));
        };
    }

    /// <summary>What is stored with each still: which frame and scene it shows, and the composition's size.</summary>
    private static Func<string, IReadOnlyDictionary<string, string>?> FrameMeta(StageFrames frames, IReadOnlyList<string> names)
    {
        var map = FrameNames.Map(names, frames.Samples);
        return name => map.TryGetValue(name, out var sample) ? Meta(sample) : null;

        IReadOnlyDictionary<string, string> Meta(FrameSample sample)
        {
            var meta = new Dictionary<string, string>
            {
                ["frame"] = sample.Frame.ToString(CultureInfo.InvariantCulture),
                ["seconds"] = sample.Seconds.ToString("0.###", CultureInfo.InvariantCulture),
                ["scene"] = sample.SceneId,
                ["reason"] = sample.Reason,
                ["width"] = frames.Width.ToString(CultureInfo.InvariantCulture),
                ["height"] = frames.Height.ToString(CultureInfo.InvariantCulture),
            };
            if (sample.FromCut is { } fromCut)
                meta["fromCut"] = fromCut.ToString("0.###", CultureInfo.InvariantCulture);
            return meta;
        }
    }

    private async Task<(IReadOnlyList<CheckFinding> Findings, bool Passed)> FindingsAsync(string jobId, JobCreated job, CheckStage stage, string commit, StageRun run,
        CancellationToken ct)
    {
        if (stage.Parse == "findings-json")
            return (CheckFindings.Parse(run.StdOut, stage.PromoteWarnings), run.Passed);

        if (stage.Parse == CheckStage.HyperFramesParse)
            return await CheckFindings.ParseHyperFramesAsync(run.StdOut, stage.PromoteWarnings,
                path => runner.ReadFileAsync(job.RepoPath, commit, path, ct), run.Passed, run.TimedOut, await ContractPreparer.SpokeAsync(store, jobId, ct).ConfigureAwait(false)).ConfigureAwait(false);

        if (stage.Parse == CheckStage.TypstParse)
        {
            var files = await runner.ListFilesAsync(job.RepoPath, commit, ct).ConfigureAwait(false);
            if (CheckFindings.ParseTypst(run.StdOut, files, run.Passed, run.TimedOut) is { } found)
                return (found, run.Passed);
        }

        return (run.Passed ? [] : [new CheckFinding("blocking", "exit", string.Join('\n', run.OutputTail))], run.Passed);
    }
}
