using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>A <see cref="RemoteGrant"/> without its hash. <paramref name="Parent"/> is the id of the token of a session.</summary>
public sealed record RemoteGrantView(
    string Id, string Kind, string? Name, string? Parent, string? Address, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <param name="MainToken">The id of the main token; null when it was never created.</param>
/// <param name="Actions">The last sensitive actions, newest first.</param>
public sealed record RemoteAccessView(
    bool Enabled, string? MainToken, IReadOnlyList<RemoteGrantView> Grants, IReadOnlyList<AuditEntry> Actions);

/// <summary>Who can come in from other machines and what was done; only from the server machine, like the other settings.</summary>
public static class RemoteAccessEndpoints
{
    private const int Shown = 50;

    public static IEndpointRouteBuilder MapRemoteAccessEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/remote/access", Get);
        app.MapDelete("/remote/access/{id}", Revoke);
        return app;
    }

    private static IResult Get(
        HttpContext context, RemoteToken main, RemoteGrants grants, AuditLog log, IOptions<CapatazOptions> options)
    {
        if (!ConfigEndpoints.IsLocal(context))
            return Forbidden();
        return Results.Ok(new RemoteAccessView(
            options.Value.Remote.Enabled,
            main.Current() is { } token ? AuditLog.TokenId(token) : null,
            [.. grants.List().Select(g => new RemoteGrantView(g.Id, g.Kind, g.Name, g.Parent?[..8], g.Address, g.CreatedAt, g.ExpiresAt))],
            [.. log.Last(Shown).Reverse()]));
    }

    private static IResult Revoke(HttpContext context, string id, RemoteGrants grants)
    {
        if (!ConfigEndpoints.IsLocal(context))
        {
            AuditTrail.Mark(context, "token.revoke", id, refused: true);
            return Forbidden();
        }
        var revoked = grants.Revoke(id);
        AuditTrail.Mark(context, "token.revoke", id, refused: revoked is null);
        return revoked is null ? Results.NotFound() : Results.NoContent();
    }

    private static IResult Forbidden() =>
        Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Ver e revogar acessos só é permitido a partir da própria máquina.");
}
