using System.Globalization;
using Capataz.Core.Approvals;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

using Capataz.Core.Projects;
using Capataz.Core.Workspaces;

namespace Capataz.Core.Jobs;

public sealed class JobValidationException(IDictionary<string, string[]> errors)
    : Exception("The job request is invalid.")
{
    public IDictionary<string, string[]> Errors { get; } = errors;
}

public enum JobDiffStatus { Ok, NotFound, NotFinished, NoIntegration }

public sealed record JobDiff(JobDiffStatus Status, string? Diff);

public enum JobResumeStatus { Resumed, NotFound, NotResumable, AlreadyRunning }

/// <param name="Reused">Subtasks kept from before the interruption.</param>
/// <param name="Detail">Why the job cannot be resumed.</param>
public sealed record JobResumeResult(JobResumeStatus Status, IReadOnlyList<string> Reused, string? Detail = null);

public enum JobExecutePlanStatus { Started, NotFound, NotPlanned, AlreadyRunning }

/// <param name="Detail">Why the job plan cannot be executed.</param>
public sealed record JobExecutePlanResult(JobExecutePlanStatus Status, string? Detail = null);

public enum JobDiscardStatus { Ok, NotFound, NotFinished }

public sealed record JobDiscardResult(JobDiscardStatus Status, IReadOnlyList<string> Deleted);

public enum JobReviewStatus { Ok, NotFound, NotApproved, InvalidVerdict }

