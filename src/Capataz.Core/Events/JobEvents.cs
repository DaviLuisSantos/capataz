using Capataz.Core.Contracts;
using Capataz.Core.Git;
using Capataz.Core.Workers;

namespace Capataz.Core.Events;

public static partial class JobEventTypes
{
    public const string JobCreated = "job.created";
    public const string PlanRequested = "plan.requested";
    public const string PlanCreated = "plan.created";
    public const string PlanRejected = "plan.rejected";
    public const string PlanReplan = "plan.replan";
    public const string PlanApproved = "plan.approved";
    public const string PlanEdited = "plan.edited";
    /// <summary>The plan of a running job changed: see <see cref="Contracts.PlanAmendment"/>.</summary>
    public const string PlanAmended = "plan.amended";
    /// <summary>What a subtask asked for was refused: see <see cref="Events.SubtaskBlocked"/>.</summary>
    public const string SubtaskBlocked = "subtask.blocked";
    /// <summary>The work of a subtask was merged while the others ran: see <see cref="Events.SubtaskIntegrated"/>.</summary>
    public const string SubtaskIntegrated = "subtask.integrated";
    /// <summary>What the merges of a running job showed: see <see cref="Events.SwarmNotice"/>.</summary>
    public const string SwarmNotice = "swarm.notice";
    /// <summary>Whether the subtasks of the plan run at the same time: see <see cref="Events.SwarmDecided"/>.</summary>
    public const string SwarmDecided = "swarm.decided";
    /// <summary>No lead has quota left and the job waits for it to come back: see <see cref="Events.PlanWaiting"/>.</summary>
    public const string PlanWaiting = "plan.waiting";
    /// <summary>A root subtask started while the lead was still writing the plan: see <see cref="Events.EarlySubtaskDispatched"/>.</summary>
    public const string PlanEarlyDispatched = "plan.early_dispatched";
    /// <summary>A subtask started early was stopped and its branch deleted: see <see cref="Events.EarlySubtaskDiscarded"/>.</summary>
    public const string PlanEarlyDiscarded = "plan.early_discarded";
    public const string SubtaskScheduled = "subtask.scheduled";
    public const string SubtaskSkipped = "subtask.skipped";
    /// <summary>A subtask waits for the quota of its worker to come back: see <see cref="Events.SubtaskWaiting"/>.</summary>
    public const string SubtaskWaiting = "subtask.waiting";
    /// <summary>A person asked to run a running subtask again: see <see cref="Events.SubtaskRetryRequested"/>.</summary>
    public const string SubtaskRetryRequested = "subtask.retry.requested";
    public const string JobCompleted = "job.completed";
    public const string JobFailed = "job.failed";
    public const string JobCancelled = "job.cancelled";
    public const string JobEscalated = "job.escalated";
    public const string JobResumed = "job.resumed";
    public const string JobSynced = "job.synced";
    public const string JobAutoMerge = "job.automerge";
    public const string IntegrationStarted = "integration.started";
    public const string IntegrationMerged = "integration.merged";
    public const string IntegrationConflict = "integration.conflict";
    public const string JobVerifyStarted = "job.verify.started";
    public const string JobVerifyFinished = "job.verify.finished";
    public const string RepairStarted = "repair.started";
    public const string RepairFinished = "repair.finished";

    /// <summary>A repair waits for quota to come back: see <see cref="Events.RepairWaiting"/>.</summary>
    public const string RepairWaiting = "repair.waiting";
    /// <summary>Repairs of the integration were taken off its branch: see <see cref="Events.RepairUndone"/>.</summary>
    public const string RepairUndone = "repair.undone";
    public const string EscalationStarted = "escalation.started";
    public const string BudgetWarning = "budget.warning";
    public const string BudgetBlocked = "budget.blocked";
    public const string CriticStarted = "critic.started";
    public const string CriticFinished = "critic.finished";
    public const string RaceStarted = "race.started";
    public const string RaceFinished = "race.finished";
    /// <summary>The verdict of a duel (a two-way race run on idle quota): see <see cref="Events.DuelRecorded"/>.</summary>
    public const string DuelRecorded = "duel.recorded";
    public const string JobRepro = "job.repro";
    /// <summary>Whether the tests catch a deliberate break of the change: see <see cref="Events.TestStrengthChecked"/>.</summary>
    public const string JobTestStrength = "job.test_strength";
    public const string ScoutStarted = "scout.started";
    public const string ScoutFinished = "scout.finished";
    public const string WaveReviewed = "wave.reviewed";
    public const string WaveVerified = "wave.verified";
    public const string JobAccepted = "job.accepted";
    /// <summary>The wait for other jobs ended: see <see cref="Events.JobReady"/>.</summary>
    public const string JobReady = "job.ready";
    public const string JobDeferred = "job.deferred";
    public const string JobAdmitted = "job.admitted";
    public const string JobMerged = "job.merged";
    public const string JobDiscarded = "job.discarded";
    /// <summary>A person checked an approved job by hand: see <see cref="Events.JobReviewed"/>.</summary>
    public const string JobReviewed = "job.reviewed";
    public const string JobSyncStarted = "job.sync.started";
    /// <summary>A worker asked the advisor (Claude Opus) a question: see <see cref="Events.AdvisorAnswered"/>.</summary>
    public const string AdvisorAnswered = "advisor.answered";
    /// <summary>A person corrected a running worker without cancelling the job: see <see cref="Events.SubtaskSteered"/>.</summary>
    public const string SubtaskSteered = "subtask.steered";
    /// <summary>An MCP tool call waits for the user: see <see cref="Events.ApprovalRequested"/>.</summary>
    public const string ApprovalRequested = "approval.requested";
    /// <summary>The user (or the time limit) answered: see <see cref="Events.ApprovalDecided"/>.</summary>
    public const string ApprovalDecided = "approval.decided";
    /// <summary>A worker asked whoever created the job: see <see cref="Events.WorkerQuestionAsked"/>.</summary>
    public const string WorkerQuestionAsked = "worker.question.asked";
    /// <summary>The question was answered, or its time ran out: see <see cref="Events.WorkerQuestionAnswered"/>.</summary>
    public const string WorkerQuestionAnswered = "worker.question.answered";
    /// <summary>Existing tests were replaced by the version of the branch: see <see cref="Events.TestsUpdated"/>.</summary>
    public const string TestsUpdated = "tests.updated";
    /// <summary>MCP servers left out of a run: see <see cref="Events.McpSkipped"/>.</summary>
    public const string McpSkipped = "mcp.skipped";
    /// <summary>The upstream has commits the checkout of the job lacks: payload <see cref="RemoteBehind"/>.</summary>
    public const string JobRemoteBehind = "job.remote_behind";

