using System.Globalization;
using Capataz.Core.Approvals;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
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

public enum JobExecutePlanStatus { Started, NotFound, NotPlanned, AlreadyRunning, InvalidPlan }

public enum JobEditPlanStatus { Edited, NotFound, NotPlanned, InvalidPlan }

public sealed record JobEditPlanResult(JobEditPlanStatus Status, string? Detail = null);

/// <param name="Detail">Why the job plan cannot be executed.</param>
public sealed record JobExecutePlanResult(JobExecutePlanStatus Status, string? Detail = null);

public enum JobDiscardStatus { Ok, NotFound, NotFinished }

public sealed record JobDiscardResult(JobDiscardStatus Status, IReadOnlyList<string> Deleted);

public enum JobReviewStatus { Ok, NotFound, NotApproved, InvalidVerdict }

public enum JobReleaseStatus { Released, NotFound, NotWaiting, NotReady }

/// <param name="Detail">Why the job cannot start yet.</param>
public sealed record JobReleaseResult(JobReleaseStatus Status, string? Detail = null);

/// <summary>Application service behind the /jobs API: a facade over validation, preparation, resume and queries.</summary>
public sealed class JobService
{
    /// <summary>The reason of a decision made only of what the request asked for.</summary>
    internal const string ExplicitRequestReason = "explicit request";

    /// <summary>The planned workers when the catalog has none that may be part of a plan.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedWorkers = WorkerSelection.DefaultAllowedWorkers;

    /// <summary>The reason of a job whose preparation the shutdown stopped.</summary>
    public const string PreparingInterruptedReason = "interrupted: preparing";

    private readonly IEventStore store;
    private readonly JobRunnerHost host;
    private readonly TimeProvider time;
    private readonly JobAdmission admission;
    private readonly JobChain chain;
    private readonly ProjectGate gate;
    private readonly WorkerSelection selection;
    private readonly JobQueries queries;
    private readonly JobRequestValidator validator;
    private readonly JobPreparer preparer;
    private readonly JobResumer resumer;
    private readonly JobPlanExecutor planExecutor;
    private readonly FolderAdoption folders;
    private readonly IKindRegistry kinds;

    public JobService(
        IEventStore store,
        WorktreeManager worktrees,
        WorkerRegistry workers,
        IWorkerCatalog catalog,
        JobRunnerHost host,
        IOptions<CapatazOptions> options,
        IRouter router,
        IssueReader issueReader,
        IRouteSignals signals,
        ProjectStore projects,
        BanditAdvisor bandit,
        TimeProvider time,
        JobAdmission admission,
        JobChain chain,
        ProjectGate gate,
        IApprovedJobs approvedJobs,
        IWorkspaceStore workspaces,
        IThreadMetadataStore threads,
        FolderAdoption folders,
        IKindRegistry kinds)
    {
        this.folders = folders;
        this.kinds = kinds;
        this.store = store;
        this.host = host;
        this.time = time;
        this.admission = admission;
        this.chain = chain;
        this.gate = gate;
        selection = new WorkerSelection(workers, catalog, options, signals, bandit, time);
        queries = new JobQueries(store, worktrees);
        validator = new JobRequestValidator(queries, worktrees, options, selection, workspaces, threads);
        preparer = new JobPreparer(store, worktrees, catalog, options, router, issueReader, projects, time, approvedJobs, selection);
        resumer = new JobResumer(store, worktrees, host, PrepareAgainAsync, options.Value, time);
        planExecutor = new JobPlanExecutor(store, worktrees, catalog, host);
    }

    /// <summary>
    /// What a planned job gets when the request names no worker: every registered worker that may be part of a plan,
    /// the cheapest first.
    /// </summary>
    public IReadOnlyList<string> DefaultWorkers => selection.DefaultWorkers;

