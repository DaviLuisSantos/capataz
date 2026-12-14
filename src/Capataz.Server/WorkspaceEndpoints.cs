using System.Net;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Capataz.Server;

/// <summary>Endpoints para gerenciamento de Workspaces (Projetos) e Thread Metadata.</summary>
public static class WorkspaceEndpoints
{
    public static IEndpointRouteBuilder MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        var ws = app.MapGroup("/workspaces");
        ws.MapGet("/", GetWorkspacesAsync);
        ws.MapPost("/", CreateWorkspaceAsync);
        ws.MapGet("/{id}", GetWorkspaceAsync);
        ws.MapPut("/{id}", UpdateWorkspaceAsync);
        ws.MapDelete("/{id}", DeleteWorkspaceAsync);
        ws.MapPost("/{id}/context", AddContextItemAsync);
        ws.MapDelete("/{id}/context/{itemId}", RemoveContextItemAsync);

        var threads = app.MapGroup("/threads");
        threads.MapGet("/", GetThreadsAsync);
        threads.MapPatch("/{rootId}", PatchThreadAsync);
        threads.MapPost("/{rootId}/split", SplitThreadAsync);

        return app;
    }

    // ==================== WORKSPACES ====================

    private static async Task<IResult> GetWorkspacesAsync(IWorkspaceStore store, bool includeArchived = false, CancellationToken ct = default)
    {
        var workspaces = await store.ListAsync(includeArchived, ct);
        return Results.Ok(workspaces);
    }

    private static async Task<IResult> CreateWorkspaceAsync(IWorkspaceStore store, WorkspaceUpsert request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["O nome do workspace é obrigatório."] });

        if (request.MemoryMode is not null && !WorkspaceMemoryModes.IsValid(request.MemoryMode))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["memoryMode"] = ["MemoryMode inválido. Use 'inherit' ou 'project_only'."] });

        try
        {
            var workspace = await store.CreateAsync(request);
            return Results.Created($"/workspaces/{workspace.Workspace.Id}", workspace);
        }
        catch (ArgumentException ex)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [ex.ParamName ?? "error"] = [ex.Message] });
        }
    }

    private static async Task<IResult> GetWorkspaceAsync(IWorkspaceStore store, string id, CancellationToken ct = default)
    {
        var workspace = await store.GetAsync(id, ct);
        return workspace is not null ? Results.Ok(workspace) : Results.NotFound();
    }

    private static async Task<IResult> UpdateWorkspaceAsync(IWorkspaceStore store, string id, WorkspaceUpsert request, CancellationToken ct = default)
    {
        if (request.MemoryMode is not null && !WorkspaceMemoryModes.IsValid(request.MemoryMode))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["memoryMode"] = ["MemoryMode inválido. Use 'inherit' ou 'project_only'."] });

        var workspace = await store.UpdateAsync(id, request);
        return workspace is not null ? Results.Ok(workspace) : Results.NotFound();
    }

    private static async Task<IResult> DeleteWorkspaceAsync(IWorkspaceStore store, string id, CancellationToken ct = default)
    {
        var deleted = await store.DeleteAsync(id, ct);
        return deleted ? Results.Ok(new { deleted = true }) : Results.NotFound();
    }

    private static async Task<IResult> AddContextItemAsync(IWorkspaceStore store, string id, WorkspaceContextItemCreate request, CancellationToken ct = default)
    {
        if (!WorkspaceContextKinds.IsValid(request.Kind))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["kind"] = ["Kind inválido. Use 'repo_path' ou 'note'."] });
        if (string.IsNullOrWhiteSpace(request.Label))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["label"] = ["O label é obrigatório."] });
        if (string.IsNullOrWhiteSpace(request.Value))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["value"] = ["O valor é obrigatório."] });

        var item = await store.AddContextItemAsync(id, request, ct);
        return item is not null ? Results.Created($"/workspaces/{id}/context/{item.Id}", item) : Results.NotFound();
    }

    private static async Task<IResult> RemoveContextItemAsync(IWorkspaceStore store, string id, string itemId, CancellationToken ct = default)
    {
        var removed = await store.RemoveContextItemAsync(id, itemId, ct);
        return removed ? Results.NoContent() : Results.NotFound();
    }

    // ==================== THREADS ====================

    private static async Task<IResult> GetThreadsAsync(IThreadMetadataStore store, string? workspaceId = null, bool includeArchived = false, CancellationToken ct = default)
    {
        var threads = await store.ListAsync(workspaceId, includeArchived, ct);
        return Results.Ok(threads);
    }

    private static async Task<IResult> PatchThreadAsync(IThreadMetadataStore store, IWorkspaceStore wsStore, string rootId, ThreadMetadataPatch request, CancellationToken ct = default)
    {
        if (request.WorkspaceId is not null)
        {
            var ws = await wsStore.GetAsync(request.WorkspaceId, ct);
            if (ws is null)
                return Results.NotFound(new { error = $"Workspace '{request.WorkspaceId}' not found." });
        }

        try
        {
            var thread = await store.PatchAsync(rootId, request, ct);
            return Results.Ok(thread);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
    }

    private static async Task<IResult> SplitThreadAsync(IThreadMetadataStore store, IWorkspaceStore wsStore, IEventStore eventStore, string rootId, CancellationToken ct = default)
    {
        // Busca o thread metadata
        var thread = await store.GetAsync(rootId, ct);
        if (thread is null)
            return Results.NotFound(new { error = $"Thread '{rootId}' not found." });

        // Busca o job para obter RepoPath e BaseRef
        var events = await eventStore.ReadJobAsync(rootId, 0, ct);
        if (events.Count == 0)
            return Results.NotFound(new { error = $"Job events for '{rootId}' not found." });

        var createdEvent = events.FirstOrDefault(e => e.Type == Capataz.Core.Events.JobEventTypes.JobCreated);
        if (createdEvent is null)
            return Results.NotFound(new { error = $"JobCreated event for '{rootId}' not found." });

        var created = createdEvent.GetPayload<JobCreated>();
        var state = Capataz.Core.Jobs.JobProjection.Fold(events, DateTimeOffset.UtcNow);

        // Usa ConversationBuilder para gerar o resumo
        var summary = await Capataz.Core.Jobs.ConversationBuilder.BuildAsync(eventStore, rootId, 4000, ct);

        var seed = new Capataz.Core.Workspaces.ThreadSplitSeed(
            SourceRootJobId: rootId,
            WorkspaceId: thread.WorkspaceId,
            RepoPath: created.RepoPath,
            SuggestedBaseRef: state.IntegrationBranch ?? state.BaseRef,
            SummaryCheckpoint: summary?.Text ?? "",
            ContextCut: summary?.Cut ?? false);

        return Results.Ok(seed);
    }
}