    /// <summary>A worker claimed a subtask from the shared task list.</summary>
    public const string SubtaskClaimed = "subtask.claimed";

    /// <summary>Progress update for a claimed subtask.</summary>
    public const string SubtaskProgress = "subtask.progress";

    /// <summary>A subtask completed successfully.</summary>
    public const string SubtaskCompleted = "subtask.completed";

    /// <summary>A subtask failed.</summary>
    public const string SubtaskFailed = "subtask.failed";

    /// <summary>Memories were put into a prompt: see <see cref="Events.MemoryInjected"/>.</summary>
    public const string MemoryInjected = "memory.injected";
    /// <summary>A worker said which memories helped or were wrong: see <see cref="Events.MemoryFeedback"/>.</summary>
    public const string MemoryFeedback = "memory.feedback";
    /// <summary>The lessons of a finished job were written: see <see cref="Events.MemoryConsolidated"/>.</summary>
    public const string MemoryConsolidated = "memory.consolidated";
    /// <summary>The job was told about the other sessions of its project: see <see cref="Events.SessionsInjected"/>.</summary>
    public const string SessionsInjected = "sessions.injected";

    /// <summary>A provider is about to receive content of the job, the first time for each provider and model of a run.</summary>
    public const string DataSent = "data.sent";

    /// <summary>A file of the job was kept in the artifact store: see <see cref="Events.ArtifactStored"/>.</summary>
    public const string ArtifactStored = "artifact.stored";
    /// <summary>A kept file was removed: see <see cref="Events.ArtifactPruned"/>.</summary>
    public const string ArtifactPruned = "artifact.pruned";

    /// <summary>A verification stage started: see <see cref="Events.CheckStarted"/>.</summary>
    public const string CheckStarted = "check.started";
    /// <summary>A verification stage ended: see <see cref="Events.CheckFinished"/>.</summary>
    public const string CheckFinished = "check.finished";

    /// <summary>The visual review of a delivery started: see <see cref="Events.VisualStarted"/>.</summary>
    public const string VisualStarted = "visual.started";
    /// <summary>The visual review ended or was skipped: see <see cref="Events.VisualFinished"/>.</summary>
    public const string VisualFinished = "visual.finished";

    /// <summary>The review of the text of a delivery started: see <see cref="Events.TextStarted"/>.</summary>
    public const string TextStarted = "text.started";
    /// <summary>The review of the text ended or was skipped: see <see cref="Events.TextFinished"/>.</summary>
    public const string TextFinished = "text.finished";

    /// <summary>The contract of a delivery was prepared before the other subtasks: see <see cref="Events.ContractPrepared"/>.</summary>
    public const string ContractPrepared = "contract.prepared";

    /// <summary>A folder without git was adopted for a job: see <see cref="Events.FolderAdopted"/>.</summary>
    public const string FolderAdopted = "folder.adopted";
    /// <summary>The delivery of a job was copied into its folder: see <see cref="Events.ArtifactsExported"/>.</summary>
    public const string ArtifactsExported = "artifacts.exported";

    /// <summary>A person asked to pause the job: see <see cref="Events.JobPauseRequested"/>.</summary>
    public const string JobPauseRequested = "job.pause.requested";
    /// <summary>A pull request of the job was opened or updated: see <see cref="Events.JobPullRequest"/>.</summary>
    public const string JobPullRequest = "job.pr";
    /// <summary>A round of work started for a failed check or a review of the pull request: see <see cref="Events.JobPrRound"/>.</summary>
    public const string JobPrRound = "job.pr.round";
    /// <summary>A hook of the repository ran: see <see cref="Events.HookFinished"/>.</summary>
    public const string HookFinished = "hook.finished";

