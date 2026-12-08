using Capataz.Core.Git;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class RemoteCheckerTests
{
    [Fact]
    public async Task UpToDate_NoWarning()
    {
        using var env = await RemoteEnv.CreateAsync();

        Assert.Null(await env.CheckAsync());
    }

    [Fact]
    public async Task Ahead_NoWarning()
    {
        using var env = await RemoteEnv.CreateAsync();
        await env.CommitAsync(env.Local.Path, "local.txt");

        Assert.Null(await env.CheckAsync());
    }

    [Fact]
    public async Task Behind_RemoteCommitUnknownLocally_Warns()
    {
        using var env = await RemoteEnv.CreateAsync();
        var pushed = await env.PushFromOtherCloneAsync("other.txt");

        Assert.Equal(new RemoteBehind("origin/main", pushed), await env.CheckAsync());
    }

    [Fact]
    public async Task Behind_RemoteCommitKnownButNotInHead_Warns()
    {
        using var env = await RemoteEnv.CreateAsync();
        var commit = await env.CommitAsync(env.Local.Path, "local.txt");
        await env.GitAsync(env.Local.Path, "push", "-q", "origin", "main");
        await env.GitAsync(env.Local.Path, "reset", "-q", "--hard", "HEAD~1");

        Assert.Equal(new RemoteBehind("origin/main", commit), await env.CheckAsync());
    }

    [Fact]
    public async Task Diverged_Warns()
    {
        using var env = await RemoteEnv.CreateAsync();
        var pushed = await env.PushFromOtherCloneAsync("other.txt");
        await env.CommitAsync(env.Local.Path, "local.txt");

        Assert.Equal(new RemoteBehind("origin/main", pushed), await env.CheckAsync());
    }

    [Fact]
    public async Task NoRemote_NoWarning()
    {
        using var repo = await TempGitRepo.CreateAsync();

        Assert.Null(await new RemoteChecker(TimeProvider.System).CheckAsync(repo.Path, CancellationToken.None));
    }

    [Fact]
    public async Task DetachedHead_NoWarning()
    {
        using var env = await RemoteEnv.CreateAsync();
        await env.PushFromOtherCloneAsync("other.txt");
        await env.GitAsync(env.Local.Path, "checkout", "-q", "--detach");

        Assert.Null(await env.CheckAsync());
    }

    [Fact]
    public async Task UnreachableRemote_NoWarning()
    {
        using var env = await RemoteEnv.CreateAsync();
        await env.GitAsync(env.Local.Path, "remote", "set-url", "origin", Path.Combine(env.Local.Path, "missing.git"));

        Assert.Null(await env.CheckAsync());
    }

    [Fact]
    public async Task MissingDirectory_NoWarning()
    {
        using var dir = new TempDir();

        Assert.Null(await new RemoteChecker(TimeProvider.System)
            .CheckAsync(Path.Combine(dir.Path, "missing"), CancellationToken.None));
    }

    [Fact]
    public async Task RemoteAnswerIsCachedForSixtySeconds()
    {
        using var env = await RemoteEnv.CreateAsync();
        Assert.Null(await env.CheckAsync());
        var pushed = await env.PushFromOtherCloneAsync("other.txt");

        env.Time.Now += TimeSpan.FromSeconds(59);
        Assert.Null(await env.CheckAsync());

        env.Time.Now += TimeSpan.FromSeconds(2);
        Assert.Equal(new RemoteBehind("origin/main", pushed), await env.CheckAsync());

        // The local side is not cached: updating the checkout clears the warning at once.
        await env.GitAsync(env.Local.Path, "pull", "-q", "--ff-only");
        Assert.Null(await env.CheckAsync());
    }

    /// <summary>A repository whose main branch tracks a local bare repository.</summary>
    private sealed class RemoteEnv : IDisposable
    {
        private readonly TempDir _dir = new("capataz-remote");

        private RemoteEnv(TempGitRepo local)
        {
            Local = local;
            Checker = new RemoteChecker(Time, limit: TestTimeouts.Flow);
        }

        public TempGitRepo Local { get; }
        public MutableTime Time { get; } = new(DateTimeOffset.UnixEpoch);
        private RemoteChecker Checker { get; }
        private string Bare => Path.Combine(_dir.Path, "origin.git");

        public static async Task<RemoteEnv> CreateAsync()
        {
            var env = new RemoteEnv(await TempGitRepo.CreateAsync());
            await env.GitAsync(env._dir.Path, "init", "-q", "--bare", "-b", "main", env.Bare);
            await env.GitAsync(env.Local.Path, "remote", "add", "origin", env.Bare);
            await env.GitAsync(env.Local.Path, "push", "-q", "-u", "origin", "main");
            return env;
        }

        public Task<RemoteBehind?> CheckAsync() => Checker.CheckAsync(Local.Path, CancellationToken.None);

        public Task<string> GitAsync(string directory, params string[] args) => Local.Git.RunCheckedAsync(directory, args);

        public async Task<string> CommitAsync(string directory, string file)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, file), file);
            await GitAsync(directory, "add", "-A");
            await GitAsync(directory,
                "-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", file);
            return (await GitAsync(directory, "rev-parse", "HEAD")).Trim();
        }

        public async Task<string> PushFromOtherCloneAsync(string file)
        {
            var other = Path.Combine(_dir.Path, "other");
            await GitAsync(_dir.Path, "clone", "-q", Bare, other);
            var commit = await CommitAsync(other, file);
            await GitAsync(other, "push", "-q", "origin", "main");
            return commit;
        }

        public void Dispose()
        {
            Local.Dispose();
            _dir.Dispose();
        }
    }
}
