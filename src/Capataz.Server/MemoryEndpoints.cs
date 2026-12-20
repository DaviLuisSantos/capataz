using Capataz.Core.Git;
using Capataz.Core.Memory;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;

namespace Capataz.Server;

/// <summary>Endpoints to review, search and evaluate the repository memory.</summary>
public static class MemoryEndpoints
{
    private const int DefaultRecall = 3;
    private const int MaxRecall = 10;

    public static IEndpointRouteBuilder MapMemoryEndpoints(this IEndpointRouteBuilder app)
    {
        var memory = app.MapGroup("/memory");
        memory.MapGet("/", ListAsync);
        memory.MapPut("/{id:long}", UpdateAsync);
        memory.MapPost("/{id:long}/approve", ApproveAsync);
        memory.MapPost("/{id:long}/reject", RejectAsync);
        memory.MapDelete("/{id:long}", DeleteAsync);
        memory.MapPost("/recall", RecallAsync);
        memory.MapPost("/eval/init", InitEvalAsync);
        memory.MapGet("/eval/report", GetEvalReportAsync);
        return app;
    }

    private static async Task<IResult> ListAsync(
        IRepoMemoryStore store, GitClient git, string? repoPath = null, string? workspaceId = null, string? status = null,
        int? max = null, CancellationToken ct = default)
    {
        var repoKey = string.IsNullOrWhiteSpace(repoPath) ? null : await RepoKeyAsync(git, repoPath, ct);
        var query = new MemoryQuery(
            repoKey,
            string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId,
            string.IsNullOrWhiteSpace(status) ? null : status);
        return Results.Ok(await store.ListAsync(max is { } n ? query with { Max = n } : query, ct));
    }

    private static async Task<IResult> UpdateAsync(
        IRepoMemoryStore store, TimeProvider time, long id, MemoryEdit request, CancellationToken ct = default)
    {
        if (request.Text is not null && string.IsNullOrWhiteSpace(request.Text))
            return Invalid("text", "O texto não pode ficar vazio.");
        if (HasSecret(request.Text))
            return Invalid("text", "O texto parece conter um segredo.");
        if (HasSecret(request.Reason))
            return Invalid("reason", "O motivo parece conter um segredo.");
        if (request.Kind is not (null or MemoryKinds.Fact or MemoryKinds.Decision or MemoryKinds.Pitfall))
            return Invalid("kind", "Kind inválido. Use 'fact', 'decision' ou 'pitfall'.");

        return await ApplyAsync(store, time, id, new MemoryPatch(request.Text, request.Reason, request.Kind), ct);
    }

    private static Task<IResult> ApproveAsync(IRepoMemoryStore store, TimeProvider time, long id, CancellationToken ct = default) =>
        ApplyAsync(store, time, id, new MemoryPatch(Status: MemoryStatuses.Active), ct);

    private static Task<IResult> RejectAsync(IRepoMemoryStore store, TimeProvider time, long id, CancellationToken ct = default) =>
        ApplyAsync(store, time, id, new MemoryPatch(Status: MemoryStatuses.Rejected), ct);

    private static async Task<IResult> DeleteAsync(IRepoMemoryStore store, long id, CancellationToken ct = default) =>
        await store.DeleteAsync(id, ct) ? Results.Ok(new { deleted = true }) : Results.NotFound();

    private static async Task<IResult> RecallAsync(
        IMemorySearch search, IWorkspaceStore workspaces, GitClient git, TimeProvider time, MemoryRecallRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.RepoPath))
            return Invalid("repoPath", "O repositório é obrigatório.");
        if (string.IsNullOrWhiteSpace(request.Query))
            return Invalid("query", "A consulta é obrigatória.");

        var workspaceId = string.IsNullOrWhiteSpace(request.WorkspaceId) ? null : request.WorkspaceId;
        var mode = workspaceId is null
            ? WorkspaceMemoryModes.Inherit
            : (await workspaces.GetAsync(workspaceId, ct))?.Workspace.MemoryMode ?? WorkspaceMemoryModes.Inherit;
        var max = request.Max is int asked && asked > 0 ? Math.Min(asked, MaxRecall) : DefaultRecall;

        return Results.Ok(await search.SearchAsync(new MemorySearchRequest(
            await RepoKeyAsync(git, request.RepoPath, ct), request.Query, time.GetUtcNow(), workspaceId, mode,
            Sources: request.Sources, Max: max), ct));
    }

    private static async Task<IResult> InitEvalAsync(MemoryEvaluator evaluator, bool force = false, CancellationToken ct = default) =>
        await evaluator.InitAsync(force, ct) is { } result
            ? Results.Ok(result)
            : Results.Conflict(new { error = $"{evaluator.FilePath} já existe. Use force para sobrescrever." });

    private static async Task<IResult> GetEvalReportAsync(MemoryEvaluator evaluator, CancellationToken ct = default) =>
        await evaluator.RunAsync(ct) is { } report ? Results.Ok(report) : Results.NotFound();

    private static async Task<IResult> ApplyAsync(
        IRepoMemoryStore store, TimeProvider time, long id, MemoryPatch patch, CancellationToken ct) =>
        await store.UpdateAsync(id, patch, time.GetUtcNow(), ct) is { } item ? Results.Ok(item) : Results.NotFound();

    private static bool HasSecret(string? text) => !string.Equals(SecretMask.Apply(text), text, StringComparison.Ordinal);

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    // A worker asks from inside its worktree; the memory is kept under the main repository.
    private static async Task<string> RepoKeyAsync(GitClient git, string repoPath, CancellationToken ct)
    {
        if (Directory.Exists(repoPath))
        {
            var common = await git.RunAsync(repoPath, ["rev-parse", "--git-common-dir"], ct);
            if (common.Success && common.StdOut.Trim() is { Length: > 0 } dir)
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir, Path.GetFullPath(repoPath)));
                // A bare repository has no checkout around its git directory.
                if (Path.GetFileName(full) == ".git" && Path.GetDirectoryName(full) is { } root)
                    return ArmStatistics.RepoKey(root);
            }
        }

        return ArmStatistics.RepoKey(repoPath);
    }
}

/// <summary>Body of the memory edit endpoint; a null field stays as it is.</summary>
public sealed record MemoryEdit(string? Text = null, string? Reason = null, string? Kind = null);

/// <summary>Body of the memory recall endpoint.</summary>
public sealed record MemoryRecallRequest(
    string? RepoPath, string? Query, string? WorkspaceId = null, IReadOnlyList<string>? Sources = null, int? Max = null);