    public static bool IsTerminal(string type) =>
        type is JobCompleted or JobFailed or JobCancelled;
}

public sealed record JobCreated(
    string RepoPath,
    string Prompt,
    string? TestCommand,
    string? BuildCommand,
    IReadOnlyList<string> AllowedWorkers,
    string BaseRef,
    string BaseCommit,
    bool PlanOnly,
    bool ForceClaude = false,
    bool SkipPlan = false,
    bool EscalateOnFailure = false,
    string? EscalatedFrom = null,
    string? PriorFailure = null,
    string? ContinuesFrom = null,
    bool Question = false,
    RouteDecision? Decision = null,
    bool ContextCut = false,
    RemoteBehind? Behind = null,
    string? Issues = null,
    AdvisorSuggestion? Advice = null,
    string? GitSync = null,
    bool Review = false,
    int? Race = null,
    int? PromptTokens = null,
    bool ReproTest = false,
    bool Scout = false,
    PairedRun? Paired = null,
    bool Duel = false,
    ExplorerTrial? ExplorerTrial = null,
    bool ExecutesPlan = false,
    string? WorkspaceId = null,
    bool Chat = false,
    IReadOnlyList<string>? McpServers = null,
    JobOrigin? Origin = null,
    /// <summary>The request said <c>review: false</c>: no critic, whatever the configuration (<see cref="Review"/> false alone leaves it to the configuration).</summary>
    bool ReviewOff = false,
    /// <summary>What the job delivers (see <see cref="Contracts.JobKinds"/>); null means code.</summary>
    string? Kind = null,
    /// <summary>What the caller of the job already decided.</summary>
    CallerSpec? Caller = null,
    /// <summary>
    /// The commit whose tests are the original ones, when the job continues work no check accepted; null means
    /// <see cref="BaseCommit"/>.
    /// </summary>
    string? TestBase = null,
    /// <summary>Existing test files the caller said may change; also those of the unaccepted work the job continues.</summary>
    IReadOnlyList<string>? TestsMayChange = null,
    /// <inheritdoc cref="CreateJobRequest.Swarm"/>
    string? Swarm = null,
    string? Profile = null,
    string? Approval = null,
    TeamProfile? Team = null,
    bool WebSearch = false,
    /// <inheritdoc cref="CreateJobRequest.VersionOf"/>
    string? VersionOf = null,
    /// <summary>The providers that received content while the job was prepared (the router); null = none.</summary>
    IReadOnlyList<DataSent>? SentTo = null)
{
    /// <summary>The commit the test guard compares the job with.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string GuardBase => TestBase ?? BaseCommit;
}

/// <summary><paramref name="Version"/> counts the files stored under one <paramref name="Name"/> in a job.</summary>
public sealed record ArtifactStored(string Id, string Name, string Role, string Mime, long Size, string Sha256,
    int Version, string? SubtaskId = null, string? Stage = null, IReadOnlyDictionary<string, string>? Meta = null);

public sealed record ArtifactPruned(string Id, string Reason);

/// <summary>One finding of a check. <paramref name="Severity"/> is blocking, warning or note.</summary>
public sealed record CheckFinding(string Severity, string Rule, string Message,
    string? File = null, string? Selector = null, double? TimeSeconds = null,
    int? X = null, int? Y = null, int? Width = null, int? Height = null);

public sealed record CheckStarted(string Stage, string Command, string Commit);

public sealed record CheckFinished(string Stage, bool Passed, int ExitCode, bool TimedOut, long ElapsedMs,
    IReadOnlyList<CheckFinding> Findings, IReadOnlyList<string> OutputTail, IReadOnlyList<string>? Artifacts = null);

/// <summary>A read-only run began; <see cref="ScoutFinished"/> with the same id ends it.</summary>
/// <param name="Focus">What an explorer among several looks for; null otherwise.</param>
/// <param name="FocusKey">The short name of a built-in focus; null for a focus taken from a plan.</param>
public sealed record ScoutStarted(string SubtaskId, string Worker, string? Focus = null, string? FocusKey = null);

public sealed record ScoutFinished(string SubtaskId, string Worker, bool Ok, int Files, decimal CostUsd, long DurationMs, string? Reason);

public sealed record WaveReviewed(string SubtaskId, string? Critic, int Blocking, bool Repaired, string? Reason);

/// <summary>
/// One check of a wave (see CapatazOptions.VerifyEachWave): <paramref name="Wave"/> counts from 1, <paramref name="Subtasks"/>
/// are its verifyAlone=false subtasks whose merged branches ran <paramref name="Command"/>. <paramref name="Skipped"/> says why
/// nothing ran (then <paramref name="Passed"/> is true: the integration takes over).
/// </summary>
public sealed record WaveVerified(
    int Wave, IReadOnlyList<string> Subtasks, string Command, string? Commit, bool Passed, int ExitCode, bool TimedOut,
    IReadOnlyList<string> OutputTail, string? Skipped = null);