/// <summary>Application service behind the /jobs API.</summary>
public sealed class JobService(
    IEventStore store,
    WorktreeManager worktrees,
    WorkerRegistry workers,
    IWorkerCatalog catalog,
    JobRunnerHost host,
    IOptions<CapatazOptions>? options = null,
    IRouter? router = null,
    RemoteChecker? remote = null,
    IssueReader? issueReader = null,
    IRouteSignals? signals = null,
    ProjectStore? projects = null,
    BanditAdvisor? bandit = null,
    TimeProvider? time = null,
    JobAdmission? admission = null,
    IApprovedJobs? approvedJobs = null,
    IWorkspaceStore? workspaces = null,
    IThreadMetadataStore? threads = null)
{
    private const string AdvisorShadow = "shadow";
    private const string AdvisorHybrid = "hybrid";
    private const string AdvisorOn = "on";
    private const string AdvisorBandit = "bandit";

    private readonly IWorkspaceStore? _workspaces = workspaces;
    private readonly IThreadMetadataStore? _threads = threads;

    /// <summary>The reason of a decision made only of what the request asked for.</summary>
    internal const string ExplicitRequestReason = "explicit request";

    /// <summary>The planned workers when the catalog has none that may be part of a plan.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedWorkers = ["dsh", "codex"];

    /// <summary>
    /// What a planned job gets when the request names no worker: every registered worker that may be part of a plan,
    /// the cheapest first.
    /// </summary>
    public IReadOnlyList<string> DefaultWorkers =>
        First(catalog.All.Where(e => !e.Direct)).Select(e => e.Name).ToList() is { Count: > 0 } names ? names : FallbackWorkers;

    /// <summary>Without the workers kept for complex tasks, which are never a first choice; all of them when only those exist.</summary>
    private IReadOnlyList<WorkerEntry> First(IEnumerable<WorkerEntry> entries)
    {
        var all = entries.ToList();
        var first = options is null ? all : all.Where(e => !ReservedWorkers.IsListed(e.Name, options.Value)).ToList();
        return first.Count > 0 ? first : all;
    }

    private IReadOnlyList<string> FallbackWorkers =>
        options?.Value is { } o && Profiles.IsSingleProvider(o, out var single) && single is not null ? [single] : DefaultAllowedWorkers;

    /// <summary>The reason of a job whose preparation the shutdown stopped.</summary>
    public const string PreparingInterruptedReason = "interrupted: preparing";

    /// <summary>What the fast validation of a request resolved; the preparation goes on from it.</summary>
    private sealed record ValidatedRequest(
        CreateJobRequest Request,
        CapatazOptions Settings,
        bool PlanOnly,
        int? Race,
        JobState? Previous,
        IReadOnlyList<string>? Given,
        IReadOnlyList<string> Allowed,
        string RepoRoot,
        string BaseRef,
        string BaseCommit,
        string? WorkspaceId = null,
        bool Chat = false,
        string? WorkspaceDefaultModel = null,
        bool WorkersFromWorkspaceDefault = false,
        bool FolderChanged = false,
        bool FromCheckout = false,
        JobOrigin? Origin = null,
        IReadOnlyList<string>? McpServers = null);

    /// <summary>Validates, prepares and starts the job before returning (tests and git sync rely on it).</summary>
    public async Task<JobState> CreateAsync(CreateJobRequest request, CancellationToken ct = default)
    {
        var validated = await ValidateAsync(request, ct).ConfigureAwait(false);
        var job = await PrepareAsync(validated, ct).ConfigureAwait(false);
        return await CreateFromAsync(job, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates the request (repoPath, baseRef, continuesFrom), writes job.accepted and returns the job while it is
    /// <see cref="JobStatus.Preparing"/>. The preparation (conversation, remote, issues, signals, routing) goes on in the
    /// background and then writes job.created and runs the job; when it fails the job ends with job.failed.
    /// </summary>
    public async Task<JobState> AcceptAsync(CreateJobRequest request, CancellationToken ct = default)
    {
        var validated = await ValidateAsync(request, ct).ConfigureAwait(false);
        var jobId = Guid.CreateVersion7().ToString("N");
        // The resolved repository and base stand in for the job until job.created carries them.
        var accepted = await store.AppendAsync(jobId, JobEventTypes.JobAccepted,
            new JobAccepted(request with
            {
                RepoPath = validated.RepoRoot,
                BaseRef = validated.BaseRef,
                // What was settled (inherited or not) stands in for the request until job.created carries it.
                WorkspaceId = validated.WorkspaceId,
                Chat = validated.Chat,
                Origin = validated.Origin,
            }),
            new EventScope(jobId, null), ct).ConfigureAwait(false);
        if (request.Deferrable == true && admission is not null)
            StartDeferred(jobId, validated, accepted.OccurredAt, alreadyDeferred: false);
        else
            host.StartPreparing(jobId, (token, shutdown) => PrepareAcceptedAsync(jobId, validated, token, shutdown));
        return JobProjection.Fold([accepted], DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Puts back in the wait a deferred job the last shutdown left waiting (its stream has no end). False when the job
    /// is not one, or when its request no longer validates (the job then ends with job.failed).
    /// </summary>
    public async Task<bool> ReadmitAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (admission is null || events.Count == 0 || events[0].Type != JobEventTypes.JobAccepted
            || !JobProjection.Fold(events, DateTimeOffset.UtcNow).Deferred || host.IsRunning(jobId))
            return false;
        try
        {
            var validated = await ValidateAsync(events[0].GetPayload<JobAccepted>().Request, ct).ConfigureAwait(false);
            StartDeferred(jobId, validated, events[0].OccurredAt, alreadyDeferred: true);
            return true;
        }
        catch (JobValidationException ex)
        {
            await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(ReasonOf(ex), [], null, null, FailureCategoryClassifier.Classify(ReasonOf(ex))),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
            return false;
        }
    }

    private static string ReasonOf(JobValidationException ex) =>
        string.Join("; ", ex.Errors.SelectMany(e => e.Value.Select(m => $"{e.Key}: {m}")));

    /// <summary>
    /// Waits for the admission as part of the running job, so a cancel reaches the wait. A shutdown during the wait
    /// writes nothing: the job is still deferred at the next start.
    /// </summary>
    private void StartDeferred(string jobId, ValidatedRequest validated, DateTimeOffset since, bool alreadyDeferred) =>
        host.StartPreparing(jobId, async (token, shutdown) =>
        {
            var scope = new EventScope(jobId, null);
            try
            {
                var reason = await admission!.WaitAsync(
                    jobId, validated.RepoRoot, validated.Given ?? [], since, () => host.Running,
                    why => alreadyDeferred
                        ? Task.CompletedTask
                        : store.AppendAsync(jobId, JobEventTypes.JobDeferred, new JobDeferred(why), scope, CancellationToken.None),
                    token).ConfigureAwait(false);
                var waited = (long)Math.Max(0, ((time ?? TimeProvider.System).GetUtcNow() - since).TotalSeconds);
                await store.AppendAsync(jobId, JobEventTypes.JobAdmitted, new JobAdmitted(reason, waited), scope,
                    CancellationToken.None).ConfigureAwait(false);
                // The repository moved on during the wait: the base is resolved again.
                // A continuation that kept its folder is validated as it came: a path would read as a change of folder.
                var again = validated.Previous is null || validated.FolderChanged
                    ? validated.Request with { RepoPath = validated.RepoRoot }
                    : validated.Request;
                validated = await ValidateAsync(again, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (!shutdown.IsCancellationRequested)
                    await store.AppendAsync(jobId, JobEventTypes.JobCancelled,
                        new JobCancelled("Cancelled while waiting for idle quota.", []), scope, CancellationToken.None)
                        .ConfigureAwait(false);
                return null;
            }
            catch (JobValidationException ex)
            {
                await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(ReasonOf(ex), [], null, null, FailureCategoryClassifier.Classify(ReasonOf(ex))), scope,
                    CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            return await PrepareAcceptedAsync(jobId, validated, token, shutdown).ConfigureAwait(false);
        });

    /// <summary>
    /// Prepares an accepted job and writes its job.created; null when the job ended instead (failed, cancelled or
    /// interrupted by the shutdown), with its terminal event written.
    /// </summary>
    private async Task<JobCreated?> PrepareAcceptedAsync(
        string jobId, ValidatedRequest validated, CancellationToken ct, CancellationToken shutdown)
    {
        string reason;
        try
        {
            var job = await PrepareAsync(validated, ct, jobId).ConfigureAwait(false);
            await store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null), CancellationToken.None)
                .ConfigureAwait(false);
            return job;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (shutdown.IsCancellationRequested)
                await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(PreparingInterruptedReason, [], null, null, FailureCategoryClassifier.Classify(PreparingInterruptedReason)),
                    new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
            else
                await store.AppendAsync(jobId, JobEventTypes.JobCancelled, new JobCancelled("Cancelled while preparing.", []),
                    new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (JobValidationException ex)
        {
            reason = string.Join("; ", ex.Errors.SelectMany(e => e.Value.Select(m => $"{e.Key}: {m}")));
        }
        catch (Exception ex)
        {
            reason = $"preparing failed: {ex.Message}";
        }
        await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(reason, [], null, null, FailureCategoryClassifier.Classify(reason)),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return null;
    }

    /// <summary>The checks that need no router, lead or network: the request, the continued job and the repository.</summary>
    private async Task<ValidatedRequest> ValidateAsync(CreateJobRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        void Error(string field, string message) => errors[field] = [message];

        if (string.IsNullOrWhiteSpace(request.Prompt))
            Error("prompt", "A prompt is required.");
        // The test command is optional: without one the job skips the final verification and ends "completed, unverified".

        var settings = options?.Value ?? new CapatazOptions();
        var planOnly = request.PlanOnly ?? false;
        if (planOnly && request.Question == true)
            Error("question", "A question cannot be plan-only.");

        // The MCP servers a turn asks for must exist in the catalog; null keeps the workspace defaults.
        if (request.McpServers is { } mcpServers)
        {
            foreach (var name in mcpServers)
            {
                if (string.IsNullOrWhiteSpace(name) || !settings.McpServers.ContainsKey(name.Trim()))
                    Error("mcpServers", $"MCP server '{name}' is not configured.");
            }
        }

        // A race runs the whole request on several model families at once: it only makes sense for a change that is
        // planned by nobody and has no model chosen.
        var race = request.Race;
        if (race is { } contestants)
        {
            var max = settings.Race.MaxContestants;
            if (contestants < 2 || contestants > max)
                Error("race", $"race must be between 2 and {max}.");
            else if (planOnly)
                Error("race", "A race cannot be plan-only.");
            else if (request.Question == true)
                Error("race", "A race cannot be a question.");
            else if (request.SkipPlan == false)
                Error("race", "A race does not plan: it cannot be combined with a plan.");
            else if (!string.IsNullOrWhiteSpace(request.Model))
                Error("race", "A race chooses its own models: it cannot be combined with a model.");
        }

        // A continuation starts from the integration branch of a finished job and inherits its repo, commands and workers.
        // A finished question, or a job that changed no file, has no integration branch: only its repo (and the base it
        // continued from) carries over. A job that failed or was cancelled has no delivery to build on: the continuation
        // starts from the base of that job. A continuation that names another folder, or asks for none, builds on nothing
        // of the previous folder: it only needs the previous delivery to be settled.
        JobState? previous = null;
        string? unfinishedCommit = null;
        var switching = false;
        var detaching = false;
        if (!string.IsNullOrWhiteSpace(request.ContinuesFrom))
        {
            var id = request.ContinuesFrom.Trim();
            previous = await GetAsync(id, ct).ConfigureAwait(false);
            if (previous is not null)
            {
                detaching = request.DetachRepo == true;
                switching = !detaching && await ChangesFolderAsync(previous, request.RepoPath, ct).ConfigureAwait(false);
            }
            if (previous is null)
                Error("continuesFrom", $"No job with id '{id}'.");
            else if (previous.Status is not (JobStatus.Completed or JobStatus.Planned or JobStatus.Failed or JobStatus.Cancelled))
                Error("continuesFrom", $"Job '{id}' has not finished, so it cannot be continued.");
            else if (detaching || switching)
            {
                if (detaching && !string.IsNullOrWhiteSpace(request.RepoPath))
                    Error("repoPath", "repoPath cannot be combined with detachRepo.");
                else if (await HasPendingDeliveryAsync(previous, ct).ConfigureAwait(false))
                    Error("repoPath", "Esta sessão tem uma entrega que ainda não foi integrada. Faça o merge ou descarte antes de trocar a pasta.");
            }
            else if (!string.IsNullOrWhiteSpace(previous.RepoPath) && !Directory.Exists(previous.RepoPath))
                Error("continuesFrom", $"The repository of job '{id}' no longer exists: '{previous.RepoPath}'.");
            else if (!DidNotComplete(previous) && !ChangedNoFile(previous)
                && (previous.IntegrationBranch is null || previous.IntegrationCommit is null))
                Error("continuesFrom", $"Job '{id}' has no integration branch to continue from.");
            else if (CarriedBranch(previous) is { } carried
                && !await worktrees.BranchExistsAsync(previous.RepoPath, carried, ct).ConfigureAwait(false))
                Error("continuesFrom", $"The integration branch of job '{id}' no longer exists.");
            else if (DidNotComplete(previous) && !string.IsNullOrWhiteSpace(previous.RepoPath)
                && (unfinishedCommit = await worktrees.ResolveCommitAsync(
                    previous.RepoPath, string.IsNullOrWhiteSpace(previous.BaseCommit) ? BaseRefOf(previous) : previous.BaseCommit, ct)
                    .ConfigureAwait(false)) is null)
                Error("continuesFrom", $"The base of job '{id}' no longer resolves to a commit in '{previous.RepoPath}'.");
            if (errors.ContainsKey("continuesFrom"))
                (previous, switching, detaching) = (null, false, false);
        }
        else if (request.DetachRepo == true)
        {
            // A new session that asks for no folder: the repository of its workspace is not filled in.
            detaching = true;
            if (!string.IsNullOrWhiteSpace(request.RepoPath))
                Error("repoPath", "repoPath cannot be combined with detachRepo.");
        }

        // The workspace of the request, or the one the thread belongs to now. A workspace that was inherited and no
        // longer exists is ignored; one that the request named must exist.
        var explicitWorkspace = !string.IsNullOrWhiteSpace(request.WorkspaceId);
        string? workspaceId = explicitWorkspace
            ? request.WorkspaceId!.Trim()
            : previous is not null ? await InheritedWorkspaceIdAsync(previous, ct).ConfigureAwait(false) : null;
        Workspaces.WorkspaceDetail? workspaceDetail = null;
        if (workspaceId is not null && _workspaces is not null)
        {
            workspaceDetail = await _workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
            if (workspaceDetail is null)
            {
                if (explicitWorkspace)
                    Error("workspaceId", $"Workspace '{workspaceId}' not found.");
                else
                    workspaceId = null;
            }
        }

        // Workers named by the request, or inherited from the continued job, or the default of the workspace. A routed
        // choice is never inherited: the continuation is routed again. A race picks its own contestants.
        IReadOnlyList<string>? given = request.AllowedWorkers is { Count: > 0 } requested ? requested
            : previous is not null && !ChangedNoFile(previous) && previous.Decision?.AutoWorkers != true
                && previous.AllowedWorkers is { Count: > 0 } inherited ? inherited
            : null;
        var workersFromWorkspaceDefault = false;
        if (given is null && race is null && workspaceDetail?.Workspace.DefaultWorker is { Length: > 0 } defaultWorker)
        {
            given = [defaultWorker];
            workersFromWorkspaceDefault = true;
        }
        List<string> allowed = given is null ? [] : ResolveWorkers(given, Error);

        // A continuation keeps the kind of its thread: a code thread in a chat workspace stays code.
        var isChat = request.Chat
            ?? (previous is not null
                ? previous.Chat
                : workspaceDetail is not null
                    && string.Equals(workspaceDetail.Workspace.DefaultMode, Workspaces.WorkspaceModes.Chat, StringComparison.OrdinalIgnoreCase));

        if (detaching && !isChat)
            Error("detachRepo", "Só uma conversa pode ficar sem pasta: detachRepo exige chat.");

        string? repoRoot = null;
        string? baseCommit = null;
        var fromCheckout = false;
        var baseRef = string.IsNullOrWhiteSpace(request.BaseRef) ? "HEAD" : request.BaseRef.Trim();
        // The job whose folder and base carry over: none when the continuation changes the folder.
        var carriedOver = switching || detaching ? null : previous;
        var repoPath = switching ? request.RepoPath : detaching ? null : previous?.RepoPath ?? request.RepoPath;
        // Only a new session takes the folder of its workspace: one that runs without a folder goes on without it.
        if (isChat && !detaching && previous is null && string.IsNullOrWhiteSpace(repoPath) && workspaceDetail?.Workspace.RepoPath is not null)
            repoPath = workspaceDetail.Workspace.RepoPath;
        if (isChat && !switching && request.BaseRef is null && workspaceDetail?.Workspace.DefaultBaseRef is not null)
            baseRef = workspaceDetail.Workspace.DefaultBaseRef;
        if (errors.ContainsKey("repoPath") || errors.ContainsKey("detachRepo"))
        {
            // The change of folder was rejected above; resolving the folder would only replace the message.
        }
        else if (detaching)
        {
            repoRoot = "";
            baseRef = "";
            baseCommit = "";
        }
        else if (carriedOver is not null && DidNotComplete(carriedOver) && !string.IsNullOrWhiteSpace(carriedOver.RepoPath))
        {
            // Never the integration branch of the job itself: what it left is not a delivery.
            repoRoot = carriedOver.RepoPath;
            baseRef = BaseRefOf(carriedOver);
            baseCommit = unfinishedCommit;
        }
        else if (carriedOver is not null && !DidNotComplete(carriedOver) && !ChangedNoFile(carriedOver))
        {
            repoRoot = carriedOver.RepoPath;
            baseRef = carriedOver.IntegrationBranch!;
            baseCommit = carriedOver.IntegrationCommit!;
        }
        else if (carriedOver is { ContinuesFrom: not null } && carriedOver.BaseRef != "HEAD")
        {
            // A question (or a job without changes) that continued another job: the next job starts where it started.
            // A session without a folder stays without one, and only a chat can run there.
            if (!isChat && string.IsNullOrWhiteSpace(carriedOver.RepoPath))
                Error("repoPath", "repoPath is required.");
            repoRoot = carriedOver.RepoPath;
            baseRef = carriedOver.BaseRef;
            baseCommit = carriedOver.BaseCommit;
        }
        else if (previous is null && !string.IsNullOrWhiteSpace(request.ContinuesFrom))
        {
            // The continuation was rejected above; there is nothing more to validate.
        }
        else if (isChat && string.IsNullOrWhiteSpace(repoPath))
        {
            repoRoot = "";
            baseRef = "";
            baseCommit = "";
        }
        else if (string.IsNullOrWhiteSpace(repoPath))
            Error("repoPath", "repoPath is required.");
        else if (!Path.IsPathFullyQualified(repoPath))
            Error("repoPath", "repoPath must be an absolute path.");
        else
        {
            repoRoot = await worktrees.GetRepositoryRootAsync(repoPath, ct).ConfigureAwait(false);
            if (repoRoot is null)
                Error("repoPath", $"'{repoPath}' is not a git repository.");
            else
            {
                baseCommit = await worktrees.ResolveCommitAsync(repoRoot, baseRef, ct).ConfigureAwait(false);
                if (baseCommit is null)
                    Error("baseRef", $"'{baseRef}' does not resolve to a commit in {repoRoot}.");
                fromCheckout = baseRef == "HEAD";
            }
        }

        if (errors.Count > 0)
            throw new JobValidationException(errors);

        // Inherit origin from parent job for continuations if not explicitly provided.
        // A request without origin is persisted as channel "api".
        var origin = request.Origin ?? previous?.Origin ?? new JobOrigin("api");

        return new ValidatedRequest(request, settings, planOnly, race, previous, given, allowed, repoRoot!, baseRef, baseCommit!, workspaceId, isChat,
            workspaceDetail?.Workspace.DefaultModel, workersFromWorkspaceDefault, switching || detaching, fromCheckout, origin,
            request.McpServers ?? workspaceDetail?.Workspace.McpServers);
    }

    /// <summary>
    /// Everything that may be slow before a job can start: the conversation, the remote, the cited issues and the
    /// signals (read at the same time), then the routing. Throws <see cref="JobValidationException"/> when the request
    /// cannot be carried out after all.
    /// </summary>
    private async Task<JobCreated> PrepareAsync(ValidatedRequest validated, CancellationToken ct, string? jobId = null)
    {
        var errors = new Dictionary<string, string[]>();
        void Error(string field, string message) => errors[field] = [message];

        var request = validated.Request;
        var settings = validated.Settings;
        var planOnly = validated.PlanOnly;
        var race = validated.Race;
        var racing = race is not null;
        var previous = validated.Previous;
        // The commands and the cited issues belong to the folder: after a change of folder they are not inherited.
        var sameFolder = validated.FolderChanged ? null : previous;
        var given = validated.Given;
        var allowed = validated.Allowed.ToList();
        var repoRoot = validated.RepoRoot;
        var baseRef = validated.BaseRef;
        var baseCommit = validated.BaseCommit;
        var chat = validated.Chat;

        // Pull and push are done by the server itself: no router, lead or worker. Like a question, such a job leaves
        // nothing to build on; the commands are kept to verify what gets pushed.
        if (!chat && settings.GitSync && !planOnly && request.Question != true
            && GitSyncRequest.Parse(request.Prompt) is { } sync)
        {
            var head = await worktrees.ResolveCommitAsync(repoRoot, "HEAD", ct).ConfigureAwait(false);
            return new JobCreated(
                repoRoot,
                request.Prompt!,
                string.IsNullOrWhiteSpace(request.TestCommand) ? sameFolder?.TestCommand : request.TestCommand.Trim(),
                string.IsNullOrWhiteSpace(request.BuildCommand) ? sameFolder?.BuildCommand : request.BuildCommand.Trim(),
                allowed.Count > 0 ? allowed : DefaultWorkers,
                "HEAD",
                head ?? baseCommit,
                PlanOnly: false,
                SkipPlan: true,
                ContinuesFrom: previous?.Id,
                Question: true,
                GitSync: sync.Operation,
                McpServers: request.McpServers,
                Origin: validated.Origin);
        }

        // The rule advisor costs no call. In shadow it is only recorded; in hybrid it decides high-confidence prompts; when on, it takes the router's place.
        // "bandit" decides question and plan as hybrid does, and then the bandit picks worker and model.
        var advisorMode = settings.Router.Advisor?.Trim();
        var advisorOn = string.Equals(advisorMode, AdvisorOn, StringComparison.OrdinalIgnoreCase);
        var advisorBandit = string.Equals(advisorMode, AdvisorBandit, StringComparison.OrdinalIgnoreCase);
        var advisorHybrid = advisorBandit || string.Equals(advisorMode, AdvisorHybrid, StringComparison.OrdinalIgnoreCase);
        var advising = !chat && !planOnly && !racing
            && (advisorOn || advisorHybrid || string.Equals(advisorMode, AdvisorShadow, StringComparison.OrdinalIgnoreCase));

        // The issues the request cites (or, for a follow-up that cites none, the previous request): not every worker can
        // reach GitHub.
        var cited = IssueReader.References(request.Prompt);
        if (cited.Count == 0)
            cited = IssueReader.References(sameFolder?.Prompt);

        // What the earlier jobs of the thread said (the router reads it, and the job records whether it had to be cut),
        // whether the remote is ahead (only a warning recorded on the job), the cited issues and the signals of the
        // advice: none depends on another, so they are read at the same time.
        var conversationTask = ConversationBuilder.BuildAsync(store, previous?.Id, settings.ContextMaxChars, ct);
        var behindTask = chat || remote is null ? Task.FromResult<RemoteBehind?>(null) : remote.CheckAsync(repoRoot, ct);
        var issuesTask = chat || issueReader is null ? Task.FromResult<string?>(null) : issueReader.ReadAsync(repoRoot, cited, ct);
        var signalsTask = !chat && (advising || settings.Router.WorkerByRules || settings.Duel.Enabled) ? ReadSignalsAsync(repoRoot, ct) : Task.FromResult(RouteSignals.Empty);
        await Task.WhenAll(conversationTask, behindTask, issuesTask, signalsTask).ConfigureAwait(false);
        var conversation = await conversationTask.ConfigureAwait(false);
        var behind = await behindTask.ConfigureAwait(false);
        var issues = await issuesTask.ConfigureAwait(false);
        var read = await signalsTask.ConfigureAwait(false);

        // How big the first prompt is: a worker whose context window cannot hold it is not offered, unless the request
        // named the workers.
        var promptTokens = TokenEstimator.ForJob(
            request.Prompt!, conversation?.Text, issues, chat || request.Question == true ? settings.Lead.RepoMapMaxChars : 0,
            settings.ContextRouting);
        int? routingTokens = given is null ? promptTokens : null;

        // Quotas, budget and health are read once for every worker the job may consider; each use narrows that reading.
        var forceClaude = request.ForceClaude ?? false;
        IReadOnlyList<string> considered = [.. catalog.All.Select(e => e.Name).Concat(allowed).Concat(FallbackWorkers)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        var everyone = new Lazy<Task<Eligibility>>(() => catalog.EligibleAsync(considered, forceClaude, ct));
        Task<Eligibility> Eligible(IReadOnlyList<string> names, int? tokens) => NarrowAsync(everyone, names, tokens, settings);
        // A worker the request named stays a choice even without quota.
        Task<Eligibility> Named(IReadOnlyList<string> names, int? tokens) => NarrowAsync(everyone, names, tokens, settings, named: true);
        // Null when the eligibility cannot be read: the job then goes on as if every worker could be used.
        async Task<Eligibility?> TryEligible(IEnumerable<WorkerEntry> entries, int? tokens)
        {
            try
            {
                return await Eligible([.. entries.Select(e => e.Name)], tokens).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }

        // The contestants: one worker per model family, the cheapest families first. Only workers named by the request
        // limit the pool (a continuation does not inherit them). No router, advisor or bandit has a say.
        if (race is { } size)
        {
            var (eligible, _) = await (request.AllowedWorkers is { Count: > 0 }
                ? Named(allowed, promptTokens)
                : Eligible([.. catalog.All.Select(e => e.Name)], promptTokens)).ConfigureAwait(false);
            var picks = RaceRoster.Pick(eligible, size);
            if (picks is null)
            {
                var listed = eligible.Count == 0 ? "nenhum" : string.Join(", ", eligible.Select(e => e.Name));
                Error("race", $"--race {size} precisa de {size} workers de famílias diferentes; elegíveis: {listed}.");
                throw new JobValidationException(errors);
            }
            allowed = [.. picks.Select(e => e.Name)];
        }

        // Carrying out an earlier plan has several steps: unless the request says otherwise, the lead splits it. A request
        // that names only direct workers cannot be planned.
        var executesPlan = !chat && !planOnly && !racing && request.SkipPlan is null && request.Question != true && previous is not null
            && (given is null || allowed.Any(name => !catalog.Get(name).Direct))
            && PlanExecutionRequest.Matches(request.Prompt!, previous.Prompt, previous.Answer);
        var askedSkipPlan = executesPlan ? false : request.SkipPlan;

        // When Capataz chooses the worker and quota leaves it nobody, the job ends here, before any call is paid for. A
        // direct worker (`claude`) is never part of a plan, so it does not count when the request asks for one.
        IReadOnlyList<WorkerEntry> offered = forceClaude
            ? [.. catalog.All.Where(e => askedSkipPlan != false || !e.Direct)]
            : First(catalog.All.Where(e => askedSkipPlan != false || !e.Direct));
        var available = given is null && !racing ? await TryEligible(offered, null).ConfigureAwait(false) : null;
        if (!planOnly && OutOfQuota(available))
            throw await NoQuotaAsync(available!.Excluded, read, repoRoot, ct).ConfigureAwait(false);
        bool Exhausted(string name) => available?.Excluded.Any(x => x.Reason == WorkerExclusions.QuotaExhausted
            && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) == true;

        // The plan-skip signals of a change whose plan nobody asked for: recorded on the decision either way, used to
        // skip the plan only with Lead:PlanSkipSignals on.
        var planSignals = !chat && !racing && !planOnly && request.Question != true && askedSkipPlan is null
            ? await PlanSignalsAsync(request.Prompt!, repoRoot, settings.Lead, ct).ConfigureAwait(false)
            : null;
        var cheapSkipSignals = settings.Lead.PlanSkipSignals
            && PlanHeuristic.IsSimple(request.Prompt!, !string.IsNullOrWhiteSpace(conversation?.Text))
                ? planSignals
                : null;
        var previousWorker = PreviousWorkerOf(previous);
        var now = (time ?? TimeProvider.System).GetUtcNow();
        Task<(AdvisorSuggestion Suggestion, IReadOnlyList<WorkerEntry> Usable)> Advise(
            IReadOnlyList<string> names, bool autoWorkers) =>
            SuggestAsync(
                new AdvisorInput(request.Prompt!, conversation?.Text, [], read, previousWorker, At: now, Price: settings.Dsh.Price,
                    PreferIdle: settings.Router.PreferIdleSubscription, PlanSkipSignals: settings.Lead.PlanSkipSignals,
                    Router: settings.Router),
                names, autoWorkers, settings.Router.EffectiveWarnAtPercent, routingTokens, Eligible, ct);

        // Recorded over every worker, even when the request names some: it is compared with what was chosen.
        var advice = advising
            ? (await Advise([.. catalog.All.Select(e => e.Name)], autoWorkers: true).ConfigureAwait(false)).Suggestion
            : null;
        // A routed change to a cheap worker always gets a plan, so the advice says the same: otherwise it would
        // diverge from the router on every such job. A request that skips the plan keeps the advice as it is.
        if (advice is { Exit: "direct", Worker.Length: > 0 } && askedSkipPlan != true
            && ClaudeRouter.WithPlanForCheapWorker(
                new RouteDecision(false, advice.Worker, null, null, false, RouteReasons.Advisor, RouteReasons.Advisor, true),
                settings.Router, catalog.Get(advice.Worker), skipSignals: cheapSkipSignals).Plan)
            advice = advice with { Exit = "plan" };

        // The router only fills what the request left empty; it has nothing to do for a plan-only job.
        RouteDecision? route = null;
        if (!chat && router is not null && settings.Router.Enabled && !planOnly && !racing
            && (request.Question is null || askedSkipPlan is null || request.AllowedWorkers is not { Count: > 0 }))
        {
            // Workers named by the request are never dropped for their quota or window; the others are, without quota or
            // when the prompt is too big.
            IReadOnlyList<string> candidates = given is not null ? allowed
                : [.. ContextFit.Filter([.. offered.Where(e => !Exhausted(e.Name))], routingTokens, settings.ContextRouting)
                    .Fit.Select(e => e.Name)];
            if (advisorOn)
            {
                var (suggestion, usable) = await Advise(candidates, autoWorkers: given is null).ConfigureAwait(false);
                route = AdvisedRoute(suggestion, usable, candidates, given is null, settings.Router, cheapSkipSignals);
            }
            else
            {
                // The router model only classifies when the worker is chosen by rule (Router:WorkerByRules).
                (AdvisorSuggestion Suggestion, IReadOnlyList<WorkerEntry> Usable)? advised =
                    advisorHybrid || settings.Router.WorkerByRules
                        ? await Advise(candidates, autoWorkers: given is null).ConfigureAwait(false)
                        : null;
                if (advisorHybrid && advised is { } a
                    && string.Equals(a.Suggestion.Confidence, "high", StringComparison.OrdinalIgnoreCase) && a.Suggestion.Worker.Length > 0)
                    route = AdvisedRoute(a.Suggestion, a.Usable, candidates, given is null, settings.Router, cheapSkipSignals);
                else
                    route = await router.DecideAsync(new RouteRequest(
                        request.Prompt!, repoRoot, candidates, forceClaude, previous?.Prompt,
                        AutoWorkers: given is null, Conversation: conversation?.Text, PreviousWorker: previousWorker,
                        RuleWorker: settings.Router.WorkerByRules && advised?.Suggestion.Worker is { Length: > 0 } w ? w : null,
                        SkipSignals: cheapSkipSignals, JobId: jobId),
                        ct).ConfigureAwait(false);
            }
            // The router only names its candidates; should it name a spent worker, a usable one takes the job.
            if (given is null && Exhausted(route.Worker) && available!.Eligible is [var first, ..])
                route = route with { Worker = first.Name, Model = null, Effort = null };
            // Routers answer "question" when in doubt; a plain order to change must not end read-only with nothing done.
            if (route.Question && request.Question is null && ChangeOrder.IsClear(request.Prompt))
                route = ClaudeRouter.WithPlanForCheapWorker(
                    route with { Question = false }, settings.Router, catalog.Get(route.Worker), Random.Shared, cheapSkipSignals);
        }

        // A question only reads the repository: it never plans, verifies or escalates. Asking for a plan means a change.
        var question = chat || (!racing && (request.Question ?? (askedSkipPlan != false && route?.Question == true)));

        // Without a router, the classifier skips planning for small single-action requests (and then also retries them
        // through the lead if they fail). A plan-only job exists to produce a plan, so it is never skipped.
        var autoSkipped = route is null
            && !racing
            && !question
            && askedSkipPlan is null
            && !planOnly
            && (options?.Value.Lead.AutoSkipPlan ?? false)
            && PlanHeuristic.ShouldSkipPlan(request.Prompt!, out _)
            // With the plan-skip signals on, the repository must also be known and the request add no dependency.
            && (!settings.Lead.PlanSkipSignals || planSignals is { AllowSkip: true });
        // A direct worker chosen by the router always runs directly.
        // A race has one subtask per contestant and no plan; a loser is not retried through the lead.
        var skipPlan = racing || question
            || (askedSkipPlan
                ?? (route is null ? autoSkipped : !route.Plan || (given is null && catalog.Get(route.Worker).Direct)));
        // A routed change that runs directly is retried through the lead if it fails.
        var escalateOnFailure = !racing && !question && (request.EscalateOnFailure
            ?? (route is null ? autoSkipped : skipPlan && (given is null || request.SkipPlan is null)));

        if (given is null && !racing)
        {
            // The default workers that cannot be used now or cannot hold the prompt are left out.
            var defaults = await TryEligible(DefaultWorkers.Select(catalog.Get), skipPlan ? null : routingTokens).ConfigureAwait(false);
            IReadOnlyList<string> chosen;
            // A chat with MCP servers goes to the first worker that may use all of them. Without one it goes on as usual,
            // and the job records which servers were left out.
            List<McpServerConfig> servers = chat
                ? [.. (validated.McpServers ?? []).Select(n => settings.McpServers.GetValueOrDefault(n.Trim())).OfType<McpServerConfig>()]
                : [];
            if (servers.Count > 0
                && await TryEligible(catalog.All.Where(e => e.AnswersInPlace && servers.All(s => McpAccess.CanUse(e.Mcp, s.Trusted))), null)
                    .ConfigureAwait(false) is { Eligible: [var withMcp, ..] })
                chosen = [withMcp.Name];
            // A chat without a repository can only be answered in place: the first worker that may do so.
            else if (chat && string.IsNullOrWhiteSpace(repoRoot)
                && await TryEligible(catalog.All.Where(e => e.AnswersInPlace), null).ConfigureAwait(false) is { Eligible: [var inPlace, ..] })
                chosen = [inPlace.Name];
            else if (skipPlan)
                // Without a router, the first default that can be used; a direct worker only when the others have no quota.
                chosen = [route?.Worker ?? defaults?.Eligible.FirstOrDefault()?.Name
                    ?? (OutOfQuota(defaults) ? available?.Eligible.FirstOrDefault()?.Name : null) ?? DefaultWorkers[0]];
            else if (defaults is { Eligible.Count: > 0 })
                chosen = [.. defaults.Eligible.Select(e => e.Name)];
            else if (!planOnly && OutOfQuota(defaults))
                throw await NoQuotaAsync(defaults!.Excluded, read, repoRoot, ct).ConfigureAwait(false);
            else
                chosen = FitNames(DefaultWorkers, routingTokens, settings);
            allowed = ResolveWorkers(chosen, Error);
            if (errors.Count > 0)
                throw new JobValidationException(errors);
        }

        var model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();
        // Chat, or the default worker of the workspace: what the workspace chose as its model is inherited unless the
        // request named one.
        if (model is null && validated.WorkspaceDefaultModel is { Length: > 0 } inheritedModel
            && (chat || validated.WorkersFromWorkspaceDefault))
            model = inheritedModel.Trim();
        var effort = string.IsNullOrWhiteSpace(request.Effort) ? null : request.Effort.Trim();
        RouteDecision? decision = null;
        if (route is not null)
        {
            // A direct job runs on its first worker; the routed model and effort belong only to the routed one.
            var worker = skipPlan ? allowed[0] : route.Worker;
            var same = string.Equals(worker, route.Worker, StringComparison.OrdinalIgnoreCase);
            decision = route with
            {
                Question = question,
                Worker = worker,
                Model = model ?? (same ? route.Model : null),
                Effort = effort ?? (same ? route.Effort : null),
                Plan = !skipPlan,
                AutoWorkers = given is null,
                Exit = ClaudeRouter.ExitOf(question, !skipPlan),
                // A draw only counts when it is what decided between the lead and the direct run.
                PlanTrial = route.PlanTrial is { } trial && askedSkipPlan is null && !question
                    && (trial.Arm == PlanTrial.Direct) == skipPlan ? trial : null,
                PlanSignals = question ? null : planSignals,
            };
        }
        else if (chat)
        {
            // A chat job has no routing: it runs on the first allowed worker with whatever model/effort was named.
            decision = new RouteDecision(true, allowed[0], model, effort, false, ExplicitRequestReason, RuleRouter.Source,
                AutoWorkers: false, Exit: ClaudeRouter.ExitOf(true, false));
        }
        else if (!racing && (model is not null || effort is not null))
        {
            // The decision is what carries model and effort to the worker.
            decision = new RouteDecision(question, allowed[0], model, effort, !skipPlan, ExplicitRequestReason, RuleRouter.Source,
                AutoWorkers: false, Exit: ClaudeRouter.ExitOf(question, !skipPlan), PlanSignals: question ? null : planSignals);
        }

        // Every advising mode records what the bandit would pick; only "bandit" uses it, and only when Capataz chose
        // the workers. A model named by the request is never replaced.
        if (advising && decision is not null)
        {
            var apply = advisorBandit && decision.AutoWorkers && model is null && !forceClaude
                && !catalog.Get(decision.Worker).Direct;
            decision = await WithBanditAsync(
                decision, given is null ? DefaultWorkers : allowed, read, repoRoot,
                request.Prompt!, apply, routingTokens, given is null ? Eligible : Named, ct).ConfigureAwait(false);
            // A direct job runs on its only allowed worker.
            if (skipPlan && decision.Bandit is { Applied: true })
                allowed = [decision.Worker];
        }

        // Who was left out of the automatic choice, and why.
        if (!chat && decision is not null && given is null
            && await TryEligible(catalog.All, routingTokens).ConfigureAwait(false) is { } choice
            && await DescribeAsync(choice.Excluded, read, repoRoot, ct).ConfigureAwait(false) is { Count: > 0 } left)
            decision = decision with { Excluded = left };

        // Duel mode: a plain change that would run on one worker, while a subscription of another family has idle quota,
        // becomes (with the chance of Duel.Rate) a two-way race. Nothing named by the request is overridden.
        var duel = false;
        if (settings.Duel.Enabled && !racing && !planOnly && !question && skipPlan && given is null && model is null
            && effort is null && previous is null && !forceClaude && allowed.Count == 1)
        {
            var (candidates, _) = await Eligible([.. catalog.All.Select(e => e.Name)], promptTokens).ConfigureAwait(false);
            if (DuelPlanner.Pick(settings.Duel, candidates, catalog.Get(allowed[0]), read.Quotas, Random.Shared.NextDouble()) is { } pair)
            {
                (race, duel, decision, escalateOnFailure) = (2, true, null, false);
                allowed = [.. pair.Select(e => e.Name)];
            }
        }

        var testCommand = string.IsNullOrWhiteSpace(request.TestCommand) ? sameFolder?.TestCommand : request.TestCommand.Trim();
        var buildCommand = string.IsNullOrWhiteSpace(request.BuildCommand) ? sameFolder?.BuildCommand : request.BuildCommand.Trim();
        // A thread that started with a question has no commands to inherit: a change in it takes the project's.
        if (!question && previous is not null && projects is not null && (testCommand is null || buildCommand is null))
        {
            var (test, build, _) = await projects.ResolveCommandsAsync(repoRoot, ct).ConfigureAwait(false);
            testCommand ??= test;
            buildCommand ??= build;
        }

        // A bug fix must come with a test that fails on the base commit; the check never fails the job.
        var reproTest = !planOnly && !question && testCommand is not null
            && (request.ReproTest
                ?? (string.Equals(settings.Repro.Mode?.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
                    && BugFixDetector.IsBugFix(request.Prompt!, issues)));

        // Taken here and not at validation: a question reads the folder itself, and a deferred job sees the folder as it
        // is when it starts.
        if (request.IncludeUncommitted == true && validated.FromCheckout && !question
            && await WorkingSnapshot.CreateIfDirtyAsync(new GitClient(), repoRoot, ct).ConfigureAwait(false) is { } snapshot)
            baseCommit = snapshot;

        var scout = ResolveScout(request.Scout, settings.Scout.Enabled, race, question);

        // Lead:Explorer: a planned job draws whether a read-only explorer runs before its lead (recorded with its propensity).
        var explorerTrial = ExplorerTrial.Draw(settings.Lead, !skipPlan && !question && race is null, Random.Shared);

        return new JobCreated(
            repoRoot,
            request.Prompt!,
            question ? null : testCommand,
            question ? null : buildCommand,
            allowed,
            baseRef,
            baseCommit,
            planOnly,
            forceClaude,
            skipPlan,
            escalateOnFailure,
            ContinuesFrom: previous?.Id,
            Question: question,
            Decision: decision,
            ContextCut: conversation?.Cut ?? false,
            Behind: behind,
            Issues: issues,
            Advice: advice,
            Review: request.Review == true,
            Race: race,
            PromptTokens: promptTokens,
            ReproTest: reproTest,
            Scout: scout,
            Paired: request.Paired,
            Duel: duel,
            ExplorerTrial: explorerTrial,
            ExecutesPlan: executesPlan && !skipPlan,
            WorkspaceId: validated.WorkspaceId,
            Chat: chat,
            McpServers: request.McpServers,
            Origin: validated.Origin);
    }

    /// <summary>
    /// The plan-skip signals of <paramref name="prompt"/> in <paramref name="repoRoot"/>; the repository counts as unknown
    /// when its approved jobs cannot be read.
    /// </summary>
    private async Task<PlanSignals> PlanSignalsAsync(string prompt, string repoRoot, LeadOptions lead, CancellationToken ct)
    {
        var approved = 0;
        if (approvedJobs is not null)
        {
            try
            {
                approved = await approvedJobs.CountAsync(repoRoot, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                approved = 0;
            }
        }
        return PlanHeuristic.Signals(prompt, approved, lead.KnownProjectMinJobs);
    }

    /// <summary>
    /// Whether the job runs a scout before its subtasks: the request wins over the option, and a race or a question
    /// never has one.
    /// </summary>
    public static bool ResolveScout(bool? requested, bool enabledByDefault, int? race, bool question) =>
        !(race is > 1) && !question && (requested ?? enabledByDefault);

    /// <summary>
    /// The eligibility of <paramref name="names"/> taken from one reading over every considered worker, as
    /// <see cref="IWorkerCatalog.EligibleAsync"/> would give it for these names alone: when none is left, the limited
    /// ones stay (one without quota only when the request <paramref name="named"/> it); then the workers whose window
    /// cannot hold <paramref name="promptTokens"/> are dropped.
    /// </summary>
    private async Task<Eligibility> NarrowAsync(
        Lazy<Task<Eligibility>> everyone, IReadOnlyList<string> names, int? promptTokens, CapatazOptions settings,
        bool named = false)
    {
        var all = await everyone.Value.ConfigureAwait(false);
        var eligible = new List<WorkerEntry>();
        var limited = new List<WorkerEntry>();
        var excluded = new List<WorkerExclusion>();
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (all.Eligible.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) is { } entry)
                eligible.Add(entry);
            else if (all.Excluded.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) is { } exclusion)
            {
                excluded.Add(exclusion);
                if (IsLimit(exclusion.Reason))
                    limited.Add(catalog.Get(exclusion.Name));
            }
            else
                excluded.Add(new WorkerExclusion(name, WorkerExclusions.NotRegistered));
        }

        if (eligible.Count == 0 && limited.Count > 0)
        {
            // Nothing would be left: the limited ones stay, as the catalog does.
            excluded.RemoveAll(x => IsLimit(x.Reason));
            eligible = limited;
        }
        var (fit, tooSmall) = ContextFit.Filter(eligible, promptTokens, settings.ContextRouting);
        excluded.AddRange(tooSmall);
        return new Eligibility(fit, excluded);

        bool IsLimit(string reason) =>
            WorkerExclusions.CanComeBack(reason) || reason == WorkerExclusions.CircuitOpen
            || (named && reason == WorkerExclusions.QuotaExhausted);
    }

    /// <summary>Nobody can be used, and at least one worker is out because its quota is spent.</summary>
    private static bool OutOfQuota(Eligibility? eligibility) =>
        eligibility is { Eligible.Count: 0 } && eligibility.Excluded.Any(x => x.Reason == WorkerExclusions.QuotaExhausted);

    /// <summary>
    /// The workers left out as the decision records them, with the usage and the reset of those out for their quota.
    /// Those that are not registered or are disabled were never a choice.
    /// </summary>
    private async Task<IReadOnlyList<ExcludedWorker>> DescribeAsync(
        IReadOnlyList<WorkerExclusion> excluded, RouteSignals read, string repoPath, CancellationToken ct)
    {
        var left = excluded.Where(x => x.Reason is not (WorkerExclusions.NotRegistered or WorkerExclusions.Disabled)).ToList();
        // The signals are only read beforehand for the advice.
        if (read.Quotas.Count == 0 && left.Any(x => WorkerExclusions.IsQuota(x.Reason)))
            read = await ReadSignalsAsync(repoPath, ct).ConfigureAwait(false);
        return [.. left.Select(x =>
        {
            var quota = !WorkerExclusions.IsQuota(x.Reason) ? null
                : MostUsed(x.Name) ?? (catalog.Get(x.Name).QuotaSource is { } source ? MostUsed(source) : null);
            return new ExcludedWorker(x.Name, x.Reason, quota?.UsedPercent, quota?.ResetsAt);
        })];

        QuotaSignal? MostUsed(string name) => read.Quotas
            .Where(q => string.Equals(q.Worker, name, StringComparison.OrdinalIgnoreCase)).MaxBy(q => q.UsedPercent);
    }

    /// <summary>The error of a job that no worker can take for lack of quota: who is out, why and until when.</summary>
    private async Task<JobValidationException> NoQuotaAsync(
        IReadOnlyList<WorkerExclusion> excluded, RouteSignals read, string repoPath, CancellationToken ct)
    {
        var clock = time ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        string At(DateTimeOffset at) =>
            TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);

        var left = await DescribeAsync(excluded, read, repoPath, ct).ConfigureAwait(false);
        var listed = left.Select(w =>
        {
            string?[] details =
            [
                w.UsedPercent is { } used ? string.Create(CultureInfo.InvariantCulture, $"{used:0.#}% usado") : null,
                w.ResetsAt is { } at && at > now ? $"renova em {At(at)}" : null,
            ];
            var known = string.Join(", ", details.Where(d => d is not null));
            return $"{w.Worker}: {ReasonText(w.Reason)}{(known.Length > 0 ? $" ({known})" : "")}";
        });
        var next = left.Where(w => w.ResetsAt > now).Min(w => w.ResetsAt);
        var message = $"Nenhum worker com cota disponível para este job. {string.Join("; ", listed)}."
            + (next is { } reset ? $" Próxima renovação: {At(reset)}." : "");
        return new JobValidationException(new Dictionary<string, string[]> { ["workers"] = [message] });
    }

    private static string ReasonText(string reason) => reason switch
    {
        WorkerExclusions.QuotaExhausted => "cota esgotada",
        WorkerExclusions.Quota => "cota perto do limite",
        WorkerExclusions.QuotaUnknown => "cota desconhecida",
        WorkerExclusions.Budget => "orçamento esgotado",
        WorkerExclusions.CircuitOpen => "em pausa após falhas",
        WorkerExclusions.ContextTooSmall => "contexto pequeno demais para o pedido",
        WorkerExclusions.NoBalance => "conta sem saldo",
        WorkerExclusions.NoExecutable => "executável não encontrado",
        _ => reason,
    };

    /// <summary>
    /// The names of <paramref name="names"/> whose context window holds the prompt. Never empty when
    /// <paramref name="names"/> is not: with none that fits, the one with the largest window stays.
    /// </summary>
    private IReadOnlyList<string> FitNames(IReadOnlyList<string> names, int? promptTokens, CapatazOptions settings) =>
        [.. ContextFit.Filter([.. names.Select(catalog.Get)], promptTokens, settings.ContextRouting).Fit.Select(e => e.Name)];

    /// <summary>
    /// <paramref name="decision"/> with the bandit's trace and, when <paramref name="apply"/>, with the worker and model
    /// of its arm. A failure of the bandit never stops the job: the decision stays as it was.
    /// </summary>
    private async Task<RouteDecision> WithBanditAsync(
        RouteDecision decision, IReadOnlyList<string> names, RouteSignals read, string repoPath, string prompt,
        bool apply, int? promptTokens, Func<IReadOnlyList<string>, int?, Task<Eligibility>> eligibility, CancellationToken ct)
    {
        if (bandit is null)
            return decision;
        try
        {
            var (eligible, _) = await eligibility(names, promptTokens).ConfigureAwait(false);
            var trace = await bandit.SuggestAsync(
                eligible, read, ArmStatistics.RepoKey(repoPath), decision.Question ? "question" : "change", prompt.Length,
                apply, Random.Shared, ct, prompt).ConfigureAwait(false);
            if (trace is null || !apply)
                return decision with { Bandit = trace };

            // Arm ids are lower case: the names come back as the catalog writes them.
            var (name, model) = ArmIds.Parse(trace.SuggestedArm);
            var entry = eligible.First(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            var same = string.Equals(entry.Name, decision.Worker, StringComparison.OrdinalIgnoreCase);
            return decision with
            {
                Worker = entry.Name,
                Model = entry.Models.FirstOrDefault(m => string.Equals(m, model, StringComparison.OrdinalIgnoreCase)),
                // Another worker keeps the effort only if it has it.
                Effort = same ? decision.Effort
                    : entry.Efforts.FirstOrDefault(e => string.Equals(e, decision.Effort, StringComparison.OrdinalIgnoreCase)),
                Bandit = trace,
            };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return decision;
        }
    }

    /// <summary>The signals only help the advice: failing to read them never stops the job.</summary>
    private async Task<RouteSignals> ReadSignalsAsync(string repoPath, CancellationToken ct)
    {
        if (signals is null)
            return RouteSignals.Empty;
        try
        {
            return await signals.GetAsync(repoPath, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return RouteSignals.Empty;
        }
    }

    /// <summary>
    /// The advice over the workers of <paramref name="names"/> that can be chosen, filtered as the router does: quota
    /// and budget only remove one when Capataz chose the workers. All of them when the eligibility cannot be read.
    /// </summary>
    private async Task<(AdvisorSuggestion Suggestion, IReadOnlyList<WorkerEntry> Usable)> SuggestAsync(
        AdvisorInput input, IReadOnlyList<string> names, bool autoWorkers, double warnAtPercent, int? promptTokens,
        Func<IReadOnlyList<string>, int?, Task<Eligibility>> eligibility, CancellationToken ct)
    {
        IReadOnlyList<WorkerEntry> usable;
        try
        {
            var (eligible, excluded) = await eligibility(names, promptTokens).ConfigureAwait(false);
            usable = autoWorkers
                ? eligible
                : names.Where(name => !excluded.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)
                        && WorkerExclusions.CannotRun(x.Reason)))
                    .Select(catalog.Get).ToList();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            usable = names.Select(catalog.Get).ToList();
        }
        return (RuleAdvisor.Suggest(input with { Eligible = usable }, warnAtPercent), usable);
    }

    /// <summary>
    /// The routing decision made from the advice. Without a suggested worker (none that is not direct can be chosen)
    /// the first usable candidate takes the job.
    /// </summary>
    private RouteDecision AdvisedRoute(
        AdvisorSuggestion advice, IReadOnlyList<WorkerEntry> usable, IReadOnlyList<string> candidates, bool autoWorkers,
        RouterOptions routing, PlanSignals? skipSignals)
    {
        var worker = advice.Worker.Length > 0 ? advice.Worker
            : usable.Count > 0 ? usable[0].Name
            : candidates.Count > 0 ? candidates[0]
            : FallbackWorkers[0];
        var entry = catalog.Get(worker);
        var question = advice.Exit == "answer";
        var decision = new RouteDecision(question, worker, null, advice.Effort,
            advice.Exit == "plan" && !entry.Direct, RouteReasons.Advisor, RouteReasons.Advisor, autoWorkers);
        // The same rule as for a routed change: a cheap worker always gets a plan.
        return ClaudeRouter.WithPlanForCheapWorker(decision, routing, entry, Random.Shared, skipSignals);
    }

    /// <summary>The integration branch a continuation of <paramref name="previous"/> builds on, if it builds on one.</summary>
    private static string? CarriedBranch(JobState previous) =>
        DidNotComplete(previous)
            ? (previous.BaseRef.StartsWith("capataz/", StringComparison.Ordinal) ? previous.BaseRef : null)
        : !ChangedNoFile(previous) ? previous.IntegrationBranch
        : previous.ContinuesFrom is not null && previous.BaseRef.StartsWith("capataz/", StringComparison.Ordinal) ? previous.BaseRef
        : null;

    /// <summary>
    /// Whether <paramref name="requested"/> names a folder other than the one of <paramref name="previous"/>. A path inside
    /// the same repository is the same folder.
    /// </summary>
    private async Task<bool> ChangesFolderAsync(JobState previous, string? requested, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return false;
        if (string.IsNullOrWhiteSpace(previous.RepoPath) || !Path.IsPathFullyQualified(requested))
            return true;
        if (SameFolder(requested, previous.RepoPath))
            return false;
        if (!Directory.Exists(requested))
            return true;
        var root = await worktrees.GetRepositoryRootAsync(requested, ct).ConfigureAwait(false);
        return root is null || !SameFolder(root, previous.RepoPath);

        static bool SameFolder(string a, string b) => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the session of <paramref name="previous"/> holds a delivery that was neither merged nor discarded. The job
    /// that owns the carried branch may be older than <paramref name="previous"/> (questions asked after the delivery). A
    /// folder or a branch that no longer exists holds nothing to merge.
    /// </summary>
    private async Task<bool> HasPendingDeliveryAsync(JobState previous, CancellationToken ct)
    {
        if (CarriedBranch(previous) is not { } carried
            || string.IsNullOrWhiteSpace(previous.RepoPath) || !Directory.Exists(previous.RepoPath)
            || !await worktrees.BranchExistsAsync(previous.RepoPath, carried, ct).ConfigureAwait(false))
            return false;

        var owner = previous;
        var seen = new HashSet<string>(StringComparer.Ordinal) { owner.Id };
        while (!string.Equals(owner.IntegrationBranch, carried, StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(owner.ContinuesFrom) || !seen.Add(owner.ContinuesFrom.Trim())
                || await GetAsync(owner.ContinuesFrom.Trim(), ct).ConfigureAwait(false) is not { } parent)
                return true;
            owner = parent;
        }
        return !owner.Merged && !owner.Discarded;
    }

    /// <summary>A job that ended without finishing its work: it has no delivery, only the base it started from.</summary>
    private static bool DidNotComplete(JobState job) => job.Status is JobStatus.Failed or JobStatus.Cancelled;

    private static string BaseRefOf(JobState job) => string.IsNullOrWhiteSpace(job.BaseRef) ? "HEAD" : job.BaseRef;

    /// <summary>
    /// The workspace a continuation of <paramref name="previous"/> belongs to: the one the thread (its root job) is in now,
    /// none when the thread was moved out of its workspace, else the one the job itself was made in.
    /// </summary>
    private async Task<string?> InheritedWorkspaceIdAsync(JobState previous, CancellationToken ct)
    {
        if (_threads is not null)
        {
            var root = previous;
            var seen = new HashSet<string>(StringComparer.Ordinal) { root.Id };
            while (!string.IsNullOrWhiteSpace(root.ContinuesFrom) && seen.Add(root.ContinuesFrom.Trim())
                && await GetAsync(root.ContinuesFrom.Trim(), ct).ConfigureAwait(false) is { } parent)
                root = parent;
            if (await _threads.GetAsync(root.Id, ct).ConfigureAwait(false) is { } thread)
            {
                if (thread.WorkspaceId is not null)
                    return thread.WorkspaceId;
                if (thread.MovedFromWorkspaceId is not null)
                    return null;
            }
        }
        return previous.WorkspaceId;
    }

    public static string? PreviousWorkerOf(JobState? previous) =>
        previous?.Subtasks.LastOrDefault(s => s.Status == SubtaskStatus.Succeeded)?.Worker
        ?? previous?.Routes.LastOrDefault(r => !string.Equals(r.Target, "lead", StringComparison.OrdinalIgnoreCase))?.Route.Worker
        ?? previous?.Decision?.Worker
        ?? previous?.Subtasks.LastOrDefault()?.Worker;

    /// <summary>A question, a planned-only job, or a change that ended without changing any file: there is nothing to build on.</summary>
    private static bool ChangedNoFile(JobState job) =>
        job.Question || job.NoChanges || job.Status == JobStatus.Planned;

    /// <summary>The registered names of <paramref name="names"/>, without repeats; the first unknown one is an error.</summary>
    private List<string> ResolveWorkers(IReadOnlyList<string> names, Action<string, string> error)
    {
        var resolved = new List<string>();
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || workers.Find(name.Trim()) is not { } worker)
            {
                error("allowedWorkers", $"Unknown worker '{name}'. Available: {string.Join(", ", workers.Names.Order())}.");
                break;
            }
            if (!catalog.Get(worker.Name).Enabled)
            {
                error("allowedWorkers", $"Worker '{worker.Name}' is disabled.");
                break;
            }
            if (!resolved.Contains(worker.Name))
                resolved.Add(worker.Name);
        }
        return resolved;
    }

    /// <summary>Writes job.created for an already validated job and starts it (the repository is not checked again).</summary>
    public async Task<JobState> CreateFromAsync(JobCreated job, CancellationToken ct = default)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var created = await store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null), ct).ConfigureAwait(false);
        host.Start(jobId, job);
        return JobProjection.Fold([created], DateTimeOffset.UtcNow);
    }

    public async Task<JobState?> GetAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        // Only a stream that is itself a job starts with job.created (or job.accepted, while it is prepared); task
        // streams of the same id do not exist.
        return IsJobStream(events) ? JobProjection.Fold(events, DateTimeOffset.UtcNow) : null;
    }

    private static bool IsJobStream(IReadOnlyList<TaskEvent> events) =>
        events.Count > 0 && events[0].Type is JobEventTypes.JobCreated or JobEventTypes.JobAccepted;

    /// <summary>The job.created of the stream; null while the job is still being prepared (or its preparation failed).</summary>
    private static TaskEvent? CreatedEvent(IReadOnlyList<TaskEvent> events) =>
        events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated);

    /// <summary>Unified diff from the job's base commit to its integration branch.</summary>
    public async Task<JobDiff> DiffAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new JobDiff(JobDiffStatus.NotFound, null);
        if (!state.IsTerminal)
            return new JobDiff(JobDiffStatus.NotFinished, null);
        if (state.IntegrationBranch is not { } branch
            || !await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
            return new JobDiff(JobDiffStatus.NoIntegration, null);
        return new JobDiff(JobDiffStatus.Ok, await worktrees.DiffAsync(state.RepoPath, state.BaseCommit, branch, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Records a person's verdict on a job Capataz approved (job.reviewed): only a completed job that ran its subtasks
    /// (not a plan, not a question) can be reviewed. The latest review counts.
    /// </summary>
    public async Task<JobReviewStatus> ReviewAsync(string jobId, string? verdict, string? note, CancellationToken ct = default)
    {
        if (ReviewVerdicts.Parse(verdict) is not { } parsed)
            return JobReviewStatus.InvalidVerdict;
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return JobReviewStatus.NotFound;
        if (state.Status != JobStatus.Completed || state.PlanOnly || state.Question)
            return JobReviewStatus.NotApproved;
        await store.AppendAsync(jobId, JobEventTypes.JobReviewed,
            new JobReviewed(parsed, string.IsNullOrWhiteSpace(note) ? null : note.Trim()),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return JobReviewStatus.Ok;
    }

    /// <summary>
    /// Deletes the integration branch and the subtask branches of a finished job and records it (job.discarded). Never
    /// touches the user's branch.
    /// </summary>
    public async Task<JobDiscardResult> DiscardAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new JobDiscardResult(JobDiscardStatus.NotFound, []);
        if (!state.IsTerminal)
            return new JobDiscardResult(JobDiscardStatus.NotFinished, []);

        var branches = new List<string>();
        if (state.IntegrationBranch is { } integration)
            branches.Add(integration);
        foreach (var s in state.Subtasks)
        {
            var name = JobScheduler.BranchName(jobId, s.Id);
            if (!branches.Contains(name))
                branches.Add(name);
        }

        var deleted = new List<string>();
        foreach (var branch in branches)
        {
            if (!await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
                continue;
            await worktrees.DeleteBranchAsync(state.RepoPath, branch, ct).ConfigureAwait(false);
            deleted.Add(branch);
        }
        await store.AppendAsync(jobId, JobEventTypes.JobDiscarded, new JobDiscarded(deleted),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return new JobDiscardResult(JobDiscardStatus.Ok, deleted);
    }

    /// <summary>
    /// A job that can run again: cancelled, or failed for any reason except going over its budget or having been
    /// replaced by the job it escalated to.
    /// </summary>
    private static bool IsResumable(JobState state) =>
        state.Status == JobStatus.Cancelled
        || (state.Status == JobStatus.Failed
            && state.EscalatedTo is null
            && state.FailureKind != JobScheduler.BudgetExceeded);

    /// <summary>
    /// Runs again, in the same job, a job that was cancelled or failed (see <see cref="IsResumable"/>): the saved
    /// plan is reused (with the workers swapped when it was approved) and subtasks whose branch still holds their commit
    /// are kept. Anything else starts over; its leftover branches are deleted first.
    /// </summary>
    public async Task<JobResumeResult> ResumeAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (!IsJobStream(events))
            return new JobResumeResult(JobResumeStatus.NotFound, []);
        if (host.IsRunning(jobId))
            return new JobResumeResult(JobResumeStatus.AlreadyRunning, []);

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (!IsResumable(state))
            return new JobResumeResult(JobResumeStatus.NotResumable, [],
                "Only a job that was cancelled or failed, without going over its budget or being replanned, can be resumed.");
        if (CreatedEvent(events) is not { } createdEvent)
            return new JobResumeResult(JobResumeStatus.NotResumable, [],
                "The job ended while it was being prepared; create it again.");
        if (!Directory.Exists(state.RepoPath)
            || await worktrees.GetRepositoryRootAsync(state.RepoPath, ct).ConfigureAwait(false) is null)
            return new JobResumeResult(JobResumeStatus.NotResumable, [], $"'{state.RepoPath}' is no longer a git repository.");

        var kept = new List<string>();
        foreach (var s in state.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded))
        {
            var tip = await worktrees.ResolveCommitAsync(state.RepoPath, $"refs/heads/{JobScheduler.BranchName(jobId, s.Id)}", ct)
                .ConfigureAwait(false);
            if (tip is not null && (s.Commit is null || string.Equals(tip, s.Commit, StringComparison.OrdinalIgnoreCase)))
                kept.Add(s.Id);
        }

        // A crash between the commit and the projection leaves the commit on the branch with its trailer and the task
        // verified, but the subtask not marked as succeeded: the work is done and is not redone.
        foreach (var s in state.Subtasks.Where(s => s.Status != SubtaskStatus.Succeeded && s.TaskId is not null))
        {
            if (await IsCommittedAndVerifiedAsync(jobId, state.RepoPath, s, ct).ConfigureAwait(false))
                kept.Add(s.Id);
        }

        // Leftovers of what did not finish: a partial subtask branch or a half-built integration branch.
        var leftovers = (state.Plan?.Subtasks ?? []).Where(s => !kept.Contains(s.Id))
            .Select(s => JobScheduler.BranchName(jobId, s.Id))
            .Append(JobIntegrator.BranchName(jobId));
        foreach (var branch in leftovers)
        {
            if (await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
                await worktrees.DeleteBranchAsync(state.RepoPath, branch, ct).ConfigureAwait(false);
        }

        // The workers chosen when the plan was approved still apply to what runs again.
        var swaps = events.LastOrDefault(e => e.Type == JobEventTypes.PlanApproved)?.GetPayload<PlanApproved>().Workers;
        var plan = state.Plan is null || swaps is not { Count: > 0 } ? state.Plan : WithWorkers(state.Plan, swaps);

        var created = createdEvent.GetPayload<JobCreated>() with { PlanOnly = state.PlanOnly };
        await store.AppendAsync(jobId, JobEventTypes.JobResumed, new JobResumed(kept),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        host.Start(jobId, created, new JobResume(plan, kept));
        return new JobResumeResult(JobResumeStatus.Resumed, kept);
    }

    private async Task<bool> IsCommittedAndVerifiedAsync(string jobId, string repo, SubtaskState s, CancellationToken ct)
    {
        var tip = await worktrees.ResolveCommitAsync(repo, $"refs/heads/{JobScheduler.BranchName(jobId, s.Id)}", ct)
            .ConfigureAwait(false);
        if (tip is null)
            return false;

        var message = await new GitClient().RunAsync(repo, ["log", "-1", "--format=%B", tip], ct).ConfigureAwait(false);
        if (!message.Success)
            return false;
        var (taskTrailer, subtaskTrailer) = CommitTrailers.Parse(message.StdOut);
        if (!string.Equals(subtaskTrailer, s.Id, StringComparison.Ordinal)
            || !string.Equals(taskTrailer, s.TaskId, StringComparison.Ordinal))
            return false;

        var taskEvents = await store.ReadAsync(s.TaskId!, 0, ct).ConfigureAwait(false);
        return taskEvents.Any(e => e.Type == EventTypes.TaskCompleted && e.GetPayload<TaskCompleted>().Approved);
    }

    /// <summary>Executes the saved plan of a <see cref="JobStatus.Planned"/> job without calling the lead again.</summary>
    public Task<JobExecutePlanResult> ExecutePlanAsync(string jobId, CancellationToken ct = default) =>
        ExecutePlanAsync(jobId, null, ct);

    /// <summary>
    /// Executes the saved plan of a <see cref="JobStatus.Planned"/> job without calling the lead again. Each entry of
    /// <paramref name="workers"/> (subtask id to worker) whose subtask is in the plan and whose worker the catalog knows
    /// replaces the planned worker; the others are ignored. The swaps applied are recorded in job.plan.approved.
    /// </summary>
    public async Task<JobExecutePlanResult> ExecutePlanAsync(
        string jobId, IReadOnlyDictionary<string, string>? workers, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (!IsJobStream(events))
            return new JobExecutePlanResult(JobExecutePlanStatus.NotFound);
        if (host.IsRunning(jobId))
            return new JobExecutePlanResult(JobExecutePlanStatus.AlreadyRunning);

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (state.Status != JobStatus.Planned || state.Plan is null || CreatedEvent(events) is not { } createdEvent)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned,
                "Only a job whose plan is ready can be executed.");
        if (!Directory.Exists(state.RepoPath)
            || await worktrees.GetRepositoryRootAsync(state.RepoPath, ct).ConfigureAwait(false) is null)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned,
                $"'{state.RepoPath}' is no longer a git repository.");
        if (await worktrees.ResolveCommitAsync(state.RepoPath, state.BaseCommit, ct).ConfigureAwait(false) is null)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned,
                $"Base commit '{state.BaseCommit}' no longer exists in '{state.RepoPath}'.");

        var swaps = ValidSwaps(state.Plan, workers);
        var plan = swaps is null ? state.Plan : WithWorkers(state.Plan, swaps);
        await store.AppendAsync(jobId, JobEventTypes.PlanApproved, new PlanApproved(swaps),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        var created = createdEvent.GetPayload<JobCreated>() with { PlanOnly = false };
        host.Start(jobId, created, new JobResume(plan, []));
        return new JobExecutePlanResult(JobExecutePlanStatus.Started);
    }

    /// <summary>
    /// The swaps of <paramref name="workers"/> that apply to <paramref name="plan"/>: a subtask of the plan and a worker
    /// the catalog knows (under its catalog name), and a worker other than the planned one. Null when none applies.
    /// </summary>
    private Dictionary<string, string>? ValidSwaps(Plan plan, IReadOnlyDictionary<string, string>? workers)
    {
        if (workers is not { Count: > 0 })
            return null;
        var swaps = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (subtaskId, name) in workers)
        {
            if (string.IsNullOrWhiteSpace(subtaskId) || string.IsNullOrWhiteSpace(name))
                continue;
            var subtask = plan.Subtasks.FirstOrDefault(s => s.Id == subtaskId.Trim());
            var known = catalog.All.FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (subtask is null || known is null || string.Equals(subtask.Worker, known.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            swaps[subtask.Id] = known.Name;
        }
        return swaps.Count > 0 ? swaps : null;
    }

    private static Plan WithWorkers(Plan plan, IReadOnlyDictionary<string, string> swaps) =>
        plan with
        {
            Subtasks = [.. plan.Subtasks.Select(s => swaps.TryGetValue(s.Id, out var worker) ? s with { Worker = worker } : s)],
        };

    /// <summary>Cancels a running job, or one still being prepared.</summary>
    public async Task<CancelOutcome> CancelAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return CancelOutcome.NotFound;
        if (state.IsTerminal)
            return CancelOutcome.AlreadyFinished;

        // A job being prepared runs in the host as well: the cancel stops its preparation.
        if (host.Cancel(jobId))
            return CancelOutcome.CancellationRequested;

        if ((await GetAsync(jobId, ct).ConfigureAwait(false))!.IsTerminal)
            return CancelOutcome.AlreadyFinished; // finished between our read and the cancel

        // Not running here (orphaned): nothing will write the end of this job, so record it directly.
        var completed = state.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded).Select(s => s.Id).ToList();
        await store.AppendAsync(jobId, JobEventTypes.JobCancelled, new JobCancelled("Cancelled before start.", completed),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return CancelOutcome.Cancelled;
    }
}
