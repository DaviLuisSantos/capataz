using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>What happens to the files git ignores in the user's folder when a branch that has them is merged.</summary>
[Trait("Category", "Slow")]
public class BranchMergerIgnoredTests
{
    private const string Branch = "capataz/job-abc/integration";
    private static readonly string[] Identity = ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false"];

    private static void Write(TempGitRepo repo, string name, string content)
    {
        var path = Path.Combine(repo.Path, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Read(TempGitRepo repo, string name) => File.ReadAllText(Path.Combine(repo.Path, name)).Replace("\r\n", "\n");

    private static async Task CommitAsync(TempGitRepo repo, params string[] files)
    {
        if (files.Length > 0)
            await repo.Git.RunCheckedAsync(repo.Path, ["add", "-f", "--", .. files]);
        await repo.Git.RunCheckedAsync(repo.Path, [.. Identity, "commit", "-q", "-m", "work"]);
    }

    /// <summary>A repository that ignores <c>out</c>, with <c>out/a.md</c> tracked, and a branch where the job wrote <paramref name="file"/>.</summary>
    private static async Task<TempGitRepo> RepoAsync(string file, bool fromUncommitted = false)
    {
        var repo = await TempGitRepo.CreateAsync();
        Write(repo, ".gitignore", "out\n*.log\n");
        Write(repo, "out/a.md", "first\n");
        await CommitAsync(repo, ".gitignore", "out/a.md");
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", "-b", Branch]);
        if (fromUncommitted)
            await repo.Git.RunCheckedAsync(repo.Path, [.. Identity, "commit", "-q", "--allow-empty", "-m", WorkingSnapshot.Subject]);
        Write(repo, file, "of the job\n");
        await CommitAsync(repo, file);
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", "main"]);
        return repo;
    }

    private static Task<MergeResponse> MergeAsync(TempGitRepo repo) =>
        new BranchMerger(new GitClient()).MergeAsync(repo.Path, Branch, "job-abc", CancellationToken.None, keepIgnored: true);

    [Fact]
    public async Task An_output_the_user_stopped_tracking_survives_the_conflict_with_the_change_of_the_job()
    {
        using var repo = await RepoAsync("out/a.md");
        await repo.Git.RunCheckedAsync(repo.Path, ["rm", "-q", "--cached", "out/a.md"]);
        await CommitAsync(repo);
        Write(repo, "out/a.md", "edited by the user\n");

        var merge = await MergeAsync(repo);

        Assert.True(merge.Status == MergeStatuses.Conflict, merge.Message);
        Assert.Equal("edited by the user\n", Read(repo, "out/a.md"));
        Assert.Equal(["a.md"], Directory.GetFiles(Path.Combine(repo.Path, "out")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task An_ignored_file_with_the_name_of_a_folder_of_the_job_is_kept()
    {
        using var repo = await RepoAsync("rel.log/b.md");
        Write(repo, "rel.log", "of the user\n");

        var merge = await MergeAsync(repo);

        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        Assert.Contains("rel.anterior.log", merge.Message);
        Assert.Equal("of the user\n", Read(repo, "rel.anterior.log"));
        Assert.Equal("of the job\n", Read(repo, "rel.log/b.md"));

        // Merged before: nothing is brought, so nothing of the user's is touched.
        var again = await MergeAsync(repo);
        Assert.Contains("nothing was changed", again.Message);
        Assert.False(File.Exists(Path.Combine(repo.Path, "rel.anterior-2.log")));
    }

    [Theory]
    // The folder itself is ignored, or only what is in it.
    [InlineData("out/novo.md", "out/novo.anterior.md", "mine.txt")]
    [InlineData("novo.md", "novo.anterior.md", "mine.log")]
    public async Task An_ignored_folder_with_the_name_of_a_file_of_the_job_is_kept_with_its_content(string file, string kept, string inside)
    {
        using var repo = await RepoAsync(file);
        Write(repo, $"{file}/{inside}", "of the user\n");
        Write(repo, $"{file}/sub/{inside}", "deeper\n");

        var merge = await MergeAsync(repo);

        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        Assert.Contains(kept, merge.Message);
        Assert.Equal("of the job\n", Read(repo, file));
        Assert.Equal("of the user\n", Read(repo, $"{kept}/{inside}"));
        Assert.Equal("deeper\n", Read(repo, $"{kept}/sub/{inside}"));
    }

    [Fact]
    public async Task A_folder_in_the_way_gets_its_name_back_when_the_merge_conflicts()
    {
        using var repo = await RepoAsync("out/novo.md");
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", Branch]);
        Write(repo, "out/a.md", "of the job\n");
        await CommitAsync(repo, "out/a.md");
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", "main"]);
        Write(repo, "out/a.md", "of the user\n");
        await CommitAsync(repo, "out/a.md");
        Write(repo, "out/novo.md/mine.txt", "of the user\n");

        var merge = await MergeAsync(repo);

        Assert.True(merge.Status == MergeStatuses.Conflict, merge.Message);
        Assert.Equal("of the user\n", Read(repo, "out/novo.md/mine.txt"));
        Assert.False(Path.Exists(Path.Combine(repo.Path, "out/novo.anterior.md")));
    }

    [Theory]
    [InlineData("out/novo.md/mine.txt", "out/Novo.md", "out/novo.anterior.md/mine.txt")]
    [InlineData("out/novo.md/mine.txt", "out/Novo.md", "out/novo.anterior.md/mine.txt", true)]
    [InlineData("out/[a] novo.md/mine.txt", "out/[A] Novo.md", "out/[a] novo.anterior.md/mine.txt")]
    [InlineData("out/novo.md", "out/Novo.md", "out/novo.anterior.md")]
    public async Task What_is_in_the_way_with_another_case_is_kept(string mine, string file, string kept, bool fromUncommitted = false)
    {
        // Elsewhere these are two names.
        if (!OperatingSystem.IsWindows())
            return;
        using var repo = await RepoAsync(file, fromUncommitted);
        Write(repo, mine, "of the user\n");

        var merge = await MergeAsync(repo);

        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        Assert.Contains("anterior", merge.Message);
        Assert.Equal(fromUncommitted, merge.Message.Contains("left uncommitted"));
        Assert.Equal("of the job\n", Read(repo, file));
        Assert.Equal("of the user\n", Read(repo, kept));
    }

    [Theory]
    [InlineData("out/novo.md/mine.txt", "out/novo.anterior.md", "out/novo.anterior-2.md/mine.txt")]
    [InlineData("out/novo.md", "out/novo.anterior.md", "out/novo.anterior-2.md")]
    [InlineData("out/novo.md", "out/novo.anterior.md/a.md", "out/novo.anterior-2.md")]
    public async Task What_is_kept_never_takes_a_name_the_job_brings_too(string mine, string other, string kept)
    {
        using var repo = await RepoAsync("out/novo.md");
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", Branch]);
        Write(repo, other, "also of the job\n");
        await CommitAsync(repo, other);
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", "main"]);
        Write(repo, mine, "of the user\n");

        var merge = await MergeAsync(repo);

        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        Assert.Contains("out/novo.anterior-2.md", merge.Message);
        Assert.Equal("of the user\n", Read(repo, kept));
        Assert.Equal("also of the job\n", Read(repo, other));
    }

    [Theory]
    [InlineData(false)]
    // What git writes back differs in the ends of the lines: both stay, and the message says so.
    [InlineData(true)]
    public async Task A_folder_git_restores_in_part_after_a_conflict_is_whole_again_or_the_message_says_what_is_not(bool otherEnds)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await repo.Git.RunCheckedAsync(repo.Path, ["config", "core.autocrlf", "false"]);
        Write(repo, ".gitignore", "*.log\n");
        Write(repo, "a.md", "first\n");
        Write(repo, "novo.md/t.md", "tracked\n");
        await CommitAsync(repo, ".gitignore", "a.md", "novo.md/t.md");
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", "-b", Branch]);
        await repo.Git.RunCheckedAsync(repo.Path, ["rm", "-q", "novo.md/t.md"]);
        Write(repo, "a.md", "of the job\n");
        Write(repo, "novo.md", "of the job\n");
        await CommitAsync(repo, "a.md", "novo.md");
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", "main"]);
        Write(repo, "a.md", "of the user\n");
        await CommitAsync(repo, "a.md");
        Write(repo, "novo.md/mine.log", "mine\n");
        Write(repo, "novo.md/sub/mine.log", "deeper\n");
        if (otherEnds)
            await repo.Git.RunCheckedAsync(repo.Path, ["config", "core.autocrlf", "true"]);

        var merge = await MergeAsync(repo);

        Assert.True(merge.Status == MergeStatuses.Conflict, merge.Message);
        Assert.Equal(("tracked\n", "mine\n", "deeper\n"),
            (Read(repo, "novo.md/t.md"), Read(repo, "novo.md/mine.log"), Read(repo, "novo.md/sub/mine.log")));
        Assert.Equal(otherEnds, Path.Exists(Path.Combine(repo.Path, "novo.anterior.md")));
        Assert.Equal(otherEnds, merge.Message.Contains("novo.anterior.md"));
        Assert.Equal(!otherEnds, merge.Message.Contains("Nothing was changed"));
    }

    [Fact]
    public async Task A_folder_in_the_way_with_a_file_open_stops_the_merge_and_stays()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var repo = await RepoAsync("out/novo.md");
        Write(repo, "out/novo.md/mine.txt", "of the user\n");

        MergeResponse merge;
        using (new FileStream(Path.Combine(repo.Path, "out/novo.md/mine.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            merge = await MergeAsync(repo);

        Assert.True(merge.Status == MergeStatuses.Locked, merge.Message);
        Assert.Contains("out/novo.md", merge.Message);
        Assert.Equal("of the user\n", Read(repo, "out/novo.md/mine.txt"));
    }

    [Theory]
    [InlineData("out/a.md")]
    [InlineData("out/b.md")]
    public async Task A_file_open_in_another_program_stops_the_merge_and_is_named(string file)
    {
        // Elsewhere an open file can be replaced.
        if (!OperatingSystem.IsWindows())
            return;
        using var repo = await RepoAsync(file);
        Write(repo, "out/b.md", "of the user\n");
        var before = Read(repo, file);
        var head = await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"]);

        MergeResponse merge;
        using (new FileStream(Path.Combine(repo.Path, file), FileMode.Open, FileAccess.Read, FileShare.Read))
            merge = await MergeAsync(repo);

        Assert.True(merge.Status == MergeStatuses.Locked, merge.Message);
        Assert.Contains(file, merge.Message);
        Assert.Equal(before, Read(repo, file));
        Assert.Equal(head, await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"]));
        Assert.Empty(Directory.GetFiles(Path.Combine(repo.Path, "out"), "*anterior*"));
        Assert.Equal(MergeStatuses.Merged, (await MergeAsync(repo)).Status);
    }
}
