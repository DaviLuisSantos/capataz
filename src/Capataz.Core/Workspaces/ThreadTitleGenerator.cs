using Capataz.Core.Completions;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workspaces;

/// <summary>
/// Generates short titles for root jobs (threads) based on the prompt.
/// Tries LLM providers first, falls back to deterministic heuristic.
/// </summary>
public sealed class ThreadTitleGenerator(
    IOptions<CapatazOptions> options,
    TextCompletionRegistry completions)
{
    /// <summary>The providers that write titles; the others of <c>Memory:Providers</c> are skipped.</summary>
    private static readonly string[] Writers = ["openrouter", "ollama", AnthropicOptions.ProviderName];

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
            if (!(Writers.Contains(provider) || options.Value.CompatibleProvider(provider) is not null) || completions.Find(provider) is not { IsAvailable: true } completion)
                continue;

            try
            {
                var title = await TryGenerateWithProviderAsync(completion, prompt, ct).ConfigureAwait(false);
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

    private async Task<string?> TryGenerateWithProviderAsync(ITextCompletion completion, string prompt, CancellationToken ct)
    {
        if (prompt.Length < MinPromptLengthForLlm)
            return null;

        var timeout = TimeSpan.FromSeconds(Math.Max(5,
            completion.Name == "openrouter" ? options.Value.OpenRouter.TimeoutSeconds :
            options.Value.CompatibleProvider(completion.Name) is { } compatible ? compatible.TimeoutSeconds :
            options.Value.Ollama.TimeoutSeconds));

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Resuma a tarefa abaixo em um título curto de 3-7 palavras (máx. 60 caracteres).");
        sb.AppendLine("Responda APENAS com JSON: { \"title\": string|null }");
        sb.AppendLine();
        sb.AppendLine($"Tarefa: {prompt}");

        var result = await completion.CompleteAsync(
            new TextCompletionRequest(sb.ToString(), TitleSchema, timeout, Model: completion.Name == AnthropicOptions.ProviderName ? options.Value.Anthropic.EffectiveTextModel() : null,
                    Think: false), ct).ConfigureAwait(false);
        if (!result.Success || string.IsNullOrWhiteSpace(result.Json))
            return null;

        using var doc = System.Text.Json.JsonDocument.Parse(result.Json);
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