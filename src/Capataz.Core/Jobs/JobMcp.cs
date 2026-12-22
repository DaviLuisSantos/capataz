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

/// <summary>Decides the MCP servers and the commands of a run, from the job, its kind, the workspace and the configuration.</summary>
public sealed class JobMcp(
    IEventStore store, IOptions<CapatazOptions> options, IWorkspaceStore workspaces, IWorkerCatalog catalog, McpReachability reachability)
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
    /// What a change of the job may use. Code, a question and a task without a job are not restricted and get no server.
    /// </summary>
    public async Task<JobTools> ToolsAsync(string? jobId, string worker, CancellationToken ct)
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
