using System.Net;
using Capataz.Core.Projects;

namespace Capataz.Server;

public sealed record FolderRequest(string? Path);

public sealed record SaveProjectRequest(string? Path, string? TestCommand, string? BuildCommand);

public sealed record PickFolderRequest(string? InitialPath);

/// <summary>Endpoints the web UI uses to remember folders and per-project commands (/ui/...).</summary>
public static class ProjectEndpoints
{
    public static IEndpointRouteBuilder MapProjectEndpoints(this IEndpointRouteBuilder app)
    {
        var ui = app.MapGroup("/ui");
        ui.MapGet("/folders", GetFoldersAsync);
        ui.MapPost("/folders", PostFolderAsync);
        ui.MapGet("/project", GetProjectAsync);
        ui.MapPut("/project", PutProjectAsync);
        ui.MapPost("/pick-folder", PickFolderAsync);
        return app;
    }

    private static async Task<IResult> GetFoldersAsync(ProjectStore store) => Results.Ok(await store.GetFoldersAsync());

    private static async Task<IResult> PostFolderAsync(FolderRequest? request, ProjectStore store, CancellationToken ct)
    {
        if (request?.Path is not { } raw || string.IsNullOrWhiteSpace(raw))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["path"] = ["A pasta é obrigatória."] });
        var info = await InspectAsync(store, raw, ct);
        if (info.IsRepo)
            await store.RememberFolderAsync(info.Path);
        return Results.Ok(info);
    }

    private static async Task<IResult> GetProjectAsync(string? path, ProjectStore store, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["path"] = ["A pasta é obrigatória."] });
        return Results.Ok(await InspectAsync(store, path, ct));
    }

    private static async Task<IResult> PutProjectAsync(SaveProjectRequest? request, ProjectStore store, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request?.Path))
            errors["path"] = ["A pasta é obrigatória."];
        if (string.IsNullOrWhiteSpace(request?.TestCommand))
            errors["testCommand"] = ["O comando de teste é obrigatório."];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var info = await InspectAsync(store, request!.Path!, ct);
        if (!info.IsRepo)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["path"] = ["Esta pasta não é um repositório git."] });

        await store.SaveCommandsAsync(info.Path, request.TestCommand, request.BuildCommand);
        return Results.Ok(await store.GetProjectAsync(info.Path, ct));
    }

    private static async Task<IResult> PickFolderAsync(
        HttpContext context, PickFolderRequest? request, IFolderPicker picker, ProjectStore store, CancellationToken ct)
    {
        // A dialog opens on the machine running the server, so only that machine may ask for it.
        if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
            return Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Escolher pasta só é permitido a partir da própria máquina.");

        var result = await picker.PickAsync(request?.InitialPath, ct);
        switch (result.Status)
        {
            case FolderPickStatus.Picked when !string.IsNullOrWhiteSpace(result.Path):
                var info = await InspectAsync(store, result.Path, ct);
                if (info.IsRepo)
                    await store.RememberFolderAsync(info.Path);
                return Results.Ok(new { path = result.Path });
            case FolderPickStatus.Unsupported:
                return Results.Problem(statusCode: 501, title: "Not implemented.", detail: result.Message ?? UnsupportedFolderPicker.UnsupportedMessage);
            default:
                return Results.NoContent();
        }
    }

    private static Task<ProjectInfo> InspectAsync(ProjectStore store, string raw, CancellationToken ct)
    {
        var path = raw.Trim().Trim('"');
        return Directory.Exists(path)
            ? store.GetProjectAsync(path, ct)
            : Task.FromResult(new ProjectInfo(path, Path.GetFileName(path.TrimEnd('\\', '/')), false, null, null, false));
    }
}
