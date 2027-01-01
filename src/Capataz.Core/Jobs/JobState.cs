using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Workers;

using Capataz.Core.Api;

namespace Capataz.Core.Jobs;

public enum JobStatus { Planning, Planned, Running, Completed, Failed, Cancelled, Preparing }

public enum SubtaskStatus { Pending, Queued, Running, Verifying, Succeeded, Failed, Skipped, Cancelled }

public sealed record SubtaskState
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Worker { get; init; }
    public required IReadOnlyList<string> DependsOn { get; init; }
    public SubtaskStatus Status { get; init; } = SubtaskStatus.Pending;
    public string? TaskId { get; init; }
    public string? Branch { get; init; }
    public string? Commit { get; init; }
    public TokenUsage? Tokens { get; init; }
    public decimal? CostUsd { get; init; }
    public long? DurationMs { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<string> Files { get; init; } = [];
    public string? Warning { get; init; }
    public bool NoChanges { get; init; }
    /// <summary>With <see cref="NoChanges"/>: the worker says it did what was asked outside the repository.</summary>
    public bool DoneOutside { get; init; }
    public string? Partial { get; init; }
    public FailureCategory? FailureCategory { get; init; }
    public SubtaskWait? Waiting { get; init; }
    /// <summary>Since when the running worker has given no output; null while it does.</summary>
    public DateTimeOffset? SilentSince { get; init; }
    /// <summary>The worker whose partial work this run continues.</summary>
    public string? ContinuesFrom { get; init; }
    /// <summary>Why the plan gained this subtask while the job ran (<see cref="AmendmentTriggers"/>); null for one of the first plan.</summary>
    public string? AddedBy { get; init; }
    /// <summary>The subtask whose end asked for it.</summary>
    public string? AddedFor { get; init; }
    /// <summary>Its work was merged with the others' while the job ran.</summary>
    public bool Integrated { get; init; }
    /// <summary>Why the last thing it asked for was refused (<see cref="BlockReasons"/>).</summary>
    public string? Blocked { get; init; }
}

/// <summary>The subtask waits for the quota of <paramref name="Worker"/>: see <see cref="SubtaskWaiting"/>.</summary>
public sealed record SubtaskWait(string Worker, string Reason, DateTimeOffset? Until);

/// <summary>Repair = rung 1 worker; Escalation = ClaudeWorker (rung 2); Review = the visual and the text review of the delivery.</summary>
public sealed record CostByRole(decimal Lead, decimal Workers, decimal Escalation, decimal Repair, decimal Scout = 0m, decimal Review = 0m);

public sealed record JobRoute(string Target, RouteResolution Route);

/// <summary>The planning waits for the quota of <paramref name="Lead"/>: see <see cref="PlanWaiting"/>.</summary>
public sealed record PlanWait(string Lead, string Reason, DateTimeOffset? Until);

/// <summary>One change of the plan: why, after which subtask, and the subtasks it added.</summary>
public sealed record JobAmendment(string Trigger, string? Subtask, IReadOnlyList<string> Added);

public sealed record JobState
{
    public required string Id { get; init; }
    public required JobStatus Status { get; init; }
    public required string RepoPath { get; init; }
    public required string Prompt { get; init; }
    public string? TestCommand { get; init; }
    public string? BuildCommand { get; init; }
    public string? WorkspaceId { get; init; }

    /// <summary>
    /// "Completed without verification": the job finished but had no test command, so nothing was tested, or its visual
    /// review could not verify it. An approved visual review that counts (the layout was measured too) stands for the test. In a job
    /// that delivers text (<see cref="JobKinds.General"/>) only the review of the text counts (<see cref="TextReview"/>), with or without
    /// a test command. Work done outside the repository (<see cref="DoneOutside"/>) never is: only the worker says it was done.
    /// Distinct from an approved job; there is no automatic repair in this case.
    /// </summary>
    public bool Unverified => DoneOutside || !Question && !NoChanges && Status == JobStatus.Completed
        && (Visual?.Unverified == true || (Kind == JobKinds.General
            ? TextReview is not { Unverified: false }
            : string.IsNullOrWhiteSpace(TestCommand) && Visual?.Review?.Approved != true));

    /// <summary>The last visual review of the delivery; null when the job ran none.</summary>
    public VisualFinished? Visual { get; init; }

    /// <summary>
    /// The last review of the text of the delivery; null when the job ran none. Once the job completed, it is unverified also when
    /// the delivered commit is not the one that was read.
    /// </summary>
    public TextFinished? TextReview { get; init; }

    /// <summary>The request of a video speaks of a voice, and the job made none: right when a person records it, and else worth a warning.</summary>
    public bool VoiceNotMade { get; init; }

    /// <summary>A read-only job: it answers a question and changes nothing.</summary>
    public bool Question { get; init; }
    /// <summary>A conversational chat job: neutral prompt, no repository requirement, optional MCP tools.</summary>
    public bool Chat { get; init; }
    /// <summary>What the job delivers (see <see cref="JobKinds"/>).</summary>
    public string Kind { get; init; } = JobKinds.Code;
    /// <summary>Every live version of the files the job kept, in the order they were stored.</summary>
    public IReadOnlyList<ArtifactStored> Artifacts { get; init; } = [];
    /// <summary>The last check of each verification stage, in the order they arrived.</summary>
    public IReadOnlyList<CheckFinished> Checks { get; init; } = [];
    /// <summary>MCP servers the run may use; null keeps the workspace defaults.</summary>
    public IReadOnlyList<string>? McpServers { get; init; }
    /// <summary>MCP tool calls that wait for the user; always empty once the job ended.</summary>
    public IReadOnlyList<ApprovalRequested> PendingApprovals { get; init; } = [];
    public bool WaitingApproval => PendingApprovals.Count > 0;
    public string? GitSync { get; init; }
    /// <summary>Where the job came from: channel (api, mcp, cli), optional client name, optional session id.</summary>
    public JobOrigin? Origin { get; init; }

    /// <summary>
    /// True only in the answer to a create request that repeated this job (see <see cref="JobService.AcceptAsync"/>):
    /// no new job was created.
    /// </summary>
    public bool? Duplicate { get; init; }

    /// <summary>
    /// The last final message of a worker, or the answer recorded when the job completed: of a question job (also when
    /// it failed) or of a job that changed nothing.
    /// </summary>
    public string? Answer { get; init; }
    /// <summary>Session the direct answer left, and the one it resumed (null: it started a new one).</summary>
    public string? AnswerSessionId { get; init; }
    public string? AnswerResumedFrom { get; init; }

