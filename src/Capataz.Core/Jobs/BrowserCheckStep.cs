using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Capataz.Core.Artifacts;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Verification;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Runs the browser stage of a commit: its preview, opened from a clean worktree, with the screenshots kept as artifacts and
/// a warning for each thing that went wrong. It never fails a delivery.
/// </summary>
public sealed class BrowserCheckStep(BrowserCheckRunner browser, IStageRunner runner, ArtifactStore artifacts, ContactSheet sheet,
    IVisualCritic critic, IOptions<CapatazOptions> options)
{
    private const string Rubric = """
        - layout: nothing overlaps, is clipped or is pushed outside the window.
        - legibility: every text can be read, with enough contrast against what is behind it.
        - content: the page is rendered: not blank, not unstyled, not showing an error.
        - consistency: spacing, alignment and sizes look intentional.
        """;

    private static readonly Regex UsesNode = new(@"\b(npm|npx|pnpm|yarn|node)\b", RegexOptions.IgnoreCase);
    private static readonly Regex Installs = new(@"\b(npm\s+(ci|install|i)|pnpm\s+(install|i)|yarn\s+install)(?![\w-])", RegexOptions.IgnoreCase);

    /// <summary>Null when the run was cancelled.</summary>
    public async Task<CheckFinished?> RunAsync(string jobId, JobCreated job, CheckStage stage, string commit, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var folder = Path.Combine(Path.GetTempPath(), "capataz-shots-" + Guid.NewGuid().ToString("N"));
        var findings = new List<CheckFinding>();
        var stored = new List<string>();
        StageRun? run = null;
        try
        {
            // From the base repository, never the worktree: the workers can edit the copy that is there.
            var repo = RepoConfig.Load(job.RepoPath);
            if (repo?.PreviewCommand is not { Length: > 0 } command || repo.PreviewUrl is not { Length: > 0 } url)
                return Finished([Warning("setup", ".capataz.json has no previewCommand and previewUrl")]);

            Directory.CreateDirectory(folder);
            BrowserReport? report = null;
            var timeout = TimeSpan.FromSeconds(stage.TimeoutSeconds ?? options.Value.Checks.StageTimeoutSeconds);
            run = await runner.RunAsync(job.RepoPath, commit, stage with { Command = Neutral(command), Parse = "exit" }, timeout,
                async (worktree, token) => report = await browser.RunAsync(worktree, command, url, repo.VisualChecks, folder, token)
                    .ConfigureAwait(false), ct).ConfigureAwait(false);
            if (run.Cancelled || ct.IsCancellationRequested)
                return null;

            if (report is null)
            {
                findings.Add(Warning("setup", string.Join('\n', run.OutputTail.Prepend("the preview was not opened: the worktree could not be prepared"))));
                return Finished(findings);
            }

            if (report.Failure is { } failure)
                findings.Add(Warning("setup", failure));

            var shots = new List<(string Path, string Label)>();
            foreach (var page in report.Pages)
            {
                var name = string.IsNullOrWhiteSpace(page.Check.Name) ? page.Check.Path : page.Check.Name;
                findings.AddRange(page.Problems.Select(p => Warning(p.Kind, $"{name}: {p.Message}")));
                if (page.Screenshot is not { } file)
                    continue;

                shots.Add((file, name));
                var meta = new Dictionary<string, string>
                {
                    ["page"] = page.Check.Path,
                    ["width"] = page.Check.Width.ToString(CultureInfo.InvariantCulture),
                    ["height"] = page.Check.Height.ToString(CultureInfo.InvariantCulture),
                };
                var artifact = await artifacts.StoreAsync(jobId, file, $"{stage.Id}/{Path.GetFileName(file)}", ArtifactRoles.Preview,
                    null, stage.Id, meta, ct).ConfigureAwait(false);
                if (artifact is not null)
                    stored.Add(artifact.Id);
            }

            await ReviewAsync(job, shots, folder, findings, ct).ConfigureAwait(false);
            return Finished(findings);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            findings.Add(Warning("setup", $"the browser check could not run: {ex.Message}"));
            return Finished(findings);
        }
        finally
        {
            Delete(folder);
        }

        CheckFinished Finished(IReadOnlyList<CheckFinding> found) => new(stage.Id, true, run?.ExitCode ?? 0, run?.TimedOut ?? false,
            watch.ElapsedMilliseconds, found, [], stored.Count > 0 ? stored : null);
    }

    private async Task ReviewAsync(JobCreated job, IReadOnlyList<(string Path, string Label)> shots, string folder,
        List<CheckFinding> findings, CancellationToken ct)
    {
        if (!options.Value.BrowserChecks.VisualCritic || shots.Count == 0 || critic.Choose() is null)
            return;

        var output = Path.Combine(folder, "contact-sheet.png");
        var columns = (int)Math.Ceiling(Math.Sqrt(shots.Count));
        var built = await sheet.BuildAsync(shots, output, columns, options.Value.VisualCritic.MaxImagePx, ct).ConfigureAwait(false);
        if (!built || !File.Exists(output))
        {
            findings.Add(Warning("visual", "the screenshots were not reviewed: the contact sheet could not be built"));
            return;
        }

        var frames = shots.Select((shot, i) => new FrameSample(i, 0, shot.Label, "page")).ToList();
        var verdict = await critic.ReviewAsync(new VisualRequest(job.Prompt, null, Rubric, output, frames), ct).ConfigureAwait(false);
        if (verdict.Review is not { } review)
        {
            findings.Add(Warning("visual", $"the screenshots were not reviewed: {verdict.Skipped ?? "the visual critic gave no review"}"));
            return;
        }

        findings.AddRange(review.Findings.Select(f => Warning("visual", f.Scene is { Length: > 0 } page ? $"{page}: {f.Message}" : f.Message)));
    }

    // The dependencies are installed only for a command that names Node, and a preview that installs by itself needs none.
    private static string Neutral(string preview) =>
        UsesNode.IsMatch(preview) && !Installs.IsMatch(preview) ? "echo node" : "echo preview";

    private static CheckFinding Warning(string kind, string message) => new("warning", $"browser_{kind}", message);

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