/// <param name="Model">The model <paramref name="Lead"/> plans with, its own when the route names none; null on older events.</param>
public sealed record PlanRequested(
    int Attempt, string Lead, bool Lean, string? PreviousError, RouteResolution? Route = null, string? Model = null);

/// <param name="CacheKey">Identifies the request the plan answers (see <see cref="PlanCache"/>); null on older events.</param>
/// <param name="ReusedFrom">
/// The job whose plan was reused instead of calling the lead; <paramref name="Attempts"/> is then empty.
/// </param>
/// <param name="EarlySubtasks">Subtasks started while the plan was streamed and kept by the final plan; null when none.</param>
/// <param name="FirstSubtaskMs">
/// Time from the start of the accepted lead attempt until its first subtask could start: the first early start, or the
/// moment the plan was accepted. Null for a plan that did not come from the lead.
/// </param>
/// <param name="WebResearch">True when the lead was given what a web research found; null when there was none and in a job of code.</param>
/// <param name="Source">"caller" for a plan written by whoever created the job (<paramref name="Attempt"/> 0); null otherwise.</param>
public sealed record PlanCreated(
    int Attempt,
    Plan Plan,
    IReadOnlyList<AddedDependency> AddedDependencies,
    IReadOnlyList<LeadUsage> Attempts,
    string? CacheKey = null,
    string? ReusedFrom = null,
    IReadOnlyList<string>? EarlySubtasks = null,
    long? FirstSubtaskMs = null,
    bool? WebResearch = null,
    string? Source = null);

/// <summary>
/// A root subtask of a plan still being streamed was started (see <c>Capataz:Lead:StreamPlan</c>).
/// <paramref name="ElapsedMs"/> is the time from the start of the plan attempt to this start.
/// </summary>
public sealed record EarlySubtaskDispatched(int Attempt, Subtask Subtask, long ElapsedMs);

/// <summary>
/// A subtask started early was cancelled and its branch deleted, because the final plan changed it, dropped it, made it wait
/// for another, or was not valid (see <see cref="Jobs.EarlyDiscardReasons"/>).
/// </summary>
public sealed record EarlySubtaskDiscarded(int Attempt, string SubtaskId, string Reason);

/// <summary>The lead ran out of turns on <paramref name="Attempt"/>; the next attempt answers without exploring.</summary>
public sealed record PlanReplan(int Attempt, string Reason);

/// <summary>
/// Written after a plan of two subtasks or more when <c>Capataz:Swarm:Mode</c> is not off. Without <paramref name="Split"/> the plan
/// was put in sequence, and <paramref name="Reason"/> (see <see cref="SwarmReasons"/>) says why.
/// </summary>
/// <param name="Speedup">The work of all the subtasks divided by their longest chain, before the sequence.</param>
/// <param name="Workers">Most subtasks of the job that run at the same time.</param>
public sealed record SwarmDecided(string Mode, bool Split, string Reason, double Speedup, int Workers, int Subtasks);

/// <summary>
/// The repair of <paramref name="Target"/> stopped for lack of quota (<paramref name="Reason"/>, the error of the last attempt) and
/// tries again at <paramref name="Until"/>, and after that until the quota is back.
/// </summary>
public sealed record RepairWaiting(string Target, string Reason, DateTimeOffset? Until);

public sealed record PlanRejected(string Reason, IReadOnlyList<LeadUsage> Attempts);

/// <summary>
/// <paramref name="Lead"/> ran out: <paramref name="Reason"/> is the error of its provider and <paramref name="Until"/> when the
/// quota comes back (null when unknown).
/// </summary>
public sealed record PlanWaiting(string Lead, string Reason, DateTimeOffset? Until);

public sealed record SubtaskScheduled(
    string SubtaskId,
    string TaskId,
    string Worker,
    string Branch,
    IReadOnlyList<string> MergeBranches,
    RouteResolution? Route = null,
    string? ContinuesFrom = null);

public sealed record SubtaskSkipped(string SubtaskId, string Reason);

/// <summary>
/// A subtask asked for a change to the plan, or failed and needed one, and will not get it. Nobody else is started for it.
/// </summary>
/// <param name="Reason">One of <see cref="BlockReasons"/>.</param>
/// <param name="Asked">What it asked for, or why it failed.</param>
/// <param name="Kept">Its work had been accepted and stays: only what it asked for is missing. False when the subtask failed.</param>
/// <param name="Usage">The call to a lead that gave no usable answer; null when none was made.</param>
/// <param name="Detail">What was wrong with that answer.</param>
public sealed record SubtaskBlocked(
    string SubtaskId, string Reason, string Asked, bool Kept, LeadUsage? Usage = null, string? Detail = null);

/// <summary>Written in the events: never renamed.</summary>
public static class BlockReasons
{
    /// <summary>It had already asked for the same.</summary>
    public const string Repeated = "repeated";
    /// <summary>The job reached <c>Capataz:Swarm:MaxAmendments</c> or <c>MaxAddedSubtasks</c>.</summary>
    public const string Limit = "limit";
    /// <summary>The file is one the workers may not change in this job.</summary>
    public const string Protected = "protected";
    /// <summary>No lead could be asked: its quota or the budget ended.</summary>
    public const string NoLead = "no_lead";
    /// <summary>The change was not a valid plan.</summary>
    public const string Invalid = "invalid";
    /// <summary>Its work conflicts with what was merged before it and nobody could repair the conflict.</summary>
    public const string Conflict = "conflict";
}

