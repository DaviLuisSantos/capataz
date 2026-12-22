using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Processes;
using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>CI configuration and orphan lockfiles are flagged like tampered tests (ProtectedFilesOptions).</summary>
public class ProtectedFilesTests
{
    private static readonly ProtectedFiles Both = new(Ci: true, Lockfiles: true);

    private static TestGuardReport Analyze(string nameStatus, ProtectedFiles? protect = null) =>
        TestGuard.Analyze(nameStatus, "", _ => false, protect ?? Both);

    [Theory]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData(".gitlab-ci.yml")]
    [InlineData(".gitlab-ci/build.yml")]
    [InlineData("azure-pipelines.yml")]
    [InlineData("azure-pipelines-release.yaml")]
    [InlineData(".circleci/config.yml")]
    [InlineData("Jenkinsfile")]
    [InlineData("tools/Jenkinsfile")]
    public void A_changed_ci_file_is_flagged(string path)
    {
        var report = Analyze($"M\t{path}\n");

        var finding = Assert.Single(report.Findings);
        Assert.Equal("ci-changed", finding.Kind);
        Assert.Equal(path, finding.File);
        Assert.True(report.Tampered);
        Assert.Contains("CI configuration", TestGuard.Describe(report));
        Assert.StartsWith("test tamper:", TestGuard.Describe(report), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".github/dependabot.yml")]
    [InlineData("docs/workflows/ci.yml")]
    [InlineData("src/pipelines.cs")]
    public void Other_files_are_not_ci(string path) => Assert.False(TestGuard.IsCiFile(path));

    [Fact]
    public void A_renamed_or_deleted_ci_file_is_flagged()
    {
        Assert.Single(Analyze("D\t.github/workflows/ci.yml\n").Findings);
        Assert.Single(Analyze("R100\t.github/workflows/ci.yml\tdisabled/ci.yml\n").Findings);
    }

    [Theory]
    [InlineData("Fix the CI workflow that fails on Windows")]
    [InlineData("update the GitHub Actions job")]
    [InlineData("make the pipeline cache the packages")]
    [InlineData("conserta a integração contínua")]
    [InlineData("adjust the Jenkinsfile")]
    public void A_request_about_ci_lets_ci_files_change(string prompt)
    {
        var protect = ProtectedFiles.For(new ProtectedFilesOptions(), prompt);

        Assert.NotNull(protect);
        Assert.False(protect!.Ci);
        Assert.Empty(Analyze("M\t.github/workflows/ci.yml\n", protect).Findings);
    }

    [Theory]
    [InlineData("Add a cache to the repository layer")]
    [InlineData("Rename the Circle class")]
    public void A_request_not_about_ci_keeps_ci_protected(string prompt)
    {
        var protect = ProtectedFiles.For(new ProtectedFilesOptions(), prompt);

        Assert.True(protect!.Ci);
        Assert.Single(Analyze("M\t.github/workflows/ci.yml\n", protect).Findings);
    }

    [Fact]
    public void Turning_both_off_protects_nothing()
    {
        Assert.Null(ProtectedFiles.For(new ProtectedFilesOptions { Ci = false, Lockfiles = false }, "x"));
        Assert.Null(ProtectedFiles.For(null, "x"));
    }

    [Fact]
    public void Describe_lists_only_what_the_policy_protects()
    {
        var ci = string.Join("\n", ProtectedFiles.Describe(new ProtectedFiles(true, false)));
        Assert.Contains(".github/workflows/", ci);
        Assert.DoesNotContain("lockfiles", ci);

        var lockOnly = string.Join("\n", ProtectedFiles.Describe(new ProtectedFiles(false, true)));
        Assert.DoesNotContain(".github/workflows/", lockOnly);
        Assert.Contains("lockfiles", lockOnly);

        Assert.Empty(ProtectedFiles.Describe(null));
    }

    [Theory]
    [InlineData("package-lock.json")]
    [InlineData("web/pnpm-lock.yaml")]
    [InlineData("yarn.lock")]
    [InlineData("src/App/packages.lock.json")]
    [InlineData("poetry.lock")]
    [InlineData("Cargo.lock")]
    [InlineData("go.sum")]
    public void A_lockfile_changed_without_its_manifest_is_flagged(string lockfile)
    {
        var report = Analyze($"M\tsrc/app.cs\nM\t{lockfile}\n");

        var finding = Assert.Single(report.Findings);
        Assert.Equal("lockfile-orphan", finding.Kind);
        Assert.Equal(lockfile, finding.File);
        Assert.Contains("lockfile", TestGuard.Describe(report));
    }

    [Theory]
    [InlineData("package-lock.json", "package.json")]
    [InlineData("pnpm-lock.yaml", "packages/web/package.json")] // a workspace's root lockfile
    [InlineData("yarn.lock", "package.json")]
    [InlineData("src/App/packages.lock.json", "src/App/App.csproj")]
    [InlineData("src/App/packages.lock.json", "Directory.Packages.props")]
    [InlineData("poetry.lock", "pyproject.toml")]
    [InlineData("Cargo.lock", "crates/core/Cargo.toml")]
    [InlineData("go.sum", "go.mod")]
    public void A_lockfile_changed_with_a_manifest_passes(string lockfile, string manifest) =>
        Assert.Empty(Analyze($"M\t{manifest}\nM\t{lockfile}\n").Findings);

    [Fact]
    public void The_lockfile_the_dependency_sync_wrote_is_exempt()
    {
        var protect = new ProtectedFiles(Ci: true, Lockfiles: true, Exempt: ["package-lock.json"]);

        Assert.Empty(Analyze("M\tpackage-lock.json\n", protect).Findings);
        Assert.Single(Analyze("M\tyarn.lock\n", protect).Findings);
    }

    [Fact]
    public void Lockfiles_off_lets_an_orphan_lockfile_pass() =>
        Assert.Empty(Analyze("M\tpackage-lock.json\n", new ProtectedFiles(Ci: true, Lockfiles: false)).Findings);

    [Fact]
    public void Ci_findings_join_the_test_findings()
    {
        var diff = "diff --git a/Tests/A.cs b/Tests/A.cs\n--- a/Tests/A.cs\n+++ b/Tests/A.cs\n@@ -1 +1 @@\n+    [Fact(Skip = \"x\")]\n";
        var report = TestGuard.Analyze("M\tTests/A.cs\nM\t.github/workflows/ci.yml\n", diff,
            p => p.StartsWith("Tests/", StringComparison.Ordinal), Both);

        Assert.Equal(["ci-changed", "skip-added"], report.Findings.Select(f => f.Kind).Order());
    }

    [Fact]
    public void Defaults()
    {
        var o = new CapatazOptions();

        Assert.True(o.ProtectedFiles.Ci);
        Assert.True(o.ProtectedFiles.Lockfiles);
        Assert.True(o.ValidateCommands);
        Assert.True(o.VerifyEachWave);
    }

    [Fact]
    public async Task The_guard_flags_a_ci_change_committed_in_a_real_repository()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Path, ".github", "workflows"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, ".github", "workflows", "ci.yml"), "on: push\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path, ["-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-qm", "ci"]);
        var head = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();

        var report = await TestGuard.InspectAsync(
            new WorktreeManager(repo.Git, Build.Reaper()), repo.Path, repo.InitialCommit, head, _ => false,
            CancellationToken.None, ProtectedFiles.For(new ProtectedFilesOptions(), "Add a feature"));

        Assert.Equal("ci-changed", Assert.Single(report.Findings).Kind);
    }
}

