using Capataz.Core.Git;
using Capataz.Core.Processes;
using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// DSH runs its edits under a low-integrity label on Windows. Everything Capataz does afterwards
/// (commit, verify in a fresh worktree, cleanup) must still work on such a worktree.
/// </summary>
public class IntegrityLabelTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Low_integrity_worktree_can_be_committed_verified_and_removed()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var repo = await TempGitRepo.CreateAsync();
        using var work = new TempDir("capataz-integ");
        var worktrees = new WorktreeManager(repo.Git, Build.Reaper());
        var wt = Path.Combine(work.Path, "wt");
        await worktrees.CreateBranchWorktreeAsync(repo.Path, wt, "capataz/integrity", repo.InitialCommit);

        var icacls = await ProcessRunner.RunAsync(
            new ProcessSpec { FileName = "icacls", Arguments = [wt, "/setintegritylevel", "(OI)(CI)low"], WorkingDirectory = wt },
            null, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(0, icacls.ExitCode);

        await File.WriteAllTextAsync(Path.Combine(wt, "edited.txt"), "hello\n");
        var commit = await worktrees.CommitAllAsync(wt, "edit under low integrity");
        Assert.NotNull(commit);

        var lines = new List<string>();
        var verifyPath = Path.Combine(work.Path, "verify");
        var verifier = new Verifier(worktrees);
        var result = await verifier.VerifyAsync(repo.Path, commit!.Commit, verifyPath, "\"%SystemRoot%\\System32\\whoami.exe\" /groups",
            TimeSpan.FromSeconds(60), l => { lines.Add(l.Text); return ValueTask.CompletedTask; }, CancellationToken.None);

        Assert.True(result.Passed, $"exit={result.ExitCode} out={string.Join(" / ", lines)}");
        Assert.DoesNotContain(lines, l => l.Contains("Low Mandatory Level", StringComparison.OrdinalIgnoreCase));

        await worktrees.RemoveWorktreeAsync(repo.Path, wt);
        Assert.False(Directory.Exists(wt));
    }
}
