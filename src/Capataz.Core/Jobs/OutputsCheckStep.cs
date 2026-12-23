using System.Diagnostics;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;

namespace Capataz.Core.Jobs;

/// <summary>
/// Runs <see cref="GeneralValidator"/> on the outputs a job wrote and, when they pass, keeps them as artifacts: they are in the
/// commit, so no command has to produce them again.
/// </summary>
internal sealed class OutputsCheckStep(IStageRunner runner, ArtifactCollector collector,
    Func<string, JobCreated, CancellationToken, Task<string>> readRequest)
{
    /// <param name="keepStrays">Whether what is outside the place of the outputs is delivered there: the stage does not pass, and nothing blocks.</param>
    /// <summary>A check that cannot be done does not pass, and says so in a warning; it never blocks.</summary>
    public async Task<CheckFinished> RunAsync(string jobId, JobCreated job, CheckStage stage, string commit, KindDefinition kind,
        CancellationToken ct, bool keepStrays = false)
    {
        var clock = Stopwatch.StartNew();
        var findings = new List<CheckFinding>();
        var artifacts = new List<string>();
        var ran = false;
        var kept = false;
        try
        {
            var changed = await runner.ChangedFilesAsync(job.RepoPath, job.BaseCommit, commit, ct).ConfigureAwait(false);
            var before = await runner.ListFilesAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false);
            var request = await readRequest(jobId, job, ct).ConfigureAwait(false);
            var written = new List<AuditedText>();
            foreach (var path in StrayFiles.Delivered(changed, before, kind, request, job.RepoPath))
                if (await runner.ReadFileAsync(job.RepoPath, commit, path, ct).ConfigureAwait(false) is { } content)
                    written.Add(new AuditedText(path, content));

            var files = await runner.ListFilesAsync(job.RepoPath, commit, ct).ConfigureAwait(false);
            // A file in the place the request gave is an output like the ones of the kind.
            var own = kind.Delivered(changed).ToHashSet(StringComparer.Ordinal);
            var asked = written.Where(w => !own.Contains(w.Path)).Select(w => new OutputSpec(w.Path, ArtifactRoles.Final)).ToList();
            kind = kind with { Outputs = [.. kind.Outputs, .. asked] };
            findings.AddRange(GeneralValidator.Run(written, kind.Outputs, Exists(job.RepoPath, files)));
            var strays = StrayFiles.Of(changed, before, kind, request, job.RepoPath);
            kept = keepStrays && strays.Any(StrayFiles.IsText);
            findings.AddRange(StrayFiles.Findings(strays, kind.Outputs, keepStrays));
            ran = true;
            if (findings.All(f => f.Severity != "blocking"))
                artifacts.AddRange(await KeepAsync(jobId, job.RepoPath, commit, stage, kind, [.. written.Select(w => w.Path)], ct).ConfigureAwait(false));
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            findings.Add(new CheckFinding("warning", ran ? "outputs_not_kept" : "check_unavailable",
                $"The outputs of this delivery were not {(ran ? "kept as artifacts" : "checked")}: {e.Message}"));
        }
        ct.ThrowIfCancellationRequested();

        var passed = ran && !kept && findings.All(f => f.Severity != "blocking");
        return new CheckFinished(stage.Id, passed, passed ? 0 : 1, false, clock.ElapsedMilliseconds, findings, [],
            artifacts.Count > 0 ? artifacts : null);
    }

    /// <summary>In the commit, or in the user's folder: what git leaves out, such as a large file, can still be linked to.</summary>
    private static Func<string, bool> Exists(string repo, IReadOnlyList<string> files)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
            for (var path = file; path.Length > 0 && known.Add(path);)
                path = path.LastIndexOf('/') is > 0 and var slash ? path[..slash] : "";
        return path => known.Contains(path) || Path.Exists(Path.Combine(repo, path));
    }

    private async Task<IEnumerable<string>> KeepAsync(string jobId, string repo, string commit, CheckStage stage, KindDefinition kind,
        IReadOnlyList<string> files, CancellationToken ct)
    {
        var folder = Directory.CreateTempSubdirectory("capataz-outputs-").FullName;
        try
        {
            await runner.ExportAsync(repo, commit, files, folder, ct).ConfigureAwait(false);
            var stored = await collector.CollectAsync(jobId, folder, kind.Outputs, null, stage.Id, ct).ConfigureAwait(false);
            return stored.Select(a => a.Id);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Left for the system's own cleaning of the temporary folder.
            }
        }
    }
}