    /// <summary>Validates, prepares and starts the job before returning (tests and git sync rely on it).</summary>
    public async Task<JobState> CreateAsync(CreateJobRequest request, CancellationToken ct = default)
    {
        var validated = await validator.ValidateAsync(request, ct).ConfigureAwait(false);
        var (ready, folder) = await CommitFolderAsync(validated, ct).ConfigureAwait(false);
        var job = await preparer.PrepareAsync(ready, ct).ConfigureAwait(false);
        return await StartCreatedAsync(job, folder, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// For a folder without git, adopted now or before, commits what is in it (adopting it first) and makes the job start
    /// from that commit. Any other request comes back as it is, with nothing to record.
    /// </summary>
    private async Task<(ValidatedRequest Request, FolderAdopted? Folder)> CommitFolderAsync(
        ValidatedRequest validated, CancellationToken ct)
    {
        if (!validated.AdoptFolder && !(validated.FromCheckout && FolderAdoption.IsAdopted(validated.RepoRoot)))
            return (validated, null);

        RepoConfig? repo = null;
        try
        {
            repo = RepoConfig.Load(validated.RepoRoot);
        }
        catch (InvalidDataException)
        {
            // An invalid file is reported by the steps that need its commands.
        }
        // Outputs that go in the commits are ordinary files of the folder: its state has them too.
        string[] outputs = JobKinds.CommitsOutputs(validated.Kind)
            ? []
            : [.. kinds.Resolve(validated.Kind, repo).Outputs.Select(o => o.Glob)];
        var adopted = await folders.AdoptAsync(validated.RepoRoot, outputs, ct).ConfigureAwait(false);
        return (validated with { BaseCommit = adopted.Commit },
            new FolderAdopted(adopted.Root, adopted.Commit, adopted.Initialized, adopted.LargeFiles));
    }

    /// <summary>
    /// Validates the request (repoPath, baseRef, continuesFrom), writes job.accepted and returns the job while it is
    /// <see cref="JobStatus.Preparing"/>. The preparation (conversation, remote, issues, signals, routing) goes on in the
    /// background and then writes job.created and runs the job; when it fails the job ends with job.failed.
    /// A client that lost the answer sends the same request again, with the same key (an AI client may do without one): it gets
    /// the job it already has, marked <see cref="JobState.Duplicate"/>, instead of a second one doing the same work.
    /// </summary>
    public async Task<JobState> AcceptAsync(CreateJobRequest request, CancellationToken ct = default)
    {
        var wait = await validator.WaitOfAsync(request, ct).ConfigureAwait(false);
        var validated = wait is null
            ? await validator.ValidateAsync(request, ct).ConfigureAwait(false)
            : await validator.ValidateWaitingAsync(request, wait, ct).ConfigureAwait(false);
        // The resolved repository and base stand in for the job until job.created carries them.
        var settled = request with
        {
            RepoPath = validated.RepoRoot,
            // A base is resolved when the wait ends: what was asked for is kept until then.
            BaseRef = wait is null ? validated.BaseRef : request.BaseRef,
            WaitFor = wait?.Jobs,
            WaitUntil = wait?.Until,
            // What was settled (inherited or not) stands in for the request until job.created carries it.
            WorkspaceId = validated.WorkspaceId,
            Chat = validated.Chat,
            Origin = validated.Origin,
        };
        if (settled.IdempotencyKey is { } token && (string.IsNullOrWhiteSpace(token) || token.Length > 128))
            throw InvalidKey("idempotencyKey must have 1 to 128 characters.");
        // Only an AI client repeats a request without saying so: for anyone else, the same text again is a new request.
        if (validated.Origin?.Channel != JobOrigin.Mcp && settled.IdempotencyKey is null)
            return await StartAcceptedAsync(settled, validated).ConfigureAwait(false);

        // One at a time, so two copies of a request that arrive together do not both miss each other.
        await _acceptOnce.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await FindDuplicateAsync(settled, ct).ConfigureAwait(false)
                ?? await StartAcceptedAsync(settled, validated).ConfigureAwait(false);
        }
        finally
        {
            _acceptOnce.Release();
        }
    }

    private static JobValidationException InvalidKey(string message) =>
        new(new Dictionary<string, string[]> { ["idempotencyKey"] = [message] });

    /// <summary>How far back a job still running is looked for.</summary>
    private static readonly TimeSpan DuplicateLookback = TimeSpan.FromHours(24);

    /// <summary>A job that already succeeded still answers a repeated request for this long: short jobs end before the retry.</summary>
    private static readonly TimeSpan DuplicateAfterSuccess = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _acceptOnce = new(1, 1);

    /// <summary>
    /// The job the same channel created with the key of this request, however it ended. Without one, for an AI client, the newest
    /// job with exactly this request that is still running or has just succeeded. One that failed, was cancelled, merged or
    /// discarded is no duplicate: asking again is a new attempt.
    /// </summary>
    private async Task<JobState?> FindDuplicateAsync(CreateJobRequest request, CancellationToken ct)
    {
        static string KeyOf(CreateJobRequest r) => System.Text.Json.JsonSerializer.Serialize(r with { Origin = null }, CapatazJson.Options);

        var now = (time ?? TimeProvider.System).GetUtcNow();
        var key = KeyOf(request);
        var events = await store.ReadByTypesAsync([JobEventTypes.JobAccepted], now - DuplicateLookback, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        foreach (var e in events.OrderByDescending(e => e.OccurredAt))
        {
            var earlier = e.GetPayload<JobAccepted>().Request;
            if (earlier.Origin?.Channel != request.Origin?.Channel)
                continue;
            if (request.IdempotencyKey is { } token && earlier.IdempotencyKey == token)
            {
                if (KeyOf(earlier) != key)
                    throw InvalidKey("idempotencyKey already belongs to a different request.");
                if (await GetAsync(e.TaskId, ct).ConfigureAwait(false) is { } original)
                    return original with { Duplicate = true };
                throw new InvalidOperationException("The accepted job could not be recovered.");
            }
            if (request.Origin?.Channel != JobOrigin.Mcp || KeyOf(earlier) != key
                || await GetAsync(e.TaskId, ct).ConfigureAwait(false) is not { } job)
                continue;
            var justSucceeded = job is { Status: JobStatus.Completed or JobStatus.Planned, Merged: false, Discarded: false }
                && now - e.OccurredAt < DuplicateAfterSuccess;
            if (!job.IsTerminal || justSucceeded)
                return job with { Duplicate = true };
        }
        return null;
    }

    private async Task<JobState> StartAcceptedAsync(CreateJobRequest request, ValidatedRequest validated)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        // Not the caller's token: a connection that drops now must not leave a job recorded that nothing runs.
        var accepted = await store.AppendAsync(jobId, JobEventTypes.JobAccepted, new JobAccepted(request), new EventScope(jobId, null),
            CancellationToken.None).ConfigureAwait(false);
        StartPreparing(jobId, request, validated, [accepted]);
        return JobProjection.Fold([accepted], DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Puts back in the wait a job the last shutdown left waiting for quota or for other jobs (its stream has no end). False when
    /// the job is not one, or when its request no longer validates (the job then ends with job.failed).
    /// </summary>
    public async Task<bool> ReadmitAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (admission is null || events.Count == 0 || events[0].Type != JobEventTypes.JobAccepted
            || !JobProjection.Fold(events, DateTimeOffset.UtcNow).Deferred || host.IsRunning(jobId))
            return false;
        try
        {
            var request = events[0].GetPayload<JobAccepted>().Request;
            var validated = await ValidateAgainAsync(request, events, ct).ConfigureAwait(false);
            // The server already answers while the queue is put back: the job may have been cancelled during the validation.
            if (await EndedAsync().ConfigureAwait(false))
                return false;
            StartPreparing(jobId, request, validated, events);
            return true;
        }
        catch (JobValidationException ex)
        {
            if (await EndedAsync().ConfigureAwait(false))
                return false;
            await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(ReasonOf(ex), [], null, null, FailureCategoryClassifier.Classify(ReasonOf(ex))),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
            return false;
        }

        async Task<bool> EndedAsync() =>
            JobProjection.Fold(await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false), DateTimeOffset.UtcNow).IsTerminal;
    }

    /// <summary>
    /// Prepares from its request, in the same job, one the server interrupted before job.created. A deferred job that was not
    /// admitted yet waits for idle quota first.
    /// </summary>
    private async Task<JobResumeResult> PrepareAgainAsync(string jobId, IReadOnlyList<TaskEvent> events, CancellationToken ct)
    {
        var request = events[0].GetPayload<JobAccepted>().Request;
        ValidatedRequest validated;
        try
        {
            validated = await ValidateAgainAsync(request, events, ct).ConfigureAwait(false);
        }
        catch (JobValidationException ex)
        {
            return new JobResumeResult(JobResumeStatus.NotResumable, [], ReasonOf(ex));
        }

        await store.AppendAsync(jobId, JobEventTypes.JobResumed, new JobResumed([]), new EventScope(jobId, null), CancellationToken.None)
            .ConfigureAwait(false);
        StartPreparing(jobId, request, validated, events);
        return new JobResumeResult(JobResumeStatus.Resumed, []);
    }

    /// <summary>The wait that is still ahead of an accepted job; null when it has none or it ended.</summary>
    private static JobWait? PendingWait(CreateJobRequest request, IReadOnlyList<TaskEvent> events) =>
        events.Any(e => e.Type == JobEventTypes.JobReady) ? null : JobWait.Of(request);

    private async Task<ValidatedRequest> ValidateAgainAsync(
        CreateJobRequest request, IReadOnlyList<TaskEvent> events, CancellationToken ct) =>
        PendingWait(request, events) is { } wait
            ? await validator.ValidateWaitingAsync(request, wait, ct).ConfigureAwait(false)
            : await validator.ValidateAsync(await CurrentAsync(request, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>
    /// The request as it stands after its wait: when the job it continues was escalated meanwhile, it continues the one that
    /// took its place.
    /// </summary>
    private async Task<CreateJobRequest> CurrentAsync(CreateJobRequest request, CancellationToken ct) =>
        request.ContinuesFrom?.Trim() is { Length: > 0 } id && request.WaitFor?.Contains(id) == true
            ? request with { ContinuesFrom = await JobChain.FollowAsync(id, queries.GetAsync, ct).ConfigureAwait(false) }
            : request;

    /// <summary>
    /// Runs in the host what an accepted job still has ahead, given its events: the wait for other jobs, for its paused project
    /// and for idle quota, and the preparation.
    /// </summary>
    private void StartPreparing(string jobId, CreateJobRequest request, ValidatedRequest validated, IReadOnlyList<TaskEvent> events)
    {
        var accepted = events[0].OccurredAt;
        var wait = PendingWait(request, events);
        var defers = request.Deferrable == true && admission is not null && events.All(e => e.Type != JobEventTypes.JobAdmitted);
        // Only a shutdown leaves it waiting: resumed after any other end, it says again that it waits.
        var waiting = events.LastOrDefault(e => e.Type is JobEventTypes.JobDeferred or JobEventTypes.JobReady
            or JobEventTypes.JobFailed or JobEventTypes.JobCancelled) is { Type: JobEventTypes.JobDeferred } last
            ? last.GetPayload<JobDeferred>().Reason : null;
        var held = waiting == ProjectGate.Paused;
        host.StartPreparing(jobId, async (token, shutdown) =>
        {
            var since = accepted;
            var ready = validated;
            if (wait is not null)
            {
                if (await AwaitJobsAsync(jobId, request, wait, since, token, shutdown).ConfigureAwait(false) is not { } after)
                    return null;
                (ready, since) = (after, Now());
            }
            if (await AwaitProjectAsync(jobId, ready, accepted, held, token, shutdown).ConfigureAwait(false) is not { } open)
                return null;
            if (!ReferenceEquals(open, ready))
                (ready, since) = (open, Now());
            if (defers)
            {
                if (await AwaitQuotaAsync(jobId, ready, since, waiting is not null && !held, token, shutdown).ConfigureAwait(false) is not { } admitted)
                    return null;
                // The project may have been paused during the wait, which takes hours.
                if (await AwaitProjectAsync(jobId, admitted, accepted, held: false, token, shutdown).ConfigureAwait(false) is not { } still)
                    return null;
                ready = still;
            }
            return await PrepareAcceptedAsync(jobId, ready, token, shutdown).ConfigureAwait(false);
        });
    }

    private DateTimeOffset Now() => (time ?? TimeProvider.System).GetUtcNow();

    private long WaitedSeconds(DateTimeOffset since) => (long)Math.Max(0, (Now() - since).TotalSeconds);

    /// <summary>
    /// Runs one of the waits before the preparation; null when the job ended instead. A shutdown during it writes nothing: the
    /// job still waits at the next start.
    /// </summary>
    /// <param name="what">What it waits for, for the reason of a cancel.</param>
    private async Task<ValidatedRequest?> AwaitAsync(
        string jobId, string what, Func<EventScope, Task<ValidatedRequest?>> wait, CancellationToken ct, CancellationToken shutdown)
    {
        var scope = new EventScope(jobId, null);
        try
        {
            return await wait(scope).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!shutdown.IsCancellationRequested)
                await store.AppendAsync(jobId, JobEventTypes.JobCancelled,
                    new JobCancelled($"Cancelled while waiting for {what}.", []), scope, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (JobValidationException ex)
        {
            await store.AppendAsync(jobId, JobEventTypes.JobFailed,
                new JobFailed(ReasonOf(ex), [], null, null, FailureCategoryClassifier.Classify(ReasonOf(ex))), scope, CancellationToken.None)
                .ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>The repository moved on during the wait: the base is resolved again.</summary>
    private Task<ValidatedRequest> ValidateAfterWaitAsync(ValidatedRequest validated, CancellationToken ct) =>
        // A continuation that kept its folder is validated as it came: a path would read as a change of folder.
        validator.ValidateAsync(validated.Previous is null || validated.FolderChanged
            ? validated.Request with { RepoPath = validated.RepoRoot }
            : validated.Request, ct);

    /// <summary>Waits for the jobs this one depends on and validates the request with what they left.</summary>
    private Task<ValidatedRequest?> AwaitJobsAsync(
        string jobId, CreateJobRequest request, JobWait wait, DateTimeOffset since, CancellationToken ct, CancellationToken shutdown) =>
        AwaitAsync(jobId, "another job", async scope =>
        {
            var (reason, failure) = await chain.WaitAsync(jobId, wait, queries.GetAsync, ct).ConfigureAwait(false);
            if (failure is not null)
            {
                await store.AppendAsync(jobId, JobEventTypes.JobFailed,
                    new JobFailed($"not started: {failure}", [], JobChain.WaitFailed), scope, CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            await store.AppendAsync(jobId, JobEventTypes.JobReady, new JobReady(reason, WaitedSeconds(since)), scope, CancellationToken.None)
                .ConfigureAwait(false);
            return await validator.ValidateAsync(await CurrentAsync(request, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }, ct, shutdown);

    /// <summary>Waits while the project of the job is paused; <paramref name="validated"/> as it came when it is not.</summary>
    private Task<ValidatedRequest?> AwaitProjectAsync(
        string jobId, ValidatedRequest validated, DateTimeOffset accepted, bool held, CancellationToken ct, CancellationToken shutdown) =>
        AwaitAsync(jobId, "its paused project", async scope =>
        {
            var since = Now();
            using var turn = await gate.WaitAsync(jobId, validated.WorkspaceId, accepted, held,
                () => held
                    ? Task.CompletedTask
                    : store.AppendAsync(jobId, JobEventTypes.JobDeferred, new JobDeferred(ProjectGate.Paused), scope, CancellationToken.None),
                ct).ConfigureAwait(false);
            if (turn is null)
                return validated;
            await store.AppendAsync(jobId, JobEventTypes.JobReady, new JobReady(ProjectGate.Resumed, WaitedSeconds(held ? accepted : since)), scope,
                CancellationToken.None).ConfigureAwait(false);
            return await ValidateAfterWaitAsync(validated, ct).ConfigureAwait(false);
        }, ct, shutdown);

    /// <summary>
    /// Starts a job that waits for others without waiting any longer. One that continues a job still running cannot: there is
    /// nothing to start from yet.
    /// </summary>
    public async Task<JobReleaseResult> ReleaseAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (!JobQueries.IsJobStream(events))
            return new JobReleaseResult(JobReleaseStatus.NotFound);
        if (JobProjection.Fold(events, DateTimeOffset.UtcNow).WaitsFor is null)
            return new JobReleaseResult(JobReleaseStatus.NotWaiting);
        try
        {
            await validator.ValidateAsync(
                await CurrentAsync(events[0].GetPayload<JobAccepted>().Request, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        catch (JobValidationException ex)
        {
            return new JobReleaseResult(JobReleaseStatus.NotReady, ReasonOf(ex));
        }
        return new JobReleaseResult(chain.Release(jobId) ? JobReleaseStatus.Released : JobReleaseStatus.NotWaiting);
    }

    private static string ReasonOf(JobValidationException ex) =>
        string.Join("; ", ex.Errors.SelectMany(e => e.Value.Select(m => $"{e.Key}: {m}")));

    /// <summary>Waits for the admission as part of the running job, so a cancel reaches the wait.</summary>
    private Task<ValidatedRequest?> AwaitQuotaAsync(
        string jobId, ValidatedRequest validated, DateTimeOffset since, bool alreadyDeferred, CancellationToken ct, CancellationToken shutdown) =>
        AwaitAsync(jobId, "idle quota", async scope =>
        {
            var reason = await admission!.WaitAsync(
                jobId, validated.RepoRoot, validated.Given ?? [], since, () => host.Running,
                why => alreadyDeferred
                    ? Task.CompletedTask
                    : store.AppendAsync(jobId, JobEventTypes.JobDeferred, new JobDeferred(why), scope, CancellationToken.None),
                ct).ConfigureAwait(false);
            await store.AppendAsync(jobId, JobEventTypes.JobAdmitted, new JobAdmitted(reason, WaitedSeconds(since)), scope,
                CancellationToken.None).ConfigureAwait(false);
            return await ValidateAfterWaitAsync(validated, ct).ConfigureAwait(false);
        }, ct, shutdown);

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
            var (ready, folder) = await CommitFolderAsync(validated, ct).ConfigureAwait(false);
            if (folder is not null)
                await store.AppendAsync(jobId, JobEventTypes.FolderAdopted, folder, new EventScope(jobId, null), CancellationToken.None)
                    .ConfigureAwait(false);
            var job = await preparer.PrepareAsync(ready, ct, jobId).ConfigureAwait(false);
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

    /// <summary>Writes job.created for an already validated job and starts it (the repository is not checked again).</summary>
    public Task<JobState> CreateFromAsync(JobCreated job, CancellationToken ct = default) => StartCreatedAsync(job, null, ct);

    private async Task<JobState> StartCreatedAsync(JobCreated job, FolderAdopted? folder, CancellationToken ct)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var created = await store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null), ct).ConfigureAwait(false);
        // After job.created: without job.accepted it is what makes the stream a job, so it has to come first.
        if (folder is not null)
            await store.AppendAsync(jobId, JobEventTypes.FolderAdopted, folder, new EventScope(jobId, null), CancellationToken.None)
                .ConfigureAwait(false);
        host.Start(jobId, job);
        return JobProjection.Fold([created], DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Whether the job runs a scout before its subtasks: the request wins over the option, and a race or a question
    /// never has one.
    /// </summary>
    public static bool ResolveScout(bool? requested, bool enabledByDefault, int? race, bool question) =>
        JobPreparer.ResolveScout(requested, enabledByDefault, race, question);

    public static string? PreviousWorkerOf(JobState? previous) => JobPreparer.PreviousWorkerOf(previous);

    public Task<JobState?> GetAsync(string jobId, CancellationToken ct = default) => queries.GetAsync(jobId, ct);

    /// <summary>Unified diff from the job's base commit to its integration branch.</summary>
    public Task<JobDiff> DiffAsync(string jobId, CancellationToken ct = default) => queries.DiffAsync(jobId, ct);

    /// <summary>
    /// Records a person's verdict on a job Capataz approved (job.reviewed): only a completed job that ran its subtasks
    /// (not a plan, not a question) can be reviewed. The latest review counts.
    /// </summary>
    public Task<JobReviewStatus> ReviewAsync(string jobId, string? verdict, string? note, CancellationToken ct = default) =>
        queries.ReviewAsync(jobId, verdict, note, ct);

    /// <summary>
    /// Deletes the integration branch and the subtask branches of a finished job and records it (job.discarded). Never
    /// touches the user's branch.
    /// </summary>
    public async Task<JobDiscardResult> DiscardAsync(string jobId, CancellationToken ct = default)
    {
        using var command = await CommandAsync(jobId, ct).ConfigureAwait(false);
        return await queries.DiscardAsync(jobId, ct).ConfigureAwait(false);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _commands = new(StringComparer.Ordinal);

    /// <summary>
    /// Waits for the turn of a command that changes a finished job (resume, execute its plan, merge, discard) until the result is
    /// disposed. Two devices may ask for different ones at once: the second then sees what the first did, and is refused or not.
    /// </summary>
    internal async Task<IDisposable> CommandAsync(string jobId, CancellationToken ct)
    {
        var turn = _commands.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct).ConfigureAwait(false);
        return new CommandTurn(turn);
    }

    private sealed class CommandTurn(SemaphoreSlim turn) : IDisposable
    {
        public void Dispose() => turn.Release();
    }

    /// <summary>
    /// Runs again, in the same job, a job that was cancelled or failed: the saved plan is reused (with the workers
    /// swapped when it was approved) and subtasks whose branch still holds their commit are kept. Anything else starts
    /// over; its leftover branches are deleted first. A job the server interrupted while preparing it is prepared again.
    /// </summary>
    public async Task<JobResumeResult> ResumeAsync(string jobId, CancellationToken ct = default)
    {
        using var command = await CommandAsync(jobId, ct).ConfigureAwait(false);
        return await ProjectPausedAsync(jobId, ct).ConfigureAwait(false)
            ? new JobResumeResult(JobResumeStatus.NotResumable, [], ProjectGate.Refusal)
            : await resumer.ResumeAsync(jobId, ct).ConfigureAwait(false);
    }

    public async Task<bool> ProjectPausedAsync(string jobId, CancellationToken ct = default) =>
        await GetAsync(jobId, ct).ConfigureAwait(false) is { } job && await gate.IsPausedAsync(job.WorkspaceId, ct).ConfigureAwait(false);

    /// <summary>Executes the saved plan of a <see cref="JobStatus.Planned"/> job without calling the lead again.</summary>
    public Task<JobExecutePlanResult> ExecutePlanAsync(string jobId, CancellationToken ct = default) =>
        ExecutePlanAsync(jobId, null, null, ct);

    /// <summary>
    /// Executes the saved plan of a <see cref="JobStatus.Planned"/> job without calling the lead again. Each entry of
    /// <paramref name="workers"/> (subtask id to worker) whose subtask is in the plan and whose worker the catalog knows
    /// replaces the planned worker; the others are ignored. The swaps applied are recorded in job.plan.approved.
    /// </summary>
    public Task<JobExecutePlanResult> ExecutePlanAsync(
        string jobId, IReadOnlyDictionary<string, string>? workers, CancellationToken ct = default) =>
        ExecutePlanAsync(jobId, workers, null, ct);

    public async Task<JobExecutePlanResult> ExecutePlanAsync(string jobId, IReadOnlyDictionary<string, string>? workers,
        IReadOnlyDictionary<string, SubtaskOverride>? overrides, CancellationToken ct = default)
    {
        using var command = await CommandAsync(jobId, ct).ConfigureAwait(false);
        return await ProjectPausedAsync(jobId, ct).ConfigureAwait(false)
            ? new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned, ProjectGate.Refusal)
            : await planExecutor.ExecutePlanAsync(jobId, workers, overrides, ct).ConfigureAwait(false);
    }

    public Task<JobEditPlanResult> EditPlanAsync(string jobId, Plan plan, string source = "ui", CancellationToken ct = default) =>
        planExecutor.EditPlanAsync(jobId, plan, source, ct);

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

    /// <summary>
    /// Stops a job that is to go on later: a cancel marked as a pause, so the job ends cancelled and
    /// <see cref="JobState.Paused"/>, and <see cref="ResumeAsync"/> runs it again keeping the subtasks that have their commit.
    /// </summary>
    /// <param name="source">Who asked, as recorded in job.pause.requested.</param>
    public async Task<PauseResponse> PauseAsync(string jobId, string source, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new PauseResponse("notFound");
        if (state.IsTerminal)
            return new PauseResponse("notRunning");

        // Before the cancel: the job must not end cancelled without its log saying it was a pause. Neither step follows the
        // caller's token, so a request given up halfway does not leave one without the other.
        await store.AppendAsync(jobId, JobEventTypes.JobPauseRequested, new JobPauseRequested(source),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        if (state.TeamProfile is not null)
            await store.AppendAsync(jobId, JobEventTypes.TeamHalted, new TeamHalted(source),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return new PauseResponse(await CancelAsync(jobId, CancellationToken.None).ConfigureAwait(false) switch
        {
            CancelOutcome.CancellationRequested => "requested",
            CancelOutcome.Cancelled => "paused",
            // It ended by itself meanwhile, and stays as it ended.
            _ => "notRunning",
        });
    }
}
