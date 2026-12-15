using System.Globalization;
using System.Text.RegularExpressions;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>What a git request asks for: <see cref="Operation"/> is "pull", "push" or "sync" (both).</summary>
/// <param name="Branch">The branch the request names ("main" or "master"), which must be the one checked out.</param>
public sealed partial record GitSyncRequest(string Operation, string? Branch)
{
    public const string Pull = "pull", Push = "push", Sync = "sync";

    public bool Pulls => Operation != Push;

    public bool Pushes => Operation != Pull;

    // Matched against lower-case text without accents. The whole request must be the git operation: anything else in it
    // ("como fazer push?", "faça push e abra um PR") is left to the usual path.
    private const string Courtesy = @"^(?:(?:por favor|pf|pode|poderia|consegue)[ ,]+)?";
    private const string Verb = @"(?:faca|faz|fazer|roda|rode|rodar|executa|execute|executar|da|de|manda|mande)";
    private const string Target = @"(?:\s+(?:na|da|do|no|pra|para|em|com|on|to|from)\s+(?:(?:a|o)\s+)?(?:branch\s+)?"
        + @"(?<target>main|master|origin|remoto|github|repositorio|repo))?";
    private const string End = @"(?:[ ,]+(?:por favor|pf|ai|agora))?\s*[.!?]*$";

    [GeneratedRegex(Courtesy + @"(?:" + Verb + @"\s+(?:(?:o|um)\s+)?)?(?:git\s+)?(?<a>pull|push)"
        + @"(?:(?:\s*(?:\be\b|\band\b|\+|&|,)\s*|\s+)(?:(?:depois|em seguida|then)\s+)?(?:" + Verb + @"\s+)?"
        + @"(?:(?:o|um)\s+)?(?:git\s+)?(?<b>pull|push))?" + Target + End)]
    private static partial Regex Commands();

    [GeneratedRegex(Courtesy + @"sincroniz(?:a|ar|e)(?:\s+(?:o\s+)?(?:repo|repositorio))?" + Target + End)]
    private static partial Regex Synchronize();

    /// <summary>The git operation <paramref name="prompt"/> asks for, or null when it asks for anything else.</summary>
    public static GitSyncRequest? Parse(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return null;
        var plain = PlainText.Fold(prompt.Trim());

        var match = Commands().Match(plain);
        string operation;
        if (match.Success)
        {
            var (a, b) = (match.Groups["a"].Value, match.Groups["b"].Value);
            operation = b.Length > 0 && b != a ? Sync : a;
        }
        else
        {
            match = Synchronize().Match(plain);
            // "sincroniza" alone could be about anything in the code: it needs to name the remote.
            if (!match.Success || match.Groups["target"].Value.Length == 0)
                return null;
            operation = Sync;
        }

        var target = match.Groups["target"].Value;
        return new GitSyncRequest(operation, target is "main" or "master" ? target : null);
    }
}

/// <summary>How a git request ended; <paramref name="FailureReason"/> is null when it was done.</summary>
public sealed record GitSyncOutcome(string? Report, string? FailureReason = null);