    /// <summary>Questions of workers that wait for an answer; always empty once the job ended.</summary>
    public IReadOnlyList<WorkerQuestionAsked> PendingQuestions { get; init; } = [];
    public bool WaitingInput => PendingQuestions.Count > 0;
    /// <summary>What the integration warned about (tests.updated); null when nothing.</summary>
    public string? IntegrationWarning { get; init; }
    /// <summary>Test files the last check of the job ran in their original version, not in the one of the branch (tests.guarded).</summary>
    public IReadOnlyList<string> RestoredTests { get; init; } = [];
    /// <summary>What the caller of the job already decided.</summary>
    public CallerSpec? Caller { get; init; }

    /// <summary>The first subtask warning of a completed job and the warnings of its integration.</summary>
    public string? Warning => Status == JobStatus.Completed
        && new[] { Subtasks.Select(s => s.Warning).FirstOrDefault(w => w is not null), IntegrationWarning }.OfType<string>().ToList() is { Count: > 0 } warnings
        ? string.Join("; ", warnings) : null;

    public required IReadOnlyList<string> AllowedWorkers { get; init; }
    public required string BaseRef { get; init; }
    public required string BaseCommit { get; init; }
    /// <inheritdoc cref="JobCreated.TestBase"/>
    public string? TestBase { get; init; }
    /// <inheritdoc cref="JobCreated.TestsMayChange"/>
    public IReadOnlyList<string>? TestsMayChange { get; init; }
    public bool PlanOnly { get; init; }
    public bool ForceClaude { get; init; }
    public bool SkipPlan { get; init; }
    public bool EscalateOnFailure { get; init; }
    public string? EscalatedFrom { get; init; }
    public string? EscalatedTo { get; init; }
    public string? ContinuesFrom { get; init; }
    public string? VersionOf { get; init; }
    public Plan? Plan { get; init; }
    public TeamProfile? TeamProfile { get; init; }
    public string? TeamStatus { get; init; }
    public int ReviewRound { get; init; }
    public IReadOnlyDictionary<string, TaskVerdictReport> Verdicts { get; init; } = new Dictionary<string, TaskVerdictReport>();
    public IReadOnlyList<AddedDependency> AddedDependencies { get; init; } = [];
    public IReadOnlyList<LeadUsage> PlanAttempts { get; init; } = [];
    public IReadOnlyList<SubtaskState> Subtasks { get; init; } = [];
    public required TokenUsage Tokens { get; init; }
    public decimal LeadCostUsd { get; init; }
    public decimal WorkerCostUsd { get; init; }
    public decimal EstimatedCostUsd { get; init; }
    public CostByRole CostByRole { get; init; } = new(0m, 0m, 0m, 0m);
    public string? IntegrationBranch { get; init; }
    public string? IntegrationCommit { get; init; }
    public string? SuggestedMergeCommand { get; init; }
    /// <summary>Set when the project has the automatic merge on and the job reached its end with a branch.</summary>
    public JobAutoMerged? AutoMerge { get; init; }
    /// <summary>The branch was merged, by the automatic merge or by a job.merged event.</summary>
    public bool Merged { get; init; }
    /// <summary>The job.discarded event was recorded: the job branches were deleted.</summary>
    public bool Discarded { get; init; }
    /// <summary>The job was cancelled after a pause request (job.pause.requested) made since it last resumed.</summary>
    public bool Paused { get; init; }
    /// <summary>The last job.pr of the job; null when it has no pull request.</summary>
    public JobPullRequest? PullRequest { get; init; }
    /// <summary>The latest verdict of a person on the approved job (job.reviewed); null when none.</summary>
    public string? HumanReview { get; init; }
    /// <summary>A base sync started and has not finished yet.</summary>
    public bool Syncing { get; init; }
    /// <summary>The last base sync that finished.</summary>
    public JobSynced? LastSync { get; init; }
    /// <summary>Why the critic did not review (it did not run or failed); null when it reviewed.</summary>
    public string? ReviewSkipped { get; init; }
    public IReadOnlyList<string> LastTestOutput { get; init; } = [];
    public string? FailureKind { get; init; }
    /// <inheritdoc cref="JobFailed.Detail"/>
    public string? FailureDetail { get; init; }
    public FailureCategory? FailureCategory { get; init; }
    /// <summary>Set while the job waits for a lead with quota; null once it asks for a plan again or ends.</summary>
    public PlanWait? Waiting { get; init; }
    public long DurationMs { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<string> CompletedSubtasks { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public long LastEventId { get; init; }
    public bool IsTerminal { get; init; }
    /// <summary>
    /// Not started yet: it waits for idle quota (see <see cref="JobAdmission"/>), for its paused project (see
    /// <see cref="ProjectGate"/>) or for other jobs (<see cref="WaitsFor"/>).
    /// </summary>
    public bool Deferred { get; init; }
    /// <summary>The reason of the last job.deferred while it is <see cref="Deferred"/>; null while it waits for other jobs.</summary>
    public string? DeferredReason { get; init; }
    /// <summary>The jobs it waits for before it starts; null once the wait ended.</summary>
    public JobWait? WaitsFor { get; init; }
    /// <summary>The comparison this job is a run of; null for ordinary work.</summary>
    public PairedRun? Paired { get; init; }
    public RouteDecision? Decision { get; init; }
    /// <summary>A completed change job whose subtasks all succeeded without changing any file: nothing was integrated.</summary>
    public bool NoChanges { get; init; }
    /// <summary>With <see cref="NoChanges"/>: a worker says it did what was asked outside the repository, as in calls to a service.</summary>
    public bool DoneOutside { get; init; }
    /// <summary>What the workers of a completed job said is left to do; null when all of it was done.</summary>
    public string? Partial { get; init; }

    /// <summary>The subtasks a completed job left out of its delivery because they, or one they needed, failed.</summary>
    public IReadOnlyList<string> Missing { get; init; } = [];

    /// <summary>Whether the plan was split, and why; null when nobody had to decide.</summary>
    public SwarmDecided? Swarm { get; init; }

    /// <summary>The changes of the plan while the job ran, in order.</summary>
    public IReadOnlyList<JobAmendment> Amendments { get; init; } = [];

    /// <summary>What the last repair that said something left undone, also before the job ends; not in the answers of the API.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LeftByRepair { get; init; }
    /// <summary>The earlier conversation of a continuation did not fit and was cut.</summary>
    public bool ContextCut { get; init; }
    /// <summary>The checkout was behind its upstream when the job was created.</summary>
    public RemoteBehind? Behind { get; init; }
    public IReadOnlyList<JobRoute> Routes { get; init; } = [];
    /// <summary>The providers that received content of the job, in order, without repeats. Jobs of before it was recorded have none.</summary>
    public IReadOnlyList<DataSent> SentTo { get; init; } = [];
    public AdvisorSuggestion? Advice { get; init; }
    public bool Review { get; init; }
    /// <summary>The request turned the critic off for this job.</summary>
    public bool ReviewOff { get; init; }
    public CriticReview? ReviewResult { get; init; }
    /// <summary>Blocking findings of the critic that nobody repaired in a job that ended as completed; else 0.</summary>
    public int UnresolvedBlocking { get; init; }
    /// <summary>The result of the race between workers, when the job ran one.</summary>
    public RaceFinished? Race { get; init; }
    /// <summary>How many contestants the race had.</summary>
    public int? RaceSize { get; init; }
    /// <summary>The check that the reproduction test fails before the fix.</summary>
    public ReproChecked? Repro { get; init; }
    /// <summary>The contract of the delivery as it was prepared: the duration of the voice and the one asked for.</summary>
    public ContractPrepared? Contract { get; init; }
    /// <summary>The check that the tests catch a deliberate break of the change.</summary>
    public TestStrengthChecked? TestStrength { get; init; }
    /// <summary>The estimated size of the prompt, used to route by context window.</summary>
    public int? PromptTokens { get; init; }
    public bool ReproTest { get; init; }
    /// <summary>The job carries out an earlier plan: its lead splits it in parallel waves.</summary>
    public bool ExecutesPlan { get; init; }
    /// <summary>The job ran a read-only scout before its subtasks.</summary>
    public bool Scout { get; init; }
    /// <summary>What each scout run reported.</summary>
    public IReadOnlyList<ScoutFinished> Scouts { get; init; } = [];
    /// <summary>What the wave reviews of the subtasks found.</summary>
    public IReadOnlyList<WaveReviewed> WaveReviews { get; init; } = [];
}

public static class JobProjection
{
    private static readonly TokenUsage ZeroTokens = new(0, 0, 0, 0, 0);

    /// <summary>Folds the output of ReadJobAsync. While not terminal, the duration runs until <paramref name="now"/>.</summary>
    public static JobState Fold(IEnumerable<TaskEvent> jobEvents, DateTimeOffset now)
    {
        var events = jobEvents.ToList();
        if (events.Count == 0 || events[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted))
            throw new InvalidOperationException("A job stream must start with job.created.");

        var first = events[0];
        // A job accepted first is Preparing until its job.created arrives; the request stands in for it meanwhile.
        var createdEvent = first.Type == JobEventTypes.JobCreated
            ? first : events.FirstOrDefault(x => x.Type == JobEventTypes.JobCreated);
        JobCreated created;
        if (createdEvent is not null) created = createdEvent.GetPayload<JobCreated>();
        else
        {
            var req = first.GetPayload<JobAccepted>().Request;
            created = new JobCreated(req.RepoPath ?? "", req.Prompt ?? "", req.TestCommand, req.BuildCommand,
                req.AllowedWorkers ?? [], req.BaseRef ?? "HEAD", "", req.PlanOnly ?? false,
                req.ForceClaude ?? false, req.SkipPlan ?? false, req.EscalateOnFailure ?? false,
                ContinuesFrom: req.ContinuesFrom, Question: req.Question ?? false, Review: req.Review ?? false,
                Race: req.Race, ReproTest: req.ReproTest ?? false, Scout: req.Scout ?? false,
                WorkspaceId: req.WorkspaceId, Chat: req.Chat ?? false, McpServers: req.McpServers,
                Origin: req.Origin, ReviewOff: req.Review == false, Paired: req.Paired,
                Kind: JobKinds.Normalize(req.Kind) == JobKinds.Code ? null : JobKinds.Normalize(req.Kind),
                VersionOf: req.VersionOf);
        }

        var waitsFor = first.Type == JobEventTypes.JobAccepted && events.All(x => x.Type != JobEventTypes.JobReady)
            ? JobWait.Of(first.GetPayload<JobAccepted>().Request) : null;
        var deferral = events.LastOrDefault(x => x.Type is JobEventTypes.JobDeferred or JobEventTypes.JobAdmitted or JobEventTypes.JobReady);
        var status = createdEvent is null ? JobStatus.Preparing : JobStatus.Planning;
        var planOnly = created.PlanOnly;
        var behind = created.Behind;
        Plan? plan = null;
        IReadOnlyList<AddedDependency> added = [];
        IReadOnlyList<LeadUsage> attempts = [];
        var dropped = new List<SubtaskState>();
        SwarmDecided? swarm = null;
        var amendments = new List<JobAmendment>();
        var subtasks = new List<SubtaskState>();
        string? reason = null;
        IReadOnlyList<string>? terminalCompleted = null;
        DateTimeOffset? terminalAt = null;
        var terminal = false;

        void Update(string id, Func<SubtaskState, SubtaskState> change)
        {
            var i = subtasks.FindIndex(s => s.Id == id);
            if (i >= 0) subtasks[i] = change(subtasks[i]);
        }

        string? integrationBranch = null, integrationCommit = null, failureKind = null;
        string? failureDetail = null;
        PlanWait? waiting = null;
        FailureCategory? failureCategory = null;
        var baseCommit = created.BaseCommit;
        IReadOnlyList<string> lastTestOutput = [];
        var repairCost = 0m;
        var escalationCost = 0m;
        var scoutCost = 0m;
        var reviewCost = 0m;
        var scouts = new List<ScoutFinished>();
        List<DataSent> sentTo = [.. created.SentTo ?? []];
        var waveReviews = new List<WaveReviewed>();
        var repairTokens = ZeroTokens;
        string? escalatedTo = null;
        string? answer = null;
        // Where the workers ran, when it was not the repository itself.
        var worktrees = new List<string>();
        CriticReview? reviewResult = null;
        var unresolvedBlocking = 0;
        // The last repair of the integration was of what the critic blocked.
        var repairingCritic = false;
        var routes = new List<JobRoute>();
        // A direct answer has no plan, so its run is not one of the subtasks.
        var directTokens = ZeroTokens;
        var directCost = 0m;
        string? directPartial = null;
        // What was left undone before each repair of the integration, for when it is undone.
        var leftBefore = new Stack<(Dictionary<string, string?> Subtasks, string? Direct)>();
        string? answerSession = null, answerResumedFrom = null;
        JobAutoMerged? autoMerge = null;
        RaceFinished? race = null;
        int? raceSize = created.Race;
        ReproChecked? repro = null;
        ContractPrepared? contract = null;
        TestStrengthChecked? testStrength = null;
        var mergedByEvent = false;
        var discarded = false;
        var pauseRequested = false;
        JobPullRequest? pullRequest = null;
        string? humanReview = null;
        var syncing = false;
        JobSynced? lastSync = null;
        string? reviewSkipped = null;
        var approvals = new List<ApprovalRequested>();
        var questions = new List<WorkerQuestionAsked>();
        var integrationWarnings = new List<string>();
        IReadOnlyList<string> restoredTests = [];
        IReadOnlyList<string> missing = [];
        var artifacts = new List<ArtifactStored>();
        var checks = new List<CheckFinished>();
        VisualFinished? visual = null;
        TextFinished? textReview = null;
        var spoke = false;

        // Events written before routes were recorded carry none.
        void AddRoute(string target, RouteResolution? route)
        {
            if (route is not null) routes.Add(new JobRoute(target, route));
        }

        foreach (var e in events.Skip(1))
        {
            // Read before the filters below: a subtask repair is scoped to its subtask. No continue.
            if (e.Type == JobEventTypes.PlanRequested)
            {
                waiting = null;
                AddRoute("lead", e.GetPayload<PlanRequested>().Route);
            }
            else if (e.Type == JobEventTypes.SubtaskScheduled)
            {
                var scheduled = e.GetPayload<SubtaskScheduled>();
                AddRoute(plan is null && scheduled.SubtaskId == DirectAnswerer.SubtaskId
                    ? DirectAnswerer.RouteTarget : $"subtask:{scheduled.SubtaskId}", scheduled.Route);
            }
            else if (e.Type == JobEventTypes.RepairStarted)
            {
                var started = e.GetPayload<RepairStarted>();
                AddRoute($"repair:{started.Target}", started.Route);
                if (started.Target == "integration")
                    repairingCritic = started.Trigger == "critic_feedback";
            }

            // What the subtask delivers: after a repair, a commit later than the one of its task, and a resume keeps the subtask
            // only when it is the tip of the branch.
            if (e.Type == JobEventTypes.SubtaskCompleted && e.GetPayload<SubtaskCompleted>() is { Commit: { } delivered } done)
                Update(done.SubtaskId, s => s with { Commit = delivered });

            if (e.Type == JobEventTypes.RepairFinished)
            {
                var rf = e.GetPayload<RepairFinished>();
                if (rf.Rung == 2) escalationCost += rf.CostUsd ?? 0m;
                else repairCost += rf.CostUsd ?? 0m;
                if (rf.Tokens is not null) repairTokens = repairTokens.Add(rf.Tokens);
                if (rf.Succeeded && rf.Target.StartsWith("subtask:", StringComparison.Ordinal))
                {
                    Update(rf.Target["subtask:".Length..], s => s with { Status = SubtaskStatus.Succeeded });
                }
                else if (rf.Succeeded)
                {
                    // A review made after the repair counts its own findings again.
                    if (repairingCritic)
                        unresolvedBlocking = 0;
                    leftBefore.Push((subtasks.ToDictionary(s => s.Id, s => s.Partial), directPartial));
                    if (rf.Partial is { } left)
                    {
                        for (var i = 0; i < subtasks.Count; i++)
                            subtasks[i] = subtasks[i] with { Partial = null };
                        directPartial = left.Length > 0 ? left : null;
                    }
                }
                continue;
            }

            if (e.Type == JobEventTypes.RepairUndone)
            {
                for (var undone = e.GetPayload<RepairUndone>().Repairs; undone > 0 && leftBefore.TryPop(out var before); undone--)
                {
                    directPartial = before.Direct;
                    foreach (var (id, partial) in before.Subtasks)
                        Update(id, s => s with { Partial = partial });
                }
                continue;
            }

            if (e.Type == JobEventTypes.PlanWaiting)
            {
                var wait = e.GetPayload<PlanWaiting>();
                waiting = new PlanWait(wait.Lead, wait.Reason, wait.Until);
                continue;
            }

            if (e.Type == JobEventTypes.ApprovalRequested)
            {
                approvals.Add(e.GetPayload<ApprovalRequested>());
                continue;
            }

            if (e.Type == JobEventTypes.ApprovalDecided)
            {
                var decided = e.GetPayload<ApprovalDecided>();
                approvals.RemoveAll(a => a.ApprovalId == decided.ApprovalId);
                continue;
            }

            if (e.Type == JobEventTypes.WorkerQuestionAsked)
            {
                questions.Add(e.GetPayload<WorkerQuestionAsked>());
                continue;
            }

            if (e.Type == JobEventTypes.WorkerQuestionAnswered)
            {
                var answered = e.GetPayload<WorkerQuestionAnswered>();
                questions.RemoveAll(q => q.QuestionId == answered.QuestionId);
                continue;
            }

            if (e.Type == JobEventTypes.TestsUpdated)
            {
                var updated = e.GetPayload<TestsUpdated>();
                if (!integrationWarnings.Contains(updated.Warning))
                    integrationWarnings.Add(updated.Warning);
                restoredTests = [.. restoredTests.Except(updated.Files, StringComparer.Ordinal)];
                continue;
            }

            if (e.Type == EventTypes.TestsGuarded)
            {
                restoredTests = e.GetPayload<TestsGuarded>().Restored;
                continue;
            }

            if (e.Type == JobEventTypes.ScoutStarted)
                continue;

            if (e.Type == JobEventTypes.DataSent)
            {
                var sent = e.GetPayload<DataSent>();
                if (!sentTo.Contains(sent))
                    sentTo.Add(sent);
                continue;
            }
            if (e.Type == JobEventTypes.ScoutFinished)
            {
                var sf = e.GetPayload<ScoutFinished>();
                scoutCost += sf.CostUsd;
                scouts.Add(sf);
                continue;
            }

            if (e.Type == JobEventTypes.WaveReviewed)
            {
                waveReviews.Add(e.GetPayload<WaveReviewed>());
                continue;
            }

            // Artifact events carry their own subtask and never change a status.
            if (e.Type == JobEventTypes.ArtifactStored)
            {
                artifacts.Add(e.GetPayload<ArtifactStored>());
                continue;
            }

            if (e.Type == JobEventTypes.ArtifactPruned)
            {
                var pruned = e.GetPayload<ArtifactPruned>();
                artifacts.RemoveAll(a => a.Id == pruned.Id);
                continue;
            }

            // A check never changes a status; a later run of a stage replaces the earlier one.
            if (e.Type == JobEventTypes.CheckFinished)
            {
                var check = e.GetPayload<CheckFinished>();
                checks.RemoveAll(c => c.Stage == check.Stage);
                checks.Add(check);
                continue;
            }

            spoke |= e.Type == JobEventTypes.ContractPrepared;
            if (e.Type == JobEventTypes.ContractPrepared)
            {
                contract = e.GetPayload<ContractPrepared>();
                continue;
            }

            if (e.Type == JobEventTypes.JobTestStrength)
            {
                testStrength = e.GetPayload<TestStrengthChecked>();
                continue;
            }

            if (e.Type == JobEventTypes.VisualFinished)
            {
                visual = e.GetPayload<VisualFinished>();
                reviewCost += visual.Review?.CostUsd ?? 0m;
                continue;
            }

            if (e.Type == JobEventTypes.TextFinished)
            {
                textReview = e.GetPayload<TextFinished>();
                reviewCost += (textReview.Review?.CostUsd ?? 0m) + (textReview.Unused ?? []).Sum(c => c.CostUsd ?? 0m);
                continue;
            }

            // Fills Behind only: it may arrive at any point of the log and never changes the status.
            if (e.Type == JobEventTypes.JobRemoteBehind)
            {
                behind = e.GetPayload<RemoteBehind>();
                continue;
            }

            if (e.Type == JobEventTypes.JobEscalated)
            {
                escalatedTo = e.GetPayload<JobEscalated>().NewJobId;
                continue;
            }

            if (e.Type == JobEventTypes.PlanApproved)
            {
                if (plan is not null && e.GetPayload<PlanApproved>().Workers is { Count: > 0 } swaps)
                {
                    plan = plan with { Subtasks = plan.Subtasks.Select(task => swaps.TryGetValue(task.Id, out var worker)
                        ? task with { Worker = worker } : task).ToArray() };
                    subtasks = subtasks.Select(task => swaps.TryGetValue(task.Id, out var worker)
                        ? task with { Worker = worker } : task).ToList();
                }
                terminal = false;
                terminalAt = null;
                terminalCompleted = null;
                reason = null;
                failureKind = null;
                failureDetail = null;
                planOnly = false;
                status = JobStatus.Running;
                continue;
            }

            if (e.Type == JobEventTypes.PlanEdited)
            {
                if (status == JobStatus.Planned)
                {
                    plan = e.GetPayload<PlanEdited>().Plan;
                    subtasks = plan.Subtasks.Select(s => new SubtaskState
                    {
                        Id = s.Id, Title = s.Title, Worker = s.Worker, DependsOn = s.DependsOn,
                    }).ToList();
                    added = [];
                }
                continue;
            }

            if (e.Type == JobEventTypes.JobResumed)
            {
                approvals.Clear();
                questions.Clear();
                integrationWarnings.Clear();
                restoredTests = [];
                missing = [];
                autoMerge = null;
                pauseRequested = false;
                // Back to running: only what already succeeded stays; the rest starts over.
                terminal = false;
                terminalAt = null;
                terminalCompleted = null;
                reason = null;
                failureKind = null;
                failureDetail = null;
                integrationBranch = null;
                integrationCommit = null;
                unresolvedBlocking = 0;
                status = createdEvent is null ? JobStatus.Preparing : plan is null ? JobStatus.Planning : JobStatus.Running;
                subtasks = subtasks.Select(s => s.Status == SubtaskStatus.Succeeded
                    ? s
                    : s with { Status = SubtaskStatus.Pending, Reason = null, TaskId = null, Branch = null, Commit = null, Warning = null, NoChanges = false, DoneOutside = false, Partial = null, Waiting = null, ContinuesFrom = null, SilentSince = null }).ToList();
                continue;
            }

            // No continue: the subtask fold below also needs these events.
            if (e.Type == EventTypes.WorktreeCreated)
                worktrees.Add(e.GetPayload<WorktreeCreated>().Path);
            else if (e.Type == EventTypes.TaskCreated && e.GetPayload<TaskCreated>().RepoPath is { } ranIn && ranIn != created.RepoPath)
                worktrees.Add(ranIn);
            if (e.Type == EventTypes.WorkerFinished)
                answer = WorkerStatus.Parse(e.GetPayload<WorkerFinished>().FinalMessage).Message ?? answer;

            if (plan is null && e.SubtaskId == DirectAnswerer.SubtaskId)
            {
                if (e.Type == EventTypes.WorkerFinished)
                {
                    var run = e.GetPayload<WorkerFinished>();
                    directCost += run.EstimatedCostUsd ?? 0m;
                    if (run.Tokens is not null) directTokens = directTokens.Add(run.Tokens);
                    // The last run wins: a retry after a session that could not be resumed starts a new one.
                    (answerSession, answerResumedFrom) = (run.SessionId, run.ResumedFrom);
                }
                else if (e.Type == EventTypes.TaskCompleted)
                {
                    directPartial = e.GetPayload<TaskCompleted>().Partial;
                }
            }

            if (e.Type == JobEventTypes.JobVerifyFinished)
            {
                lastTestOutput = e.GetPayload<JobVerifyFinished>().OutputTail ?? [];
                continue;
            }

            if (e.Type == JobEventTypes.IntegrationMerged)
            {
                var im = e.GetPayload<IntegrationMerged>();
                integrationBranch = im.Branch;
                integrationCommit = im.Commit;
                continue;
            }

            if (e.Type == JobEventTypes.JobSynced)
            {
                var js = e.GetPayload<JobSynced>();
                syncing = false;
                lastSync = js;
                baseCommit = js.BaseCommit;
                integrationCommit = js.IntegrationCommit;
                // A repair may have written in the files that were read; a clean merge of the base says whether it did.
                if (textReview is not null && (js.Repaired || js.DeliveryChanged == true))
                    textReview = textReview with { Unverified = true };
                continue;
            }

            if (e.Type == JobEventTypes.JobMerged)
            {
                mergedByEvent = true;
                continue;
            }

            if (e.Type == JobEventTypes.JobDiscarded)
            {
                discarded = true;
                continue;
            }

            if (e.Type == JobEventTypes.JobPauseRequested)
            {
                pauseRequested = true;
                continue;
            }

            if (e.Type == JobEventTypes.JobPullRequest)
            {
                pullRequest = e.GetPayload<JobPullRequest>();
                continue;
            }

            if (e.Type == JobEventTypes.JobReviewed)
            {
                humanReview = e.GetPayload<JobReviewed>().Verdict;
                continue;
            }

            if (e.Type == JobEventTypes.JobSyncStarted)
            {
                syncing = true;
                continue;
            }

            if (e.Type == JobEventTypes.JobAutoMerge)
            {
                autoMerge = e.GetPayload<JobAutoMerged>();
                continue;
            }

            if (e.Type == JobEventTypes.RaceStarted)
            {
                raceSize = e.GetPayload<RaceStarted>().Contestants.Count;
                continue;
            }

            if (e.Type == JobEventTypes.RaceFinished)
            {
                race = e.GetPayload<RaceFinished>();
                continue;
            }

            if (e.Type == JobEventTypes.JobRepro)
            {
                repro = e.GetPayload<ReproChecked>();
                continue;
            }

            if (e.Type == JobEventTypes.CriticFinished)
            {
                var cf = e.GetPayload<CriticFinished>();
                reviewResult = cf.Review;
                reviewSkipped = cf.Skipped;
                unresolvedBlocking = cf.Review?.Findings?.Count(f => string.Equals(f.Severity, "blocking", StringComparison.OrdinalIgnoreCase)) ?? 0;
                continue;
            }

            if (e.SubtaskId is { } sid && !JobEventTypes.IsTerminal(e.Type) && e.Type != JobEventTypes.SubtaskScheduled && e.Type != JobEventTypes.SubtaskSkipped && e.Type != JobEventTypes.SubtaskWaiting)
            {
                ApplyTaskEvent(e, sid, Update);
                continue;
            }

            switch (e.Type)
            {
                case JobEventTypes.PlanCreated:
                    var pc = e.GetPayload<PlanCreated>();
                    waiting = null;
                    plan = pc.Plan;
                    added = pc.AddedDependencies;
                    attempts = pc.Attempts;
                    // A subtask started while the plan was streamed keeps what its run already reported.
                    var startedEarly = subtasks;
                    var keptEarly = pc.EarlySubtasks ?? [];
                    subtasks = pc.Plan.Subtasks.Select(s =>
                        keptEarly.Contains(s.Id) && startedEarly.FirstOrDefault(x => x.Id == s.Id) is { } early
                            ? early with { Title = s.Title, DependsOn = s.DependsOn }
                            : new SubtaskState { Id = s.Id, Title = s.Title, Worker = s.Worker, DependsOn = s.DependsOn }).ToList();
                    status = created.PlanOnly ? JobStatus.Planning : JobStatus.Running;
                    break;

                case JobEventTypes.PlanAmended when plan is not null:
                    var change = e.GetPayload<PlanAmendment>();
                    if (change.Added.Count + change.Replaced.Count > 0)
                        amendments.Add(new JobAmendment(change.Trigger, change.Subtask, [.. change.Added.Select(s => s.Id)]));
                    plan = PlanAmender.Apply(plan, change);
                    attempts = [.. attempts, .. EffectivePlan.LeadCalls(e)];
                    // What left the plan was paid for.
                    dropped.AddRange(subtasks.Where(s => change.Dropped.Contains(s.Id)));
                    subtasks.RemoveAll(s => change.Dropped.Contains(s.Id));
                    foreach (var s in change.Replaced)
                        Update(s.Id, old => old with { DependsOn = s.DependsOn, Worker = s.Worker, Title = s.Title });
                    // It runs again: without its task, a resumed job does not take its first part for the whole.
                    if (change.Replaced.Any(s => s.Id == change.Subtask))
                        Update(change.Subtask!, old => old with
                        {
                            Status = SubtaskStatus.Pending, TaskId = null, Reason = null, FailureCategory = null, Partial = null,
                            NoChanges = false, DoneOutside = false, Warning = null, Waiting = null, SilentSince = null,
                        });
                    subtasks.AddRange(change.Added.Select(s => new SubtaskState
                    {
                        Id = s.Id, Title = s.Title, Worker = s.Worker, DependsOn = s.DependsOn, AddedBy = change.Trigger, AddedFor = change.Subtask,
                    }));
                    break;

                case JobEventTypes.TeamTaskCreated when plan is not null:
                    var newTeamTask = e.GetPayload<TeamTaskCreated>().Subtask;
                    plan = plan with { Subtasks = [.. plan.Subtasks, newTeamTask] };
                    subtasks.Add(new SubtaskState { Id = newTeamTask.Id, Title = newTeamTask.Title, Worker = newTeamTask.Worker, DependsOn = newTeamTask.DependsOn });
                    break;
                case JobEventTypes.SubtaskReassigned when plan is not null:
                    var reassigned = e.GetPayload<SubtaskReassigned>();
                    plan = plan with { Subtasks = [.. plan.Subtasks.Select(task => task.Id == reassigned.SubtaskId ? task with { Assignee = reassigned.Assignee } : task)] };
                    Update(reassigned.SubtaskId, task => task with { Status = SubtaskStatus.Pending });
                    break;
                case JobEventTypes.TeamTaskUpdated:
                    var updatedTeamTask = e.GetPayload<TeamTaskUpdated>();
                    Update(updatedTeamTask.SubtaskId, task => task with { Status = updatedTeamTask.Status switch
                    { "succeeded" => SubtaskStatus.Succeeded, "failed" => SubtaskStatus.Failed, "cancelled" => SubtaskStatus.Cancelled, _ => SubtaskStatus.Running } });
                    break;

                case JobEventTypes.SubtaskBlocked:
                    attempts = [.. attempts, .. EffectivePlan.LeadCalls(e)];
                    var refused = e.GetPayload<SubtaskBlocked>();
                    Update(refused.SubtaskId, s => s with { Blocked = refused.Reason });
                    // Its worker had ended well: only the merge says it did not.
                    if (refused.Reason == BlockReasons.Conflict)
                        Update(refused.SubtaskId, s => s with { Status = SubtaskStatus.Failed, Reason = $"merge conflict in {refused.Asked}" });
                    break;

                case JobEventTypes.SubtaskIntegrated:
                    Update(e.GetPayload<SubtaskIntegrated>().SubtaskId, s => s with { Integrated = true });
                    break;

                case JobEventTypes.SwarmDecided:
                    swarm = e.GetPayload<SwarmDecided>();
                    break;

                case JobEventTypes.PlanEarlyDispatched:
                    var ed = e.GetPayload<EarlySubtaskDispatched>().Subtask;
                    subtasks.RemoveAll(s => s.Id == ed.Id);
                    subtasks.Add(new SubtaskState { Id = ed.Id, Title = ed.Title, Worker = ed.Worker, DependsOn = [] });
                    break;

                case JobEventTypes.PlanEarlyDiscarded:
                    var dd = e.GetPayload<EarlySubtaskDiscarded>();
                    subtasks.RemoveAll(s => s.Id == dd.SubtaskId);
                    break;

                case JobEventTypes.PlanRejected:
                    var pr = e.GetPayload<PlanRejected>();
                    attempts = pr.Attempts;
                    break;

                case JobEventTypes.SubtaskScheduled:
                    var sc = e.GetPayload<SubtaskScheduled>();
                    Update(sc.SubtaskId, s => s with
                    {
                        Worker = sc.Worker, Status = SubtaskStatus.Queued, TaskId = sc.TaskId, Branch = sc.Branch, Reason = null,
                        Waiting = null, ContinuesFrom = sc.ContinuesFrom, SilentSince = null, Blocked = null,
                    });
                    break;

                case JobEventTypes.SubtaskWaiting:
                    var sw = e.GetPayload<SubtaskWaiting>();
                    // The attempt before the wait failed: the subtask is not over, it goes back to waiting its turn.
                    Update(sw.SubtaskId, s => s with
                    {
                        Status = SubtaskStatus.Pending, Reason = null, FailureCategory = null, SilentSince = null,
                        Waiting = new SubtaskWait(sw.Worker, sw.Reason, sw.Until),
                    });
                    break;

                case JobEventTypes.SubtaskSkipped:
                    var sk = e.GetPayload<SubtaskSkipped>();
                    Update(sk.SubtaskId, s => s with { Status = SubtaskStatus.Skipped, Reason = sk.Reason, Waiting = null });
                    break;

                case JobEventTypes.JobCompleted:
                    var jc = e.GetPayload<JobCompleted>();
                    status = jc.PlanOnly ? JobStatus.Planned : JobStatus.Completed;
                    terminalCompleted = jc.CompletedSubtasks;
                    if (jc.IntegrationBranch is not null) integrationBranch = jc.IntegrationBranch;
                    if (jc.IntegrationCommit is not null) integrationCommit = jc.IntegrationCommit;
                    if (textReview is not null) textReview = textReview with { Unverified = !textReview.Verifies(jc.IntegrationCommit) };
                    answer = jc.Answer ?? answer;
                    missing = jc.Missing ?? [];
                    Terminal(e);
                    break;

                case JobEventTypes.JobFailed:
                    var jf = e.GetPayload<JobFailed>();
                    status = JobStatus.Failed;
                    reason = jf.Reason;
                    failureKind = jf.FailureKind;
                    failureDetail = jf.Detail;
                    failureCategory = jf.Category;
                    if (jf.LastTestOutput is not null) lastTestOutput = jf.LastTestOutput;
                    terminalCompleted = jf.CompletedSubtasks;
                    Terminal(e);
                    break;

                case JobEventTypes.JobCancelled:
                    var jx = e.GetPayload<JobCancelled>();
                    pauseRequested |= jx.Paused;
                    status = JobStatus.Cancelled;
                    reason = jx.Reason;
                    terminalCompleted = jx.CompletedSubtasks;
                    Terminal(e);
                    break;
            }
        }

        void Terminal(TaskEvent e)
        {
            terminal = true;
            terminalAt = e.OccurredAt;
            waiting = null;
        }

        var tokens = ZeroTokens;
        foreach (var a in attempts)
            if (a.Tokens is not null) tokens = tokens.Add(a.Tokens);
        foreach (var s in subtasks.Concat(dropped))
            if (s.Tokens is not null) tokens = tokens.Add(s.Tokens);
        tokens = tokens.Add(repairTokens).Add(directTokens);

        // The routing call counts as part of the lead.
        var routing = created.Decision?.Usage;
        if (routing?.Tokens is not null) tokens = tokens.Add(routing.Tokens);

        // With a race winner only the winning subtask counts.
        var counted = race?.Winner is { } winnerId ? subtasks.Where(s => s.Id == winnerId).ToList() : subtasks;
        // Work an earlier job left is still to deliver, even when nothing was added to it.
        var noChanges = !created.Question && status == JobStatus.Completed && integrationBranch is null
            && counted.Count > 0 && counted.All(s => s.NoChanges);
        // With several subtasks each reason names its own.
        var partials = counted.Where(s => s.Partial is not null)
            .Select(s => counted.Count > 1 ? $"{s.Id}: {s.Partial}" : s.Partial)
            .ToList();
        if (directPartial is not null)
            partials.Add(directPartial);
        partials.AddRange(subtasks.Where(s => missing.Contains(s.Id)).Select(s => $"{s.Id}: {s.Title}"));
        var leadCost = attempts.Sum(a => a.CostUsd ?? 0m) + (routing?.CostUsd ?? 0m);
        var workerCost = subtasks.Concat(dropped).Sum(s => s.CostUsd ?? 0m) + directCost;
        var last = events[^1];
        var end = terminalAt ?? now;
        var teamQuality = QualityGateProjection.Fold(events);

        return new JobState
        {
            Id = first.TaskId,
            TeamProfile = events.LastOrDefault(e => e.Type == JobEventTypes.TeamCreated)?.GetPayload<TeamCreated>().Profile,
            TeamStatus = teamQuality.TeamStatus,
            ReviewRound = teamQuality.ReviewRound,
            Verdicts = teamQuality.Verdicts,
            Status = status,
            RepoPath = created.RepoPath,
            Prompt = created.Prompt,
            TestCommand = created.TestCommand,
            BuildCommand = created.BuildCommand,
            AllowedWorkers = created.AllowedWorkers,
            BaseRef = created.BaseRef,
            BaseCommit = baseCommit,
            TestBase = created.TestBase,
            TestsMayChange = created.TestsMayChange,
            PlanOnly = planOnly,
            ForceClaude = created.ForceClaude,
            SkipPlan = created.SkipPlan,
            EscalateOnFailure = created.EscalateOnFailure,
            EscalatedFrom = created.EscalatedFrom,
            EscalatedTo = escalatedTo,
            ContinuesFrom = created.ContinuesFrom,
            VersionOf = created.VersionOf,
            Question = created.Question,
            Chat = created.Chat,
            Kind = JobKinds.Normalize(created.Kind),
            Artifacts = artifacts,
            Checks = checks,
            Visual = visual,
            TextReview = textReview,
            VoiceNotMade = !spoke && status == JobStatus.Completed && !created.Question && !noChanges && NarrationRequest.Asked(created.Kind, created.Prompt),
            McpServers = created.McpServers,
            PendingApprovals = terminal ? [] : approvals,
            PendingQuestions = terminal ? [] : questions,
            IntegrationWarning = integrationWarnings.Count > 0 ? string.Join("; ", integrationWarnings) : null,
            RestoredTests = restoredTests,
            Caller = created.Caller,
            GitSync = created.GitSync,
            Origin = created.Origin,
            Answer = created.Question || noChanges ? AnswerPaths.InRepo(answer, worktrees, created.RepoPath) : null,
            Decision = created.Decision,
            Advice = created.Advice,
            NoChanges = noChanges,
            DoneOutside = noChanges && counted.Any(s => s.DoneOutside),
            LeftByRepair = leftBefore.Count > 0 ? directPartial : null,
            Partial = status == JobStatus.Completed && partials.Count > 0 ? string.Join("; ", partials) : null,
            Missing = missing,
            Swarm = swarm,
            Amendments = amendments,
            ContextCut = created.ContextCut,
            Behind = behind,
            Routes = routes,
            Plan = plan,
            Review = created.Review,
            ReviewOff = created.ReviewOff,
            ReviewResult = reviewResult,
            UnresolvedBlocking = status == JobStatus.Completed ? unresolvedBlocking : 0,
            Race = race,
            RaceSize = raceSize,
            Repro = repro,
            Contract = contract,
            TestStrength = testStrength,
            PromptTokens = created.PromptTokens,
            ReproTest = created.ReproTest,
            ExecutesPlan = created.ExecutesPlan,
            Scout = created.Scout,
            Scouts = scouts,
            SentTo = sentTo,
            WaveReviews = waveReviews,
            AddedDependencies = added,
            PlanAttempts = attempts,
            Subtasks = subtasks,
            AnswerSessionId = answerSession,
            AnswerResumedFrom = answerResumedFrom,
            Tokens = tokens,
            LeadCostUsd = leadCost,
            WorkerCostUsd = workerCost,
            EstimatedCostUsd = leadCost + workerCost + repairCost + escalationCost + scoutCost + reviewCost,
            CostByRole = new CostByRole(leadCost, workerCost, escalationCost, repairCost, scoutCost, reviewCost),
            IntegrationBranch = integrationBranch,
            IntegrationCommit = integrationCommit,
            AutoMerge = autoMerge,
            Merged = autoMerge?.Status == MergeStatuses.Merged || mergedByEvent,
            Discarded = discarded,
            Paused = status == JobStatus.Cancelled && pauseRequested,
            PullRequest = pullRequest,
            HumanReview = humanReview,
            Syncing = syncing,
            LastSync = lastSync,
            ReviewSkipped = reviewSkipped,
            SuggestedMergeCommand = status == JobStatus.Completed && integrationBranch is not null
                && autoMerge?.Status != MergeStatuses.Merged && !mergedByEvent
                ? $"git merge {integrationBranch}" : null,
            LastTestOutput = lastTestOutput,
            FailureKind = failureKind,
            FailureDetail = failureDetail,
            Waiting = waiting,
            FailureCategory = failureCategory,
            DurationMs = Math.Max(0, (long)(end - first.OccurredAt).TotalMilliseconds),
            Reason = reason,
            CompletedSubtasks = terminalCompleted
                ?? subtasks.Where(s => s.Status == SubtaskStatus.Succeeded).Select(s => s.Id).ToList(),
            CreatedAt = first.OccurredAt,
            UpdatedAt = last.OccurredAt,
            LastEventId = events.Max(x => x.Id),
            IsTerminal = terminal,
            Deferred = !terminal && createdEvent is null && (waitsFor is not null || deferral is { Type: JobEventTypes.JobDeferred }),
            DeferredReason = !terminal && createdEvent is null && waitsFor is null && deferral is { Type: JobEventTypes.JobDeferred }
                ? deferral.GetPayload<JobDeferred>().Reason : null,
            WaitsFor = terminal || createdEvent is not null ? null : waitsFor,
            WorkspaceId = created.WorkspaceId,
            Paired = created.Paired,
        };
    }

    /// <summary>The job, or one of its subtasks, waits for quota.</summary>
    public static bool WaitsForQuota(JobState state) => state.Waiting is not null || state.Subtasks.Any(s => s.Waiting is not null);

    /// <summary>
    /// Whether the job was waiting for quota when the shutdown of the server ended it, and nobody resumed or discarded it since.
    /// </summary>
    public static bool StoppedWaiting(IReadOnlyList<TaskEvent> jobEvents, DateTimeOffset now) =>
        // Its end clears the wait: what counts is the state right before.
        ShutdownEnd(jobEvents) is { } end && WaitsForQuota(Fold(jobEvents.Take(end), now));

    /// <summary>Whether a clean shutdown of the server ended the job, and nobody resumed or discarded it since.</summary>
    public static bool StoppedByShutdown(IReadOnlyList<TaskEvent> jobEvents) => ShutdownEnd(jobEvents) is not null;

    /// <summary>The position of the job.failed a clean shutdown wrote, when it is still how the job stands.</summary>
    private static int? ShutdownEnd(IReadOnlyList<TaskEvent> jobEvents)
    {
        var end = jobEvents.Count - 1;
        while (end > 0 && !JobEventTypes.IsTerminal(jobEvents[end].Type)
            && jobEvents[end].Type is not (JobEventTypes.JobResumed or JobEventTypes.PlanApproved or JobEventTypes.JobDiscarded))
            end--;
        return end > 0 && jobEvents[end].Type == JobEventTypes.JobFailed
            && jobEvents[end].GetPayload<JobFailed>().Reason is JobRunner.ShutdownReason or JobService.PreparingInterruptedReason
            ? end : null;
    }

    private static void ApplyTaskEvent(TaskEvent e, string subtaskId, Action<string, Func<SubtaskState, SubtaskState>> update)
    {
        switch (e.Type)
        {
            case EventTypes.WorkerStarted:
                update(subtaskId, s => s with { Status = SubtaskStatus.Running, Waiting = null });
                break;

            case EventTypes.WorkerFinished:
                var wf = e.GetPayload<WorkerFinished>();
                update(subtaskId, s => s with
                {
                    // A warm repair adds runs to the subtask: all of them count.
                    Tokens = s.Tokens is null ? wf.Tokens : wf.Tokens is null ? s.Tokens : s.Tokens.Add(wf.Tokens),
                    CostUsd = s.CostUsd is null ? wf.EstimatedCostUsd : s.CostUsd + (wf.EstimatedCostUsd ?? 0m),
                    DurationMs = (s.DurationMs ?? 0) + wf.DurationMs,
                });
                break;

            case EventTypes.ChangesCommitted:
                var cc = e.GetPayload<ChangesCommitted>();
                update(subtaskId, s => s with { Commit = cc.Commit, Files = cc.Files ?? [] });
                break;

            case EventTypes.VerifyStarted:
                update(subtaskId, s => s with { Status = SubtaskStatus.Verifying });
                break;

            case EventTypes.WorkerSilent:
                var since = e.GetPayload<WorkerSilent>().Since;
                update(subtaskId, s => s with { SilentSince = since });
                break;

            case EventTypes.WorkerResumed:
                update(subtaskId, s => s with { SilentSince = null });
                break;

            case EventTypes.TaskCompleted:
                var tc = e.GetPayload<TaskCompleted>();
                update(subtaskId, s => tc.Approved
                    ? s with { Status = SubtaskStatus.Succeeded, Warning = tc.Warning, NoChanges = tc.NoChanges, DoneOutside = tc.DoneOutside, Partial = tc.Partial, Waiting = null, SilentSince = null }
                    : s with { Status = SubtaskStatus.Failed, Reason = s.Reason ?? "rejected", Waiting = null, SilentSince = null });
                break;

            case EventTypes.TaskFailed:
                var tf = e.GetPayload<TaskFailed>();
                update(subtaskId, s => s with { Status = SubtaskStatus.Failed, Reason = tf.Reason, FailureCategory = tf.Category, Waiting = null, SilentSince = null });
                break;

            case EventTypes.TaskCancelled:
                var tx = e.GetPayload<TaskCancelled>();
                update(subtaskId, s => s with { Status = SubtaskStatus.Cancelled, Reason = tx.Reason, Waiting = null, SilentSince = null });
                break;
        }
    }
}
