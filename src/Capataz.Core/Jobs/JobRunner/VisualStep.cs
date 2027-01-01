using System.Globalization;
using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Has the stills of the accepted round looked at, for the kinds with a visual rubric.</summary>
public sealed class VisualStep(IVisualCritic critic, CheckStep checks, IKindRegistry kinds, ContactSheet sheet, ArtifactStore artifacts,
    IStageRunner runner, IEventStore store, IOptions<CapatazOptions> options,
    Func<JobCreated, CancellationToken, Task<IReadOnlyList<WorkspaceAttachment>>> attachments)
    : ReviewStep<VisualStarted, VisualFinished>(checks, kinds, store, options)
{
    private const int MaxReferences = 3;
    private const long MaxReferenceBytes = 5 * 1024 * 1024;

    private const string StillsStage = "stills";
    private const string PagesStage = "pages";
    private const string PageReason = "page";
    private const string GeometryStage = "geometry";
    private const string VisualStage = "visual";
    private const string ContractFile = "DESIGN.md";
    private const string SheetFile = "contact-sheet";

    // In one shot of a second a film can go wrong: it gets a second sheet, which keeps the frames of the first as large as they are.
    private const int FilmSheets = 2;

    protected override RepairKind Repair => RepairKind.VisualFeedback;

    protected override string FailureDetail => "visual review findings could not be repaired";

    protected override string ReviewName => "visual review";

    protected override (string Started, string Finished) EventNames => (JobEventTypes.VisualStarted, JobEventTypes.VisualFinished);

    protected override string NobodyReason => options.Value.VisualCritic.Enabled
        ? "no available provider takes images"
        : "the visual critic is disabled";

    protected override string? RubricOf(KindDefinition kind) => kind.VisualRubric;

    protected override (string Provider, string? Model)? Choose() => critic.Choose();

    protected override VisualStarted Started(string provider, string? model, string commit) => new(provider, model, commit);

    protected override VisualFinished Skipped(string commit, string reason) => NotSeen(reason);

    protected override VisualFinished Cancelled(string commit) => new(null, "cancelled");

    protected override CriticReview? ReviewOf(VisualFinished finished) => finished.Review;

    protected override VisualFinished Restated(VisualFinished finished) =>
        finished with { Review = finished.Review is { } review ? review with { DurationMs = 0, Tokens = null, CostUsd = null } : null };

    protected override async Task<VisualFinished> ReviewAsync(JobDelivery delivery, string commit, KindDefinition kind,
        IReadOnlyList<CheckFinished> stages, CancellationToken ct)
    {
        var (jobId, job) = (delivery.JobId, delivery.Job);
        var stills = await StillsAsync(jobId, stages, ct).ConfigureAwait(false);
        if (stills.Count == 0)
            return NotSeen("no stills to review");

        var perSheet = Math.Max(1, options.Value.Checks.ContactSheetFrames);
        var film = stills[0].Film;
        var frames = Pick(stills, film is null ? perSheet : perSheet * FilmSheets);
        var folder = Path.Combine(Path.GetTempPath(), "capataz-visual-" + Guid.NewGuid().ToString("N"));
        try
        {
            var images = frames.Select((frame, i) => (frame.Path, Label(frame.Sample, i))).ToList();
            var sheets = (images.Count + perSheet - 1) / perSheet;
            var outputs = new List<string>();
            string? sheetId = null;
            foreach (var part in images.Chunk((images.Count + sheets - 1) / sheets))
            {
                var name = outputs.Count == 0 ? $"{SheetFile}.png" : $"{SheetFile}-{outputs.Count + 1}.png";
                var output = Path.Combine(folder, name);
                var columns = (int)Math.Ceiling(Math.Sqrt(part.Length));
                var built = await sheet.BuildAsync(part, output, columns, options.Value.VisualCritic.MaxImagePx, ct, film).ConfigureAwait(false);
                if (!built || !File.Exists(output))
                    return NotSeen("the contact sheet could not be built", sheetId);

                var stored = await artifacts.StoreAsync(jobId, output, $"{VisualStage}/{name}", ArtifactRoles.Preview, null,
                    VisualStage, null, ct).ConfigureAwait(false);
                sheetId ??= stored?.Id;
                outputs.Add(output);
            }
            var contract = await runner.ReadFileAsync(job.RepoPath, commit, ContractFile, ct).ConfigureAwait(false);
            var attached = await attachments(job, ct).ConfigureAwait(false);
            var references = attached
                .Where(a => a.IsImage && new FileInfo(a.Path).Length <= MaxReferenceBytes).Take(MaxReferences).Select(a => a.Path).ToList();
            var verdict = await critic.ReviewAsync(
                new VisualRequest(delivery.OriginalPrompt, contract, kind.VisualRubric!, outputs[0], frames.Select(f => f.Sample).ToList(),
                    references.Count > 0 ? references : null,
                    kind.Name == JobKinds.Document ? await UnseenAsync(job, attached, ct).ConfigureAwait(false) : null,
                    Outlined: film is not null, MoreSheets: outputs.Count > 1 ? outputs[1..] : null), ct)
                .ConfigureAwait(false);

            if (verdict.Review is not { } review)
                return NotSeen(verdict.Skipped ?? "the visual critic gave no review", sheetId);

            // The approval of a model alone verifies nothing: the geometry has to have been checked too.
            var measured = stages.Any(s => s.Stage == GeometryStage && s.Passed);
            var blocked = review.Findings.Any(f => f.Severity == "blocking");
            return new VisualFinished(review, null, !measured || blocked, sheetId);
        }
        finally
        {
            Delete(folder);
        }
    }

    /// <summary>The names of what the writers could take a fact from and the critic is not shown.</summary>
    private async Task<IReadOnlyList<string>> UnseenAsync(JobCreated job, IReadOnlyList<WorkspaceAttachment> attached, CancellationToken ct)
    {
        List<string> unseen = [.. attached.Where(a => !a.IsImage).Select(a => $"the attachment {a.Name}")];
        if (!string.IsNullOrWhiteSpace(job.WorkspaceId))
            unseen.Add("the instructions and notes of the project");
        if (!string.IsNullOrWhiteSpace(job.ContinuesFrom))
            unseen.Add("the earlier conversation");
        if (options.Value.Lead.WebResearch && GeminiWebResearcher.NeedsExternalResearch(job.Prompt))
            unseen.Add("the web research made before the plan");
        var folder = TextReviewStep.Visible(await runner.ListFilesAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false));
        if (folder.Count > 0)
            unseen.Add($"the files of the folder: {TextReviewStep.Names(folder)}");
        return unseen;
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
                stills.Add(new VisualFrame(path, PageSample(pages, id) ?? Sample(artifact.Meta), Film(artifact.Meta)));
        }

        return stills;
    }

    private static FrameSample? PageSample(IReadOnlyList<string> pages, string id)
    {
        var index = pages.ToList().IndexOf(id);
        return index < 0 ? null : new FrameSample(index, 0, $"p{index + 1}", PageReason);
    }

    // Only the frames of a film are stored with the size of the composition.
    private static (int Width, int Height)? Film(IReadOnlyDictionary<string, string>? meta) =>
        meta is not null
        && int.TryParse(meta.GetValueOrDefault("width"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
        && int.TryParse(meta.GetValueOrDefault("height"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var height)
        && width > 0 && height > 0
            ? (width, height)
            : null;

    private static FrameSample Sample(IReadOnlyDictionary<string, string>? meta) =>
        meta is not null
        && meta.TryGetValue("frame", out var f) && int.TryParse(f, NumberStyles.Integer, CultureInfo.InvariantCulture, out var frame)
        && meta.TryGetValue("seconds", out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && meta.TryGetValue("scene", out var scene)
            ? new FrameSample(frame, seconds, scene, meta.GetValueOrDefault("reason", ""),
                double.TryParse(meta.GetValueOrDefault("fromCut"), NumberStyles.Float, CultureInfo.InvariantCulture, out var fromCut) ? fromCut : null)
            : new FrameSample(0, 0, "", "");

    /// <summary>One still per scene while they fit, then cuts; files without a scene count only when no still has one.</summary>
    private static List<VisualFrame> Pick(IReadOnlyList<VisualFrame> stills, int count)
    {
        var known = stills.Where(s => s.Sample.SceneId.Length > 0).OrderBy(s => s.Sample.Frame).ToList();
        var picked = FramePlan.Sheet(known.Select(s => s.Sample).ToList(), count)
            .Select(sample => known.First(s => s.Sample == sample))
            .ToList();

        if (picked.Count > 0)
            return picked;

        var room = Math.Min(count, stills.Count);
        return Enumerable.Range(0, room).Select(i => stills[(int)((i + 0.5) * stills.Count / room)]).ToList();
    }

    private static string Label(FrameSample sample, int index) =>
        sample.Reason == PageReason ? sample.SceneId
        : sample.SceneId.Length > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{sample.Seconds:0.###}s{(sample.Moment.Length > 0 ? $", {sample.Moment}" : "")} ({sample.SceneId})")
            : $"#{index + 1}";

    private static VisualFinished NotSeen(string reason, string? sheetId = null) => new(null, reason, true, sheetId);

    protected override string? PlaceOf(CriticFinding finding) => finding.Scene;

    protected override string Format(CriticFinding finding)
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
