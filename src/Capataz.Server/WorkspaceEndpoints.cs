using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>Endpoints para gerenciamento de Workspaces (Projetos) e Thread Metadata.</summary>
public static class WorkspaceEndpoints
{
    /// <summary>
    /// One entry of the MCP server catalog as exposed to the UI: name, transport and target only.
    /// Headers and environment (which may carry credentials) are never included.
    /// </summary>
    public sealed record McpServerCatalogItem(string Name, string Type, string? Url, string? Command);

    public static IEndpointRouteBuilder MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        var ws = app.MapGroup("/workspaces");
        ws.MapGet("/", GetWorkspacesAsync);
        ws.MapPost("/", CreateWorkspaceAsync);
        ws.MapGet("/mcp-servers", GetMcpServersAsync);
        ws.MapGet("/{id}", GetWorkspaceAsync);
        ws.MapPut("/{id}", UpdateWorkspaceAsync);
        ws.MapDelete("/{id}", DeleteWorkspaceAsync);
        ws.MapPost("/{id}/pause", PauseWorkspaceAsync);
        ws.MapPost("/{id}/resume", ResumeWorkspaceAsync);
        ws.MapPost("/{id}/context", AddContextItemAsync);
        ws.MapGet("/{id}/context-budget", GetContextBudgetAsync);
        ws.MapPatch("/{id}/context/{itemId}", UpdateContextItemAsync);
        ws.MapDelete("/{id}/context/{itemId}", RemoveContextItemAsync);
        ws.MapPost("/{id}/instructions/refresh", RefreshInstructionsAsync);
        ws.MapPost("/{id}/instructions/accept", AcceptInstructionsAsync);
        ws.MapPost("/{id}/instructions/discard", DiscardInstructionsAsync);
        ws.MapPost("/{id}/instructions/revert", RevertInstructionsAsync);
        ws.MapPost("/{id}/files", UploadFileAsync);
        ws.MapGet("/{id}/files/{itemId}", GetContextFileAsync);
        ws.MapGet("/{id}/files/{itemId}/raw", GetRawFileAsync);
        ws.MapPut("/{id}/files/{itemId}", UpdateContextFileAsync);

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

