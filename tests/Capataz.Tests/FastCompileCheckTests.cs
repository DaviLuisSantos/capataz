using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class FastCompileCheckTests
{
    private static void Write(string root, string file, string text = "")
    {
        var path = Path.Combine(root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void CheckCoreLayerRules_flags_forbidden_workers_to_budget_reference()
    {
        using var dir = new TempDir("capataz-layers");
        const string bad = "src/Capataz.Core/Workers/Bad.cs", good = "src/Capataz.Core/Workers/Good.cs";
        Write(dir.Path, bad, "// Capataz.Core.Jobs in a comment is fine\nusing Capataz.Core.Budget;\n");
        Write(dir.Path, good, "using Capataz.Core.Contracts;\n");

        // Not Capataz: no architecture test, no rule.
        Assert.Empty(FastCompileCheck.CheckCoreLayerRules(dir.Path, [bad, good]));

        // The rules come from the real test, so that a change in how it is written shows here.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Capataz.sln")))
            root = root.Parent;
        const string test = "tests/Capataz.Tests/ArchitectureTests.cs";
        Write(dir.Path, test, File.ReadAllText(Path.Combine(root.FullName, test)));

        var found = Assert.Single(FastCompileCheck.CheckCoreLayerRules(dir.Path, [bad, good]));
        Assert.StartsWith(bad + "(2): error", found);
    }

    [Fact]
    public void CommandFor_builds_the_nearest_project_of_what_changed()
    {
        using var dir = new TempDir("capataz-nearest");
        Write(dir.Path, "src/App/App.csproj");
        Write(dir.Path, "src/App/Sub/A.cs");
        Write(dir.Path, "web/tsconfig.json");
        Write(dir.Path, "web/src/a.tsx");

        Assert.Equal("dotnet build \"src/App/App.csproj\" --nologo && npx --no-install tsc --noEmit -p \"web/tsconfig.json\"",
            FastCompileCheck.CommandFor(dir.Path, ["src/App/Sub/A.cs", "src/App/B.cs", "web/src/a.tsx", "README.md"]));
        Assert.Null(FastCompileCheck.CommandFor(dir.Path, ["README.md"]));
    }

    [Theory]
    [InlineData("A.cs(1,2): error CS0103: The name 'x' does not exist", true)]
    [InlineData("npm error could not determine executable to run", false)]
    [InlineData("error NU1301: Unable to load the service index", false)]
    public void Only_a_compiler_error_goes_back_to_the_worker(string line, bool expected) =>
        Assert.Equal(expected, FastCompileCheck.SaysTheCodeIsWrong(new VerificationResult(false, 1, false, false, TimeSpan.Zero, [line])));
}

/// <summary>What the worker's tool compiles: its worktree as it is, elsewhere.</summary>
public class SubtaskCompileCheckTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_tool_checks_the_uncommitted_work_of_the_running_subtask_without_touching_its_worktree()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var taskId = Guid.CreateVersion7().ToString("N");
        var worktree = h.Paths.TaskWorktree(taskId);
        await h.Worktrees.CreateBranchWorktreeAsync(repo.Path, worktree, "capataz/x", repo.InitialCommit);
        await h.Store.AppendAsync(taskId, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, "p", "w", null, 60, "HEAD", repo.InitialCommit, CheckCommand: "git cat-file -e HEAD:new.txt && echo A.cs(1,1): error CS0001: x && exit 1"),
            new EventScope("job", "A"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "new.txt"), "x");
        var check = new SubtaskCompileCheck(h.Store, h.Worktrees, repo.Git, new Verifier(h.Worktrees), h.Paths);

        var result = await check.RunAsync("job", "A", CancellationToken.None);

        // The command only prints the error when the commit has the new file.
        Assert.False(result!.Passed);
        Assert.Contains(result.Diagnostics, l => l.Contains("CS0001"));
        Assert.Equal(repo.InitialCommit, await h.Worktrees.ResolveCommitAsync(worktree, "HEAD", CancellationToken.None));
        Assert.Null(await check.RunAsync("job", "B", CancellationToken.None));
    }
}
