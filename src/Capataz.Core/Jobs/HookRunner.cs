using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Runs the hooks a repository declares in <c>.capataz.json</c>, only with <see cref="HookOptions.Enabled"/>. The configuration
/// is always read from the repository itself, never from a worktree: the worker can edit the copy there.
/// </summary>
public sealed class HookRunner(ICommandRunner commands, IOptions<CapatazOptions> options)
{
    public const string PreVerify = "preVerify";
    public const string PostMerge = "postMerge";
    public const string OnFailure = "onFailure";

    private const int TailLines = 20;

    public bool Enabled => options.Value.Hooks.Enabled;

    /// <summary>The hooks of the repository; null when it declares none or its configuration cannot be read.</summary>
    public static RepoHooks? Load(string repoDir)
    {
        try
        {
            return RepoConfig.Load(repoDir)?.Hooks;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs <paramref name="hooks"/> in order in <paramref name="directory"/> and stops at the first that fails. One result
    /// per hook that ran; a program that cannot start is a failed result, not an exception.
    /// </summary>
    /// <param name="variables">Added to the environment of each hook, besides <c>CAPATAZ_HOOK</c>.</param>
    public async Task<IReadOnlyList<HookFinished>> RunAsync(
        string hook, IReadOnlyList<RepoHook>? hooks, string directory, CancellationToken ct,
        IReadOnlyDictionary<string, string?>? variables = null)
    {
        if (!Enabled || hooks is not { Count: > 0 })
            return [];

        var environment = new Dictionary<string, string?>(variables ?? new Dictionary<string, string?>()) { ["CAPATAZ_HOOK"] = hook };
        var finished = new List<HookFinished>();
        foreach (var declared in hooks)
        {
            var seconds = declared.TimeoutSeconds is { } own and > 0 ? own : Math.Max(1, options.Value.Hooks.DefaultTimeoutSeconds);
            var command = string.Join(' ', (declared.Args ?? []).Prepend(declared.Command));
            HookFinished result;
            try
            {
                var run = await commands.RunAsync(
                    declared.Command, declared.Args ?? [], directory, TimeSpan.FromSeconds(seconds), environment, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                string[] tail = [.. new[] { run.StdOut, run.StdErr }
                    .SelectMany(text => text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    .Select(line => line.TrimEnd('\r'))
                    .TakeLast(TailLines)];
                result = new HookFinished(hook, command, run.ExitCode, run.TimedOut, (long)run.Duration.TotalMilliseconds, tail);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = new HookFinished(hook, command, -1, false, 0, [ex.Message]);
            }

            finished.Add(result);
            if (!Succeeded(result))
                break;
        }
        return finished;
    }

    /// <summary>The <see cref="Verification.Verifier.PreVerify"/> step: hooks of <paramref name="repo"/>, run in the worktree.</summary>
    public async Task<(bool Ok, IReadOnlyList<string> Tail)> PreVerifyAsync(string repo, string worktree, CancellationToken ct)
    {
        var finished = await RunAsync(PreVerify, Load(repo)?.PreVerify, worktree, ct,
            new Dictionary<string, string?> { ["CAPATAZ_REPO"] = repo }).ConfigureAwait(false);
        if (finished.Count == 0 || Succeeded(finished[^1]))
            return (true, []);

        var failed = finished[^1];
        var timedOut = failed.TimedOut ? ", timed out" : "";
        return (false, [$"The {PreVerify} hook failed (exit code {failed.ExitCode}{timedOut}): {failed.Command}", .. failed.OutputTail]);
    }

    private static bool Succeeded(HookFinished hook) => hook is { ExitCode: 0, TimedOut: false };
}
