using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workspaces;

internal static class DshLead
{
    public static string ExtractJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "{}";
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start >= 0 && end > start)
            return text[start..(end + 1)];
        return text;
    }
}

/// <summary>
/// Generates short titles for root jobs (threads) based on the prompt.
/// Tries LLM providers first, falls back to deterministic heuristic.
/// </summary>
public sealed class ThreadTitleGenerator(
    IOptions<CapatazOptions> options,
    IOllamaClient? ollama = null,
    IOpenRouterClient? openRouter = null)
{
    private const int MaxTitleLength = 60;
    private const int MinPromptLengthForLlm = 50;

    private static readonly string TitleSchema = """
        {"type":"object","additionalProperties":false,"properties":{"title":{"type":["string","null"]}},"required":["title"]}
        """;

    public async Task<string?> GenerateAsync(string prompt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return null;

        // Try LLM providers in order
        foreach (var provider in options.Value.Memory.EffectiveProviders)
        {
            var enabled = provider switch
            {
                "openrouter" => openRouter is { IsEnabled: true },
                "ollama" => ollama is { IsEnabled: true },
                _ => false
            };

            if (!enabled)
                continue;

            try
            {
                var title = await TryGenerateWithProviderAsync(provider, prompt, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(title))
                    return Truncate(ExtractFirstSentence(title), MaxTitleLength);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Continue to next provider
            }
        }

        // Fallback: deterministic heuristic
        return FallbackTitle(prompt);
    }

    private async Task<string?> TryGenerateWithProviderAsync(string provider, string prompt, CancellationToken ct)
    {
        if (prompt.Length < MinPromptLengthForLlm)
            return null;

        var timeout = TimeSpan.FromSeconds(Math.Max(5,
            provider == "openrouter" ? options.Value.OpenRouter.TimeoutSeconds :
            options.Value.Ollama.TimeoutSeconds));

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Resuma a tarefa abaixo em um título curto de 3-7 palavras (máx. 60 caracteres).");
        sb.AppendLine("Responda APENAS com JSON: { \"title\": string|null }");
        sb.AppendLine();
        sb.AppendLine($"Tarefa: {prompt}");

        string? content = provider switch
        {
            "openrouter" => (await openRouter!.ChatAsync(sb.ToString(), TitleSchema, timeout, ct).ConfigureAwait(false)).Content,
            "ollama" => (await ollama!.ChatAsync(sb.ToString(), TitleSchema, timeout, ct, think: false).ConfigureAwait(false)).Content,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(content))
            return null;

        using var doc = System.Text.Json.JsonDocument.Parse(DshLead.ExtractJson(content));
        var root = doc.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            return null;

        if (root.TryGetProperty("title", out var el) && el.ValueKind == System.Text.Json.JsonValueKind.String)
            return el.GetString()?.Trim();

        return null;
    }

    private static string FallbackTitle(string prompt)
    {
        var firstSentence = ExtractFirstSentence(prompt);
        var trimmed = firstSentence.Trim();
        return Truncate(trimmed, MaxTitleLength);
    }

    private static string ExtractFirstSentence(string text)
    {
        // Find first sentence ending (. ! ?) followed by space or end
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if ((c == '.' || c == '!' || c == '?') && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1])))
            {
                return text[..(i + 1)];
            }
        }
        // No sentence ending found, return first line or whole text
        var newlineIndex = text.IndexOf('\n');
        return newlineIndex >= 0 ? text[..newlineIndex] : text;
    }

    private static string Truncate(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
            return text ?? "";
        return text[..(max - 1)].TrimEnd() + "…";
    }
}