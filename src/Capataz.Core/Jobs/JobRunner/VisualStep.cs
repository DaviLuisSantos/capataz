using System.Globalization;
using Capataz.Core.Artifacts;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Looks at the stills of the accepted round, sending what the review blocks to a repair and looking again at what it left.
/// A delivery that could not be looked at, or that is still blocked after the last repair, is accepted as unverified. Kinds without a visual rubric are left alone.
/// </summary>
public sealed class VisualStep(IVisualCritic critic, CheckStep checks, IKindRegistry kinds, ContactSheet sheet, ArtifactStore artifacts,
    IStageRunner runner, IEventStore store, Func<RepairRequest, CancellationToken, Task<RepairOutcome>> repair, IOptions<CapatazOptions> options,
    Func<JobCreated, CancellationToken, Task<IReadOnlyList<WorkspaceAttachment>>> attachments)
{
    /// <summary>A model's taste can keep moving: past this, a person decides.</summary>
    private const int MaxRepairs = 2;

    private const int MaxReferences = 3;
    private const long MaxReferenceBytes = 5 * 1024 * 1024;

    private const string StillsStage = "stills";
    private const string PagesStage = "pages";
    private const string PageReason = "page";
    private const string GeometryStage = "geometry";
    private const string VisualStage = "visual";
    private const string ContractFile = "DESIGN.md";
    private const string SheetFile = "contact-sheet.png";

    public async Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, CheckStepResult accepted, CancellationToken ct)
    {
        if (accepted.Commit is not { } commit || Rubric(delivery.Job) is not { } rubric)
            return accepted;

        try
        {
            for (var repairs = 0; ; repairs++)
            {
                var blocking = await LookAsync(delivery, commit, rubric, accepted.Stages ?? [], ct).ConfigureAwait(false);
                if (blocking.Count == 0 || (repairs > 0 && repairs >= Math.Min(MaxRepairs, options.Value.Checks.MaxRepairRounds)))
                    return accepted;
                accepted = await RepairAsync(delivery, branch, commit, blocking, ct).ConfigureAwait(false);
                if (accepted.Commit is not { } repaired)
                    return accepted;
                commit = repaired;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new CheckStepResult(null, true, null, []);
        }
    }

    private string? Rubric(JobCreated job)
    {
        var name = JobKinds.Normalize(job.Kind);
        if (name == JobKinds.Code)
            return null;

        KindDefinition kind;
        try
        {
            kind = kinds.Resolve(name, RepoConfig.Load(job.RepoPath));
        }
        catch (InvalidDataException)
        {
            kind = kinds.Resolve(name, null);
        }

        return string.IsNullOrWhiteSpace(kind.VisualRubric) ? null : kind.VisualRubric;
    }

    /// <summary>Reviews once, writing the <c>visual.*</c> events; returns the blocking findings.</summary>
    private async Task<IReadOnlyList<string>> LookAsync(JobDelivery delivery, string commit, string rubric,
        IReadOnlyList<CheckFinished> stages, CancellationToken ct)
    {
        var jobId = delivery.JobId;
        if (critic.Choose() is not { } chosen)
        {
            await FinishAsync(jobId, Skipped(options.Value.VisualCritic.Enabled
                ? "no available provider takes images"
                : "the visual critic is disabled")).ConfigureAwait(false);
            return [];
        }

        await store.AppendAsync(jobId, JobEventTypes.VisualStarted, new VisualStarted(chosen.Provider, chosen.Model, commit),
            new EventScope(jobId, null), ct).ConfigureAwait(false);

        VisualFinished finished;
        try
        {
            finished = await ReviewAsync(delivery, commit, rubric, stages, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            await FinishAsync(jobId, new VisualFinished(null, "cancelled")).ConfigureAwait(false);
            throw new OperationCanceledException(ct);
        }
        catch (Exception e)
        {
            finished = Skipped($"the visual review failed: {e.Message}");
        }

        await FinishAsync(jobId, finished).ConfigureAwait(false);
        return finished.Review?.Findings.Where(f => f.Severity == "blocking").Select(Format).ToList() ?? [];
    }

    private async Task<VisualFinished> ReviewAsync(JobDelivery delivery, string commit, string rubric,
        IReadOnlyList<CheckFinished> stages, CancellationToken ct)
    {
        var (jobId, job) = (delivery.JobId, delivery.Job);
        var stills = await StillsAsync(jobId, stages, ct).ConfigureAwait(false);
        if (stills.Count == 0)
            return Skipped("no stills to review");

        var frames = Pick(stills, Math.Max(1, options.Value.Checks.ContactSheetFrames));
        var folder = Path.Combine(Path.GetTempPath(), "capataz-visual-" + Guid.NewGuid().ToString("N"));
        try
        {
            var output = Path.Combine(folder, SheetFile);
            var images = frames.Select((frame, i) => (frame.Path, Label(frame.Sample, i))).ToList();
            var columns = (int)Math.Ceiling(Math.Sqrt(frames.Count));
            var built = await sheet.BuildAsync(images, output, columns, options.Value.VisualCritic.MaxImagePx, ct).ConfigureAwait(false);
            if (!built || !File.Exists(output))
                return Skipped("the contact sheet could not be built");

            var stored = await artifacts.StoreAsync(jobId, output, $"{VisualStage}/{SheetFile}", ArtifactRoles.Preview, null,
                VisualStage, null, ct).ConfigureAwait(false);
            var contract = await runner.ReadFileAsync(job.RepoPath, commit, ContractFile, ct).ConfigureAwait(false);
            var references = (await attachments(job, ct).ConfigureAwait(false))
                .Where(a => a.IsImage && new FileInfo(a.Path).Length <= MaxReferenceBytes).Take(MaxReferences).Select(a => a.Path).ToList();
            var verdict = await critic.ReviewAsync(
                new VisualRequest(delivery.OriginalPrompt, contract, rubric, output, frames.Select(f => f.Sample).ToList(),
                    references.Count > 0 ? references : null), ct)
                .ConfigureAwait(false);

            if (verdict.Review is not { } review)
                return Skipped(verdict.Skipped ?? "the visual critic gave no review", stored?.Id);

            // The approval of a model alone verifies nothing: the geometry has to have been checked too.
            var measured = stages.Any(s => s.Stage == GeometryStage && s.Passed);
            var blocked = review.Findings.Any(f => f.Severity == "blocking");
            return new VisualFinished(review, null, !measured || blocked, stored?.Id);
        }
        finally
        {
            Delete(folder);
        }
    }

    /// <summary>The images the accepted round kept; one without meta comes with an empty scene.</summary>
    private async Task<IReadOnlyList<VisualFrame>> StillsAsync(string jobId, IReadOnlyList<CheckFinished> stages, CancellationToken ct)
    {
        // The pages of a document come in order and carry no time.
        var pages = stages.FirstOrDefault(s => s.Stage == PagesStage)?.Artifacts ?? [];
        var ids = stages.Where(s => s.Stage is StillsStage or PagesStage).SelectMany(s => s.Artifacts ?? []).ToList();
        if (ids.Count == 0)
            return [];

        var stored = (await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false))
            .Where(e => e.Type == JobEventTypes.ArtifactStored)
            .Select(e => e.GetPayload<ArtifactStored>())
            .ToDictionary(a => a.Id, StringComparer.Ordinal);

        var stills = new List<VisualFrame>();
        foreach (var id in ids)
        {
            if (stored.TryGetValue(id, out var artifact) && artifact.Mime.StartsWith("image/", StringComparison.Ordinal)
                && artifacts.PathOf(artifact.Sha256) is { } path)
                stills.Add(new VisualFrame(path, PageSample(pages, id) ?? Sample(artifact.Meta)));
        }

        return stills;
    }

    private static FrameSample? PageSample(IReadOnlyList<string> pages, string id)
    {
        var index = pages.ToList().IndexOf(id);
        return index < 0 ? null : new FrameSample(index, 0, $"p{index + 1}", PageReason);
    }

    private static FrameSample Sample(IReadOnlyDictionary<string, string>? meta) =>
        meta is not null
        && meta.TryGetValue("frame", out var f) && int.TryParse(f, NumberStyles.Integer, CultureInfo.InvariantCulture, out var frame)
        && meta.TryGetValue("seconds", out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && meta.TryGetValue("scene", out var scene)
            ? new FrameSample(frame, seconds, scene, meta.GetValueOrDefault("reason", ""))
            : new FrameSample(0, 0, "", "");

    /// <summary>One still per scene while they fit, then cuts; the ones without a scene fill what is left.</summary>
    private static List<VisualFrame> Pick(IReadOnlyList<VisualFrame> stills, int count)
    {
        var known = stills.Where(s => s.Sample.SceneId.Length > 0).OrderBy(s => s.Sample.Frame).ToList();
        var picked = FramePlan.Sheet(known.Select(s => s.Sample).ToList(), count)
            .Select(sample => known.First(s => s.Sample == sample))
            .ToList();

        var unknown = stills.Where(s => s.Sample.SceneId.Length == 0).ToList();
        var room = Math.Min(count - picked.Count, unknown.Count);
        picked.AddRange(Enumerable.Range(0, room).Select(i => unknown[(int)((i + 0.5) * unknown.Count / room)]));
        return picked;
    }

    private static string Label(FrameSample sample, int index) =>
        sample.Reason == PageReason ? sample.SceneId
        : sample.SceneId.Length > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{sample.SceneId} · {sample.Seconds:0.###}s")
            : $"#{index + 1}";

    private async Task<CheckStepResult> RepairAsync(JobDelivery delivery, string branch, string commit,
        IReadOnlyList<string> findings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (options.Value.Checks.MaxRepairRounds <= 0)
            return Failed(findings);

        var job = delivery.Job;
        var outcome = await repair(new RepairRequest(
            delivery.JobId, null, RepairKind.VisualFeedback, job.RepoPath, branch, delivery.OriginalPrompt, delivery.DefaultWorker,
            job.TestCommand ?? "", [], findings, [], null, BaseCommit: job.BaseCommit), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!IntegrationRepair.Succeeded(outcome) || string.Equals(outcome.Commit, commit, StringComparison.OrdinalIgnoreCase))
            return Failed(findings);

        // The checks decide on the repaired commit before the critic looks at it.
        return await checks.RunAsync(delivery, branch, outcome.Commit!, ct).ConfigureAwait(false);
    }

    private Task FinishAsync(string jobId, VisualFinished finished) =>
        store.AppendAsync(jobId, JobEventTypes.VisualFinished, finished, new EventScope(jobId, null), CancellationToken.None);

    private static VisualFinished Skipped(string reason, string? sheetId = null) => new(null, reason, true, sheetId);

    private static CheckStepResult Failed(IReadOnlyList<string> findings) =>
        new(null, false, "visual review findings could not be repaired", findings);

    private static string Format(CriticFinding finding)
    {
        var where = finding.Scene ?? "";
        if (finding.TimeSeconds is { } time)
            where += string.Create(CultureInfo.InvariantCulture, $" @ {time:0.###}s");
        where = where.Trim();
        return $"[{finding.File}] {(where.Length > 0 ? where + ": " : "")}{finding.Message}";
    }

    private static void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover in the temp folder does not change the result.
        }
    }
}
