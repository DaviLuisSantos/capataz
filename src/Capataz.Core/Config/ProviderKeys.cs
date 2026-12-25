using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Capataz.Core.Config;

/// <summary>
/// An API key given on the settings screen: it goes to the environment variables the providers read, in this process
/// (so a restarted server inherits it) and, on Windows, in the user's saved variables (so the next start has it too).
/// </summary>
public static class ProviderKeys
{
    /// <summary>The variables that receive the key of <paramref name="provider"/>; empty when it takes none.</summary>
    public static IReadOnlyList<string> Variables(string provider, CapatazOptions options)
    {
        static string Or(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
        return provider.ToLowerInvariant() switch
        {
            "gemini" => [Or(options.Gemini.ApiKeyVariable, new GeminiOptions().ApiKeyVariable)],
            // The opencode CLI always reads OPENROUTER_API_KEY, whatever the name configured for the client.
            "openrouter" => new[] { Or(options.OpenRouter.ApiKeyVariable, new OpenRouterOptions().ApiKeyVariable), new OpenRouterOptions().ApiKeyVariable }
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            "anthropic" => [Or(options.Anthropic.ApiKeyVariable, new AnthropicOptions().ApiKeyVariable)],
            "dsh" => [Or(options.Dsh.ApiKeyVariable, new DshOptions().ApiKeyVariable)],
            // Groq, Cerebras and the other entries of OpenAiCompatible, by their own variable.
            _ => options.OpenAiCompatible.TryGetValue(provider, out var compatible) && !string.IsNullOrWhiteSpace(compatible.ApiKeyVariable)
                ? [compatible.ApiKeyVariable.Trim()]
                : [],
        };
    }

    /// <summary>A key is one line of printable text; anything else was pasted by mistake.</summary>
    public static bool IsPlausible(string? key) =>
        key is { Length: >= 8 and <= 512 } && key.All(c => c > ' ' && c < 127);

    /// <summary>Writes the key; true when it was also saved for the next starts (only Windows has the user's variables).</summary>
    public static bool Save(
        IEnumerable<string> variables, string key, Action<string, string?> setProcess, Action<string, string?>? setUser)
    {
        foreach (var name in variables)
        {
            setProcess(name, key);
            setUser?.Invoke(name, key);
        }
        return setUser is not null;
    }

    /// <summary><see cref="Save(IEnumerable{string}, string, Action{string, string?}, Action{string, string?}?)"/> on this machine.</summary>
    public static bool Save(IEnumerable<string> variables, string key) =>
        Save(variables, key, Environment.SetEnvironmentVariable,
            OperatingSystem.IsWindows() ? (name, value) => Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User) : null);
}

/// <summary>
/// OpenRouter's OAuth with PKCE: the user authorizes Capataz on openrouter.ai and comes back to a local address with a
/// code, which is exchanged for a key of their account. Only the last flow started is accepted, and for ten minutes.
/// </summary>
public sealed class OpenRouterAuth(HttpClient http, TimeProvider time)
{
    public const string AuthorizeUrl = "https://openrouter.ai/auth";
    public const string ExchangeUrl = "https://openrouter.ai/api/v1/auth/keys";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private (string Verifier, DateTimeOffset Expires, string? Tag)? _pending;

    /// <summary>Starts a flow: the address to send the user to. <paramref name="tag"/> comes back with the key.</summary>
    public string Start(string callbackUrl, string? tag = null)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        lock (_gate)
            _pending = (verifier, time.GetUtcNow() + Lifetime, tag);
        return $"{AuthorizeUrl}?callback_url={Uri.EscapeDataString(callbackUrl)}&code_challenge={challenge}"
               + "&code_challenge_method=S256&key_label=Capataz";
    }

    /// <summary>The key for <paramref name="code"/>, or the reason there is none. The flow ends either way.</summary>
    public async Task<(string? Key, string? Error, string? Tag)> ExchangeAsync(string? code, CancellationToken ct)
    {
        string? verifier = null, tag = null;
        lock (_gate)
        {
            if (_pending is { } p && p.Expires > time.GetUtcNow())
                (verifier, tag) = (p.Verifier, p.Tag);
            _pending = null;
        }
        var (key, error) = await ExchangeAsync(code, verifier, ct);
        return (key, error, tag);
    }

    private async Task<(string? Key, string? Error)> ExchangeAsync(string? code, string? verifier, CancellationToken ct)
    {
        if (verifier is null)
            return (null, "A conexão com o OpenRouter expirou ou não foi iniciada aqui. Comece de novo pela tela de provedores.");
        if (string.IsNullOrWhiteSpace(code))
            return (null, "O OpenRouter não devolveu o código de autorização.");

        try
        {
            using var response = await http.PostAsJsonAsync(ExchangeUrl,
                new ExchangeRequest(code, verifier, "S256"), ct);
            if (!response.IsSuccessStatusCode)
                return (null, $"O OpenRouter recusou a troca do código (HTTP {(int)response.StatusCode}).");
            var body = await response.Content.ReadFromJsonAsync<ExchangeResponse>(ct);
            return ProviderKeys.IsPlausible(body?.Key) ? (body!.Key, null) : (null, "O OpenRouter não devolveu uma chave.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return (null, $"Sem resposta do OpenRouter: {ex.Message}");
        }
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record ExchangeRequest(
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("code_verifier")] string CodeVerifier,
        [property: JsonPropertyName("code_challenge_method")] string CodeChallengeMethod);

    private sealed record ExchangeResponse([property: JsonPropertyName("key")] string? Key);
}
