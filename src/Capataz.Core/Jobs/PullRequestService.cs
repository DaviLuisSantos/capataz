using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>
/// Publishes the integration branch of a finished job as a pull request of the origin remote. A conversation keeps one
/// pull request while it is open: a later job pushes to its branch, without force.
/// </summary>
public sealed partial class PullRequestService(
    JobService jobs,
    GitClient git,
    PullRequestClient client,
    IEventStore store,
    ILogger<PullRequestService> logger)
{
    private const int MaxTitleChars = 72;
    private const int MaxRequestChars = 600;

    [GeneratedRegex(@"<instruction:(?:[^<>]|<[^<>]*>)*>", RegexOptions.IgnoreCase)]
    private static partial Regex InstructionMarker();

    // A drive path, a UNC path or a path under the usual roots of Unix.
    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/][^\s""'`<>|()\[\]]*|\\\\[\w.$-]+\\[^\s""'`<>|()\[\]]*|(?<![\w.:/\\-])/(?:home|Users|tmp|var|mnt|root|opt|srv)/[^\s""'`<>|()\[\]]*")]
    private static partial Regex LocalPath();

    // The user and token a remote address may carry.
    [GeneratedRegex(@"(?<=://)[^/@\s]+@")]
    private static partial Regex Credentials();

    /// <param name="source">Who asked for it, as in job.merged: "ui", "cli", "mcp" or the loop.</param>
    public async Task<PullRequestResponse> OpenAsync(string jobId, CreatePullRequestRequest request, string source, CancellationToken ct)
    {
        var state = await jobs.GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new PullRequestResponse(PullRequestStatuses.NotFound, null, null, null, $"No job with id '{jobId}'.");
        if (!state.IsTerminal)
            return new PullRequestResponse(PullRequestStatuses.NotFinished, null, null, null, $"Job '{jobId}' is still running.");

        try
        {
            var repo = state.RepoPath;
            var branch = state.IntegrationBranch;
            var head = branch is null
                ? null
                : await git.RunAsync(repo, ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], ct).ConfigureAwait(false);
            if (branch is null || head is not { Success: true })
                return new PullRequestResponse(PullRequestStatuses.NoIntegration, null, null, branch, $"Job '{jobId}' has no integration branch.");
            var commit = head.StdOut.Trim();

            if (!(await git.RunAsync(repo, ["remote", "get-url", "origin"], ct).ConfigureAwait(false)).Success)
                return Failed(jobId, null, branch, "The repository has no 'origin' remote.");

            var known = await KnownAsync(state, ct).ConfigureAwait(false);
            // A merged or closed one takes no more work: this delivery gets its own.
            if (known is not null && await client.StatusAsync(repo, known.Number, ct).ConfigureAwait(false) is { IsOpen: false })
                known = null;
            var target = known?.Branch ?? branch;
            var push = await git.RunAsync(repo, ["push", "origin", $"{commit}:refs/heads/{target}"], ct).ConfigureAwait(false);
            if (!push.Success)
                return Failed(jobId, known, target, $"git push failed: {push.StdErr.Trim()}");

            if (known is not null)
            {
                await RecordAsync(jobId, new JobPullRequest(known.Number, known.Url, target, commit, PullRequestStatuses.Updated, source))
                    .ConfigureAwait(false);
                return new PullRequestResponse(PullRequestStatuses.Updated, known.Number, known.Url, target, null);
            }

            var created = await client.CreateAsync(repo, target, request.Base,
                string.IsNullOrWhiteSpace(request.Title) ? Title(state) : request.Title.Trim(),
                request.Body ?? Body(state), request.Draft, ct).ConfigureAwait(false);
            if (created is not { Error: null, Number: { } number, Url: { } url })
                return Failed(jobId, null, target, created.Error ?? "gh did not open the pull request.");

            await RecordAsync(jobId, new JobPullRequest(number, url, target, commit, PullRequestStatuses.Opened, source))
                .ConfigureAwait(false);
            return new PullRequestResponse(PullRequestStatuses.Opened, number, url, target, null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Job {JobId}: the pull request was not opened", jobId);
            return Failed(jobId, null, state.IntegrationBranch, e.Message);
        }
    }

    /// <summary>The first line of the request, without local paths, cut to the size of a title.</summary>
    public static string Title(JobState state)
    {
        var line = Public(state.Prompt, state.RepoPath)
            .Split('\n')
            .Select(l => l.Trim().TrimStart('#').Trim())
            .FirstOrDefault(l => l.Length > 0) ?? $"Job {state.Id}";
        return Cut(line, MaxTitleChars);
    }

    /// <summary>The request in short, the subtasks and the result of the checks: no local path and no log.</summary>
    public static string Body(JobState state)
    {
        var body = new StringBuilder();
        body.Append("## Request\n\n").Append(Cut(Public(state.Prompt, state.RepoPath), MaxRequestChars)).Append('\n');

        var done = state.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded).ToList();
        if (done.Count > 0)
        {
            body.Append("\n## Changes\n\n");
            foreach (var subtask in done)
                body.Append("- ").Append(Public(subtask.Title, state.RepoPath)).Append('\n');
        }

        body.Append("\n## Verification\n\n");
        body.Append(state.Status != JobStatus.Completed ? "- The job did not complete: the delivery was not verified.\n"
            : string.IsNullOrWhiteSpace(state.TestCommand) ? "- Not tested: the job had no test command.\n"
            : "- Tests passed.\n");
        foreach (var check in state.Checks)
            body.Append("- ").Append(check.Stage).Append(": ").Append(check.Passed ? "passed" : "failed").Append('\n');
        return body.ToString();
    }

    // The pull request of the job, or of the closest earlier job of its conversation that has one.
    private async Task<JobPullRequest?> KnownAsync(JobState state, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { state.Id };
        var current = state;
        while (current.PullRequest is null)
        {
            if (string.IsNullOrWhiteSpace(current.ContinuesFrom) || !seen.Add(current.ContinuesFrom)
                || await jobs.GetAsync(current.ContinuesFrom, ct).ConfigureAwait(false) is not { } earlier)
                return null;
            current = earlier;
        }
        return current.PullRequest;
    }

    // Recorded also when the caller gave up: the pull request exists on GitHub by now.
    private Task RecordAsync(string jobId, JobPullRequest pullRequest) =>
        store.AppendAsync(jobId, JobEventTypes.JobPullRequest, pullRequest, new EventScope(jobId, null), CancellationToken.None);

    private PullRequestResponse Failed(string jobId, JobPullRequest? known, string? branch, string message)
    {
        var clean = Credentials().Replace(message, "");
        logger.LogWarning("Job {JobId}: the pull request failed: {Message}", jobId, clean);
        return new PullRequestResponse(PullRequestStatuses.Failed, known?.Number, known?.Url, branch, clean);
    }

    private static string Public(string text, string repo)
    {
        var clean = InstructionMarker().Replace(text, "");
        var root = repo.TrimEnd('/', '\\');
        if (root.Length > 1)
        {
            clean = clean.Replace(root.Replace('/', '\\'), ".", StringComparison.OrdinalIgnoreCase)
                .Replace(root.Replace('\\', '/'), ".", StringComparison.OrdinalIgnoreCase);
        }
        return LocalPath().Replace(clean, "[local path]").Replace("\r", "").Trim();
    }

    private static string Cut(string text, int max)
    {
        if (text.Length <= max)
            return text;
        var end = max - 3;
        if (char.IsHighSurrogate(text[end - 1]))
            end--;
        return text[..end].TrimEnd() + "...";
    }
}