/// <param name="Commit">The merge, which has every subtask integrated before this one.</param>
/// <param name="Repaired">The merge conflicted and a worker resolved it.</param>
public sealed record SubtaskIntegrated(string SubtaskId, string Commit, bool Repaired = false);

/// <param name="Kind">One of <see cref="SwarmNotices"/>.</param>
/// <param name="With">The other subtasks it is about.</param>
/// <param name="Method">How a running worker was told (<see cref="Workers.SteerMethods"/>).</param>
/// <param name="Output">The end of the output of the build that broke.</param>
public sealed record SwarmNotice(
    string Kind, string SubtaskId, IReadOnlyList<string> Files, IReadOnlyList<string>? With = null, string? Method = null,
    IReadOnlyList<string>? Output = null);

/// <summary>Written in the events: never renamed.</summary>
public static class SwarmNotices
{
    /// <summary>The subtask changed files that its plan did not list and nobody else has.</summary>
    public const string OutsideScope = "outside_scope";
    /// <summary>The subtask changed files of others that are running: they are merged after it.</summary>
    public const string Overlap = "overlap";
    /// <summary>Its merge conflicted; a repair follows.</summary>
    public const string Conflict = "conflict";
    /// <summary>The merged subtasks stopped compiling with this one.</summary>
    public const string BuildBroken = "build_broken";
    /// <summary>A running worker was told that files it uses changed.</summary>
    public const string StaleBase = "stale_base";
    /// <summary>It waits for what only one subtask at a time may use: <c>Files</c> has the names the repository gave to it.</summary>
    public const string ResourceBusy = "resource_busy";
}

/// <summary>
/// <paramref name="Worker"/> ran out and <paramref name="SubtaskId"/> waits: <paramref name="Reason"/> is the error of its provider
/// and <paramref name="Until"/> when the quota comes back (null when unknown).
/// </summary>
public sealed record SubtaskWaiting(string SubtaskId, string Worker, string Reason, DateTimeOffset? Until);

/// <summary>
/// The running attempt of <paramref name="SubtaskId"/> is stopped and the subtask runs again. A null <paramref name="Worker"/>,
/// <paramref name="Model"/> or <paramref name="Effort"/> leaves the choice as it was; <paramref name="FromScratch"/> drops the
/// partial work.
/// </summary>
public sealed record SubtaskRetryRequested(string SubtaskId, string? Worker, string? Model, string? Effort, bool FromScratch);

/// <param name="Missing">The subtasks left out of a partial delivery; null when the whole plan was delivered.</param>
public sealed record JobCompleted(
    bool PlanOnly,
    IReadOnlyList<string> CompletedSubtasks,
    IReadOnlyList<string> Branches,
    string? IntegrationBranch = null,
    string? IntegrationCommit = null,
    string? Answer = null,
    IReadOnlyList<string>? Missing = null);

public sealed record JobFailed(
    string Reason,
    IReadOnlyList<string> CompletedSubtasks,
    string? FailureKind = null,
    IReadOnlyList<string>? LastTestOutput = null,
    FailureCategory Category = FailureCategory.Other,
    string? Detail = null);

public sealed record JobCancelled(string Reason, IReadOnlyList<string> CompletedSubtasks, bool Paused = false);

public sealed record JobEscalated(string NewJobId, string Reason);

/// <summary>Written after a job.failed whose reason starts with "interrupted": the job runs again, keeping <paramref name="ReusedSubtasks"/>.</summary>
public sealed record JobResumed(IReadOnlyList<string> ReusedSubtasks);

/// <summary>Written after a job.completed (PlanOnly) when the user approves executing the saved plan.</summary>
public sealed record PlanApproved(IReadOnlyDictionary<string, string>? Workers = null);

public sealed record PlanEdited(Plan Plan, string Source);

/// <param name="DeliveryChanged">
/// The merge of the base changed a file the job delivers, so nobody read what it says now. Only said of a job that delivers text.
/// </param>
public sealed record JobSynced(
    string BaseRef,
    string BaseCommit,
    string IntegrationCommit,
    bool Repaired,
    bool Verified,
    string? Reason = null,
    bool? DeliveryChanged = null);

public sealed record IntegrationStarted(string Branch, IReadOnlyList<string> Branches);

public sealed record IntegrationMerged(string Branch, string Commit);

public sealed record IntegrationConflict(string ConflictBranch, IReadOnlyList<string> ConflictFiles);

public sealed record JobVerifyStarted(string Command, string Commit);

public sealed record JobVerifyFinished(bool Passed, int ExitCode, bool TimedOut, IReadOnlyList<string> OutputTail, bool Reused = false);

