namespace Capataz.Tests;

using Capataz.Server;
using Capataz.Tests.Support;
using Capataz.Core.Api;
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
        Assert.Equal(LocalGitBlocks.Changed, (await RunAsync(confirmed)).Blocked?.Code);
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
        Assert.Equal(LocalGitBlocks.Changed, (await RunAsync(retry)).Blocked?.Code);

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
    [Trait("Category", "Slow")]
    public async Task StagedOnlyAndWhatTheRemoteWouldRefuse()
    {
        using var dir = new TempDir("local-staged");
        string repo = Path.Combine(dir.Path, "repo");
        string bare = Path.Combine(dir.Path, "remote.git");
        Directory.CreateDirectory(repo);
        Task<string> G(params string[] args) => new GitClient().RunCheckedAsync(repo, args);
        await G("init", "-b", "main");
        await G("config", "user.name", "Test User");
        await G("config", "user.email", "test@example.com");
        await G("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "first");
        await G("add", "-A");
        await G("commit", "-m", "init");
        await G("init", "--bare", bare);
        await G("remote", "add", "origin", bare);
        await G("push", "-u", "origin", "main");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "staged");
        await G("add", "a.txt");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "loose");

        // Only the index is committed; the loose part of the same file and a new file stay as they are.
        File.WriteAllText(Path.Combine(repo, "new.txt"), "new");
        var staged = new LocalGitRequest(repo, "commit do staged");
        var preview = await RunAsync(staged);
        Assert.Equal(["a.txt"], preview.Files);
        Assert.True(preview.Staged);
        Assert.NotNull((await RunAsync(staged with { Confirmation = preview.Confirmation })).Commit);
        Assert.Equal("staged", (await G("show", "HEAD:a.txt")).Trim());
        Assert.Equal("loose", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.Equal([" M a.txt", "?? new.txt"], (await G("status", "--porcelain")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd()));

        // Somebody else pushed and nothing was fetched: said before the commit, not by a refused push after it.
        var other = Path.Combine(dir.Path, "other");
        await G("clone", "-q", "-b", "main", bare, other);
        await new GitClient().RunCheckedAsync(other, ["-c", "user.name=o", "-c", "user.email=o@example.com", "commit", "-q", "--allow-empty", "-m", "theirs"]);
        await new GitClient().RunCheckedAsync(other, ["push", "-q"]);
        var request = new LocalGitRequest(repo, "commit and push all changes");
        Assert.Equal(LocalGitBlocks.Diverged, (await RunAsync(request)).Blocked?.Code);
        await G("checkout", "-q", "-b", "alone");
        Assert.Equal(LocalGitBlocks.NoUpstream, (await RunAsync(request)).Blocked?.Code);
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
        Assert.Equal(LocalGitBlocks.StagedAndLoose, (await RunAsync(request)).Blocked?.Code);

        Assert.Equal("B", (await G("show", ":a.txt")).Trim());
        Assert.Equal("C", File.ReadAllText(Path.Combine(repo, "a.txt")));

        await G("switch", "--detach", "HEAD");

        Assert.Equal(LocalGitBlocks.Detached, (await RunAsync(request)).Blocked?.Code);

        File.WriteAllText(Path.Combine(repo, ".git", "MERGE_HEAD"), (await G("rev-parse", "HEAD")).Trim());
        Assert.Equal(("in_progress", "merge"), ((await RunAsync(request)).Blocked?.Code, (await RunAsync(request)).Blocked?.Detail));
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

    [Fact]
    public async Task CommitsTheChosenFilesWithTheMessageOfTheRequest()
    {
        using var dir = new TempDir("local-files");
        var repo = dir.Path;
        Task<string> G(params string[] args) => new GitClient().RunCheckedAsync(repo, args);
        await G("init", "-b", "main");
        await G("config", "user.name", "Test");
        await G("config", "user.email", "test@localhost");
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
            File.WriteAllText(Path.Combine(repo, name), "first");
        await G("add", "-A");
        await G("commit", "-m", "init");
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
            File.WriteAllText(Path.Combine(repo, name), "second");
        await G("add", "b.txt");
        const string Message = "Corrige a sessão\n\n- não perde o botão";
        var request = new LocalGitRequest(repo, $"commit do arquivo a.txt com a mensagem \"{Message}\"");

        var preview = await RunAsync(request);
        Assert.Equal(["a.txt"], preview.Files);
        Assert.Equal((Message, false), (preview.Message, preview.Suggested));
        Assert.NotNull((await RunAsync(request with { Confirmation = preview.Confirmation })).Commit);

        Assert.Equal(Message, (await G("log", "-1", "--format=%B")).Trim());
        Assert.Equal(["M  b.txt", " M c.txt"], (await G("status", "--porcelain")).Split('\n', StringSplitOptions.RemoveEmptyEntries));

        Assert.Equal((LocalGitBlocks.UnknownFiles, "x.txt"),
            await RunAsync(new LocalGitRequest(repo, "commit dos arquivos c.txt e x.txt")) is { Blocked: { } b } ? (b.Code, b.Detail) : default);
        // The staged version of the file would be lost.
        File.WriteAllText(Path.Combine(repo, "b.txt"), "third");
        Assert.Equal(LocalGitBlocks.StagedAndLoose, (await RunAsync(new LocalGitRequest(repo, "commit do arquivo b.txt"))).Blocked?.Code);
    }

    [Fact]
    public async Task HooksOfTheRepositoryDecide()
    {
        using var dir = new TempDir("local-hooks");
        var repo = dir.Path;
        Task<string> G(params string[] args) => new GitClient().RunCheckedAsync(repo, args);
        void Hook(string name, string body)
        {
            var path = Path.Combine(repo, ".git", "hooks", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        async Task<LocalGitResult> CommitAsync()
        {
            var request = new LocalGitRequest(repo, "commit de tudo com a mensagem ajustes");
            return await RunAsync(request with { Confirmation = (await RunAsync(request)).Confirmation });
        }
        await G("init", "-b", "main");
        await G("config", "user.name", "Test");
        await G("config", "user.email", "test@localhost");
        await G("commit", "--allow-empty", "-m", "init");
        var head = await G("rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "content");

        Hook("pre-commit", "git diff --cached --name-only; echo 'lint failed' >&2; exit 1");
        var refused = (await CommitAsync()).Blocked;
        Assert.Equal(LocalGitBlocks.HookFailed, refused?.Code);
        Assert.Contains("lint failed", refused!.Detail);
        Assert.Contains("a.txt", refused.Detail);

        Hook("pre-commit", "echo formatted > a.txt; git add a.txt");
        Assert.Equal((LocalGitBlocks.HookChanged, "pre-commit"), await CommitAsync() is { Blocked: { } b } ? (b.Code, b.Detail) : default);
        Assert.Equal(head, await G("rev-parse", "HEAD"));

        // Formatted once, the same hook has nothing more to change; commit-msg may edit the message.
        Hook("commit-msg", "echo 'Refs: 1' >> \"$1\"");
        Assert.NotNull((await CommitAsync()).Commit);
        Assert.Equal("ajustes\nRefs: 1", (await G("log", "-1", "--format=%B")).Trim());
        Assert.Empty(await G("status", "--porcelain"));
    }
}
