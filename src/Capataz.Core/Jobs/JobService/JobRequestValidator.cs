using System.Globalization;
using Capataz.Core.Approvals;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Projects;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>The checks that need no router, lead or network: the request, the continued job and the repository.</summary>
internal sealed class JobRequestValidator(
    JobQueries queries,
    WorktreeManager worktrees,
    IOptions<CapatazOptions> options,
    WorkerSelection selection,
    IWorkspaceStore workspaces,
    IThreadMetadataStore threads)
{
    /// <summary>The acceptance of a subtask nobody wrote one for.</summary>
    internal const string DefaultAcceptance = "The request is done and the build and tests pass.";

    /// <summary>Stands for the worker a subtask of the caller does not name, until one is picked.</summary>
    private const string PendingWorker = "auto";

    /// <summary>
    /// The wait a new request asks for, each job once; null when it asks for none. Throws when a job does not exist or can no
    /// longer reach the condition.
    /// </summary>
    internal async Task<JobWait?> WaitOfAsync(CreateJobRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var until = WaitConditions.Normalize(request.WaitUntil);
        if (until is null)
            errors["waitUntil"] = [$"waitUntil must be {string.Join(", ", WaitConditions.All)}."];
        if (request.WaitFor is not { Count: > 0 } named)
        {
            if (!string.IsNullOrWhiteSpace(request.WaitUntil))
                errors["waitUntil"] = ["waitUntil needs waitFor."];
            return errors.Count > 0 ? throw new JobValidationException(errors) : null;
        }

        var jobs = named.Select(id => id?.Trim() ?? "").Distinct(StringComparer.Ordinal).ToList();
        foreach (var id in jobs)
        {
            if (await queries.GetAsync(id, ct).ConfigureAwait(false) is null)
                errors["waitFor"] = [$"No job with id '{id}'."];
            else if (until is not null)
            {
                var now = await JobChain.FollowAsync(id, queries.GetAsync, ct).ConfigureAwait(false);
                if (JobChain.Judge(now, await queries.GetAsync(now, ct).ConfigureAwait(false), until) is { Met: false } never)
                    errors["waitFor"] = [$"It would never start: {never.Reason}."];
            }
        }
        return errors.Count > 0 ? throw new JobValidationException(errors) : new JobWait(jobs, until!);
    }

    /// <summary>
    /// The checks of a request that is to wait. What it continues may not have a result yet: the rest is checked against its
    /// folder, and the whole request again when the wait ends.
    /// </summary>
    internal async Task<ValidatedRequest> ValidateWaitingAsync(CreateJobRequest request, JobWait wait, CancellationToken ct)
    {
        var checkedNow = request;
        if (request.ContinuesFrom?.Trim() is { } id && wait.Jobs.Contains(id)
            && await queries.GetAsync(id, ct).ConfigureAwait(false) is { } running
            && JobChain.Judge(id, running, WaitConditions.Completed).Met is null)
        {
            checkedNow = request with
            {
                ContinuesFrom = null,
                RepoPath = string.IsNullOrWhiteSpace(request.RepoPath) ? running.RepoPath : request.RepoPath,
                WorkspaceId = request.WorkspaceId ?? running.WorkspaceId,
                Chat = request.Chat ?? running.Chat,
            };
        }
        var validated = await ValidateAsync(checkedNow, ct).ConfigureAwait(false);
        return validated.Chat
            ? throw new JobValidationException(new Dictionary<string, string[]> { ["waitFor"] = ["A chat answers at once: it cannot wait for a job."] })
            : validated;
    }

    /// <summary>The checks that need no router, lead or network: the request, the continued job and the repository.</summary>
    internal async Task<ValidatedRequest> ValidateAsync(CreateJobRequest request, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(request.Profile))
            request = request with { Question = false, Chat = false, SkipPlan = false, Race = null };
        var errors = new Dictionary<string, string[]>();
        void Error(string field, string message) => errors[field] = [message];

        if (string.IsNullOrWhiteSpace(request.Prompt))
            Error("prompt", "A prompt is required.");
        else if (request.Question != true && request.Chat != true && LocalGitIntent.Refusal(request.Prompt) is { } refusal)
            Error("prompt", refusal);
        // The test command is optional: without one the job skips the final verification and ends "completed, unverified".

        var settings = options?.Value ?? new CapatazOptions();
        if (request.Approval is not (null or "automatic" or "staged"))
            Error("approval", "approval must be automatic or staged.");
        var approval = request.Approval ?? (SwarmModes.Normalize(request.Swarm ?? settings.Swarm.Mode) != SwarmModes.Off
            ? settings.Swarm.Approval : "automatic");
        var planOnly = request.PlanOnly == true || approval == "staged";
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
        // continued from) carries over. A job that failed after its integration left work to correct, and the continuation
        // starts there; one that failed before it, or was cancelled, only has the base it started from. A continuation that names another folder, or asks for none, builds on nothing
        // of the previous folder: it only needs the previous delivery to be settled.
        JobState? previous = null;
        string? unfinishedCommit = null;
        var switching = false;
        var detaching = false;
        if (!string.IsNullOrWhiteSpace(request.ContinuesFrom))
        {
            var id = request.ContinuesFrom.Trim();
            previous = await queries.GetAsync(id, ct).ConfigureAwait(false);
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
            else if ((LeftWork(previous) ? previous.IntegrationBranch : CarriedBranch(previous)) is { } carried
                && !await worktrees.BranchExistsAsync(previous.RepoPath, carried, ct).ConfigureAwait(false))
                Error("continuesFrom", $"The integration branch of job '{id}' no longer exists.");
            else if (DidNotComplete(previous) && !LeftWork(previous) && !string.IsNullOrWhiteSpace(previous.RepoPath)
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

        if (!string.IsNullOrWhiteSpace(request.VersionOf))
        {
            if (!string.IsNullOrWhiteSpace(request.ContinuesFrom))
                Error("versionOf", "versionOf is for a request that continues no job: two that continue the same job are already versions.");
            else if (await queries.GetAsync(request.VersionOf.Trim(), ct).ConfigureAwait(false) is null)
                Error("versionOf", $"No job with id '{request.VersionOf.Trim()}'.");
        }

        // The workspace of the request, or the one the thread belongs to now. A workspace that was inherited and no
        // longer exists is ignored; one that the request named must exist.
        var explicitWorkspace = !string.IsNullOrWhiteSpace(request.WorkspaceId);
        string? workspaceId = explicitWorkspace
            ? request.WorkspaceId!.Trim()
            : previous is not null ? await InheritedWorkspaceIdAsync(previous, ct).ConfigureAwait(false) : null;
        Workspaces.WorkspaceDetail? workspaceDetail = null;
        if (workspaceId is not null && workspaces is not null)
        {
            workspaceDetail = await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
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
        List<string> allowed = given is null ? [] : selection.ResolveWorkers(given, Error);

        // A continuation keeps the kind of its thread: a code thread in a chat workspace stays code.
        var isChat = request.Chat
            ?? (previous is not null
                ? previous.Chat
                : workspaceDetail is not null
                    && string.Equals(workspaceDetail.Workspace.DefaultMode, Workspaces.WorkspaceModes.Chat, StringComparison.OrdinalIgnoreCase));

        if (detaching && !isChat)
            Error("detachRepo", "Só uma conversa pode ficar sem pasta: detachRepo exige chat.");
        if (request.WebSearch == true && !isChat && request.Question != true)
            Error("webSearch", "WebSearch só é permitido em conversa (chat) ou pergunta (question), nunca em jobs que alteram arquivos.");

        if (request.WebSearch == true && !settings.ClaudeWorker.AllowWebSearch)
            Error("webSearch", "Pesquisa web desativada. Ative a pesquisa nas configurações ou remova o pedido de pesquisa.");
        if (request.WebSearch == true && given is { Count: > 0 } && !given.Contains("claude", StringComparer.OrdinalIgnoreCase))
            Error("webSearch", "Pesquisa web incompatível com o executor. Selecione Claude ou desative a pesquisa.");

        ValidateCallerFields(request, isChat, Error);

        string? repoRoot = null;
        string? baseCommit = null;
        string? testBase = null;
        var fromCheckout = false;
        var adoptFolder = false;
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
        else if (carriedOver is not null && LeftWork(carriedOver))
        {
            // Nothing accepted that work: the tests it changed are still judged against the base it started from.
            repoRoot = carriedOver.RepoPath;
            baseRef = carriedOver.IntegrationBranch!;
            baseCommit = carriedOver.IntegrationCommit!;
            testBase = carriedOver.TestBase ?? carriedOver.BaseCommit;
        }
        else if (carriedOver is not null && DidNotComplete(carriedOver) && !string.IsNullOrWhiteSpace(carriedOver.RepoPath))
        {
            repoRoot = carriedOver.RepoPath;
            baseRef = BaseRefOf(carriedOver);
            baseCommit = unfinishedCommit;
            testBase = carriedOver.TestBase;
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
            testBase = carriedOver.TestBase;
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
            if (repoRoot is not null)
            {
                baseCommit = await worktrees.ResolveCommitAsync(repoRoot, baseRef, ct).ConfigureAwait(false);
                fromCheckout = baseRef == "HEAD";
                // An adoption cancelled before its first commit: the state is committed when the job is prepared.
                if (baseCommit is null && fromCheckout && FolderAdoption.IsAdopted(repoRoot))
                    baseCommit = "";
                if (baseCommit is null)
                    Error("baseRef", $"'{baseRef}' does not resolve to a commit in {repoRoot}.");
            }
            else if (!settings.PlainFolders.Enabled || request.AdoptFolder != true)
                Error("repoPath", $"'{repoPath}' is not a git repository. To work on a folder without git, send "
                    + "adoptFolder: true with PlainFolders:Enabled on.");
            else if (FolderAdoption.Refusal(repoPath, settings.PlainFolders, ct) is { } refusal)
                Error("repoPath", refusal);
            else
            {
                // Only read here: the folder is adopted when the job is prepared, which is also when it gets a commit.
                repoRoot = Path.TrimEndingDirectorySeparator(RealPath.Resolve(repoPath));
                baseCommit = "";
                fromCheckout = true;
                adoptFolder = true;
                if (baseRef != "HEAD")
                    Error("baseRef", "A folder without git has no history yet: baseRef must be HEAD.");
            }
        }

        var kind = await ResolveKindAsync(request, previous, repoRoot, isChat, Error, ct).ConfigureAwait(false);

        if (errors.Count > 0)
            throw new JobValidationException(errors);

        // Inherit origin from parent job for continuations if not explicitly provided.
        // A request without origin is persisted as channel "api".
        var origin = request.Origin ?? previous?.Origin ?? new JobOrigin("api");

        // The tests that work changed stay allowed while nothing accepted it.
        var testsMayChange = (request.TestsMayChange ?? []).Select(ContextPacket.Normalize)
            .Concat(carriedOver is not null && (DidNotComplete(carriedOver) || ChangedNoFile(carriedOver)) ? carriedOver.TestsMayChange ?? [] : [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ValidatedRequest(request, settings, planOnly, race, previous, given, allowed, repoRoot!, baseRef, baseCommit!, workspaceId, isChat,
            workspaceDetail?.Workspace.DefaultModel, workersFromWorkspaceDefault, switching || detaching, fromCheckout, origin,
            request.McpServers ?? workspaceDetail?.Workspace.McpServers, kind, adoptFolder, testBase,
            testsMayChange.Count > 0 ? testsMayChange : null);
    }

    /// <summary>
    /// What the caller already decided: a plan takes the place of the lead, the loose fields only reach a run without one,
    /// and every path they name stays inside the repository.
    /// </summary>
    private void ValidateCallerFields(CreateJobRequest request, bool isChat, Action<string, string> error)
    {
        var plan = request.Plan;
        if (plan is not null)
        {
            if (request.PlanOnly == true)
                error("plan", "A plan of the request cannot be plan-only.");
            else if (request.Question == true)
                error("plan", "A question cannot have a plan.");
            else if (request.Race is > 1)
                error("plan", "A race cannot be combined with a plan.");
            else if (isChat)
                error("plan", "A chat cannot have a plan.");
            else if (request.SkipPlan == false)
                error("plan", "A plan takes the place of the lead: it cannot be combined with skipPlan: false.");
        }

        (string Field, bool Sent)[] loose =
        [
            ("files", request.Files is { Count: > 0 }),
            ("contextFiles", request.ContextFiles is { Count: > 0 }),
            ("decisions", request.Decisions?.Any(d => !string.IsNullOrWhiteSpace(d)) == true),
            ("acceptance", !string.IsNullOrWhiteSpace(request.Acceptance)),
        ];
        foreach (var (field, _) in loose.Where(f => f.Sent))
        {
            if (plan is not null)
                error(field, $"With a plan, {field} goes in its subtasks.");
            else if (request.SkipPlan != true)
                error(field, $"{field} needs skipPlan: true.");
        }

        void Paths(string field, string owner, IReadOnlyList<string>? paths, bool folders)
        {
            foreach (var path in paths ?? [])
            {
                var normal = ContextPacket.Normalize(path);
                if (!ContextPacket.IsSafe(folders ? normal.TrimEnd('/') : normal))
                    error(field, $"{owner}'{path}' is not a relative path inside the repository.");
            }
        }

        Paths("files", "", request.Files, folders: true);
        Paths("contextFiles", "", request.ContextFiles, folders: false);
        if (!string.IsNullOrWhiteSpace(request.Swarm) && !SwarmModes.All.Contains(request.Swarm.Trim(), StringComparer.OrdinalIgnoreCase))
            error("swarm", $"'{request.Swarm}' is not one of {string.Join(", ", SwarmModes.All)}.");
        if (request.TestsMayChange is { Count: > 0 } tests)
        {
            Paths("testsMayChange", "", tests, folders: false);
            if (request.Question == true || isChat)
                error("testsMayChange", "A question or a chat changes no tests.");
            else if (tests.FirstOrDefault(t => t?.IndexOfAny(['*', '?']) >= 0) is { } pattern)
                error("testsMayChange", $"'{pattern}' is a pattern: name each test file.");
        }
        if (plan is null)
            return;
        var subtasks = (plan.Subtasks ?? []).Where(s => s is not null).ToList();
        foreach (var s in subtasks)
        {
            Paths("plan", $"Subtask {s.Id}: ", s.Files, folders: true);
            Paths("plan", $"Subtask {s.Id}: ", s.ContextFiles, folders: false);
        }

        // The structure of the plan is checked now, so that a broken one is refused instead of failing the job later.
        var draft = PlanOf(plan, PendingWorker);
        var workers = draft.Subtasks.Where(s => s is not null).Select(s => s.Worker).ToList();
        if (PlanProblem(PlanValidator.Validate(draft, workers)) is { } problem)
            error("plan", problem);
        selection.ResolveWorkers([.. subtasks.Where(s => !string.IsNullOrWhiteSpace(s.Worker)).Select(s => s.Worker!)],
            (_, message) => error("plan", message));
    }

    /// <summary>The caller's plan as the job keeps it; <paramref name="worker"/> takes the subtasks that name none.</summary>
    internal static Plan PlanOf(CallerPlanRequest plan, string worker) => new(
        [.. (plan.Subtasks ?? []).Select(s => s is null ? null! : new Subtask(
            s.Id?.Trim() ?? "",
            s.Title ?? "",
            s.Description ?? "",
            [.. (s.Files ?? []).Select(ContextPacket.Normalize)],
            [.. (s.DependsOn ?? []).Select(d => d?.Trim() ?? "")],
            string.IsNullOrWhiteSpace(s.Acceptance) ? DefaultAcceptance : s.Acceptance,
            string.IsNullOrWhiteSpace(s.Worker) ? worker : s.Worker.Trim(),
            s.VerifyAlone ?? true,
            s.Decisions,
            s.ContextFiles is null ? null : [.. s.ContextFiles.Select(ContextPacket.Normalize)],
            Model: s.Model, Effort: s.Effort, RolePrompt: s.RolePrompt, Assignee: s.Assignee,
            Kind: s.Kind, Objective: s.Objective, InScope: s.InScope, Verify: s.Verify))],
        plan.Summary,
        plan.Atomic ?? false);

    /// <summary>Why a plan of the caller cannot run as it was written; null when it can.</summary>
    internal static string? PlanProblem(PlanValidationResult result) =>
        !result.IsValid ? string.Join("; ", result.Errors)
        : result.DroppedSubtasks.Count > 0
            ? $"Read-only subtasks are not allowed in a plan: {string.Join(", ", result.DroppedSubtasks)}."
            : null;

    /// <summary>
    /// The kind of the job: the request, else the thread, else the repository's <c>.capataz.json</c>, else code. A chat or
    /// a question delivers nothing: naming another kind for one is an error, and an inherited one does not apply.
    /// </summary>
    private async Task<string> ResolveKindAsync(CreateJobRequest request, JobState? previous, string? repoRoot, bool isChat,
        Action<string, string> error, CancellationToken ct)
    {
        var answers = isChat || request.Question == true;
        if (!string.IsNullOrWhiteSpace(request.Kind))
        {
            if (!JobKinds.IsKnown(request.Kind))
                error("kind", $"Unknown kind '{request.Kind}'.");
            else if (answers && JobKinds.Normalize(request.Kind) != JobKinds.Code)
                error("kind", "A chat or a question cannot have a kind other than code.");
            return JobKinds.Normalize(request.Kind);
        }

        if (answers)
            return JobKinds.Code;

        if (previous is not null)
        {
            // A question asked in the middle of a thread has no kind of its own: the one before it still holds.
            var source = previous;
            var seen = new HashSet<string>(StringComparer.Ordinal) { source.Id };
            while (source.Question && source.Kind == JobKinds.Code && !string.IsNullOrWhiteSpace(source.ContinuesFrom)
                && seen.Add(source.ContinuesFrom.Trim())
                && await queries.GetAsync(source.ContinuesFrom.Trim(), ct).ConfigureAwait(false) is { } parent)
                source = parent;
            return source.Kind;
        }

        if (string.IsNullOrWhiteSpace(repoRoot))
            return JobKinds.Code;
        string? configured = null;
        try
        {
            configured = RepoConfig.Load(repoRoot)?.Kind;
        }
        catch (InvalidDataException)
        {
            // An invalid file is reported by the steps that need its commands.
        }
        if (!JobKinds.IsKnown(configured))
            error("kind", $"Unknown kind '{configured}' in {RepoConfig.FileName}.");
        return JobKinds.Normalize(configured);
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
                || await queries.GetAsync(owner.ContinuesFrom.Trim(), ct).ConfigureAwait(false) is not { } parent)
                return true;
            owner = parent;
        }
        // Work that failed is not a delivery to settle; the one it was built on may still be.
        if (LeftWork(owner))
            return await HasPendingDeliveryAsync(owner, ct).ConfigureAwait(false);
        return !owner.Merged && !owner.Discarded;
    }

    /// <summary>A job that ended without finishing its work: it has no delivery.</summary>
    private static bool DidNotComplete(JobState job) => job.Status is JobStatus.Failed or JobStatus.Cancelled;

    /// <summary>A job that integrated its work and then failed its checks: the work is there to be corrected.</summary>
    private static bool LeftWork(JobState job) =>
        job is { Status: JobStatus.Failed, FailureKind: JobRunner.NeedsHuman, Discarded: false, IntegrationBranch: not null, IntegrationCommit: not null };

    private static string BaseRefOf(JobState job) => string.IsNullOrWhiteSpace(job.BaseRef) ? "HEAD" : job.BaseRef;

    /// <summary>
    /// The workspace a continuation of <paramref name="previous"/> belongs to: the one the thread (its root job) is in now,
    /// none when the thread was moved out of its workspace, else the one the job itself was made in.
    /// </summary>
    private async Task<string?> InheritedWorkspaceIdAsync(JobState previous, CancellationToken ct)
    {
        if (threads is not null)
        {
            var root = previous;
            var seen = new HashSet<string>(StringComparer.Ordinal) { root.Id };
            while (!string.IsNullOrWhiteSpace(root.ContinuesFrom) && seen.Add(root.ContinuesFrom.Trim())
                && await queries.GetAsync(root.ContinuesFrom.Trim(), ct).ConfigureAwait(false) is { } parent)
                root = parent;
            if (await threads.GetAsync(root.Id, ct).ConfigureAwait(false) is { } thread)
            {
                if (thread.WorkspaceId is not null)
                    return thread.WorkspaceId;
                if (thread.MovedFromWorkspaceId is not null)
                    return null;
            }
        }
        return previous.WorkspaceId;
    }

    /// <summary>A question, a planned-only job, or a change that ended without changing any file: there is nothing to build on.</summary>
    private static bool ChangedNoFile(JobState job) =>
        job.Question || job.NoChanges || job.Status == JobStatus.Planned;

}