/// <summary>
/// Target is "subtask:{id}" or "integration"; Trigger is build_failed, no_changes, merge_conflict or test_failed.
/// Rung 0 is the fix command, 1 the cheap worker, 2 the escalation, 3 the race after a failed escalation.
/// <paramref name="Value"/> is the expected-value reckoning behind a rung-1 attempt, when there was one.
/// </summary>
public sealed record RepairStarted(string Target, int Rung, int Attempt, string Worker, string Trigger, RouteResolution? Route = null,
    RepairValue? Value = null);

/// <summary>
/// The expected-value reckoning of a rung-1 repair (all in US$): <paramref name="ValueUsd"/> is what a fixed task is
/// worth (<c>Repair.HandCostUsd</c>); P1 and C1 the chance and cost of the cheap attempt by <paramref name="Worker"/>,
/// P2 and C2 those of the escalation; <paramref name="DelayUsd"/> the cost of a wasted attempt.
/// <c>TryRung1 = P1·V − C1 + (1 − P1)·(Escalate − Delay)</c> and <c>Escalate = P2·V − C2</c> (0 without an escalation);
/// rung 1 is skipped when Escalate is the larger.
/// </summary>
public sealed record RepairValue(string Worker, double ValueUsd, double P1, double C1, double P2, double C2, double DelayUsd,
    double TryRung1, double Escalate, bool SkipRung1);

/// <param name="Partial">
/// What the worker says is left after the repair, "" when nothing is; it replaces what the workers before it said. Null when it said
/// nothing, and always in a <c>code</c> job.
/// </param>
/// <param name="Said">What the worker said in an attempt that changed no file, on one line; null in the others.</param>
public sealed record RepairFinished(
    string Target,
    int Rung,
    int Attempt,
    bool Succeeded,
    string Worker,
    TokenUsage? Tokens,
    decimal? CostUsd,
    long DurationMs,
    string? Reason,
    // How the attempt moved the subscription windows (Claude only, null when its stream had no rate_limit_event).
    QuotaDelta? Quota = null,
    string? Partial = null,
    string? Said = null);

/// <summary>
/// The branch went back to <paramref name="Commit"/>, dropping the last <paramref name="Repairs"/> repairs of the integration that
/// had succeeded and were not undone yet.
/// </summary>
public sealed record RepairUndone(string Commit, int Repairs);

/// <summary><paramref name="Value"/>: the expected-value reckoning that skipped rung 1, when that is why.</summary>
public sealed record EscalationStarted(string Target, int FromRung, int ToRung, string Worker, RepairValue? Value = null);

/// <summary>Kind is money, subscription_window, claude_day, claude_week or claude_quota (percentages).</summary>
public sealed record BudgetWarning(string Kind, decimal Used, decimal Limit, double Fraction);

/// <summary>Action is swapped or refused; Reason is "budget_exceeded".</summary>
public sealed record BudgetBlocked(string Kind, decimal Used, decimal Limit, string Action, string? FromWorker, string? ToWorker, string Reason);

/// <summary>
/// <paramref name="TimeSeconds"/> and <paramref name="Scene"/> place a finding of the visual review, whose criterion is in
/// <paramref name="File"/>; <paramref name="Criterion"/> is the one a finding of the text review fails.
/// </summary>
public sealed record CriticFinding(string Severity, string File, string Message, double? TimeSeconds = null, string? Scene = null,
    string? Criterion = null);

/// <summary>A call to a critic that cost something and gave nothing that could be used.</summary>
public sealed record CriticCall(string Provider, string? Model, long DurationMs, TokenUsage? Tokens, decimal? CostUsd);

public sealed record CriticReview(
    bool Approved,
    string Summary,
    IReadOnlyList<CriticFinding> Findings,
    string Provider,
    long DurationMs,
    TokenUsage? Tokens = null,
    decimal? CostUsd = null);

public sealed record CriticStarted(string Provider, string? Model);

/// <summary>When the critic does not run or fails, Review is approved and empty and Skipped says why.</summary>
public sealed record CriticFinished(CriticReview Review, string? Skipped = null);

public sealed record VisualStarted(string Provider, string? Model, string Commit);

/// <summary>
/// A null <paramref name="Review"/> means there was no review, and <paramref name="Skipped"/> says why.
/// <paramref name="Unverified"/>: the delivery was accepted without being looked at. <paramref name="Sheet"/> is the
/// artifact id of the contact sheet that was reviewed.
/// </summary>
public sealed record VisualFinished(CriticReview? Review, string? Skipped = null, bool Unverified = false, string? Sheet = null);

public sealed record TextStarted(string Provider, string? Model, string Commit);

/// <summary>
/// The review of the text of <paramref name="Commit"/>. A null <paramref name="Review"/> means there was no review, and
/// <paramref name="Skipped"/> says why. <paramref name="Unverified"/>: false only when the review approved it and the structure and
/// the facts passed their checks. <paramref name="Cut"/>: what the critic read only in part, for its size (the request, the contract,
/// files of the delivery). <paramref name="Unread"/>: the delivered files it was not shown. <paramref name="Partial"/>: it judged a
/// delivery it did not read enough of, which leaves it unverified; data cut in the middle does not count.
/// <paramref name="Unused"/>: the calls that were paid for and gave no review. <paramref name="Misplaced"/>: files delivered outside
/// the place of the outputs, because the repairs did not move them; they leave the delivery unverified.
/// </summary>
public sealed record TextFinished(CriticReview? Review, string? Skipped, bool Unverified, string Commit,
    IReadOnlyList<string>? Cut = null, bool Partial = false, IReadOnlyList<string>? Unread = null, IReadOnlyList<CriticCall>? Unused = null,
    IReadOnlyList<string>? Misplaced = null)
{
    /// <summary>Whether the review verifies a delivery: a later repair makes a commit nobody read.</summary>
    public bool Verifies(string? delivered) => !Unverified && string.Equals(Commit, delivered, StringComparison.OrdinalIgnoreCase);
}

