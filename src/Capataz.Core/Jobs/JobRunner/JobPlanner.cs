using System.Diagnostics;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Gets the plan of a job: the fixed one of a race or of a job that skips the lead, a reused one, or the lead's.</summary>
internal sealed class JobPlanner(
    JobEventLog eventLog, LeadSelector selector, LeadPreparation preparation, LeadWorkerList workerList, LeadCheckouts checkouts,
    LeadCaller caller, EarlySubtasks earlySubtasks, PlanReuser reuser, SwarmPlanner swarm, IWorkerCatalog? catalog, IKindRegistry kinds,
    IOptions<CapatazOptions> options, Func<JobCreated, CancellationToken, Task<IReadOnlyList<WorkspaceAttachment>>> attachments,
    TimeProvider time, ILogger logger)
{
    /// <summary>How many files the search of the request adds (<see cref="LexicalPrefetch"/>).</summary>
    private const int MaxLikelyFiles = 8;

    /// <summary>The same search when it takes the place of an explorer that gave nothing.</summary>
    private const int MaxSearchedFiles = 24;

    /// <summary>Told to a lead whose plan had only exploration.</summary>
    internal const string ExploredForLead =
        "The plan only explored the repository. That exploration was done: its result is in the explorer handoff. Plan the changes now; every subtask must change files.";

    /// <summary>How many of the paths a request cites are looked up in the base commit.</summary>
    private const int MaxCitedFiles = 50;

    internal static bool ShouldStage(JobCreated job, SwarmOptions settings) =>
        (job.Approval ?? (SwarmModes.Normalize(job.Swarm ?? settings.Mode) != SwarmModes.Off ? settings.Approval : "automatic")) == "staged";

    /// <summary>Returns the validated plan, or null after writing job.failed (after plan.rejected when no plan was valid).</summary>
    /// <param name="early">
    /// Receives the subtasks started while the plan was streamed and kept by the final plan (see
    /// <see cref="LeadOptions.StreamPlan"/>); null = the plan is not streamed.
    /// </param>
    internal async Task<Plan?> PlanAsync(
        string jobId, JobCreated job, string? context, Task<string?> memoryTask, Task<BoardNote?> sessionsTask, CancellationToken ct,
        List<EarlySubtask>? early = null)
    {
        // Subtasks started early by the attempt under way; the final plan keeps or discards them.
        var live = new List<EarlySubtask>();
        try
        {
            return await PlanCoreAsync(jobId, job, context, memoryTask, sessionsTask, ct, early, live).ConfigureAwait(false);
        }
        catch
        {
            await earlySubtasks.DiscardAsync(jobId, job.RepoPath, live, EarlyDiscardReasons.Stopped).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<Plan?> PlanCoreAsync(
        string jobId, JobCreated job, string? context, Task<string?> memoryTask, Task<BoardNote?> sessionsTask, CancellationToken ct,
        List<EarlySubtask>? early, List<EarlySubtask> live)
    {
        if (job.Team is { Mode: TeamModes.Seed } seed)
        {
            var seeded = PlanValidator.Validate(TeamPlanning.SeedPlan(seed), job.AllowedWorkers, qualityGates: seed.QualityGates);
            if (!seeded.IsValid || seeded.Plan is null)
            {
                await RejectPlanAsync(jobId, string.Join("; ", seeded.Errors), []).ConfigureAwait(false);
                return null;
            }
            await eventLog.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, seeded.Plan, seeded.AddedDependencies, [])).ConfigureAwait(false);
            return seeded.Plan;
        }
        // A race does not ask the lead: every contestant gets the whole request.
        if (job.Race is > 1)
            return await RaceAsync(jobId, job).ConfigureAwait(false);

        // The caller wrote the plan: neither the lead nor an earlier plan is asked.
        if (job.Caller?.Plan is { } theirs)
            return await CallerPlanAsync(jobId, job, theirs, ct).ConfigureAwait(false);

        if (job.SkipPlan)
        {
            var plan = SyntheticPlan(job, await ContextFilesAsync(job, ct).ConfigureAwait(false));
            await eventLog.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], [])).ConfigureAwait(false);
            return plan;
        }

        var lean = options.Value.Lead.Lean;
        var leadPrompt = JobPrompts.WithConversation(job.Prompt, context);
        preparation.PrewarmVerification(jobId, job);
        // The map, the workers and the checkout do not depend on each other. A reused plan needs only the workers, so the
        // map and the checkout start after the lookup.
        var workersTask = workerList.LeadWorkersAsync(job, ct);
        var kind = kinds.Resolve(JobKinds.Normalize(job.Kind), null);
        string? cacheKey = null;
        try
        {
            cacheKey = PlanCache.Key(
                leadPrompt + (job.Team is { } team ? TeamPlanning.CaptainContext(team) : ""), job.BaseCommit, job.AllowedWorkers, selector.Configured.Name, selector.Configured.ConfiguredModel(options.Value),
                job.BuildCommand, job.PriorFailure, job.ReproTest, job.Question, ArmStatistics.RepoKey(job.RepoPath),
                job.ExecutesPlan, job.Kind, kind.LeadRules,
                WorkspaceAttachments.Fingerprint(await attachments(job, ct).ConfigureAwait(false)), swarm.ModeOf(job));
        }
        // With no key this plan is not reused either: nobody knows which texts it was made from.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Job {JobId}: an attached text could not be read, so no earlier plan is reused", jobId);
        }
        if (cacheKey is not null
            && await reuser.ReusedPlanAsync(jobId, job, cacheKey, workersTask, kind, ct).ConfigureAwait(false) is { } reused)
            return reused;
        var mapTask = preparation.RepoMapAsync(job, ct);
        // The lead explores the commit the job starts from, which may differ from what the repository has checked out.
        var checkoutTask = checkouts.LeadCheckoutAsync(jobId, job, ct);
        var webResearchTask = preparation.WebResearchAsync(jobId, job, ct);
        var couplingTask = swarm.CouplingAsync(job, ct);
        try
        {
            await Task.WhenAll(mapTask, workersTask, checkoutTask, memoryTask, sessionsTask, webResearchTask, couplingTask).ConfigureAwait(false);
        }
        catch
        {
            if (checkoutTask.IsCompletedSuccessfully)
                await checkoutTask.Result.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        var repoMap = mapTask.Result;
        var (workers, workerSignals) = workersTask.Result;
        await using var checkout = checkoutTask.Result;

        // Read-only runs in the lead's checkout, whose handoff goes into the lead prompt: one for the explorer arm of the trial,
        // several for a job that may be split. The arm without an explorer never has any.
        var explorers = options.Value.Swarm.Explorers;
        var explorerHandoff = job.ExplorerTrial is { Arm: not ExplorerTrial.Explorer }
            ? null
            : await preparation.ExploreAsync(
                jobId, job, checkout.Directory, job.ExplorerTrial?.Worker,
                swarm.ModeOf(job) != SwarmModes.Off && explorers > 0 ? ExplorerSwarm.DefaultFocuses(explorers) : null,
                repoMap, ct).ConfigureAwait(false);
        var likelyFiles = await LexicalPrefetch.RankAsync(checkout.Directory, job.Prompt, MaxLikelyFiles, ct).ConfigureAwait(false);
        var referencedFiles = await ReferencedFilesAsync(checkout.Directory, leadPrompt, job.RepoPath, likelyFiles, ct).ConfigureAwait(false);
        var inputs = new LeadInputs(
            checkout.Directory, leadPrompt, context, workers, workerSignals, repoMap, memoryTask.Result, webResearchTask.Result,
            explorerHandoff, referencedFiles, lean, likelyFiles.Count > 0, checkout.HasTexts, couplingTask.Result?.Central,
            sessionsTask.Result?.Text);

        // With StreamPlan, root subtasks start while the lead writes the plan (a question or a plan to approve runs nothing).
        // A kind with a contract needs the whole plan first: it says which subtask owns the contract. So does the gate, which may
        // put the roots in sequence.
        var streamPlan = early is not null && options.Value.Lead.StreamPlan && !job.Question && !job.PlanOnly
            && !kind.RequiresContract && !kind.ContractWhenSplit && swarm.ModeOf(job) != SwarmModes.Auto;

        var attempts = new List<LeadUsage>();
        string? previousError = null;
        // Running out of turns gets one extra attempt per job, told to answer without exploring.
        var replanned = false;
        var outOfTurns = false;
        // A plan that only explores is explored, once per job, and asked for again.
        var explored = false;
        var maxAttempts = JobRunner.MaxPlanAttempts;
        // Leads out for this job: each one that failed on its provider hands the plan to the next that has not.
        var failedLeads = new Dictionary<string, LeadFailure>(StringComparer.OrdinalIgnoreCase);
        // Leads whose plan was invalid while another one was left to try.
        var rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // When the job first waited for quota: the ceiling counts from here, over every wait of the job.
        DateTimeOffset? waitingSince = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var (chosen, planModel, choice, leadsOut) = await selector.ChooseAsync(jobId, job, attempt, failedLeads, rejected, ct).ConfigureAwait(false);
            if (leadsOut is not null)
            {
                waitingSince ??= time.GetUtcNow();
                if (!await WaitForQuotaAsync(jobId, job, leadsOut, failedLeads, waitingSince.Value, ct).ConfigureAwait(false))
                    return null;
                attempt--; // the wait is not an attempt
                continue;
            }
            if (chosen is not { } active)
            {
                await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed,
                    new JobFailed($"plan not requested: {choice.StopReason}", [], JobScheduler.StopKind(choice.StopReason), null, FailureCategoryClassifier.Classify($"plan not requested: {choice.StopReason}"))).ConfigureAwait(false);
                return null;
            }

            await eventLog.AppendAsync(jobId, JobEventTypes.PlanRequested, new PlanRequested(
                attempt, active.Name, lean, previousError, choice.Route, planModel ?? active.ConfiguredModel(options.Value))).ConfigureAwait(false);

            var clock = Stopwatch.StartNew();
            var result = await caller.AskAsync(
                jobId, job, inputs, active, planModel, choice.Route.Effort, attempt, previousError, outOfTurns,
                streamPlan ? live : null, clock, ct).ConfigureAwait(false);
            attempts.Add(result.Usage);
            outOfTurns = false;

            if (await selector.RecordAsync(jobId, job, active, result, failedLeads, ct).ConfigureAwait(false))
                maxAttempts++;

            if (result.Plan is null)
            {
                await earlySubtasks.DiscardAsync(jobId, job.RepoPath, live, EarlyDiscardReasons.PlanInvalid).ConfigureAwait(false);
                previousError = result.Error ?? "the lead returned no plan";
                if (result.HitMaxTurns && !replanned && options.Value.Lead.ReplanOnMaxTurns)
                {
                    replanned = outOfTurns = true;
                    if (attempt == maxAttempts)
                        maxAttempts++;
                    await eventLog.AppendAsync(jobId, JobEventTypes.PlanReplan, new PlanReplan(attempt, previousError)).ConfigureAwait(false);
                }
                continue;
            }

            var teamPlan = TeamPlanning.ApplyMembers(result.Plan, job.Team);
            var validation = PlanValidator.Validate(teamPlan, workers, job.Prompt, p => ReferencedFilesReader.Exists(checkout.Directory, p), kind,
                qualityGates: job.Team?.QualityGates == true,
                verified: !string.IsNullOrWhiteSpace(job.BuildCommand) || !string.IsNullOrWhiteSpace(job.TestCommand),
                exclusive: ExclusiveResources.Of(job.RepoPath));
            if (validation.IsValid && validation.Plan is { } checkedPlan)
            {
                var (valid, added, decision) = await swarm.ShapeAsync(job, checkedPlan, validation.AddedDependencies, ct).ConfigureAwait(false);
                var kept = await earlySubtasks.KeepAsync(jobId, job.RepoPath, live, valid).ConfigureAwait(false);
                early?.AddRange(kept);
                var firstMs = kept.Count > 0 ? kept.Min(k => k.ElapsedMs) : clock.ElapsedMilliseconds;
                await eventLog.AppendAsync(jobId, JobEventTypes.PlanCreated,
                    new PlanCreated(attempt, valid, added, attempts, cacheKey,
                        EarlySubtasks: kept.Count > 0 ? kept.Select(k => k.Subtask.Id).ToList() : null,
                        FirstSubtaskMs: firstMs,
                        WebResearch: webResearchTask.Result is null || kind.Name == JobKinds.Code ? null : true)).ConfigureAwait(false);
                if (decision is not null)
                    await eventLog.AppendAsync(jobId, JobEventTypes.SwarmDecided, decision).ConfigureAwait(false);
                return valid;
            }
            await earlySubtasks.DiscardAsync(jobId, job.RepoPath, live, EarlyDiscardReasons.PlanInvalid).ConfigureAwait(false);
            if (validation.Exploration.Count > 0 && !explored)
            {
                explored = true;
                var found = await preparation.ExploreAsync(
                    jobId, job, checkout.Directory, job.ExplorerTrial?.Worker,
                    ExplorerSwarm.FocusesOf(validation.Exploration, Math.Max(1, explorers)), repoMap, ct).ConfigureAwait(false)
                    ?? await SearchedAsync(checkout.Directory, job.Prompt, validation.Exploration, likelyFiles, ct).ConfigureAwait(false);
                if (found is not null)
                {
                    inputs = inputs with { Explorer = inputs.Explorer is null ? found : $"{inputs.Explorer}\n\n{found}" };
                    previousError = ExploredForLead;
                    if (attempt == maxAttempts)
                        maxAttempts++;
                    await eventLog.AppendAsync(jobId, JobEventTypes.PlanReplan, new PlanReplan(attempt, previousError)).ConfigureAwait(false);
                    continue;
                }
            }
            previousError = string.Join("; ", validation.Errors);
            if (attempt < maxAttempts)
                await selector.RejectAsync(jobId, job, active, failedLeads, rejected, ct).ConfigureAwait(false);
        }

        await RejectPlanAsync(jobId, previousError ?? "no valid plan", attempts).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Holds the job until a lead can be asked for the plan. False after writing job.failed: the wait reached
    /// <see cref="AdmissionOptions.MaxWaitHours"/> (0 = no ceiling), or nothing tells when a lead comes back.
    /// </summary>
    private async Task<bool> WaitForQuotaAsync(
        string jobId, JobCreated job, LeadsOut leadsOut, Dictionary<string, LeadFailure> failedLeads, DateTimeOffset since,
        CancellationToken ct)
    {
        var told = false;
        for (LeadsOut? current = leadsOut; current is not null;
            current = await selector.StillOutAsync(job, failedLeads, ct).ConfigureAwait(false))
        {
            var settings = options.Value.Admission;
            var now = time.GetUtcNow();
            var left = settings.MaxWaitHours > 0 ? since + TimeSpan.FromHours(settings.MaxWaitHours) - now : TimeSpan.MaxValue;
            if (!current.ComesBack || left <= TimeSpan.Zero)
            {
                await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed,
                    new JobFailed($"no lead with quota left: {current.Reason}", [], null, null, FailureCategory.Quota)).ConfigureAwait(false);
                return false;
            }
            if (!told)
            {
                told = true;
                await eventLog.AppendAsync(jobId, JobEventTypes.PlanWaiting,
                    new PlanWaiting(current.Lead, current.Reason, current.Until)).ConfigureAwait(false);
            }

            var delay = TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds));
            if (current.Until - now < delay)
                delay = TimeSpan.FromSeconds(Math.Max(1, (current.Until.Value - now).TotalSeconds));
            await Task.Delay(delay < left ? delay : left, time, ct).ConfigureAwait(false);
        }
        return true;
    }

    private async Task RejectPlanAsync(string jobId, string reason, IReadOnlyList<LeadUsage> attempts)
    {
        await eventLog.AppendAsync(jobId, JobEventTypes.PlanRejected, new PlanRejected(reason, attempts)).ConfigureAwait(false);
        await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed($"plan rejected: {reason}", [], null, null, FailureCategoryClassifier.Classify($"plan rejected: {reason}"))).ConfigureAwait(false);
    }

    /// <summary>The caller's plan, validated as the lead's is: the validator only adds the order of shared files.</summary>
    private async Task<Plan?> CallerPlanAsync(string jobId, JobCreated job, Plan theirs, CancellationToken ct)
    {
        await using var checkout = theirs.Atomic && JobKinds.Normalize(job.Kind) == JobKinds.Motion
            ? await checkouts.LeadCheckoutAsync(jobId, job, ct).ConfigureAwait(false) : null;
        var validation = PlanValidator.Validate(TeamPlanning.ApplyMembers(theirs, job.Team), job.AllowedWorkers,
            fileExists: checkout is null ? null : path => ReferencedFilesReader.Exists(checkout.Directory, path),
            kind: kinds.Resolve(JobKinds.Normalize(job.Kind), null), qualityGates: job.Team?.QualityGates == true,
            exclusive: ExclusiveResources.Of(job.RepoPath));
        if (JobRequestValidator.PlanProblem(validation) is { } problem)
        {
            await RejectPlanAsync(jobId, problem, []).ConfigureAwait(false);
            return null;
        }
        var plan = validation.Plan!;
        await eventLog.AppendAsync(jobId, JobEventTypes.PlanCreated,
            new PlanCreated(0, plan, validation.AddedDependencies, [], Source: "caller")).ConfigureAwait(false);
        return plan;
    }

    private async Task<Plan> RaceAsync(string jobId, JobCreated job)
    {
        var race = RaceRoster.Plan(job.Prompt, job.AllowedWorkers);
        await eventLog.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, race, [], [])).ConfigureAwait(false);
        var contestants = race.Subtasks
            .Select(s => new RaceContestant(s.Id, s.Worker, WorkerFamily.Of(s.Worker, catalog, options.Value)))
            .ToList();
        await eventLog.AppendAsync(jobId, JobEventTypes.RaceStarted, new RaceStarted(contestants)).ConfigureAwait(false);
        return race;
    }

    /// <summary>
    /// What a search finds for the exploration the lead asked, when no explorer could run: the files, and the text of those that
    /// are not among <paramref name="known"/>, which the lead already has. Null when nothing matches.
    /// </summary>
    private static async Task<string?> SearchedAsync(
        string directory, string prompt, IReadOnlyList<Subtask> exploration, IReadOnlyList<string> known, CancellationToken ct)
    {
        var asked = string.Join('\n', exploration.Select(s => $"{s.Title} {s.Description}").Append(prompt));
        var files = await LexicalPrefetch.RankAsync(directory, asked, MaxSearchedFiles, ct).ConfigureAwait(false);
        if (files.Count == 0)
            return null;
        var list = "No explorer was available. A search of the repository found these files for what the plan wanted to explore:\n"
            + string.Join('\n', files.Select(f => $"- {f}"));
        var texts = await ReferencedFilesReader.ReadPathsAsync(directory, [.. files.Except(known)], ct: ct).ConfigureAwait(false);
        // The reader's title says the request named the files: only its file sections are kept.
        return texts is null ? list : $"{list}\n{texts[texts.IndexOf("\n### ", StringComparison.Ordinal)..]}";
    }

    /// <summary>
    /// The files the request cites, then those of <paramref name="likely"/> it does not, under their own title, all within
    /// the budget of <see cref="ReferencedFilesReader"/>.
    /// </summary>
    private static async Task<string?> ReferencedFilesAsync(
        string directory, string prompt, string sourceRoot, IReadOnlyList<string> likely, CancellationToken ct)
    {
        var cited = await ReferencedFilesReader.ReadAsync(directory, prompt, ct: ct, sourceRoot: sourceRoot).ConfigureAwait(false);
        var others = likely.Where(path => cited?.Contains($"### {path}\n", StringComparison.OrdinalIgnoreCase) != true).ToList();
        var found = await ReferencedFilesReader.ReadPathsAsync(
            directory, others, ReferencedFilesReader.DefaultMaxTotalChars - (cited?.Length ?? 0), ct: ct)
            .ConfigureAwait(false);
        if (found is null)
            return cited;
        // The reader's title says the request named the files: only its file sections are kept.
        var block = LeadPrompt.LikelyFilesHeader + found[found.IndexOf("\n### ", StringComparison.Ordinal)..];
        return cited is null ? block : $"{cited}\n\n{block}";
    }

    /// <summary>
    /// Without a lead to name them, the files the worker should read: those the caller named, then those the request cites,
    /// then those a search of the repository finds. Only files of the base commit, which the checkout may differ from.
    /// </summary>
    private async Task<IReadOnlyList<string>?> ContextFilesAsync(JobCreated job, CancellationToken ct)
    {
        if (job.Question || !options.Value.ContextPacket.Enabled)
            return null;
        var likely = await LexicalPrefetch.RankAsync(job.RepoPath, job.Prompt, MaxLikelyFiles, ct).ConfigureAwait(false);
        var candidates = (job.Caller?.ContextFiles ?? [])
            .Concat(ReferencedFilesReader.ExtractPaths(job.Prompt, job.RepoPath).Take(MaxCitedFiles))
            .Concat(likely)
            .Where(ContextPacket.IsSafe)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var files = await FilesAtAsync(job.RepoPath, job.BaseCommit, candidates, ct).ConfigureAwait(false);
        return files.Count > 0 ? files : null;
    }

    /// <summary>Those of <paramref name="paths"/> that are files at <paramref name="commit"/>, in the same order.</summary>
    private static async Task<IReadOnlyList<string>> FilesAtAsync(
        string repoPath, string commit, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0)
            return [];
        try
        {
            var result = await new GitClient().RunAsync(repoPath, ["ls-tree", "-z", "--full-tree", commit, "--", .. paths], ct)
                .ConfigureAwait(false);
            if (!result.Success)
                return [];
            // Each entry is "<mode> <type> <hash>\t<path>".
            var files = result.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Split('\t', 2))
                .Where(entry => entry.Length == 2 && entry[0].Contains(" blob ", StringComparison.Ordinal))
                .Select(entry => entry[1])
                .ToHashSet(StringComparer.Ordinal);
            return [.. paths.Where(files.Contains)];
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // These files are only a hint: they never fail the job.
            return [];
        }
    }

    /// <summary>The single-subtask plan used when the user skips the lead.</summary>
    private static Plan SyntheticPlan(JobCreated job, IReadOnlyList<string>? contextFiles)
    {
        var line = string.Join(' ', job.Prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var title = line.Length <= 80 ? line : line[..77].TrimEnd() + "...";
        var caller = job.Caller;
        return new Plan([
            new Subtask("main", title, job.Prompt, caller?.Files ?? [], [],
                caller?.Acceptance ?? JobRequestValidator.DefaultAcceptance, job.AllowedWorkers[0],
                Decisions: caller?.Decisions, ContextFiles: contextFiles ?? caller?.ContextFiles),
        ]);
    }
}
