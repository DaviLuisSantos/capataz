namespace Capataz.Tests;

using Capataz.Server;
using Capataz.Tests.Support;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Xunit;

public class LocalGitTests
{
    private static Task<LocalGitResult> RunAsync(LocalGitRequest request) =>
        LocalGit.RunAsync(request, LocalGitIntent.Parse(request.Prompt)!, CancellationToken.None);

    [Fact]
    public async Task PreviewAndPush()
    {
        using var dir = new TempDir();
        string repo = Path.Combine(dir.Path, "repo");
        string bare = Path.Combine(dir.Path, "remote.git");
        Directory.CreateDirectory(repo);

        Task<string> G(params string[] args) => new GitClient().RunCheckedAsync(repo, args);

        await G("init", "-b", "main");
        await G("config", "user.name", "Test User");
        await G("config", "user.email", "test@example.com");
        await G("config", "commit.gpgsign", "false");

        File.WriteAllText(Path.Combine(repo, "a.txt"), "content a");
        await G("add", "-A");
        await G("commit", "-m", "init");
        await G("init", "--bare", bare);
        await G("remote", "add", "origin", bare);
        await G("push", "-u", "origin", "main");

        File.WriteAllText(Path.Combine(repo, "b.txt"), "content b");

        var request = new LocalGitRequest(repo, "commit and push all changes");
        var preview = await RunAsync(request);

        Assert.NotNull(preview.Confirmation);
        Assert.Contains("b.txt", preview.Files);
        Assert.Equal("1", (await G("rev-list", "--count", "HEAD")).Trim());
        var confirmed = request with { Confirmation = preview.Confirmation };
        await File.WriteAllTextAsync(Path.Combine(repo, "b.txt"), "changed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(confirmed));
        preview = await RunAsync(request);
        confirmed = request with { Confirmation = preview.Confirmation };
        Directory.Move(bare, bare + ".off");
        var partial = await RunAsync(confirmed);
        Assert.NotNull(partial.Commit);
        Assert.NotNull(partial.Partial);
        Assert.False(partial.Pushed);
        Directory.Move(bare + ".off", bare);
        preview = await RunAsync(request);
        Assert.Empty(preview.Files);
        Assert.Single(preview.Commits);
        var retry = request with { Confirmation = preview.Confirmation };
        var result = await RunAsync(retry);
        Assert.True(result.Pushed);
        Assert.Null(result.Commit);
        Assert.Equal("2", (await G("rev-list", "--count", "HEAD")).Trim());
        Assert.Equal(partial.Commit, (await G("rev-parse", "origin/main")).Trim());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAsync(retry));

        // "push" alone sends the commits and leaves loose changes as they are, staged or not.
        await G("commit", "--allow-empty", "-m", "second");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "staged");
        await G("add", "a.txt");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "loose");
        var push = new LocalGitRequest(repo, "push dos commits locais");
        preview = await RunAsync(push);
        Assert.Empty(preview.Files);
        Assert.Single(preview.Commits);
        result = await RunAsync(push with { Confirmation = preview.Confirmation });
        Assert.True(result.Pushed);
        Assert.Null(result.Commit);
        Assert.Equal((await G("rev-parse", "HEAD")).Trim(), (await G("rev-parse", "origin/main")).Trim());
        Assert.Equal("staged", (await G("show", ":a.txt")).Trim());
        Assert.Equal("loose", File.ReadAllText(Path.Combine(repo, "a.txt")));
    }

    [Fact]
    public async Task RefusesDetachedHeadAndDivergentIndex()
    {
        using var dir = new TempDir("local-safety");
        var repo = dir.Path;
        Task<string> G(params string[] args) => new GitClient().RunCheckedAsync(repo, args);


        await G("init", "-b", "main");
        await G("config", "user.name", "Test User");
        await G("config", "user.email", "test@example.com");
        await G("config", "commit.gpgsign", "false");

        File.WriteAllText(Path.Combine(repo, "a.txt"), "A");
        await G("add", "a.txt");
        await G("commit", "-m", "init");

        File.WriteAllText(Path.Combine(repo, "a.txt"), "B");
        await G("add", "a.txt");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "C");

        var request = new LocalGitRequest(repo, "commit all changes");
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(request));

        Assert.Equal("B", (await G("show", ":a.txt")).Trim());
        Assert.Equal("C", File.ReadAllText(Path.Combine(repo, "a.txt")));

        await G("switch", "--detach", "HEAD");

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(request));
    }

    [Fact]
    public async Task CommitWithoutRemoteDoesNotPush()
    {
        using var dir = new TempDir("commit-preview");
        var repo = dir.Path;
        Task<string> G(params string[] args) => new GitClient().RunCheckedAsync(repo, args);

        await G("init", "-b", "main");

        await G("config", "user.name", "Test");
        await G("config", "user.email", "test@localhost");
        await G("config", "commit.gpgsign", "false");

        await G("commit", "--allow-empty", "-m", "init");

        var request = new LocalGitRequest(repo, "faça commit de tudo que só está no local");
        var empty = await RunAsync(request);
        Assert.Null(empty.Confirmation);

        File.WriteAllText(Path.Combine(repo, "a.txt"), "content");

        var preview = await RunAsync(request);
        Assert.Null(preview.Remote);
        Assert.Single(preview.Files);

        var request2 = new LocalGitRequest(repo, "faça commit de tudo que só está no local")
        {
            Confirmation = preview.Confirmation
        };
        var result = await RunAsync(request2);

        Assert.NotNull(result.Commit);
        Assert.False(result.Pushed);
        Assert.Null(result.Partial);
        Assert.Equal(result.Commit, (await G("rev-parse", "HEAD")).Trim());
        Assert.Empty((await G("status", "--porcelain")).Trim());
    }
}
