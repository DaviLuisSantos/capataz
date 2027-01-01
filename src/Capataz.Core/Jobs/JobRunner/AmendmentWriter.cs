using System.Diagnostics;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>What a job has besides its plan: the merges while it runs and the changes to the plan, asking a lead for the subtasks no rule can write.</summary>
internal sealed class AmendmentWriter(
    IEventStore store, LeadSelector selector, LeadPreparation preparation, LeadWorkerList workerList,
    LeadCheckouts checkouts, LeadCaller caller, SwarmPlanner swarm, WorktreeManager worktrees, JobVerifier verifier,
    IRepairEngine repairs, SubtaskSteerer steerer, DataPaths paths, IOptions<CapatazOptions> options, ILogger logger)
{
    /// <summary>A lead whose provider fails hands the question to the next one, this many times.</summary>
    private const int MaxCalls = 3;

    /// <summary>Null when the plan of the job runs as it is and is merged at the end.</summary>
    internal async Task<SwarmRun?> ForAsync(string jobId, JobCreated job, Plan plan)
    {
        var o = options.Value.Swarm;
        var split = swarm.ModeOf(job) != SwarmModes.Off && plan.Subtasks.Count >= 2;
        // The members of a team are not replaced by subtasks without an owner.
        var shrink = options.Value.Repair.ShrinkOnFailure && o.MaxAmendments > 0 && !plan.Atomic && job.Team is null
            && !job.Question && !job.Chat && job.Race is not > 1 && JobKinds.Normalize(job.Kind) == JobKinds.Code;
        if (plan.Atomic || (!split && !shrink))
            return null;
        var protect = ProtectedFiles.For(options.Value.ProtectedFiles, job.Prompt);
        var earlier = await store.ReadJobAsync(jobId, 0, CancellationToken.None).ConfigureAwait(false);
        // One question at a time: the folder of the lead is one per job.
        var turn = new SemaphoreSlim(1, 1);
        return new SwarmRun(
            plan,
            o.MaxAmendments <= 0 ? null : new Replanner(o.MaxAmendments, o.MaxAddedSubtasks, path => protect?.Ci == true && TestGuard.IsCiFile(path), earlier,
                shrink, shrinkOnly: !split,
                reorders: string.Equals(o.OutOfScope, SwarmOutOfScope.Replan, StringComparison.OrdinalIgnoreCase),
                exclusive: ExclusiveResources.Of(job.RepoPath)),
            async (ask, ct) =>
            {
                await turn.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return await WriteAsync(jobId, job, ask, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Job {JobId}: no lead could be asked about the subtask {SubtaskId}", jobId, ask.Subtask.Id);
                    return new AmendmentDraft(null, ex.Message);
                }
                finally
                {
                    turn.Release();
                }
            },
            job.AllowedWorkers,
            split ? new MergeLane(jobId, job, store, repairs, worktrees, paths, Check(jobId, job), logger) : null,
            split ? (subtaskId, text, ct) => steerer.TellAsync(jobId, subtaskId, text, ct) : null,
            ShareWorkers: split && job.Caller?.Plan is null && earlier.All(e => e.Type != JobEventTypes.PlanApproved));
    }

    private Func<string, CancellationToken, Task<VerificationResult>>? Check(string jobId, JobCreated job) =>
        CompileCheck.CommandFor(job.RepoPath, job.BuildCommand, job.TestCommand) is { } command
            ? (commit, ct) => verifier.VerifyQuietAsync(jobId, job.RepoPath, commit, command, "lane", ct)
            : null;

    private async Task<AmendmentDraft> WriteAsync(string jobId, JobCreated job, AmendmentAsk ask, CancellationToken ct)
    {
        var (workers, signals) = await workerList.LeadWorkersAsync(job, ct).ConfigureAwait(false);
        var repoMap = await preparation.RepoMapAsync(job, ct).ConfigureAwait(false);
        var amendment = AmendmentPrompt.Describe(ask, await DiffAsync(job, ask, ct).ConfigureAwait(false));
        await using var checkout = await checkouts.LeadCheckoutAsync(jobId, job, ct).ConfigureAwait(false);
        var inputs = new LeadInputs(
            checkout.Directory, job.Prompt, null, workers, signals, repoMap, null, null, null, null, options.Value.Lead.Lean,
            HasLikelyFiles: false, checkout.HasTexts);

        var failedLeads = new Dictionary<string, LeadFailure>(StringComparer.OrdinalIgnoreCase);
        LeadUsage? usage = null;
        string? error = null;
        for (var call = 1; call <= MaxCalls; call++)
        {
            var (lead, model, choice, leadsOut) = await selector.ChooseAsync(jobId, job, 1, failedLeads, [], ct).ConfigureAwait(false);
            // The job does not stop to wait for quota: the others go on.
            if (lead is null)
                return new AmendmentDraft(null, leadsOut?.Reason ?? choice.StopReason ?? error, usage, NoLead: true);
            var result = await caller.AskAsync(
                jobId, job, inputs, lead, model, choice.Route.Effort, 1, null, outOfTurns: false, live: null, Stopwatch.StartNew(), ct,
                amendment).ConfigureAwait(false);
            // One event has one usage: the calls that failed on their provider are added to the one that answered.
            usage = usage is null ? result.Usage : result.Usage with
            {
                CostUsd = usage.CostUsd is null ? result.Usage.CostUsd : usage.CostUsd + (result.Usage.CostUsd ?? 0m),
                Tokens = usage.Tokens is null ? result.Usage.Tokens : result.Usage.Tokens is null ? usage.Tokens : usage.Tokens.Add(result.Usage.Tokens),
                DurationMs = usage.DurationMs + result.Usage.DurationMs,
            };
            var elsewhere = await selector.RecordAsync(jobId, job, lead, result, failedLeads, ct).ConfigureAwait(false);
            if (result.Plan is { } plan)
                return new AmendmentDraft(
                    plan.Subtasks is [{ Id: AmendmentPrompt.NothingMissing }] ? [] : plan.Subtasks, null, usage);
            error = result.Error ?? "the lead returned no plan";
            if (!elsewhere)
                break;
        }
        return new AmendmentDraft(null, error, usage);
    }

    /// <summary>What the subtask changed; null when it left no commit or it cannot be read.</summary>
    private async Task<string?> DiffAsync(JobCreated job, AmendmentAsk ask, CancellationToken ct)
    {
        if (ask.Commit is not { } commit)
            return null;
        try
        {
            // Its first parent already has the work of what it depends on.
            return await worktrees.DiffAsync(job.RepoPath, ask.Subtask.DependsOn.Count == 0 ? ask.Base ?? job.BaseCommit : $"{commit}~1", commit, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read what the subtask {SubtaskId} changed", ask.Subtask.Id);
            return null;
        }
    }
}
