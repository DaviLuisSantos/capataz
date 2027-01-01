using System.Net;
using System.Text.Json.Serialization;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Projects;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

public sealed record FolderRequest(string? Path);

/// <param name="AutoMerge">Null keeps what is saved.</param>
public sealed record SaveProjectRequest(string? Path, string? TestCommand, string? BuildCommand, bool? AutoMerge = null);

public sealed record PickFolderRequest(string? InitialPath);

public sealed record SaveGroupsRequest(IReadOnlyList<ProjectGroup?>? Groups);

public sealed record WorkerUiInfo(
    string Name, string Description, string Billing, int CostRank, bool Direct, bool NeedsPlan, bool AnswersInPlace,
    bool Healthy = true, DateTimeOffset? CircuitOpenUntil = null, string? UnhealthyReason = null);

public sealed record PendingResponse(int Count);

/// <param name="Behind">Always written, also as null.</param>
public sealed record RemoteResponse([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] RemoteBehind? Behind);

/// <summary>Endpoints the web UI uses to remember folders, project groups and per-project commands (/ui/...).</summary>
public static class ProjectEndpoints
{
    public static IEndpointRouteBuilder MapProjectEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/local-git", LocalGitAsync);
        var ui = app.MapGroup("/ui");
        ui.MapGet("/folders", GetFoldersAsync);
        ui.MapPost("/folders", PostFolderAsync);
        ui.MapPost("/local-git", LocalGitAsync);
        ui.MapGet("/groups", GetGroupsAsync);
        ui.MapPut("/groups", PutGroupsAsync);
        ui.MapGet("/project", GetProjectAsync);
        ui.MapPut("/project", PutProjectAsync);
        ui.MapPost("/pick-folder", PickFolderAsync);
        ui.MapGet("/browse", Browse);
        ui.MapGet("/repos", GetRepositoriesAsync);
        ui.MapGet("/remote", GetRemoteAsync);
        ui.MapGet("/pending", GetPendingAsync);
        ui.MapGet("/workers", GetWorkers);
        return app;
    }

    private static IResult GetWorkers(IWorkerCatalog catalog, IWorkerHealth? health = null) => Results.Ok(
        catalog.Named.Select(w =>
        {
            var status = health?.GetStatus(w.Name);
            return new WorkerUiInfo(
                w.Name,
                w.Description,
                w.Billing.ToString().ToLowerInvariant(),
                w.CostRank,
                w.Direct,
                w.NeedsPlan,
                w.AnswersInPlace,
                status?.Healthy ?? true,
                status?.CircuitOpenUntil,
                status is { Healthy: false } ? Summarize(status.LastFailureReason) : null);
        }).ToList());

    private const int MaxReasonChars = 200;

    /// <summary>The first line of a failure reason, short enough to show in a list.</summary>
    private static string? Summarize(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return null;
        var line = reason.Trim().Split('\n', 2)[0].TrimEnd();
        return line.Length > MaxReasonChars ? line[..MaxReasonChars] : line;
    }

    private static async Task<IResult> GetFoldersAsync(ProjectStore store) => Results.Ok(await store.GetFoldersAsync());

    private static async Task<IResult> GetGroupsAsync(ProjectStore store) => Results.Ok(await store.GetGroupsAsync());

    private static async Task<IResult> PutGroupsAsync(SaveGroupsRequest? request, ProjectStore store) =>
        request?.Groups is { } groups
            ? Results.Ok(await store.SaveGroupsAsync(groups))
            : Results.ValidationProblem(new Dictionary<string, string[]> { ["groups"] = ["A lista de grupos é obrigatória."] });

    private static async Task<IResult> PostFolderAsync(
        FolderRequest? request, ProjectStore store, IOptions<CapatazOptions> options, CancellationToken ct)
    {
        if (request?.Path is not { } raw || string.IsNullOrWhiteSpace(raw))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["path"] = ["A pasta é obrigatória."] });
        var info = await InspectAsync(store, raw, ct);
        if (info.IsRepo)
            await store.RememberFolderAsync(info.Path);
        return Results.Ok(WithRefusal(info, options.Value, ct));
    }

    private static async Task<IResult> GetProjectAsync(
        string? path, ProjectStore store, IOptions<CapatazOptions> options, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["path"] = ["A pasta é obrigatória."] });
        return Results.Ok(WithRefusal(await InspectAsync(store, path, ct), options.Value, ct));
    }

    private static async Task<IResult> PutProjectAsync(SaveProjectRequest? request, ProjectStore store, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request?.Path))
            errors["path"] = ["A pasta é obrigatória."];
        // Both commands are optional: an empty test command means "this project has no tests" (jobs end unverified).
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var info = await InspectAsync(store, request!.Path!, ct);
        if (!info.IsRepo)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["path"] = ["Esta pasta não é um repositório git."] });

        await store.SaveCommandsAsync(info.Path, request.TestCommand, request.BuildCommand);
        if (request.AutoMerge is { } autoMerge)
            await store.SaveAutoMergeAsync(info.Path, autoMerge);
        return Results.Ok(await store.GetProjectAsync(info.Path, ct));
    }

    private static async Task<IResult> PickFolderAsync(
        HttpContext context, PickFolderRequest? request, IFolderPicker picker, ProjectStore store, CancellationToken ct)
    {
        // A dialog opens on the machine running the server, so only that machine may ask for it.
        if (!IsLocal(context))
            return LocalOnly();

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

    // The listing shows the server machine's folders, so it follows the same rule as the dialog.
    private static IResult Browse(HttpContext context, string? path)
    {
        if (!IsLocal(context))
            return LocalOnly();
        return FolderBrowser.List(path?.Trim().Trim('"')) is { } listing
            ? Results.Ok(listing)
            : Results.Problem(statusCode: 404, title: "Not found.", detail: "Pasta não encontrada.");
    }

    private static async Task<IResult> GetRepositoriesAsync(HttpContext context, ProjectStore store)
    {
        if (!IsLocal(context))
            return LocalOnly();
        return Results.Ok(FolderBrowser.FindRepositories((await store.GetFoldersAsync()).Recent));
    }

    private static bool IsLocal(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);

    private static IResult LocalOnly() =>
        Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Escolher pasta só é permitido a partir da própria máquina.");

    private static async Task<IResult> GetRemoteAsync(string? path, RemoteChecker remote, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["path"] = ["A pasta é obrigatória."] });
        // A folder that is missing, not a repository or offline simply has no warning.
        return Results.Ok(new RemoteResponse(await remote.CheckAsync(path.Trim().Trim('"'), ct)));
    }

    private static readonly PendingChanges Pending = new();

    private static async Task<IResult> GetPendingAsync(string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["path"] = ["A pasta é obrigatória."] });
        // A folder that is missing, not a repository or slow to answer simply has nothing pending.
        return Results.Ok(new PendingResponse(await Pending.CountAsync(path.Trim().Trim('"'), ct)));
    }

    /// <summary>The same check a job on the folder goes through, so the UI does not offer what would be refused.</summary>
    private static ProjectInfo WithRefusal(ProjectInfo info, CapatazOptions options, CancellationToken ct)
    {
        if (info.IsRepo || !Directory.Exists(info.Path))
            return info;
        if (!options.PlainFolders.Enabled)
            return info with { Refusal = $"'{info.Path}' is not a git repository and PlainFolders:Enabled is off." };
        try
        {
            return info with { Refusal = FolderAdoption.Refusal(info.Path, options.PlainFolders, ct) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only a hint for the UI: the job still goes through the check.
            return info;
        }
    }

    private static Task<ProjectInfo> InspectAsync(ProjectStore store, string raw, CancellationToken ct)
    {
        var path = raw.Trim().Trim('"');
        return Directory.Exists(path)
            ? store.GetProjectAsync(path, ct)
            : Task.FromResult(new ProjectInfo(path, Path.GetFileName(path.TrimEnd('\\', '/')), false, null, null, false));
    }

    private static async Task<IResult> LocalGitAsync(HttpContext context, LocalGitRequest request, ProjectStore store, CancellationToken ct)
    {
        // The web asks this of every change request, also from another machine: one that is not about local Git goes on as a job.
        if (LocalGitIntent.Parse(request.Prompt) is not { } intent)
        {
            return LocalGitIntent.BlockOf(request.Prompt) is { } block ? Blocked(block) : Results.Ok(new { matched = false });
        }
        static IResult Blocked(string code) => Results.Ok(LocalGitResult.Refused(LocalGitBlocks.Of(code)));
        try
        {
            if (!IsLocal(context))
            {
                return Blocked(LocalGitBlocks.NotLocal);
            }
            if (!RemoteAccess.IsLoopbackHost(context.Request.Host.Host))
            {
                return Results.BadRequest(new { detail = "Host is not loopback" });
            }
            if (context.Request.Headers.TryGetValue("Origin", out var originValues) && originValues.Count > 0)
            {
                var origin = originValues[0];
                if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
                {
                    return Results.BadRequest(new { detail = "Invalid Origin header" });
                }
                if (!string.Equals(originUri.Scheme, context.Request.Scheme, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(originUri.Authority, context.Request.Host.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    return Results.BadRequest(new { detail = "Origin mismatch" });
                }
            }
            var secFetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
            if (!string.IsNullOrEmpty(secFetchSite) && string.Equals(secFetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { detail = "Cross-site request" });
            }
            if (!context.Request.HasJsonContentType())
            {
                return Results.BadRequest(new { detail = "JSON content type required" });
            }
            if (string.IsNullOrWhiteSpace(request.RepoPath) || !Path.IsPathRooted(request.RepoPath))
            {
                return Results.BadRequest(new { detail = "Invalid RepoPath" });
            }
            // A page only reaches the projects the user opened. The CLI and MCP run as the user, who already has the folder.
            var fromBrowser = originValues.Count > 0 || !string.IsNullOrEmpty(secFetchSite);
            if (fromBrowser && !(await store.GetFoldersAsync()).Recent.Contains(Path.GetFullPath(request.RepoPath)))
            {
                return Blocked(LocalGitBlocks.UnknownFolder);
            }
            var result = await LocalGit.RunAsync(request, intent, ct);
            // Without the confirmation it is only the preview.
            if (!string.IsNullOrEmpty(request.Confirmation))
                AuditTrail.Mark(context, result.Pushed ? "git.push" : "git.commit", request.RepoPath, refused: result.Commit is null && !result.Pushed);
            return Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { detail = ex.Message });
        }
        catch (IOException ex)
        {
            return Results.BadRequest(new { detail = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { detail = ex.Message });
        }
    }
}