/// <summary><paramref name="RequestedSeconds"/>: the duration the draft asked for, when the voice made it differ by over 1 s.</summary>
public sealed record ContractPrepared(double DurationSeconds, int Scenes, string Commit, double? RequestedSeconds = null);

/// <summary><paramref name="Initialized"/>: the history was created now. <paramref name="LargeFiles"/> were left out of it.</summary>
public sealed record FolderAdopted(string Root, string Commit, bool Initialized, int LargeFiles);

public sealed record ArtifactsExported(IReadOnlyList<string> Files, IReadOnlyList<string> Kept, IReadOnlyList<string> Skipped);

public sealed record RaceContestant(string SubtaskId, string Worker, string Family);

public sealed record RaceStarted(IReadOnlyList<RaceContestant> Contestants);

public sealed record RaceEntry(string SubtaskId, string Worker, string Branch, string Status, string? Detail,
    CriticReview? Review = null, IReadOnlyList<string>? OutputTail = null);

public sealed record RaceFinished(string? Winner, string Reason, IReadOnlyList<RaceEntry> Entries, IReadOnlyList<string> DiscardedBranches, string? Layer = null);

/// <summary>One pairwise comparison of a duel: the worker whose branch the arbiter chose beat the other. TaskKind is "change".</summary>
public sealed record DuelRecorded(string Winner, string Loser, string TaskKind, string Reason, string? Layer);

public static class RaceStatuses
{
    public const string Passed = "passed", FailedBuild = "failed_build", FailedTests = "failed_tests",
        NoChanges = "no_changes", NotRun = "not_run", NoWinner = "race_no_winner",
        // Changed CI configuration or a lockfile on its own (see ProtectedFilesOptions).
        Tampered = "tampered";
}

public static class ReproOutcomes
{
    public const string Reproduced = "reproduced", CompileError = "compile_error", NotReproduced = "not_reproduced",
        NoTests = "no_tests", Error = "error";
}

public sealed record ReproChecked(string Outcome, IReadOnlyList<string> TestFiles, string? SyntheticCommit,
    IReadOnlyList<string> OutputTail, string Message, long? ElapsedMs = null);

public static class TestStrengthOutcomes
{
    public const string Strong = "strong", Weak = "weak", Skipped = "skipped", Error = "error";
}

/// <summary>Survivors: "file:line: original -> swapped" of each break that no test caught.</summary>
public sealed record TestStrengthChecked(string Outcome, int Tried, int Caught, IReadOnlyList<string> Survivors, string Message,
    long? ElapsedMs = null);

/// <summary>What the automatic merge did, written before job.completed. Status is one of the merge statuses.</summary>
public sealed record JobAutoMerged(string Status, string Branch, string? Commit, string? Message);

/// <summary>Written first, before job.created, when the job is accepted and its preparation runs in the background.</summary>
public sealed record JobAccepted(CreateJobRequest Request);

/// <summary>
/// A job that waited may start; Reason is "met" (the jobs it waited for got there), "released" (a person did not want to
/// wait) or "project_resumed" (its paused project went on).
/// </summary>
public sealed record JobReady(string Reason, long WaitedSeconds);

/// <summary>A job started waiting; Reason is "busy" or "no_idle_quota" (a deferrable one), or "project_paused".</summary>
public sealed record JobDeferred(string Reason);

/// <summary>A deferred job was let in; Reason is "idle_quota: worker" or "max_wait".</summary>
public sealed record JobAdmitted(string Reason, long WaitedSeconds);

/// <summary>
/// Source is "ui", "cli", "mcp" or "auto". <paramref name="Message"/>: what the merge answered, for a kind whose merge may rename
/// files of the user, so whoever opens the job later still sees it.
/// </summary>
public sealed record JobMerged(string? Commit, string Source, string? Message = null);

public sealed record JobDiscarded(IReadOnlyList<string> Deleted);

/// <summary>
/// A person's verdict on a job Capataz approved (<see cref="ReviewVerdicts"/>): "wrong" is a false green. The latest
/// review of a job replaces the earlier ones.
/// </summary>
public sealed record JobReviewed(string Verdict, string? Note = null);

public static class ReviewVerdicts
{
    public const string Correct = "correct";
    public const string Wrong = "wrong";
    public const string Partial = "partial";

    /// <summary>The verdict a word names (English or the Portuguese certo/errado/parcial); null when none.</summary>
    public static string? Parse(string? word) => word?.Trim().ToLowerInvariant() switch
    {
        "correct" or "certo" or "right" => Correct,
        "wrong" or "errado" => Wrong,
        "partial" or "parcial" => Partial,
        _ => null,
    };
}

