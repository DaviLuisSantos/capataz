using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>
/// Checks that the tests a worker added for a bug fix really reproduce the bug: applies only the test files of the
/// final commit on top of the base commit and runs the tests there. They are expected to fail.
/// </summary>
public sealed partial class ReproChecker(WorktreeManager worktrees, JobVerifier verifier, DataPaths paths, ILogger? logger = null)
{
    private const int FilesPerGitCall = 100;
    private readonly GitClient _git = new();

    [GeneratedRegex(@"error CS\d+|error TS\d+|SyntaxError|cannot find symbol|ModuleNotFoundError|ImportError|Build FAILED")]
    private static partial Regex CompileErrorPattern();

    [GeneratedRegex(@"(?<![\w-])(dotnet\s+test|cargo\s+test|go\s+test|mvn(w|\.cmd)?\s+([\w:.-]+\s+)*test|gradle(w|\.bat)?\s+([\w:.-]+\s+)*test)(?![\w-])", RegexOptions.IgnoreCase)]
    private static partial Regex CompilingTestCommandPattern();

    /// <summary>True when the test command already compiles the project, so a separate build step adds nothing.</summary>
    public static bool TestCommandCompiles(string testCommand) => CompilingTestCommandPattern().IsMatch(testCommand);

    public async Task<ReproChecked> CheckAsync(
        string jobId, string repo, string baseCommit, string finalCommit, string testCommand, string? buildCommand,
        Func<string, bool> isTestFile, CancellationToken ct)
    {
        IReadOnlyList<string> testFiles = [];
        string? synthetic = null;
        var worktree = paths.VerifyWorktree($"repro-{jobId[^Math.Min(8, jobId.Length)..]}");
        try
        {
            var diff = await _git.RunCheckedAsync(repo,
                ["diff", "--name-status", "--no-renames", "-z", baseCommit, finalCommit], ct).ConfigureAwait(false);
            var changes = ParseNameStatus(diff).Where(c => isTestFile(c.Path)).ToList();
            testFiles = changes.Select(c => c.Path).ToArray();
            if (changes.Count == 0)
                return new ReproChecked(ReproOutcomes.NoTests, [], null, [], "The change adds or edits no test file.");

            synthetic = await BuildSyntheticCommitAsync(repo, worktree, baseCommit, finalCommit, changes, ct).ConfigureAwait(false);
            if (synthetic is null)
                return new ReproChecked(ReproOutcomes.NoTests, testFiles, null, [], "The test files do not differ from the base commit.");

            var runBuild = !string.IsNullOrWhiteSpace(buildCommand) && !TestCommandCompiles(testCommand);
            if (runBuild)
            {
                var build = await verifier.VerifyQuietAsync(jobId, repo, synthetic, buildCommand!, "repro-build", ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (build.TimedOut)
                    return new ReproChecked(ReproOutcomes.Error, testFiles, synthetic, build.OutputTail, "The build timed out.");
                if (!build.Passed)
                    return new ReproChecked(ReproOutcomes.CompileError, testFiles, synthetic, build.OutputTail,
                        "The new tests do not compile on the base commit.");
            }

            var test = await verifier.VerifyQuietAsync(jobId, repo, synthetic, testCommand, "repro", ct, focusFiles: testFiles)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (test.TimedOut)
                return new ReproChecked(ReproOutcomes.Error, testFiles, synthetic, test.OutputTail, "The tests timed out.");
            if (test.Passed)
                return new ReproChecked(ReproOutcomes.NotReproduced, testFiles, synthetic, test.OutputTail,
                    "The new tests pass on the base commit: they do not reproduce the bug.");
            if (!runBuild && CompileErrorPattern().IsMatch(string.Join('\n', test.OutputTail)))
                return new ReproChecked(ReproOutcomes.CompileError, testFiles, synthetic, test.OutputTail,
                    "The new tests do not compile on the base commit.");
            return new ReproChecked(ReproOutcomes.Reproduced, testFiles, synthetic, test.OutputTail,
                "The new tests fail on the base commit: the bug is reproduced.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Repro check of job {JobId} failed", jobId);
            return new ReproChecked(ReproOutcomes.Error, testFiles, synthetic, [], $"The repro check failed: {ex.Message}");
        }
        finally
        {
            try
            {
                await worktrees.RemoveWorktreeAsync(repo, worktree, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not remove the repro worktree {Path}", worktree);
            }
        }
    }

    private async Task<string?> BuildSyntheticCommitAsync(
        string repo, string worktree, string baseCommit, string finalCommit, List<(char Status, string Path)> changes, CancellationToken ct)
    {
        if (Directory.Exists(worktree))
            await worktrees.RemoveWorktreeAsync(repo, worktree, CancellationToken.None).ConfigureAwait(false);
        await worktrees.CreateDetachedWorktreeAsync(repo, worktree, baseCommit, ct).ConfigureAwait(false);

        var deleted = changes.Where(c => c.Status == 'D').Select(c => c.Path).ToList();
        var kept = changes.Where(c => c.Status != 'D').Select(c => c.Path).ToList();
        foreach (var chunk in kept.Chunk(FilesPerGitCall))
            await _git.RunCheckedAsync(worktree, ["--literal-pathspecs", "checkout", finalCommit, "--", .. chunk], ct).ConfigureAwait(false);
        foreach (var chunk in deleted.Chunk(FilesPerGitCall))
            await _git.RunCheckedAsync(worktree, ["--literal-pathspecs", "rm", "--quiet", "--ignore-unmatch", "--", .. chunk], ct).ConfigureAwait(false);

        var commit = await worktrees.CommitAllAsync(worktree, "capataz: tests of the fix on the base commit", ct).ConfigureAwait(false);
        return commit?.Commit;
    }

    /// <summary>Parses <c>git diff --name-status -z</c> output (no renames): <c>STATUS NUL path NUL</c> pairs.</summary>
    private static List<(char Status, string Path)> ParseNameStatus(string output)
    {
        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<(char, string)>();
        for (var i = 0; i + 1 < tokens.Length; i += 2)
            result.Add((tokens[i][0], tokens[i + 1]));
        return result;
    }
}
