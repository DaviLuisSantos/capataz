using System.ComponentModel;
using System.Text.Json;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Commit and failure are both null when there was nothing to prepare.</summary>
public sealed record ContractPreparation(string? Commit, string? Failure, string? FailureKind = null);

/// <summary>
/// Finishes the contract of a delivery before the other subtasks start: narrates the script and gives the draft
/// timeline the times that were spoken, in a commit on the contract's branch.
/// </summary>
public sealed class ContractPreparer(WorktreeManager worktrees, ICommandRunner commands, IStageRunner reader,
    IEventStore store, DataPaths paths, IOptions<CapatazOptions> options)
{
    private const string DefaultLanguage = "pt-br";
    private const string ScriptFile = "narration/script.md";
    private const string WordsFile = "narration/words.json";
    private const string TimelinePath = "timeline.json";
    private const string VoiceFile = "narration/voice.wav";

    private static readonly ContractPreparation Nothing = new(null, null);

    /// <summary>Whether this job made the voice of its film: only a script in the contract its plan asked for does that.</summary>
    internal static async Task<bool> SpokeAsync(IEventStore store, string jobId, CancellationToken ct) =>
        (await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false)).Any(e => e.Type == JobEventTypes.ContractPrepared);

    /// <summary>Whether the contract of the plan has the script that is spoken before the scenes start.</summary>
    public static bool Speaks(Subtask subtask) =>
        (subtask.Files ?? []).Any(f => f.Replace('\\', '/').TrimStart('.', '/').Equals(ScriptFile, StringComparison.OrdinalIgnoreCase));

    public async Task<ContractPreparation> RunAsync(string jobId, JobCreated job, string branch, CancellationToken ct)
    {
        if (!new KindRegistry().Resolve(JobKinds.Normalize(job.Kind), null).RequiresContract) return Nothing;

        // What says the work is done is the timeline on the branch, not the log: a resumed job may redo the contract
        // subtask, and its new draft has to be bound again.
        var tip = await worktrees.ResolveCommitAsync(job.RepoPath, branch, ct).ConfigureAwait(false);
        if (tip is null) return Failed($"the branch {branch} does not exist");

        var script = await reader.ReadFileAsync(job.RepoPath, tip, ScriptFile, ct).ConfigureAwait(false);
        var json = script is null ? null : await reader.ReadFileAsync(job.RepoPath, tip, TimelinePath, ct).ConfigureAwait(false);
        if (script is null || json is null || Draft(json) is not { } draft) return Nothing;

        IReadOnlyList<ScriptLine> lines;
        try
        {
            lines = NarrationTimeline.ParseScript(script);
        }
        catch (InvalidDataException ex)
        {
            return Failed(ex.Message);
        }

        var repo = Configuration(job.RepoPath);
        var package = await reader.ReadFileAsync(job.RepoPath, tip, "package.json", ct).ConfigureAwait(false);
        var render = options.Value.Checks.RenderTimeoutSeconds;
        var engine = EngineDetector.Detect(package, repo) switch
        {
            HyperFramesEngine.EngineName => new HyperFramesEngine(render),
            RemotionEngine.EngineName => (IMotionEngine)new RemotionEngine(render),
            _ => null,
        };
        if (engine is null)
            return Failed("no motion engine found: add hyperframes or remotion to package.json, or set engine in .capataz.json");

        var language = string.IsNullOrWhiteSpace(repo?.Narration?.Language) ? DefaultLanguage : repo.Narration.Language;
        var voice = string.IsNullOrWhiteSpace(repo?.Narration?.Voice) ? DefaultVoice(language) : repo.Narration.Voice;

        var worktree = paths.VerifyWorktree($"narration-{jobId}");
        // A run that was interrupted may have left it behind.
        await worktrees.RemoveWorktreeAsync(job.RepoPath, worktree, ct).ConfigureAwait(false);
        try
        {
            await worktrees.CreateWorktreeOnBranchAsync(job.RepoPath, worktree, branch, ct).ConfigureAwait(false);
            var originals = new LinkedOriginals();
            WorktreeAssets.SyncAdoptedForWriting(job.RepoPath, worktree, options.Value.PlainFolders, originals, ct);

            foreach (var command in engine.NarrationCommands(voice, language))
            {
                var failure = await RunCommandAsync(command, worktree, ct).ConfigureAwait(false);
                if ((originals.Damage() ?? failure) is { } reason)
                {
                    // The plan may not have named the script: what the machine lacks is said here too.
                    return failure is not null && await NarrationVoice.MissingAsync(commands, worktree, ct).ConfigureAwait(false) is { } lacking
                        ? new ContractPreparation(null, NarrationVoice.Message(lacking), JobRunner.VoiceMissing)
                        : Failed(reason);
                }
            }

            var words = Path.Combine(worktree, WordsFile);
            if (!File.Exists(words)) return Failed($"{WordsFile} was not written");

            Timeline bound;
            try
            {
                bound = NarrationTimeline.Bind(draft, lines,
                    NarrationTimeline.ParseWords(await File.ReadAllTextAsync(words, ct).ConfigureAwait(false)));
            }
            catch (InvalidDataException ex)
            {
                return Failed(ex.Message);
            }

            await File.WriteAllTextAsync(Path.Combine(worktree, TimelinePath), NarrationTimeline.Write(json, bound) + "\n", ct)
                .ConfigureAwait(false);
            CommitInfo? commit;
            // The film needs its voice even where the repository ignores audio. Keyed by the whole branch, so the
            // registration the job may have, by its prefix, stays.
            using (worktrees.CommitIgnored(branch, [VoiceFile], []))
                commit = await worktrees.CommitAllAsync(worktree, "bind the timeline to the narration", ct).ConfigureAwait(false);
            if (commit is null) return Failed("there is nothing to commit");

            await store.AppendAsync(jobId, JobEventTypes.ContractPrepared,
                new ContractPrepared(bound.DurationSeconds, bound.Scenes.Count, commit.Commit, Requested(json, bound.DurationSeconds)),
                new EventScope(jobId, null), ct)
                .ConfigureAwait(false);
            return new ContractPreparation(commit.Commit, null);
        }
        catch (GitException ex)
        {
            return Failed(ex.Message);
        }
        finally
        {
            await worktrees.RemoveWorktreeAsync(job.RepoPath, worktree, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Why the command failed; null when it succeeded.</summary>
    private async Task<string?> RunCommandAsync(NarrationCommand command, string worktree, CancellationToken ct)
    {
        var name = string.Join(' ', command.Arguments.Prepend(command.FileName).Where(a => a != "--yes")
            .Take(command.FileName == "npx" ? 3 : 1));
        CommandResult result;
        try
        {
            result = await commands.RunAsync(command.FileName, command.Arguments, worktree,
                TimeSpan.FromSeconds(command.TimeoutSeconds), ct).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            return $"{name} could not start: {ex.Message}";
        }

        ct.ThrowIfCancellationRequested();
        if (result.Cancelled) throw new OperationCanceledException();
        if (result.TimedOut) return $"{name} timed out after {command.TimeoutSeconds} seconds";
        if (result.ExitCode == 0) return null;

        var output = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut : result.StdErr;
        var last = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return $"{name} failed with exit code {result.ExitCode}" + (last is null ? "" : $": {last}");
    }

    /// <summary>Null when the timeline is not a draft, or is not valid: the checks of the job report that.</summary>
    private static Timeline? Draft(string json)
    {
        try
        {
            return TimelineFile.ParseDraft(json);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The "requestedDuration" in seconds at the root of the draft, when the voice ended more than 1 s away from it.</summary>
    private static double? Requested(string json, double spoken)
    {
        using var draft = JsonDocument.Parse(json);
        return draft.RootElement.TryGetProperty("requestedDuration", out var value) && value.ValueKind == JsonValueKind.Number
            && value.GetDouble() is > 0 and var asked && Math.Abs(asked - spoken) > 1
            ? asked : null;
    }

    private static RepoConfig? Configuration(string repo)
    {
        try
        {
            return RepoConfig.Load(repo);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static string DefaultVoice(string language) =>
        language.Trim().StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pf_dora" : "af_heart";

    private static ContractPreparation Failed(string reason) =>
        new(null, "narration: " + char.ToLowerInvariant(reason[0]) + reason[1..]);
}
