using Capataz.Core;
using Capataz.Core.Config;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>The answer of <c>POST /config/keys/{provider}</c>: the variables written and whether the key outlives a reboot.</summary>
public sealed record ProviderKeyResult(IReadOnlyList<string> Variables, bool Persisted);

/// <summary>The body of <c>POST /config/keys/{provider}</c>.</summary>
public sealed record ProviderKeyRequest(string? Key);

/// <summary>
/// Connecting a provider from the settings screen: its API key pasted, or, for OpenRouter, obtained through OAuth.
/// The key goes to the environment variables the provider reads (never to a config file nor to a response) and the
/// server asks for a restart, which picks it up. Accepted from this machine only.
/// </summary>
public static class ProviderKeyEndpoints
{
    /// <summary>Where the browser lands after OpenRouter: the providers page, told which item asked, so it can switch it on and restart.</summary>
    public static string AfterConnect(string provider) => $"/?connected={provider}#/config/basico/provedores";

    public static IEndpointRouteBuilder MapProviderKeyEndpoints(this IEndpointRouteBuilder app)
    {
        var config = app.MapGroup("/config");
        config.MapPost("/keys/{provider}", SaveKey);
        config.MapGet("/openrouter/connect", Connect);
        config.MapGet("/openrouter/callback", Callback);
        return app;
    }

    private static IResult SaveKey(
        HttpContext context, string provider, ProviderKeyRequest body, IOptions<CapatazOptions> options, ConfigState state)
    {
        if (!ConfigEndpoints.IsLocal(context))
            return Forbidden();
        var variables = ProviderKeys.Variables(provider, options.Value);
        if (variables.Count == 0)
            return Results.Problem(statusCode: 404, title: $"O provedor '{provider}' não recebe chave pela tela.");
        var key = body.Key?.Trim();
        if (!ProviderKeys.IsPlausible(key))
            return Results.Problem(statusCode: 400, title: "Chave inválida.", detail: "Cole a chave inteira, numa linha, sem espaços.");
        var persisted = ProviderKeys.Save(variables, key!);
        state.PendingRestart = true;
        return Results.Ok(new ProviderKeyResult(variables, persisted));
    }

    private static IResult Connect(HttpContext context, OpenRouterAuth auth, string? @for)
    {
        if (!ConfigEndpoints.IsLocal(context))
            return Forbidden();
        // OpenRouter accepts a callback on localhost at any port; the server only listens on loopback here.
        var port = context.Request.Host.Port ?? context.Connection.LocalPort;
        // The OpenCode item connects through OpenRouter too, and is the one to switch on afterwards.
        var tag = string.Equals(@for, "opencode", StringComparison.OrdinalIgnoreCase) ? "opencode" : "openrouter";
        return Results.Redirect(auth.Start($"http://localhost:{port}/config/openrouter/callback", tag));
    }

    private static async Task<IResult> Callback(
        HttpContext context, string? code, OpenRouterAuth auth, IOptions<CapatazOptions> options, ConfigState state, CancellationToken ct)
    {
        if (!ConfigEndpoints.IsLocal(context))
            return Forbidden();
        var (key, error, tag) = await auth.ExchangeAsync(code, ct);
        if (key is null)
            return Results.Problem(statusCode: 502, title: "Não foi possível conectar o OpenRouter.", detail: error);
        ProviderKeys.Save(ProviderKeys.Variables("openrouter", options.Value), key);
        state.PendingRestart = true;
        return Results.Redirect(AfterConnect(tag ?? "openrouter"));
    }

    private static IResult Forbidden() =>
        Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Conectar um provedor só é permitido a partir da própria máquina.");
}
