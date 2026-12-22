using System.Collections.Concurrent;
using Capataz.Core.Processes;

namespace Capataz.Core.Git;

/// <summary>The remote commit of <paramref name="Upstream"/> that the local branch does not contain.</summary>
public sealed record RemoteBehind(string Upstream, string RemoteCommit);

/// <summary>Tells whether the checkout is behind its remote (see <see cref="RemoteChecker"/>).</summary>
public interface IRemoteChecker
{
    Task<RemoteBehind?> CheckAsync(string repo, CancellationToken ct);
}

/// <summary>
/// Tells whether the upstream of the current branch has commits the checkout lacks, using <c>ls-remote</c>
/// (never fetching). It is only a warning: anything that goes wrong means "no warning".
/// </summary>
public sealed class RemoteChecker(TimeProvider time, string executable = "git", TimeSpan? limit = null) : IRemoteChecker
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time = time;
    private readonly string _executable = executable;
    private readonly TimeSpan _limit = limit ?? TimeSpan.FromSeconds(5);

    // Only the network answer is cached (failures too); the local comparison is redone, so a pull clears the warning.
    private readonly ConcurrentDictionary<(string Repo, string Remote, string Ref), (DateTimeOffset At, string? Commit)> _cache = new();

    public async Task<RemoteBehind?> CheckAsync(string repo, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var limit = new CancellationTokenSource(_limit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await CompareAsync(repo, ct, linked.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<RemoteBehind?> CompareAsync(string repo, CancellationToken caller, CancellationToken ct)
    {
        // Fails on a detached HEAD and outside a repository.
        var head = await GitAsync(repo, ["symbolic-ref", "-q", "HEAD"], ct).ConfigureAwait(false);
        const string heads = "refs/heads/";
        if (head.ExitCode != 0 || !head.Output.StartsWith(heads, StringComparison.Ordinal))
            return null;
        var branch = head.Output[heads.Length..];

        var remote = (await GitAsync(repo, ["config", "--get", $"branch.{branch}.remote"], ct).ConfigureAwait(false)).Output;
        var merge = (await GitAsync(repo, ["config", "--get", $"branch.{branch}.merge"], ct).ConfigureAwait(false)).Output;
        // "." is an upstream that is another local branch.
        if (remote is "" or "." || merge.Length == 0)
            return null;

        var commit = await RemoteCommitAsync(repo, remote, merge, caller, ct).ConfigureAwait(false);
        if (commit is null)
            return null;

        var exists = await GitAsync(repo, ["cat-file", "-e", $"{commit}^{{commit}}"], ct).ConfigureAwait(false);
        if (exists.ExitCode == 0)
        {
            // 0: HEAD contains it; 1: it does not; anything else is an error.
            var ancestor = await GitAsync(repo, ["merge-base", "--is-ancestor", commit, "HEAD"], ct).ConfigureAwait(false);
            if (ancestor.ExitCode != 1)
                return null;
        }

        var shortRef = merge.StartsWith(heads, StringComparison.Ordinal) ? merge[heads.Length..] : merge;
        return new RemoteBehind($"{remote}/{shortRef}", commit);
    }

    private async Task<string?> RemoteCommitAsync(
        string repo, string remote, string merge, CancellationToken caller, CancellationToken ct)
    {
        var key = (Path.GetFullPath(repo), remote, merge);
        if (_cache.TryGetValue(key, out var cached) && _time.GetUtcNow() - cached.At < CacheFor)
            return cached.Commit;

        var environment = await NoPromptEnvironmentAsync(repo, ct).ConfigureAwait(false);
        string? commit = null;
        try
        {
            var result = await GitAsync(repo,
                ["-c", "credential.interactive=false", "ls-remote", "--", remote, merge], ct, environment).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                // The pattern also matches the tail of longer ref names, so compare the whole name.
                commit = result.Output.Split('\n')
                    .Select(line => line.Trim().Split('\t'))
                    .FirstOrDefault(parts => parts.Length == 2 && parts[1] == merge)?[0];
            }
        }
        finally
        {
            // A timeout is remembered too, so an unreachable remote does not cost the full limit on every call.
            if (!caller.IsCancellationRequested)
                _cache[key] = (_time.GetUtcNow(), commit);
        }

        return commit;
    }

    /// <summary>Environment that makes git and ssh fail instead of asking for credentials.</summary>
    private async Task<Dictionary<string, string?>> NoPromptEnvironmentAsync(string repo, CancellationToken ct)
    {
        var environment = new Dictionary<string, string?>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GCM_INTERACTIVE"] = "never",
            // Empty disables any askpass program, including core.askPass.
            ["GIT_ASKPASS"] = "",
        };

        // The user's own ssh command wins; only the default one is put in batch mode.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_SSH_COMMAND"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_SSH"))
            && (await GitAsync(repo, ["config", "--get", "core.sshCommand"], ct).ConfigureAwait(false)).Output.Length == 0)
        {
            environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes";
        }

        return environment;
    }

    private async Task<(int ExitCode, string Output)> GitAsync(
        string repo, IReadOnlyList<string> args, CancellationToken ct, Dictionary<string, string?>? environment = null)
    {
        environment ??= new Dictionary<string, string?>();
        // A partial clone would otherwise download the object being looked up.
        environment["GIT_NO_LAZY_FETCH"] = "1";
        var spec = new ProcessSpec
        {
            FileName = _executable,
            Arguments = args,
            WorkingDirectory = repo,
            Environment = environment,
        };
        var output = new List<string>();
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                if (line.Stream == OutputStream.StdOut)
                    output.Add(line.Text);
                return ValueTask.CompletedTask;
            },
            null,
            ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (result.ExitCode, string.Join('\n', output).Trim());
    }
}