/// <summary>
/// Pulls and pushes the checked-out branch of the user's repository, without lead or worker. A merge is made and
/// verified in a temporary worktree; the user's folder only moves forward (<c>merge --ff-only</c>) once everything
/// passed, and the push is never forced.
/// </summary>
public sealed class GitSyncer(
    WorktreeManager worktrees,
    JobVerifier verifier,
    DataPaths paths,
    ILogger<GitSyncer> logger)
{
    private const int FailureTailLines = 15;

    private readonly GitClient _git = new();

    public async Task<GitSyncOutcome> RunAsync(
        string jobId, string repo, GitSyncRequest request, string? verifyCommand, CancellationToken ct)
    {
        var branchResult = await _git.RunAsync(repo, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct).ConfigureAwait(false);
        if (!branchResult.Success)
            return Fail("o repositório não está em uma branch (HEAD solto)");
        var branch = branchResult.StdOut.Trim();
        if (request.Branch is { } named && !string.Equals(named, branch, StringComparison.Ordinal))
            return Fail($"o pedido cita a branch '{named}', mas a branch atual é '{branch}'; troque de branch e peça de novo");

        var remote = await ConfigAsync(repo, $"branch.{branch}.remote", ct).ConfigureAwait(false);
        var remoteRef = await ConfigAsync(repo, $"branch.{branch}.merge", ct).ConfigureAwait(false);
        if (remote is null or "." || remoteRef is null)
            return Fail($"a branch '{branch}' não acompanha nenhuma branch remota");

        // A branch merged and deleted on the remote stays configured here, with or without a leftover tracking ref.
        // Exit code 2 is "no such ref"; any other failure is left for the fetch to report.
        var listed = await _git.RunAsync(repo, ["ls-remote", "--exit-code", remote, remoteRef], ct).ConfigureAwait(false);
        if (listed.ExitCode == 2)
            return Fail($"a branch remota que '{branch}' acompanha não existe mais em '{remote}' (apagada depois do merge?); " +
                "troque para outra branch e peça de novo");

        var fetch = await _git.RunAsync(repo, ["fetch", "--quiet", remote], ct).ConfigureAwait(false);
        if (!fetch.Success)
            return Fail($"git fetch falhou: {fetch.StdErr.Trim()}");

        var upstream = (await _git.RunCheckedAsync(repo, ["rev-parse", "--abbrev-ref", $"{branch}@{{upstream}}"], ct)
            .ConfigureAwait(false)).Trim();
        var start = await HeadAsync(repo, ct).ConfigureAwait(false);
        var counts = (await _git.RunCheckedAsync(repo, ["rev-list", "--left-right", "--count", $"{start}...{upstream}"], ct)
            .ConfigureAwait(false)).Split(['\t', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var ahead = int.Parse(counts[0], CultureInfo.InvariantCulture);
        var behind = int.Parse(counts[1], CultureInfo.InvariantCulture);

        if (!request.Pulls && behind > 0)
            return Fail($"'{upstream}' está {behind} commit(s) à frente; peça \"pull e push\"");

        var steps = new List<string> { $"Branch `{branch}`: {ahead} commit(s) locais e {behind} remotos em relação a `{upstream}`." };
        var push = request.Pushes && ahead > 0;
        if (behind == 0 && !push)
        {
            steps.Add(request.Pushes ? "Nada para enviar nem para trazer." : "Nada para trazer.");
            return Done(steps);
        }

        // The commit the branch will point at: the remote one, the local one or a merge of the two.
        var target = ahead == 0 && behind > 0
            ? (await _git.RunCheckedAsync(repo, ["rev-parse", upstream], ct).ConfigureAwait(false)).Trim()
            : start;
        if (ahead > 0 && behind > 0)
        {
            var path = paths.VerifyWorktree($"git-{jobId[^Math.Min(8, jobId.Length)..]}");
            await worktrees.RemoveWorktreeAsync(repo, path, CancellationToken.None).ConfigureAwait(false);
            await worktrees.CreateDetachedWorktreeAsync(repo, path, start, ct).ConfigureAwait(false);
            try
            {
                // With the user's identity: the merge is theirs, as if they had pulled.
                var merge = await _git.RunAsync(
                    path, ["merge", "--no-edit", "--no-stat", "-m", $"Merge remote-tracking branch '{upstream}'", upstream], ct)
                    .ConfigureAwait(false);
                if (!merge.Success)
                {
                    var unmerged = await _git.RunAsync(path, ["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false);
                    var files = unmerged.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    return Fail(files.Length > 0
                        ? $"conflito no merge com '{upstream}' em: {string.Join(", ", files)}; nada foi alterado"
                        : $"git merge falhou: {merge.StdErr.Trim()} {merge.StdOut.Trim()}; nada foi alterado");
                }
                target = await HeadAsync(path, ct).ConfigureAwait(false);
            }
            finally
            {
                await worktrees.RemoveWorktreeAsync(repo, path, CancellationToken.None).ConfigureAwait(false);
            }
            steps.Add($"Merge de `{upstream}` sem conflitos.");
        }

        if (push)
        {
            if (string.IsNullOrWhiteSpace(verifyCommand))
                steps.Add("Sem comando de teste ou build: enviado sem verificação.");
            else
            {
                var verification = await verifier.VerifyAsync(jobId, repo, target, verifyCommand, ct, baseCommit: start).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!verification.Passed)
                {
                    var tail = string.Join('\n', verification.OutputTail.TakeLast(FailureTailLines));
                    return Fail($"`{verifyCommand}` falhou; nada foi alterado nem enviado\n{tail}");
                }
                steps.Add($"`{verifyCommand}` passou.");
            }
        }

        if (target != start)
        {
            if (await HeadAsync(repo, ct).ConfigureAwait(false) != start)
                return Fail("a branch mudou durante a operação; nada foi alterado, peça de novo");
            var forward = await _git.RunAsync(repo, ["merge", "--ff-only", "--no-stat", target], ct).ConfigureAwait(false);
            if (!forward.Success)
                return Fail($"não foi possível atualizar a sua pasta (há alterações sem commit?): {forward.StdErr.Trim()}");
            steps.Add($"Pull feito: `{branch}` agora em `{Short(target)}`.");
        }

        if (push)
        {
            // A repeated push (a retry after a lost answer) must not push again when the remote is already there.
            var remoteHead = await _git.RunAsync(repo, ["ls-remote", remote, remoteRef], ct).ConfigureAwait(false);
            if (remoteHead.Success && remoteHead.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Split('\t')[0].Trim())
                    .Any(sha => string.Equals(sha, target, StringComparison.OrdinalIgnoreCase)))
            {
                logger.LogInformation("Job {JobId}: remote {Remote} is already at {Commit}; push skipped", jobId, remote, Short(target));
                steps.Add($"Já estava enviado: `{upstream}` já está em `{Short(target)}`.");
                return Done(steps);
            }

            var pushed = await _git.RunAsync(repo, ["push", "--quiet", remote, $"{target}:{remoteRef}"], ct).ConfigureAwait(false);
            if (!pushed.Success)
            {
                logger.LogWarning("Job {JobId}: push rejected: {Error}", jobId, pushed.StdErr);
                var kept = target != start ? " O pull ficou aplicado na sua pasta." : "";
                return Fail($"git push falhou: {pushed.StdErr.Trim()}{kept}");
            }
            steps.Add($"Push feito para `{upstream}` (`{Short(target)}`).");
        }
        else if (request.Pushes)
            steps.Add("Nada para enviar.");

        return Done(steps);
    }

    private async Task<string?> ConfigAsync(string repo, string key, CancellationToken ct)
    {
        var result = await _git.RunAsync(repo, ["config", "--get", key], ct).ConfigureAwait(false);
        return result.Success ? result.StdOut.Trim() : null;
    }

    private async Task<string> HeadAsync(string directory, CancellationToken ct) =>
        (await _git.RunCheckedAsync(directory, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();

    private static string Short(string commit) => commit[..Math.Min(10, commit.Length)];

    private static GitSyncOutcome Done(IEnumerable<string> steps) => new(string.Join('\n', steps.Select(s => $"- {s}")));

    private static GitSyncOutcome Fail(string reason) => new(null, reason);
}
