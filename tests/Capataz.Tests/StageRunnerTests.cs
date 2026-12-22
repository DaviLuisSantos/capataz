using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class StageRunnerTests : IDisposable
{
    private readonly TempDir _dir = new("capataz-stage");

    public void Dispose() => _dir.Dispose();

    private VerifierStageRunner NewRunner(GitClient git)
    {
        var worktrees = new WorktreeManager(git, Build.Reaper());
        return new VerifierStageRunner(new Verifier(worktrees), worktrees, new DataPaths(Path.Combine(_dir.Path, "data")));
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("a/..\\..\\secret.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\secret.txt")]
    [InlineData("HEAD:secret.txt")]
    public async Task A_path_that_leaves_the_root_is_not_read(string path)
    {
        // The repository does not exist: starting git there would throw.
        var missing = Path.Combine(_dir.Path, "no-repo");

        var content = await NewRunner(new GitClient()).ReadFileAsync(missing, "HEAD", path, CancellationToken.None);

        Assert.Null(content);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_stage_runs_in_a_worktree_of_the_commit_and_returns_its_stdout()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var runner = NewRunner(repo.Git);
        string? worktree = null;

        var run = await runner.RunAsync(repo.Path, repo.InitialCommit,
            new CheckStage("lint", "echo from-stage", "subtask", "findings-json"), TimeSpan.FromSeconds(60),
            (path, _) =>
            {
                worktree = path;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.True(run.Passed, string.Join('\n', run.OutputTail));
        Assert.Equal("from-stage", run.StdOut.Trim());
        Assert.NotNull(worktree);
        Assert.NotEqual(Path.GetFullPath(repo.Path), Path.GetFullPath(worktree));
        Assert.Null(await runner.ReadFileAsync(repo.Path, repo.InitialCommit, "not-there.txt", CancellationToken.None));
    }
}