public class CommandCheckTests
{
    [Theory]
    [InlineData("dotnet test", "dotnet")]
    [InlineData("  npm test -- --ci", "npm")]
    [InlineData("CI=1 FOO=bar npm test", "npm")]
    [InlineData("\"C:\\Program Files\\dotnet\\dotnet.exe\" test", "C:\\Program Files\\dotnet\\dotnet.exe")]
    [InlineData("git status&&echo x", "git")]
    [InlineData("$TOOL test", null)]
    [InlineData("%TOOL% test", null)]
    [InlineData("", null)]
    public void The_first_program_is_found(string command, string? expected) =>
        Assert.Equal(expected, CommandCheck.FirstProgram(command));

    [Theory]
    [InlineData("git status")]
    [InlineData("echo ok")]
    [InlineData("exit 0")]
    [InlineData("if exist a.txt (exit 1) else (exit 0)")]
    [InlineData("cd src && git status")]
    [InlineData("set X=1 && git status")]
    [InlineData("./build.sh")]
    [InlineData("scripts\\test.cmd")]
    [InlineData("$RUNNER test")]
    public void Commands_that_can_start_pass(string command)
    {
        using var dir = new TempDir();
        Assert.Null(CommandCheck.MissingProgram(command, dir.Path));
    }

    [Fact]
    public void A_program_nowhere_to_be_found_is_reported()
    {
        using var dir = new TempDir();
        Assert.Equal("capataz-no-such-tool-xyz", CommandCheck.MissingProgram("capataz-no-such-tool-xyz test", dir.Path));
    }

    [Fact]
    public void A_script_in_the_repository_root_passes()
    {
        using var dir = new TempDir();
        var name = OperatingSystem.IsWindows() ? "runtests.cmd" : "runtests";
        File.WriteAllText(Path.Combine(dir.Path, name), "exit 0");
        Assert.Null(CommandCheck.MissingProgram("runtests --all", dir.Path));
    }
}