public sealed record JobSyncStarted();

public sealed record JobPauseRequested(string Source);

/// <summary><paramref name="Action"/> is opened or updated.</summary>
public sealed record JobPullRequest(int Number, string Url, string Branch, string? Commit, string Action, string Source);

/// <summary><paramref name="Cause"/> is ci or review.</summary>
public sealed record JobPrRound(int Number, int Round, string Cause, IReadOnlyList<string> Keys, string? JobId);

public sealed record HookFinished(string Hook, string Command, int ExitCode, bool TimedOut, long DurationMs, IReadOnlyList<string> OutputTail);

/// <summary>
/// One call of the advisor (`capataz_ask_advisor`), scoped to the job and the subtask that asked. <paramref name="Error"/>
/// is set when the call ran but gave no answer; it still counts as a Claude call.
/// </summary>
public sealed record AdvisorAnswered(
    string SubtaskId,
    string Question,
    string? Answer,
    string? Error,
    string? Model,
    TokenUsage? Tokens,
    decimal? CostUsd,
    long DurationMs,
    QuotaDelta? Quota = null);

/// <summary>
/// A correction (<c>/corrigir</c>) sent to the worker of a running subtask. <paramref name="Method"/> says how it reached
/// the worker (<see cref="Capataz.Core.Workers.SteerMethods"/>): turn_interrupt, session_cancel or restart.
/// </summary>
public sealed record SubtaskSteered(string SubtaskId, string TaskId, string Text, string Method);

/// <summary>An MCP tool call that waits for the user. <paramref name="Input"/> is the whole input, as indented JSON.</summary>
public sealed record ApprovalRequested(string ApprovalId, string Server, string Tool, string Input);

public sealed record ApprovalDecided(string ApprovalId, string Server, string Tool, bool Allowed, string? Reason = null);

/// <summary>A question of a worker that waits for an answer until <paramref name="ExpiresAt"/>.</summary>
public sealed record WorkerQuestionAsked(string QuestionId, string SubtaskId, string Question, IReadOnlyList<string>? Options = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record WorkerQuestionAnswered(string QuestionId, string SubtaskId, string? Answer, bool TimedOut = false);

/// <summary>
/// The version of the branch of existing tests was accepted: they did not compile against the new signature and the branch passed
/// in full, or the caller said they may change.
/// </summary>
public sealed record TestsUpdated(string Commit, IReadOnlyList<string> Files, string Warning);

/// <summary>The servers <paramref name="Worker"/> did not receive.</summary>
/// <param name="Reason">
/// needs_approval (it cannot ask the user before using them), unreachable or worker_has_network; null in a direct answer.
/// </param>
public sealed record McpSkipped(string Worker, IReadOnlyList<string> Servers, string? Reason = null);

/// <summary>A worker claimed a subtask from the shared task list.</summary>
public sealed record SubtaskClaimed(string SubtaskId, string WorkerName, string? AttemptId = null, int Attempt = 0, string? Assignee = null);

/// <summary>Progress update for a claimed subtask.</summary>
public sealed record SubtaskProgress(string SubtaskId, SubtaskExecutionStatus Status, string? Note);

/// <summary>A subtask completed successfully.</summary>
public sealed record SubtaskCompleted(string SubtaskId, string TaskId, string? Commit, string? Report, IReadOnlyList<string>? ChangedFiles);

/// <summary>A subtask failed.</summary>
public sealed record SubtaskFailed(string SubtaskId, string Reason);

/// <summary>One item put into a prompt: <paramref name="Id"/> and <paramref name="Source"/> as in <see cref="RetrievalResult"/>.</summary>
public sealed record MemoryInjectedItem(string Id, string Source, double Score, string Why, string? Warning = null);

/// <summary>
/// <paramref name="HeldOut"/> says the job was left without memory on purpose (<c>Memory.HoldoutPercent</c>).
/// <paramref name="Target"/> is prompt or repair.
/// </summary>
public sealed record MemoryInjected(IReadOnlyList<MemoryInjectedItem> Items, bool HeldOut = false, string Target = "prompt");

public sealed record MemoryFeedback(IReadOnlyList<MemoryVote> Votes);

/// <summary><paramref name="Rejected"/> holds the reasons of the lessons the entry gate turned down.</summary>
public sealed record MemoryConsolidated(int Added, IReadOnlyList<string> Rejected);

/// <summary><paramref name="JobIds"/> are the jobs shown; <paramref name="Hash"/> identifies the text that was given.</summary>
public sealed record SessionsInjected(IReadOnlyList<string> JobIds, string Hash);

/// <summary>Execution status of a subtask.</summary>
public enum SubtaskExecutionStatus
{
    Pending,      // Not yet available (dependencies not met)
    Available,    // Dependencies met, not yet claimed
    Claimed,      // Claimed by a worker, not yet started
    InProgress,   // Worker is actively working on it
    Completed,    // Successfully completed
    Failed,       // Failed (may be retried)
    Blocked,      // Blocked by external factor
    Skipped       // Skipped (e.g., job cancelled, dependency failed)
}
