using Capataz.Core.Approvals;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>The servers a worker gets, and the ones left out: not supported by the worker, or not answering.</summary>
public sealed record McpSelection(
    IReadOnlyList<ResolvedMcpServer> Servers, IReadOnlyList<string> Unsupported, IReadOnlyList<string> Unreachable);

/// <summary>What a run of a job may use besides its files.</summary>
/// <param name="Commands">Null when the run is not restricted.</param>
/// <param name="Networked">Servers left out because the worker has a network of its own.</param>
public sealed record JobTools(CommandPolicy? Commands, McpSelection Mcp, IReadOnlyList<string> Networked)
{
    public static JobTools Unrestricted { get; } = new(null, new McpSelection([], [], []), []);
}

/// <summary>The command that starts <c>capataz mcp</c>; an empty <paramref name="Exe"/> when there is none.</summary>
public sealed record CapatazMcpCommand(string Exe, IReadOnlyList<string> Args);

/// <summary>Decides the MCP servers and the commands of a run, from the job, its kind, the workspace and the configuration.</summary>
public sealed class JobMcp(
    IEventStore store, IOptions<CapatazOptions> options, IWorkspaceStore workspaces, IWorkerCatalog catalog, McpReachability reachability,
    CapatazMcpCommand capatazMcp, TeamRoster teams)
{
    /// <summary>The configured servers among <paramref name="chosen"/>; null inherits the workspace's list.</summary>
    public async Task<IReadOnlyList<ResolvedMcpServer>> ResolveAsync(
        IReadOnlyList<string>? chosen, string? workspaceId, CancellationToken ct)
    {
        // A list chosen for the turn wins even when empty ([] turns every MCP off).
        var names = chosen;
        if (names is null)
        {
            if (string.IsNullOrWhiteSpace(workspaceId) || workspaces is null)
                return [];
            names = (await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false))?.Workspace.McpServers;
        }
        var resolved = new List<ResolvedMcpServer>();
        foreach (var name in names ?? [])
        {
            if (string.IsNullOrWhiteSpace(name)
                || !options.Value.McpServers.TryGetValue(name.Trim(), out var cfg)
                || cfg is null
                || string.Equals(name.Trim(), McpAccess.ApprovalServer, StringComparison.OrdinalIgnoreCase))
                continue;
            resolved.Add(new ResolvedMcpServer(
                name.Trim(),
                string.IsNullOrWhiteSpace(cfg.Type) ? "http" : cfg.Type.Trim(),
                cfg.Url,
                cfg.Headers is { Count: > 0 } headers ? new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase) : null,
                cfg.Command,
                cfg.Args is { Count: > 0 } args ? args.ToList() : null,
                cfg.Env is { Count: > 0 } env ? new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase) : null,
                cfg.ReadTools is { Count: > 0 } read ? read.ToList() : null,
                cfg.Trusted));
        }
        return resolved;
    }

    /// <summary>
    /// The servers <paramref name="worker"/> may receive: one that cannot ask the user only gets the trusted ones, and a
    /// server whose host does not answer is left out, since the worker would wait for its connection timeout.
    /// </summary>
    public async Task<McpSelection> SelectAsync(string worker, IReadOnlyList<ResolvedMcpServer> servers, CancellationToken ct)
    {
        if (servers.Count == 0)
            return new McpSelection([], [], []);
        var usable = McpAccess.Usable(catalog.Get(worker).Mcp, servers);
        var checks = await Task.WhenAll(usable.Select(s => reachability.IsReachableAsync(s, ct))).ConfigureAwait(false);
        return new McpSelection(
            [.. usable.Where((_, i) => checks[i])],
            [.. servers.Except(usable).Select(s => s.Name)],
            [.. usable.Where((_, i) => !checks[i]).Select(s => s.Name)]);
    }

    /// <summary>
    /// What a change of the job may use. Code, a question and a task without a job are not restricted and get no configured
    /// server; a code subtask, to ask and to check that it compiles, or a team member subtask with a credential may get the Capataz server.
    /// </summary>
    public async Task<JobTools> ToolsAsync(string? jobId, string worker, string? subtaskId, CancellationToken ct)
    {
        var tools = await KindToolsAsync(jobId, worker, ct).ConfigureAwait(false);
        if (await CapatazServerAsync(jobId, worker, subtaskId, ct).ConfigureAwait(false) is not { } capataz)
            return tools;
        // A server of the same name the user configured gives way to this one.
        var others = tools.Mcp.Servers.Where(s => !string.Equals(s.Name, McpAccess.CapatazServer, StringComparison.OrdinalIgnoreCase));
        return tools with { Mcp = tools.Mcp with { Servers = [.. others, capataz] } };
    }

    private async Task<ResolvedMcpServer?> CapatazServerAsync(string? jobId, string worker, string? subtaskId, CancellationToken ct)
    {
        // Without a catalog nothing is known of what the worker accepts.
        if (capatazMcp.Exe.Length == 0 || catalog is null
            || string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(subtaskId))
            return null;
        var events = await store.ReadAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>() is not { Question: false, Chat: false } job
            || !McpAccess.CanUse(catalog.Get(worker).Mcp, trusted: true))
            return null;
        var asking = options.Value.WorkerQuestions;
        var canAsk = asking.Enabled && asking.InjectCapatazMcp
            && WorkerQuestionBroker.CanBeAnswered(events)
            && JobKinds.Normalize(job.Kind) == JobKinds.Code;
        string? memberId = null;
        string? credential = null;
        if (job.Team is not null)
        {
            var run = await teams.GetAsync(jobId, ct).ConfigureAwait(false);
            memberId = run.Plan.Subtasks.FirstOrDefault(s => s.Id == subtaskId)?.Assignee;
            credential = memberId is null ? null : run.TokenFor(memberId);
        }
        var hasTeamCredential = memberId is not null && credential is not null;
        var canCompile = options.Value.Repair.WorkerCompileTool && asking.InjectCapatazMcp
            && JobKinds.Normalize(job.Kind) == JobKinds.Code;
        if (!canAsk && !hasTeamCredential && !canCompile)
            return null;
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CAPATAZ_JOB_ID"] = jobId,
            ["CAPATAZ_SUBTASK_ID"] = subtaskId,
            // The server that runs the job, also when it does not listen on the default port.
            ["CAPATAZ_URL"] = $"http://127.0.0.1:{options.Value.Port}",
        };
        if (!canAsk && !hasTeamCredential)
            env[McpAccess.CannotAskVariable] = "1";
        if (hasTeamCredential)
        {
            env["CAPATAZ_MEMBER_ID"] = memberId!;
            env["CAPATAZ_MEMBER_TOKEN"] = credential!;
        }
        return new ResolvedMcpServer(McpAccess.CapatazServer, "stdio",
            Command: capatazMcp.Exe, Args: capatazMcp.Args, Env: env, Trusted: true);
    }

    private async Task<JobTools> KindToolsAsync(string? jobId, string worker, CancellationToken ct)
    {
        if (await RestrictedAsync(jobId, ct).ConfigureAwait(false) is not { } found)
            return JobTools.Unrestricted;
        var (job, kind) = found;
        var commands = PolicyOf(kind);
        if (kind.McpServers.Count == 0)
            return new JobTools(commands, new McpSelection([], [], []), []);

        var allowed = kind.McpServers.Select(n => n.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var servers = (await ResolveAsync(job.McpServers, job.WorkspaceId, ct).ConfigureAwait(false))
            .Where(s => allowed.Contains(s.Name)).ToList();
        // A server that is not trusted, what the user's machine holds and a way out never meet in one run.
        var networked = servers.Count > 0 && catalog.Get(worker).Network ? servers.Where(s => !s.Trusted).ToList() : [];
        var selection = await SelectAsync(worker, [.. servers.Except(networked)], ct).ConfigureAwait(false);
        if (selection.Servers.Any(s => !s.Trusted))
            commands = CommandPolicy.None;
        return new JobTools(commands, selection, [.. networked.Select(s => s.Name)]);
    }

    /// <summary>The commands a repair of the job may run; null when it is not restricted.</summary>
    public async Task<CommandPolicy?> CommandsAsync(string? jobId, CancellationToken ct) =>
        await RestrictedAsync(jobId, ct).ConfigureAwait(false) is { } found ? PolicyOf(found.Kind) : null;

    /// <summary>The policy of a kind; null when its workers run any command.</summary>
    public static CommandPolicy? PolicyOf(KindOptions? kind) =>
        kind is null || string.Equals(kind.CommandPolicy?.Trim(), KindOptions.Open, StringComparison.OrdinalIgnoreCase)
            ? null
            : new CommandPolicy(kind.Commands);

    private async Task<(JobCreated Job, KindOptions Kind)?> RestrictedAsync(string? jobId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return null;
        var events = await store.ReadAsync(jobId, 0, ct).ConfigureAwait(false);
        return events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>() is { Question: false, Chat: false } job
            && options.Value.Kinds.For(job.Kind) is { } kind
                ? (job, kind)
                : null;
    }
}
