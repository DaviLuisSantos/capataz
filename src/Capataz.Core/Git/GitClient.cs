using System.Diagnostics;
using System.Text;
using Capataz.Core.Processes;

namespace Capataz.Core.Git;

public sealed record GitResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Success => ExitCode == 0;
}

public sealed class GitException(string message) : Exception(message);

/// <summary>Thin wrapper over the git CLI. Reads whole outputs (diffs must keep their exact bytes).</summary>
public sealed class GitClient(string executable = "git")
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Answers a call (directory, arguments, environment) without starting git; null lets git answer. Only the tests set
    /// it: a process per call is most of the time of a test suite that makes tens of thousands of them.
    /// </summary>
    public static Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?, GitResult?>? InProcess { get; set; }

    public Task<GitResult> RunAsync(string workingDirectory, IEnumerable<string> args, CancellationToken cancellationToken = default) =>
        RunAsync(workingDirectory, args, null, cancellationToken);

    /// <param name="environment">Variables set for this call only, such as GIT_INDEX_FILE.</param>
    public async Task<GitResult> RunAsync(
        string workingDirectory, IEnumerable<string> args, IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken = default)
    {
        if (InProcess is { } inProcess && executable == "git")
        {
            cancellationToken.ThrowIfCancellationRequested();
            var list = args as IReadOnlyList<string> ?? [.. args];
            args = list;
            // On another thread: the callers count on a call that does not block.
            if (await Task.Run(() => inProcess(workingDirectory, list, environment), cancellationToken).ConfigureAwait(false) is { } answer)
                return answer;
        }

        var utf8 = new UTF8Encoding(false);
        var psi = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        // A long data directory plus a deep repository passes Windows' 260 characters; git ignores this elsewhere.
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.longpaths=true");
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["LC_ALL"] = "C";
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
            psi.Environment[key] = value;

        using var process = Process.Start(psi) ?? throw new GitException("Failed to start git.");
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(DefaultTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ProcessRunner.KillTree(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new GitException($"git {string.Join(' ', psi.ArgumentList)} timed out.");
        }

        return new GitResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    public async Task<string> RunCheckedAsync(string workingDirectory, IEnumerable<string> args, CancellationToken cancellationToken = default)
    {
        var list = args.ToList();
        var r = await RunAsync(workingDirectory, list, cancellationToken).ConfigureAwait(false);
        if (!r.Success)
            throw new GitException($"git {string.Join(' ', list)} failed ({r.ExitCode}): {r.StdErr.Trim()}");
        return r.StdOut;
    }
}
