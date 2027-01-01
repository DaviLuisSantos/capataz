using Capataz.Core.Approvals;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Memory;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Stats;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>How a direct answer ended; <paramref name="FailureReason"/> is null when the question was answered.</summary>
public sealed record DirectAnswerOutcome(string? Answer, string? FailureReason = null, string? FailureKind = null);

/// <summary>
/// Answers a question job in the repository folder itself, with a worker that <see cref="WorkerEntry.AnswersInPlace"/>
/// and a read-only prompt: no plan, no scheduler, no worktree and no branch. The run is recorded as the task "answer" of
/// the job, and it fails when HEAD or `git status` changed while it ran. Nothing in the repository is ever reverted.
/// </summary>
public sealed class DirectAnswerer(
    IEventStore store,
    TaskEventHub hub,
    WorkerRegistry workers,
    IWorkerCatalog catalog,
    IModelPolicy policy,
    DataPaths paths,
    IOptions<CapatazOptions> options,
    TimeProvider time,
    ILogger<DirectAnswerer> logger,
    IWorkerHealth health,
    IBudgetGuard budget,
    SharedWorktreePool pool,
    ProcessSlots slots,
    IWorkspaceStore workspaces,
    ToolCallRecorder recorder,
    MemoryRecall recall,
    JobMcp jobMcp)
{
    /// <summary>The subtask id of the run in the job's events.</summary>
    public const string SubtaskId = "answer";

    /// <summary>The route target of the run.</summary>
    public const string RouteTarget = "answer";

    public const string RepoChangedReason = "o repositório mudou durante a resposta";

    private readonly GitClient _git = new();
    private readonly IWorkspaceStore? _workspaces = workspaces;
    private readonly DataPaths _paths = paths;

    private async Task<string?> BuildProjectContextAsync(
        string workspaceId, string repoPath, string worker, CancellationToken ct, string query, ChatContext snapshot)
    {
        if (_workspaces is null)
            return null;
        var detail = await _workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        if (detail is null)
            return null;
        var filesRoot = Path.Combine(_paths.Root, "workspace-files", workspaceId);
        var budget = await WorkspaceContextBuilder.BuildWithReportAsync(
            detail, repoPath, options.Value.Workspaces.ContextMaxChars, options.Value.Workspaces.MaxContextFileChars,
            filesRoot, ct, query, chat: snapshot).ConfigureAwait(false);
        // Only claude opens images and PDFs with its own tools.
        var note = worker != "claude" ? null : WorkspaceAttachments.ChatNote(
            await WorkspaceAttachments.ListAsync(_workspaces, _paths, workspaceId, ct).ConfigureAwait(false));
        var gaps = budget.Items.Where(i => i.Missing || i.Overflow || i.Truncated)
            .Select(i => $"{i.Label} ({(i.Missing || i.Overflow ? "unread" : "partial")})").Take(12).ToArray();
        var warning = gaps.Length == 0 ? null : "Source limits: " + string.Join(", ", gaps)
            + ". State any missing evidence. Cite only timestamps present in the source.";
        return string.Join("\n\n", new[] { budget.Text, note, warning }.Where(t => !string.IsNullOrWhiteSpace(t)));
    }

    public sealed record Access(string Worker, bool Web, bool Files, bool Transcript, Dictionary<string, string> Connectors);

    private static bool LocalReads(IWorker? worker) =>
        worker is ClaudeWorker or AnthropicWorker or CodexWorker or GeminiWorker or DshWorker or OpenCodeWorker;

    private async Task<(IReadOnlyList<ResolvedMcpServer> Servers, Dictionary<string, string> Status)> ReadServersAsync(
        string worker, IReadOnlyList<string>? names, string? workspaceId, CancellationToken ct)
    {
        var found = await jobMcp.ResolveAsync(names, workspaceId, ct).ConfigureAwait(false);
        var status = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names ?? []) if (!string.IsNullOrWhiteSpace(name)) status[name.Trim()] = "unavailable";
        var eligible = new List<ResolvedMcpServer>();
        foreach (var server in found)
        {
            if (worker != "auto" && catalog.Get(worker).Mcp != McpSupport.Gated)
                status[server.Name] = "incompatible";
            else if (McpAccess.ReadOnly(server) is not { } read)
                status[server.Name] = "approval";
            else if (worker == "auto") status[server.Name] = "auto";
            else eligible.Add(read);
        }
        if (eligible.Count == 0) return ([], status);
        var selected = await jobMcp.SelectAsync(worker, eligible, ct).ConfigureAwait(false);
        foreach (var server in selected.Servers) status[server.Name] = "read";
        foreach (var name in selected.Unreachable) status[name] = "unavailable";
        foreach (var name in selected.Unsupported) status[name] = "incompatible";
        return (selected.Servers, status);
    }

    public async Task<Access> PreviewAsync(string worker, string? workspaceId, string[]? names, CancellationToken ct)
    {
        var detail = _workspaces is null || string.IsNullOrEmpty(workspaceId)
            ? null : await _workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        var (_, status) = await ReadServersAsync(worker, names ?? detail?.Workspace.McpServers, workspaceId, ct).ConfigureAwait(false);
        return new(worker, worker == "claude" && options.Value.ClaudeWorker.AllowWebSearch,
            LocalReads(workers.Find(worker)), detail?.ContextItems.Any(i =>
                Path.GetExtension(i.Value).ToLowerInvariant() is ".srt" or ".vtt") == true, status);
    }

    /// <summary>The folder of the workspace's files, when the run works in another one and there are attachments to open.</summary>
    private async Task<string?> AttachmentsFolderAsync(string? workspaceId, string folder, CancellationToken ct) =>
        _workspaces is not null && !string.IsNullOrWhiteSpace(workspaceId) && folder != WorkspaceAttachments.FilesRoot(_paths, workspaceId)
        && (await WorkspaceAttachments.ListAsync(_workspaces, _paths, workspaceId, ct).ConfigureAwait(false)).Count > 0
            ? WorkspaceAttachments.FilesRoot(_paths, workspaceId)
            : null;

    private string ChatWorkDir(string? workspaceId)
    {
        var dir = string.IsNullOrWhiteSpace(workspaceId)
            ? Path.Combine(_paths.Root, "chat")
            : Path.Combine(_paths.Root, "workspace-files", workspaceId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>What identifies the first message of a new chat conversation: see <see cref="Warm"/>.</summary>
    public sealed record ChatWarmRequest(
        string? WorkspaceId, string? RepoPath, IReadOnlyList<string>? McpServers, string? Model, string? Effort);

    /// <summary>
    /// Asks for the <c>claude</c> process of the next first chat message to be started now, without waiting for it. It
    /// creates no job, writes no event and sends no prompt; any failure is only logged and the message starts its own process.
    /// </summary>
    public void Warm(ChatWarmRequest request) =>
        _ = Task.Run(async () =>
        {
            try
            {
                await WarmAsync(request, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not warm the chat process");
            }
        });

    /// <summary>
    /// Starts the process as the first turn would (same servers, model, effort and folder). False when nothing was
    /// started: no Claude worker, a server that asks the user (its approval secret belongs to a run), or a process already kept.
    /// </summary>
    public async Task<bool> WarmAsync(ChatWarmRequest request, CancellationToken ct)
    {
        using var privacy = Privacy.DataScope.Enter(options.Value, request.RepoPath);
        if (workers.Find("claude") is not ClaudeWorker worker
            || !catalog.Get(worker.Name).Enabled
            || (health is not null && !health.IsAvailable(worker.Name)))
            return false;

        var (usable, _) = await ReadServersAsync(worker.Name, request.McpServers, request.WorkspaceId, ct).ConfigureAwait(false);
        IReadOnlyList<ResolvedMcpServer>? resolved = usable.Count == 0 ? null : usable;
        var dir = !string.IsNullOrWhiteSpace(request.RepoPath) ? request.RepoPath : ChatWorkDir(request.WorkspaceId);
        var settings = new WorkerSettings(WorkerValues.Clean(request.Model), WorkerValues.Clean(request.Effort),
            McpServers: resolved, ChatMode: true, KeepSession: true, StreamText: true,
            ReadFolder: await AttachmentsFolderAsync(request.WorkspaceId, dir, ct).ConfigureAwait(false),
            NoFiles: HasNoFiles(request.RepoPath, request.WorkspaceId));
        return worker.Warm(request.WorkspaceId ?? "", dir, settings);
    }

    /// <summary>A chat outside a repository and a project runs in an empty folder: there is nothing to read.</summary>
    private static bool HasNoFiles(string? repoPath, string? workspaceId) =>
        string.IsNullOrWhiteSpace(repoPath) && string.IsNullOrWhiteSpace(workspaceId);

    private sealed record Snapshot(string Head, string Status);

    /// <summary>
    /// Null when the job cannot be answered in place and takes the usual path: no routed worker, one that does not
    /// answer in place or cannot run, or a base commit other than the one checked out (the folder shows other code).
    /// </summary>
    /// <param name="work">The job as the workers read it.</param>
    /// <param name="sessions">The other sessions of the project; read only when the job is answered here.</param>
    /// <param name="shutdown">Tells a shutdown apart from a user cancel.</param>
    public async Task<DirectAnswerOutcome?> TryAnswerAsync(
        string jobId, JobCreated job, JobCreated work, string? context, Func<Task<string?>> repoMap, Func<Task<BoardNote?>> sessions,
        CancellationToken ct, CancellationToken shutdown)
    {
        if (job.Decision is not { } decision
            || !job.AllowedWorkers.Contains(decision.Worker, StringComparer.OrdinalIgnoreCase)
            || !await CanAnswerAsync(jobId, decision.Worker, job, acquire: false, ct).ConfigureAwait(false))
            return null;

        if (!job.Chat)
        {
            var head = await _git.RunAsync(job.RepoPath, ["rev-parse", "HEAD"], ct).ConfigureAwait(false);
            if (!head.Success || !string.Equals(head.StdOut.Trim(), job.BaseCommit, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        var choice = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Subtask, jobId, SubtaskId, 1, 0, decision.Worker, decision.Model, decision.Effort,
                job.AllowedWorkers, job.ForceClaude, ReasonOf(decision)),
            ct).ConfigureAwait(false);
        if (!choice.Proceed)
            return new DirectAnswerOutcome(null, choice.StopReason ?? JobScheduler.BudgetExceeded, JobScheduler.StopKind(choice.StopReason));

        // A budget swap may pick a worker that needs a checkout of its own.
        var route = choice.Route;
        if (job.Chat && !string.Equals(route.Worker, decision.Worker, StringComparison.OrdinalIgnoreCase))
            return new DirectAnswerOutcome(null, "O executor solicitado está indisponível. Selecione outro executor ou tente de novo.");
        if (!await CanAnswerAsync(jobId, route.Worker, job, acquire: true, ct).ConfigureAwait(false)
            || workers.Find(route.Worker) is not { } worker)
            return null;

        var taskId = Guid.CreateVersion7().ToString("N");
        var timeout = job.Question ? options.Value.QuestionTimeoutSeconds : options.Value.SubtaskTimeoutSeconds;
        var subtask = new Subtask(SubtaskId, "Answer the question", work.Prompt, [], [], "answered", worker.Name);
        // The servers of a chat and of a question about the folder; a job that changes files gets its own by kind (JobMcp).
        IReadOnlyList<ResolvedMcpServer>? resolvedMcp = null;

        if (job.WebSearch && (!options.Value.ClaudeWorker.AllowWebSearch || worker.Name != "claude"))
            return new DirectAnswerOutcome(null, "Pesquisa web indisponível. Selecione Claude ou desligue a pesquisa.");
        var (readServers, status) = await ReadServersAsync(worker.Name, job.McpServers, job.WorkspaceId, ct).ConfigureAwait(false);
        foreach (var group in status.Where(p => p.Value != "read").GroupBy(p => p.Value))
            await store.AppendAsync(jobId, JobEventTypes.McpSkipped,
                new McpSkipped(worker.Name, group.Select(p => p.Key).ToList(), group.Key),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        if (job.McpServers is { Count: > 0 } && status.Any(p => p.Value != "read"))
            return new DirectAnswerOutcome(null, "Conector solicitado sem acesso de leitura. Troque o executor ou remova o conector: "
                + string.Join(", ", status.Where(p => p.Value != "read").Select(p => $"{p.Key} ({p.Value})")));
        resolvedMcp = readServers.Count == 0 ? null : readServers;
        var isolated = job.Chat && !LocalReads(worker);
        var runDir = isolated ? ChatWorkDir(null)
            : !string.IsNullOrWhiteSpace(job.RepoPath) ? job.RepoPath : ChatWorkDir(job.WorkspaceId);
        var snapshot = new ChatContext();
        var projectContext = job.WorkspaceId is null ? null
            : await BuildProjectContextAsync(job.WorkspaceId, job.RepoPath, worker.Name, ct, job.Prompt, snapshot).ConfigureAwait(false);
        ChatContext.Seen? seen = null;

        // A worker that keeps sessions picks up the one the previous message of the thread left, when nothing changed.
        string? sessionKey = null;
        string? resume = null;
        // The list of the other sessions the resumed conversation already read.
        string? knownSessions = null;
        if (worker is ISessionWorker { ResumesSessions: true })
        {

            var keyContext = System.Text.Json.JsonSerializer.Serialize(new
            {
                snapshot.Version, job.WorkspaceId, job.RepoPath, job.WebSearch, route.Model, isolated, resolvedMcp
            });
            sessionKey = AnswerSessions.Key(job.Chat, null, job.Chat ? null : job.BaseCommit, keyContext);
            if (!string.IsNullOrWhiteSpace(job.ContinuesFrom))
            {
                var earlier = await store.ReadJobAsync(job.ContinuesFrom, ct: ct).ConfigureAwait(false);
                var previous = AnswerSessions.Find(earlier);
                if (AnswerSessions.CanResume(previous, worker.Name, runDir, sessionKey)
                    && !await AnswerSessions.MovedOnAsync(store, job.ContinuesFrom, previous!, jobId, ct).ConfigureAwait(false))
                {
                    resume = previous!.SessionId;
                    seen = earlier.LastOrDefault(e => e.Type == ChatContext.Event)?.GetPayload<ChatContext.Seen>();
                    knownSessions = earlier.LastOrDefault(e => e.Type == JobEventTypes.SessionsInjected)?.GetPayload<SessionsInjected>().Hash;
                }
            }
        }

        var allowWebSearch = job.WebSearch
            && options.Value.ClaudeWorker.AllowWebSearch
            && string.Equals(worker.Name, "claude", StringComparison.OrdinalIgnoreCase);

        string? fullPrompt = null;
        async Task<string> FullPromptAsync()
        {
            if (fullPrompt is not null)
                return fullPrompt;
            var built = SubtaskPrompt.Build(new SubtaskRunRequest(
                jobId, subtask, job.RepoPath, work.Prompt, job.BaseRef, job.BaseCommit, "", [], null, timeout,
                Question: job.Chat ? false : true,
                RepoMap: job.Chat || string.IsNullOrWhiteSpace(job.RepoPath) ? null : await repoMap().ConfigureAwait(false),
                Context: context,
                ProjectContext: projectContext,
                Chat: job.Chat,
                Memory: job.Chat || string.IsNullOrWhiteSpace(job.RepoPath) ? null : await recall.ForJobAsync(jobId, job, ct).ConfigureAwait(false),
                Sessions: (await sessions().ConfigureAwait(false))?.Text));
            return fullPrompt = allowWebSearch ? AppendWebSearchInstruction(built) : built;
        }

        // A resumed session already holds the context and the earlier turns: it gets only the new message and, when it
        // changed, the list of the other sessions. That list is never part of the key: it would end the session on each job.
        async Task<string> ResumedPromptAsync()
        {
            var built = SubtaskPrompt.BuildResumed(work.Prompt, question: !job.Chat,
                BoardText.Update(await sessions().ConfigureAwait(false), knownSessions));
            if (snapshot.Delta(seen) is { } delta) built = delta + "\n\n" + built;
            return allowWebSearch ? AppendWebSearchInstruction(built) : built;
        }
        var prompt = await (resume is null ? FullPromptAsync() : ResumedPromptAsync()).ConfigureAwait(false);
        var before = job.Chat || string.IsNullOrWhiteSpace(job.RepoPath) ? null : await SnapshotAsync(job.RepoPath, ct).ConfigureAwait(false);

        // The same events as a subtask, so usage, history, conversation and route are read as usual.
        await store.AppendAsync(jobId, JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled(SubtaskId, taskId, worker.Name, "", [], route),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        await store.AppendAsync(taskId, EventTypes.TaskCreated,
            new TaskCreated(job.RepoPath, prompt, worker.Name, null, timeout, job.BaseRef, job.BaseCommit,
                Title: subtask.Title, Model: route.Model, Effort: route.Effort),
            new EventScope(jobId, SubtaskId), CancellationToken.None).ConfigureAwait(false);

        async Task<(string? Answer, string? Partial, string? Failure, bool TimedOut, bool ExitNonZero, bool SessionUnusable)> RunOnceAsync(
            string dir, string runTaskId, string runPrompt, string? resumeSession)
        {
            try
            {
                var result = await RunWorkerAsync(jobId, runTaskId, worker, dir, runPrompt, timeout, route, ct, resolvedMcp, job.Chat, null,
                    sessionKey, resumeSession, job.WorkspaceId ?? "", allowWebSearch,
                    noFiles: isolated || job.Chat && HasNoFiles(job.RepoPath, job.WorkspaceId)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var report = WorkerStatus.Parse(result.FinalMessage);
                return (report.Message, report.Partial, FailureOf(result, report.Message, timeout),
                    result.TimedOut, result.ExitCode != 0, resumeSession is not null && result.SessionUnusable);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (shutdown.IsCancellationRequested)
                    await AppendAsync(runTaskId, EventTypes.TaskFailed, new TaskFailed(JobRunner.ShutdownReason, FailureCategoryClassifier.Classify(JobRunner.ShutdownReason))).ConfigureAwait(false);
                else
                    await AppendAsync(runTaskId, EventTypes.TaskCancelled, new TaskCancelled("Cancelled by request.")).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Job {JobId}: the direct answer failed", jobId);
                return (null, null, $"Unexpected error: {ex.Message}", false, false, false);
            }
        }

        // Fails the current task and starts another one, which answers with the full prompt and a session of its own.
        async Task RestartAsync(string reason, string repoPath, string newPrompt)
        {
            await AppendAsync(taskId, EventTypes.TaskFailed, new TaskFailed(reason, FailureCategoryClassifier.Classify(reason))).ConfigureAwait(false);
            taskId = Guid.CreateVersion7().ToString("N");
            await store.AppendAsync(taskId, EventTypes.TaskCreated,
                new TaskCreated(repoPath, newPrompt, worker.Name, null, timeout, job.BaseRef, job.BaseCommit,
                    Title: subtask.Title, Model: route.Model, Effort: route.Effort),
                new EventScope(jobId, SubtaskId), CancellationToken.None).ConfigureAwait(false);
            // The draft of the first attempt is discarded: the question is answered again.
            hub.Publish(StreamEvent.Transient(taskId, EventTypes.AnswerDelta, time.GetUtcNow(),
                new AnswerDelta("", Reset: true), jobId, SubtaskId));
        }

        var (answer, partial, failure, timedOut, exitNonZero, sessionUnusable) =
            await RunOnceAsync(runDir, taskId, prompt, resume).ConfigureAwait(false);

        // The session is gone or belongs to another account: the agent never started, so it is asked again from scratch.
        if (sessionUnusable)
        {
            seen = null;
            var newPrompt = await FullPromptAsync().ConfigureAwait(false);
            await RestartAsync(failure ?? "the previous session could not be resumed", job.RepoPath, newPrompt).ConfigureAwait(false);
            (answer, partial, failure, timedOut, exitNonZero, _) =
                await RunOnceAsync(runDir, taskId, newPrompt, null).ConfigureAwait(false);
        }

        // Checked after a failed run too: a change in the user's folder matters more than why the worker failed.
        if (before is not null)
        {
            try
            {
                if (await SnapshotAsync(job.RepoPath, CancellationToken.None).ConfigureAwait(false) != before)
                    failure = RepoChangedReason;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Job {JobId}: could not check {Repo} after the answer", jobId, job.RepoPath);
                failure = $"could not check the repository after the answer: {ex.Message}";
            }
        }

        // The folder changed (the user kept working, or the worker wrote): the question is answered again, at the base
        // commit, in the shared worktree. The folder itself is never touched.
        // Never after a run with MCP servers: it would repeat what was already done outside.
        if (failure == RepoChangedReason && pool is not null && resolvedMcp is null)
        {
            SharedWorktreeLease? lease = null;
            try
            {
                lease = await pool.TryAcquireAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Job {JobId}: the shared worktree is not available for a second answer", jobId);
            }

            if (lease is not null)
            {
                await using (lease.ConfigureAwait(false))
                {
                    // Another folder than the one of any session: always the full prompt and a new session.
                    var newPrompt = await FullPromptAsync().ConfigureAwait(false);
                    await RestartAsync(RepoChangedReason, lease.Path, newPrompt).ConfigureAwait(false);
                    (answer, partial, failure, timedOut, exitNonZero, _) =
                        await RunOnceAsync(lease.Path, taskId, newPrompt, null).ConfigureAwait(false);
                }
            }
        }

        if (failure is null)
        {
            if (sessionKey is not null && job.WorkspaceId is not null)
                await store.AppendAsync(jobId, ChatContext.Event, snapshot.Remember(seen),
                    new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
            health?.RecordSuccess(worker.Name, route.Model);
            await AppendAsync(taskId, EventTypes.TaskCompleted, new TaskCompleted(true, false, Partial: partial)).ConfigureAwait(false);
            return new DirectAnswerOutcome(answer, null);
        }

        var failureClass = FailureClassifier.Classify(failure, timedOut).Class;
        var canHealthRecord = FailureClassifier.PunishesHealth(failureClass);
        // A quota exhaustion does not punish the health score, but the worker's circuit still has to open.
        if (canHealthRecord || failureClass == FailureClass.QuotaExhausted)
            health?.RecordFailure(worker.Name, failure, route.Model);

        await AppendAsync(taskId, EventTypes.TaskFailed, new TaskFailed(failure, FailureCategoryClassifier.Classify(failure))).ConfigureAwait(false);

        if (!job.Chat && !job.WebSearch && failure != RepoChangedReason
            // Another worker would repeat what this one already did through the MCP servers.
            && resolvedMcp is null
            // A denied permission says nothing about the provider's health, but another worker may still answer.
            && (canHealthRecord || failureClass is FailureClass.QuotaExhausted or FailureClass.PermissionDenied
                || (exitNonZero && job.Decision?.AutoWorkers == true))
            && await HasFailoverCandidateAsync(job, worker.Name, ct).ConfigureAwait(false))
        {
            logger.LogWarning("Job {JobId}: direct answer by {Worker} failed ({Failure}); handing off to scheduler for failover.",
                jobId, worker.Name, failure);
            return null;
        }

        return new DirectAnswerOutcome(answer, failure, WorkerFailures.SaysOutOfCredit(failure) ? WorkerFailures.OutOfCredit : null);
    }

    private async Task<bool> HasFailoverCandidateAsync(JobCreated job, string failedWorker, CancellationToken ct)
    {
        var pool = (job.Decision?.AutoWorkers == true
                ? catalog.All.Select(e => e.Name)
                    .Where(w => !ReservedWorkers.Blocks(w, options.Value, job.Decision.Complexity, job.ForceClaude))
                : job.AllowedWorkers)
            .Where(w => !string.Equals(w, failedWorker, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (pool.Count == 0)
            return false;

        try
        {
            var eligibility = await catalog.EligibleAsync(pool, job.ForceClaude, ct, job.PromptTokens).ConfigureAwait(false);
            return eligibility.Eligible.Any(e => !string.Equals(e.Name, failedWorker, StringComparison.OrdinalIgnoreCase)
                    && ContextFit.Fits(e, job.PromptTokens, options.Value.ContextRouting))
                || eligibility.Excluded.Any(x => !string.Equals(x.Name, failedWorker, StringComparison.OrdinalIgnoreCase)
                    && !WorkerExclusions.CannotRun(x.Reason)
                    && x.Reason is not WorkerExclusions.CircuitOpen and not WorkerExclusions.ContextTooSmall
                        and not WorkerExclusions.QuotaExhausted);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// The worker is registered with an executable, answers in place, fits the prompt, has no open circuit and its budget
    /// is not refused. These are asked directly: the catalog never leaves its choice empty, so asking it about a single
    /// worker would say yes to one whose circuit is open. <paramref name="acquire"/> takes the half-open probe, only for
    /// the worker that will run.
    /// </summary>
    private async Task<bool> CanAnswerAsync(string jobId, string worker, JobCreated job, bool acquire, CancellationToken ct)
    {
        var entry = catalog.Get(worker);
        if (!entry.Enabled || !entry.AnswersInPlace || !ContextFit.Fits(entry, job.PromptTokens, options.Value.ContextRouting))
            return false;
        try
        {
            if (workers.Find(worker) is not { } registered
                || (registered is IExecutableWorker cli && ExecutableResolver.Resolve(cli.Executable) is null))
                return false;

            if (health is not null && !(acquire ? health.TryAcquire(worker) : health.IsAvailable(worker)))
                return false;

            if (budget is not null)
            {
                var decision = await budget.CheckWorkerAsync(worker, [worker], jobId, SubtaskId, job.ForceClaude, ct)
                    .ConfigureAwait(false);
                if (decision.Action == BudgetAction.Refuse)
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not check whether {Worker} can answer", worker);
            return false;
        }
    }

    private async Task<Snapshot> SnapshotAsync(string repo, CancellationToken ct)
    {
        var head = await _git.RunCheckedAsync(repo, ["rev-parse", "HEAD"], ct).ConfigureAwait(false);
        // No optional locks: reading must not rewrite the user's index. Every untracked file is listed, so a new one
        // inside an already untracked folder is seen.
        var status = await _git.RunCheckedAsync(
            repo, ["--no-optional-locks", "status", "--porcelain", "--untracked-files=all"], ct).ConfigureAwait(false);
        return new Snapshot(head.Trim(), status);
    }

    private async Task<WorkerResult> RunWorkerAsync(
        string jobId, string taskId, IWorker worker, string repo, string prompt, int timeoutSeconds,
        RouteResolution route, CancellationToken ct,
        IReadOnlyList<ResolvedMcpServer>? mcpServers = null, bool chat = false, McpApprovalEndpoint? approval = null,
        string? sessionKey = null, string? resumeSession = null, string? warmKey = null, bool allowWebSearch = false,
        bool noFiles = false)
    {
        using var role = FreeCallScope.EnterRole(FreeCallRoles.Worker);
        using var slot = slots is null ? null : await slots.AcquireAsync(ct).ConfigureAwait(false);
        // A conversation with no model asked for may take another one than the rest of the worker's runs.
        var model = WorkerValues.Clean(route.Model)
            ?? (chat ? WorkerValues.Clean((worker as IChatModelDefault)?.DefaultChatModel) : null);
        var effort = WorkerValues.Clean(route.Effort)
            ?? (chat ? WorkerValues.Clean((worker as IChatModelDefault)?.DefaultChatEffort) : null);
        if (await Privacy.DataScope.PassAsync(options.Value, worker.Name, model ?? WorkerValues.Clean((worker as IWorkerDefaults)?.DefaultModel))
            .ConfigureAwait(false) is { } refusal)
            return new WorkerResult(-1, null, null, false, false, TimeSpan.Zero, ErrorTail: refusal, FailureReason: refusal);
        await AppendAsync(taskId, EventTypes.WorkerStarted, new WorkerStarted(worker.Name,
            model ?? WorkerValues.Clean((worker as IWorkerDefaults)?.DefaultModel),
            effort ?? WorkerValues.Clean((worker as IWorkerDefaults)?.DefaultEffort))).ConfigureAwait(false);

        void Publish(string type, object payload) =>
            hub.Publish(StreamEvent.Transient(taskId, type, time.GetUtcNow(), payload, jobId, SubtaskId));

        var readFolder = noFiles ? null : await AttachmentsFolderAsync(warmKey, repo, ct).ConfigureAwait(false);
        WorkerResult result;
        var activities = new WorkerActivityParser();
        var deltas = new AnswerDeltaParser();
        await using (var log = new WorkerLog(paths.WorkerLog(taskId), paths.WorkerStderrLog(taskId)))
        using (var calls = recorder?.Begin(jobId, taskId, SubtaskId, ToolCallSource.Answer, worker.Name))
        {
            result = await worker.RunAsync(
                repo,
                prompt,
                TimeSpan.FromSeconds(timeoutSeconds),
                async line =>
                {
                    // Chunks of a message that also arrives whole: only the text of the answer is taken from them.
                    if (line.Stream == OutputStream.StdOut && line.Text.StartsWith("{\"type\":\"stream_event\"", StringComparison.Ordinal))
                    {
                        if (deltas.Feed(line.Text) is { } chunk)
                            Publish(EventTypes.AnswerDelta, new AnswerDelta(chunk));
                        return;
                    }
                    await log.WriteAsync(line).ConfigureAwait(false);
                    if (line.Stream == OutputStream.StdOut)
                        calls?.Feed(line.Text);
                    // Live quota/rate-limit signals open the circuit before the run ends, as in TaskOrchestrator.
                    QuotaSignalParser.Report(health, worker.Name, route.Model, line.Text);
                    Publish(EventTypes.WorkerOutput, new
                    {
                        stream = line.Stream == OutputStream.StdOut ? "stdout" : "stderr",
                        line = line.Text,
                    });
                    if (line.Stream == OutputStream.StdOut && activities.Feed(line.Text) is { } activity)
                        Publish(EventTypes.WorkerActivity,
                            System.Text.Json.JsonSerializer.SerializeToElement(activity, System.Text.Json.JsonSerializerOptions.Web));
                    if (line.Stream == OutputStream.StdOut && deltas.Feed(line.Text) is { } delta)
                        Publish(EventTypes.AnswerDelta, new AnswerDelta(delta));
                },
                ct,
                new WorkerSettings(model, effort, McpServers: mcpServers, ChatMode: chat, McpApproval: approval,
                    ResumeSession: resumeSession, KeepSession: sessionKey is not null, StreamText: true, WarmKey: warmKey,
                    ReadFolder: readFolder, AllowWebSearch: allowWebSearch, NoFiles: noFiles)).ConfigureAwait(false);
        }

        await AppendAsync(taskId, EventTypes.WorkerFinished, new WorkerFinished(
            result.ExitCode,
            result.Tokens,
            (long)result.Duration.TotalMilliseconds,
            result.TimedOut,
            result.Cancelled,
            result.FinalMessage,
            result.EstimatedCostUsd,
            result.StepLimitHit,
            result.Quota,
            SessionId: result.SessionId,
            SessionDir: sessionKey is null ? null : repo,
            SessionKey: sessionKey,
            ResumedFrom: resumeSession,
            SessionCompacted: result.SessionCompacted)).ConfigureAwait(false);
        return result;
    }

    /// <summary>The same rules as a read-only task: the worker finished within its limits and answered.</summary>
    private static string? FailureOf(WorkerResult result, string? answer, int timeoutSeconds)
    {
        if (result.TimedOut)
            return $"Worker timed out after {timeoutSeconds}s; process tree killed.";
        if (result.StepLimitHit)
            return $"{WorkerFailures.MaxSteps}: step limit reached";
        if (result.FailureReason is not null)
        {
            return WorkerFailures.IsPermissionDenial(result.FailureReason)
                ? $"{WorkerFailures.Denied}: {result.FailureReason}"
                : result.FailureReason;
        }
        var answered = !string.IsNullOrWhiteSpace(answer);
        if (result.ExitCode != 0)
        {
            return answered
                ? $"Worker exited with code {result.ExitCode}: {answer}"
                : $"Worker exited with code {result.ExitCode} without an answer.";
        }
        return answered ? null : "Worker finished without an answer.";
    }

    /// <summary>Why the routed worker is the planned one.</summary>
    private static string ReasonOf(RouteDecision decision) =>
        decision.Source == ClaudeRouter.Source ? RouteReasons.Router
        : decision.Source == RouteReasons.Advisor ? RouteReasons.Advisor
        : decision.Reason == JobService.ExplicitRequestReason ? RouteReasons.Request
        : RouteReasons.Rules;

    private static string AppendWebSearchInstruction(string prompt)
    {
        const string block =
            "\n\n## Pesquisa na web\nVocê pode usar a ferramenta WebSearch para consultar informações na web. Sempre que usá-la, liste as fontes consultadas (título e URL) na resposta.";
        var marker = prompt.IndexOf(WorkerStatus.Instruction, StringComparison.Ordinal);
        return marker >= 0
            ? prompt[..marker].TrimEnd() + block + "\n\n" + prompt[marker..]
            : prompt.TrimEnd() + block;
    }

    private Task AppendAsync<T>(string taskId, string type, T payload) =>
        store.AppendAsync(taskId, type, payload, CancellationToken.None);
}
