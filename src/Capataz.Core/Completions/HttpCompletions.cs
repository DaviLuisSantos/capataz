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
        if (request.Images is { Count: > 0 })
            return TextCompletionResult.Skipped("ollama takes no images");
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

    public bool AcceptsImages => true;

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        if (!client.IsAvailable)
            return TextCompletionResult.Skipped("gemini is not available");
        var answer = request.Images is { Count: > 0 } images
            ? await client.GenerateWithImagesAsync(
                request.Prompt, images, request.JsonSchema, request.Timeout, ct, request.Model, request.Effort)
                .ConfigureAwait(false)
            : await client.GenerateAsync(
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

    public bool AcceptsImages => client.AcceptsImages;

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        if (!client.IsEnabled)
            return TextCompletionResult.Skipped("openrouter is not enabled");
        var images = request.Images is { Count: > 0 } list ? list : null;
        if (images is not null && !client.AcceptsImages)
            return TextCompletionResult.Skipped("openrouter has no vision model configured");
        var answer = images is null
            ? await client.ChatAsync(
                request.Prompt, request.JsonSchema, request.Timeout, ct, request.Model).ConfigureAwait(false)
            : await client.ChatWithImagesAsync(
                request.Prompt, images, request.JsonSchema, request.Timeout, ct, request.Model).ConfigureAwait(false);
        // With images the model asked for, or the first of the list, may not be one that was tried.
        var model = answer.Model ?? (images is null ? request.Model ?? client.Model : null);
        return TextCompletionResult.FromAnswer(
            answer.Content, answer.Error, answer.Tokens, 0m, model, answer.DurationMs);
    }
}

/// <summary>A provider with the OpenAI chat API by name (cerebras, groq...), see <see cref="CapatazOptions.OpenAiCompatible"/>.</summary>
public sealed class OpenAiCompatibleCompletion(OpenAiCompatibleClient client) : ITextCompletion
{
    public string Name => client.Name;

    public bool IsAvailable => client.IsAvailable;

    public bool UsesProcess => false;

    public bool AcceptsImages => client.AcceptsImages;

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        if (!client.IsAvailable)
            return TextCompletionResult.Skipped($"{client.Name} is not available");
        var images = request.Images is { Count: > 0 } list ? list : null;
        if (images is not null && !client.AcceptsImages)
            return TextCompletionResult.Skipped($"{client.Name} has no vision model configured");
        var answer = images is null
            ? await client.ChatAsync(
                request.Prompt, request.JsonSchema, request.Timeout, ct, request.Model).ConfigureAwait(false)
            : await client.ChatWithImagesAsync(
                request.Prompt, images, request.JsonSchema, request.Timeout, ct, request.Model).ConfigureAwait(false);
        return TextCompletionResult.FromAnswer(
            answer.Content, answer.Error, answer.Tokens, 0m,
            answer.Model ?? (images is null ? request.Model : null), answer.DurationMs);
    }
}
