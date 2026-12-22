using Capataz.Core.Workers;

namespace Capataz.Core.Completions;

public sealed class OllamaCompletion(IOllamaClient client) : ITextCompletion
{
    public string Name => "ollama";

    public bool IsAvailable => client.IsEnabled;

    public bool UsesProcess => false;

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        if (!client.IsEnabled)
            return TextCompletionResult.Skipped("ollama is not enabled");
        var answer = await client.ChatAsync(
            request.Prompt, request.JsonSchema, request.Timeout, ct, request.Model, request.Think).ConfigureAwait(false);
        return TextCompletionResult.FromAnswer(
            answer.Content, answer.Error, answer.Tokens, 0m, request.Model ?? client.Model, answer.DurationMs);
    }
}

public sealed class GeminiCompletion(IGeminiClient client) : ITextCompletion
{
    public string Name => "gemini";

    public bool IsAvailable => client.IsAvailable;

    public bool UsesProcess => false;

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        if (!client.IsAvailable)
            return TextCompletionResult.Skipped("gemini is not available");
        var answer = await client.GenerateAsync(
            request.Prompt, request.JsonSchema, request.Timeout, ct, model: request.Model, thinkingLevel: request.Effort)
            .ConfigureAwait(false);
        return TextCompletionResult.FromAnswer(
            answer.Content, answer.Error, answer.Tokens, answer.CostUsd, request.Model ?? answer.Model, answer.DurationMs);
    }
}

public sealed class OpenRouterCompletion(IOpenRouterClient client) : ITextCompletion
{
    public string Name => "openrouter";

    public bool IsAvailable => client.IsEnabled;

    public bool UsesProcess => false;

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        if (!client.IsEnabled)
            return TextCompletionResult.Skipped("openrouter is not enabled");
        var answer = await client.ChatAsync(
            request.Prompt, request.JsonSchema, request.Timeout, ct, request.Model).ConfigureAwait(false);
        return TextCompletionResult.FromAnswer(
            answer.Content, answer.Error, answer.Tokens, 0m, answer.Model ?? request.Model ?? client.Model, answer.DurationMs);
    }
}

/// <summary>A provider with the OpenAI chat API by name (cerebras, groq...), see <see cref="CapatazOptions.OpenAiCompatible"/>.</summary>
public sealed class OpenAiCompatibleCompletion(OpenAiCompatibleClient client) : ITextCompletion
{
    public string Name => client.Name;

    public bool IsAvailable => client.IsAvailable;

    public bool UsesProcess => false;

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        if (!client.IsAvailable)
            return TextCompletionResult.Skipped($"{client.Name} is not available");
        var answer = await client.ChatAsync(
            request.Prompt, request.JsonSchema, request.Timeout, ct, request.Model).ConfigureAwait(false);
        return TextCompletionResult.FromAnswer(
            answer.Content, answer.Error, answer.Tokens, 0m, answer.Model ?? request.Model, answer.DurationMs);
    }
}