    private static Task<IResult> GetMcpServersAsync(IOptions<CapatazOptions> options)
    {
        var items = options.Value.McpServers
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new McpServerCatalogItem(
                kv.Key,
                string.IsNullOrWhiteSpace(kv.Value.Type) ? "http" : kv.Value.Type.Trim(),
                kv.Value.Url,
                kv.Value.Command))
            .ToList();
        return Task.FromResult(Results.Ok(items));
    }

    private static async Task<IResult> CreateWorkspaceAsync(IWorkspaceStore store, WorkspaceUpsert request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["O nome do workspace é obrigatório."] });

        if (request.MemoryMode is not null && !WorkspaceMemoryModes.IsValid(request.MemoryMode))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["memoryMode"] = ["MemoryMode inválido. Use 'inherit' ou 'project_only'."] });

        if (request.DefaultMode is not null && !WorkspaceModes.IsValid(request.DefaultMode))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["defaultMode"] = ["DefaultMode inválido. Use 'code' ou 'chat'."] });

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

        if (request.DefaultMode is not null && !WorkspaceModes.IsValid(request.DefaultMode))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["defaultMode"] = ["DefaultMode inválido. Use 'code' ou 'chat'."] });

        try
        {
            var workspace = await store.UpdateAsync(id, request);
            return workspace is not null ? Results.Ok(workspace) : Results.NotFound();
        }
        catch (ArgumentException ex)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [ex.ParamName ?? "error"] = [ex.Message] });
        }
    }

    /// <summary>
    /// Pauses a project: its jobs wait and its automatic tasks call no model. <c>until</c> takes it back by itself; <c>running</c>
    /// says what becomes of the jobs already running: <c>finish</c> (the default) or <c>pause</c>.
    /// </summary>
    private static async Task<IResult> PauseWorkspaceAsync(
        ProjectPauses pauses, TimeProvider time, string id, PauseWorkspaceRequest? request, CancellationToken ct = default)
    {
        if (request?.Until is { } until && until <= time.GetUtcNow())
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["until"] = ["until must be in the future."] });
        if (request?.Running is not (null or "finish" or "pause"))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["running"] = ["running must be finish or pause."] });
        return await pauses.PauseAsync(id, request?.Reason, request?.Until, request?.Running == "pause", ct) is { } detail
            ? Results.Ok(detail) : Results.NotFound();
    }

    private static async Task<IResult> ResumeWorkspaceAsync(ProjectPauses pauses, string id, CancellationToken ct = default) =>
        await pauses.ResumeAsync(id, ct) is { } detail ? Results.Ok(detail) : Results.NotFound();

    private static async Task<IResult> DeleteWorkspaceAsync(
        IWorkspaceStore store, ProjectGate gate, string id, CancellationToken ct = default)
    {
        var deleted = await store.DeleteAsync(id, ct);
        // Without the project nothing holds its jobs.
        gate.Changed();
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

    /// <summary>
    /// Reports how the workspace context block spends its character budget. The built text itself is
    /// deliberately omitted: only per-item counts and flags are exposed, never the raw content.
    /// </summary>
    private static async Task<IResult> GetContextBudgetAsync(
        IWorkspaceStore store, DataPaths paths, IOptions<CapatazOptions> options, string id, CancellationToken ct = default)
    {
        var detail = await store.GetAsync(id, ct);
        if (detail is null)
            return Results.NotFound();

        var filesRoot = Path.Combine(paths.Root, "workspace-files", id);
        var report = await WorkspaceContextBuilder.BuildWithReportAsync(
            detail,
            detail.Workspace.RepoPath,
            options.Value.Workspaces.ContextMaxChars,
            options.Value.Workspaces.MaxContextFileChars,
            filesRoot,
            ct);

        return Results.Ok(new
        {
            totalChars = report.TotalChars,
            budgetChars = report.BudgetChars,
            instructionsChars = report.InstructionsChars,
            instructionsTruncated = report.InstructionsTruncated,
            items = report.Items,
        });
    }

    private static async Task<IResult> UpdateContextItemAsync(
        IWorkspaceStore store, string id, string itemId, WorkspaceContextItemPatch patch, CancellationToken ct = default)
    {
        try
        {
            var item = await store.UpdateContextItemAsync(id, itemId, patch, ct);
            return item is not null ? Results.Ok(item) : Results.NotFound();
        }
        catch (ArgumentException ex)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [ex.ParamName ?? "error"] = [ex.Message] });
        }
    }

    /// <summary>
    /// Returns the content of a note (its value) or an uploaded file (read from disk). Missing items and
    /// stored names that escape the workspace directory both yield 404.
    /// </summary>
    private static async Task<IResult> GetContextFileAsync(
        IWorkspaceStore store, WorkspaceFileStore fileStore, string id, string itemId, CancellationToken ct = default)
    {
        var detail = await store.GetAsync(id, ct);
        if (detail is null)
            return Results.NotFound();

        var item = detail.ContextItems.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
        if (item is null)
            return Results.NotFound();

        string? content;
        if (string.Equals(item.Kind, WorkspaceContextKinds.Note, StringComparison.OrdinalIgnoreCase))
        {
            content = item.Value;
        }
        else if (string.Equals(item.Kind, WorkspaceContextKinds.File, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                content = await fileStore.ReadTextFileAsync(id, item.Value, ct);
            }
            catch (ArgumentException)
            {
                return Results.NotFound();
            }
        }
        else
        {
            return Results.NotFound();
        }

        return content is not null
            ? Results.Ok(new { id = item.Id, label = item.Label, content, hash = WorkspaceFileStore.HashText(content) })
            : Results.NotFound();
    }

    /// <summary>
    /// Returns the bytes of a binary attachment with the same protective headers as artifacts. Missing items, text
    /// files and stored names that escape the workspace directory all yield 404.
    /// </summary>
    private static async Task<IResult> GetRawFileAsync(
        IWorkspaceStore store, WorkspaceFileStore fileStore, HttpResponse response, string id, string itemId, CancellationToken ct = default)
    {
        var detail = await store.GetAsync(id, ct);
        if (detail is null)
            return Results.NotFound();

        var item = detail.ContextItems.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
        if (item is null || !string.Equals(item.Kind, WorkspaceContextKinds.File, StringComparison.OrdinalIgnoreCase))
            return Results.NotFound();

        string? path;
        try
        {
            path = fileStore.BinaryPath(id, item.Value);
        }
        catch (ArgumentException)
        {
            return Results.NotFound();
        }
        if (path is null)
            return Results.NotFound();

        var head = new byte[4096];
        int read;
        try
        {
            await using var stream = File.OpenRead(path);
            read = await stream.ReadAsync(head, ct);
        }
        catch (IOException)
        {
            return Results.NotFound();
        }

        var mime = MimeSniffer.Detect(head.AsSpan(0, read), item.Label);
        foreach (var (name, value) in ArtifactEndpoints.ContentHeaders(mime, item.Label))
            response.Headers[name] = value;

        return TypedResults.PhysicalFile(path, mime, enableRangeProcessing: true);
    }

    /// <summary>
    /// Replaces the content of an uploaded file. A stale <c>expectedHash</c> yields 409 and nothing is written;
    /// missing items, items that are not files and escaping stored names yield 404.
    /// </summary>
    private static async Task<IResult> UpdateContextFileAsync(
        IWorkspaceStore store, WorkspaceFileStore fileStore, string id, string itemId, WorkspaceFileEdit request, CancellationToken ct = default)
    {
        if (request.Content is null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["content"] = ["O conteúdo do arquivo é obrigatório."] });
        if (string.IsNullOrWhiteSpace(request.ExpectedHash))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["expectedHash"] = ["O hash esperado é obrigatório."] });

        var detail = await store.GetAsync(id, ct);
        var item = detail?.ContextItems.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
        if (item is null || !string.Equals(item.Kind, WorkspaceContextKinds.File, StringComparison.OrdinalIgnoreCase))
            return Results.NotFound();

        WorkspaceFileUpdate update;
        try
        {
            update = await fileStore.UpdateTextFileAsync(id, item.Value, request.Content, request.ExpectedHash, ct);
        }
        catch (ArgumentException ex) when (ex.ParamName == "storedName")
        {
            return Results.NotFound();
        }
        catch (ArgumentException ex)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [ex.ParamName ?? "file"] = [ex.Message] });
        }

        return update.Status switch
        {
            WorkspaceFileUpdateStatus.Updated => Results.Ok(new { id = item.Id, label = item.Label, hash = update.Hash }),
            WorkspaceFileUpdateStatus.HashMismatch => Results.Conflict(new { error = "O arquivo mudou desde que foi aberto. Recarregue antes de salvar." }),
            _ => Results.NotFound(),
        };
    }

    private static async Task<IResult> RemoveContextItemAsync(IWorkspaceStore store, WorkspaceFileStore fileStore, string id, string itemId, CancellationToken ct = default)
    {
        var detail = await store.GetAsync(id, ct);
        if (detail is null)
            return Results.NotFound();

        var item = detail.ContextItems.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
        var removed = await store.RemoveContextItemAsync(id, itemId, ct);
        if (!removed)
            return Results.NotFound();

        if (item is not null && string.Equals(item.Kind, WorkspaceContextKinds.File, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                fileStore.DeleteFile(id, item.Value);
            }
            catch
            {
                // The context item is gone; a leftover file on disk must not fail the request.
            }
        }

        return removed ? Results.NoContent() : Results.NotFound();
    }

    // ==================== LIVING INSTRUCTIONS ====================

    private static async Task<IResult> RefreshInstructionsAsync(
        WorkspaceInstructionsSynthesizer synthesizer, ProjectGate gate, string id, InstructionsRefreshRequest? request, CancellationToken ct = default)
    {
        if (await gate.IsPausedAsync(id, ct))
            return Results.Problem(statusCode: 409, title: "Project paused.", detail: ProjectGate.Refusal);
        var result = await synthesizer.RefreshAsync(id, request?.ForceApply ?? false, ct);
        return result is not null ? Results.Ok(result) : Results.NotFound();
    }

    private static async Task<IResult> AcceptInstructionsAsync(IWorkspaceStore store, string id, CancellationToken ct = default)
    {
        var detail = await store.GetAsync(id, ct);
        if (detail is null)
            return Results.NotFound();
        if (string.IsNullOrWhiteSpace(detail.Workspace.PendingInstructions))
            return Results.Conflict(new { error = "Nenhuma proposta pendente para aplicar." });

        var accepted = await store.AcceptPendingInstructionsAsync(id, ct);
        return accepted is not null ? Results.Ok(accepted) : Results.NotFound();
    }

    private static async Task<IResult> DiscardInstructionsAsync(IWorkspaceStore store, string id, CancellationToken ct = default)
    {
        var detail = await store.GetAsync(id, ct);
        if (detail is null)
            return Results.NotFound();

        var discarded = await store.DiscardPendingInstructionsAsync(id, ct);
        return discarded is not null ? Results.Ok(discarded) : Results.NotFound();
    }

    private static async Task<IResult> RevertInstructionsAsync(IWorkspaceStore store, string id, CancellationToken ct = default)
    {
        var detail = await store.GetAsync(id, ct);
        if (detail is null)
            return Results.NotFound();
        if (string.IsNullOrWhiteSpace(detail.Workspace.Instructions) && string.IsNullOrWhiteSpace(detail.Workspace.PreviousInstructions))
            return Results.Conflict(new { error = "Nenhuma versão anterior para reverter." });

        var reverted = await store.RevertInstructionsAsync(id, ct);
        return reverted is not null ? Results.Ok(reverted) : Results.NotFound();
    }

    // ==================== UPLOADED FILES ====================

    private static async Task<IResult> UploadFileAsync(
        HttpRequest request, IWorkspaceStore store, WorkspaceFileStore fileStore, IOptions<CapatazOptions> options,
        string id, CancellationToken ct = default)
    {
        // Room for the multipart boundaries and the small text fields around the file.
        const long EnvelopeMarginBytes = 64 * 1024;
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            bodyLimit.MaxRequestBodySize = options.Value.Workspaces.MaxUploadedBinaryBytes + EnvelopeMarginBytes;

        string fileName;
        string? textContent = null;
        IFormFile? binaryFile = null;
        bool? pinned;

        if (request.HasFormContentType)
        {
            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync(ct);
            }
            catch (InvalidDataException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [ex.Message] });
            }

            var file = form.Files.GetFile("file");
            if (file is null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = ["A parte 'file' é obrigatória."] });

            pinned = null;
            if (form.TryGetValue("pinned", out var pinnedValues) && pinnedValues.Count > 0 && !string.IsNullOrWhiteSpace(pinnedValues[0]))
            {
                if (!bool.TryParse(pinnedValues[0], out var parsedPinned))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["pinned"] = ["O campo pinned deve ser true ou false."] });
                pinned = parsedPinned;
            }

            fileName = file.FileName;
            if (string.IsNullOrWhiteSpace(fileName))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["fileName"] = ["O nome do arquivo é obrigatório."] });

            if (WorkspaceFileStore.IsBinaryName(fileName))
            {
                binaryFile = file;
            }
            else
            {
                await using var stream = file.OpenReadStream();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                textContent = await reader.ReadToEndAsync(ct);
            }
        }
        else
        {
            WorkspaceFileUpload? upload;
            try
            {
                upload = await request.ReadFromJsonAsync<WorkspaceFileUpload>(ct);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["JSON inválido."] });
            }
            if (upload is null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["O corpo da requisição é obrigatório."] });

            if (string.IsNullOrWhiteSpace(upload.FileName))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["fileName"] = ["O nome do arquivo é obrigatório."] });
            if (upload.Content is null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["content"] = ["O conteúdo do arquivo é obrigatório."] });

            fileName = upload.FileName;
            textContent = upload.Content;
            pinned = upload.Pinned;
        }

        var detail = await store.GetAsync(id, ct);
        if (detail is null)
            return Results.NotFound();

        string storedName;
        try
        {
            if (binaryFile is not null)
            {
                await using var stream = binaryFile.OpenReadStream();
                storedName = await fileStore.SaveFileAsync(id, fileName, stream, ct);
            }
            else
            {
                storedName = await fileStore.SaveTextFileAsync(id, fileName, textContent!, ct);
            }
        }
        catch (ArgumentException ex)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [ex.ParamName ?? "file"] = [ex.Message] });
        }

        var item = await store.AddContextItemAsync(id, new WorkspaceContextItemCreate(
            WorkspaceContextKinds.File, fileName, storedName, pinned ?? false), ct);
        return item is not null
            ? Results.Created($"/workspaces/{id}/context/{item.Id}", item)
            : Results.NotFound();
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

/// <summary>Optional body of the instructions refresh endpoint.</summary>
public sealed record InstructionsRefreshRequest(bool? ForceApply = null);

/// <param name="Until">When the project goes on by itself; without it, a person resumes it.</param>
/// <param name="Running">What becomes of the jobs already running: finish (the default) or pause.</param>
public sealed record PauseWorkspaceRequest(string? Reason = null, DateTimeOffset? Until = null, string? Running = null);

/// <summary>Body of the workspace file upload endpoint.</summary>
public sealed record WorkspaceFileUpload(string FileName, string Content, bool? Pinned = null);

/// <summary>Body of the workspace file edit endpoint.</summary>
public sealed record WorkspaceFileEdit(string? Content, string? ExpectedHash);
