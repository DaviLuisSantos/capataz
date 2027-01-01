using Capataz.Core.Privacy;

namespace Capataz.Core.Completions;

/// <summary>
/// One read-only prompt that answers with a JSON object, on one provider. The caller keeps what it decides today: which
/// provider, the model, the timeout, the budget, the health and the process slot.
/// </summary>
public interface ITextCompletion
{
    string Name { get; }

    /// <summary>The client is enabled or the default executable exists; a call with its own executable does not depend on it.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Why no call can be made now, with <paramref name="executable"/> in place of the configured one of a CLI when it is given;
    /// null when one can.
    /// </summary>
    string? Unavailable(string? executable) => IsAvailable ? null : "not configured";

    /// <summary>A call starts or occupies a process on this machine, so it takes a process slot; false for an HTTP client.</summary>
    bool UsesProcess => true;

    /// <summary>The provider can be given <see cref="TextCompletionRequest.Images"/> with the prompt.</summary>
    bool AcceptsImages => false;

    /// <summary>
    /// A failed, timed out or cancelled CLI call comes back as a result without <see cref="TextCompletionResult.Success"/>;
    /// what a client or the start of the process throws reaches the caller.
    /// </summary>
    Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct);
}

/// <summary>An image file that goes with a prompt; <paramref name="Mime"/> is its content type (image/png).</summary>
public sealed record CompletionImage(string Path, string Mime);

/// <param name="Model">Null = the provider's default. dsh and the ACP agents have no model per call and ignore it.</param>
/// <param name="WorkingDirectory">Where a CLI runs; null = the temp folder. The HTTP clients ignore it.</param>
/// <param name="Executable">Replaces the configured executable of a CLI.</param>
/// <param name="Effort">Reasoning level, for the providers that take one per call (gemini).</param>
/// <param name="Think">Turns the reasoning of a local model on or off (ollama); null = the model's default.</param>
/// <param name="OwnProcess">Always a process of its own, never the shared <c>codex app-server</c>.</param>
/// <param name="StablePrefix">Keeps the prompt prefix equal between runs, for the provider cache (claude).</param>
/// <param name="Images">Only for a provider with <see cref="ITextCompletion.AcceptsImages"/>; null = a text-only call.</param>
/// <param name="SystemPrompt">Instructions sent before the prompt as a cached system block (anthropic); the other providers ignore it.</param>
public sealed record TextCompletionRequest(
    string Prompt,
    string JsonSchema,
    TimeSpan Timeout,
    string? Model = null,
    string? WorkingDirectory = null,
    string? Executable = null,
    string? Effort = null,
    bool? Think = null,
    bool OwnProcess = false,
    bool StablePrefix = false,
    IReadOnlyList<CompletionImage>? Images = null,
    string? SystemPrompt = null);

/// <param name="Json">The JSON object of the answer, out of any envelope, fence or text around it. Not validated against the schema.</param>
/// <param name="Usage">Also filled when a call that was made failed.</param>
/// <param name="Raw">The answer as it came (the whole envelope of claude); null when the call failed or answered nothing.</param>
/// <param name="Model">The model that answered, when known.</param>
/// <param name="Turns">Turns or steps the agent took, when the CLI says.</param>
/// <param name="NotRun">No call was made: the client is disabled or the executable is missing.</param>
public sealed record TextCompletionResult(
    bool Success,
    string? Json,
    TokenUsage? Usage,
    decimal? CostUsd,
    string? Error,
    string? Raw = null,
    string? Model = null,
    long DurationMs = 0,
    int? Turns = null,
    bool NotRun = false)
{
    internal static TextCompletionResult Skipped(string error) => new(false, null, null, null, error, NotRun: true);

    /// <summary>The result of an answer in plain text: without one, the call failed with <paramref name="error"/>.</summary>
    internal static TextCompletionResult FromAnswer(
        string? answer, string? error, TokenUsage? usage, decimal? cost, string? model, long durationMs, int? turns = null) =>
        string.IsNullOrWhiteSpace(answer)
            ? new(false, null, usage, cost, error ?? "empty output", null, model, durationMs, turns)
            : new(true, JsonText.Extract(answer), usage, cost, null, answer, model, durationMs, turns);
}

/// <param name="options">Null = the privacy levels are only checked inside a <see cref="DataScope"/>.</param>
public sealed class TextCompletionRegistry(IEnumerable<ITextCompletion> providers, CapatazOptions? options = null)
{
    // Later registrations win, as in the worker registry.
    private readonly Dictionary<string, ITextCompletion> _byName = providers
        .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => (ITextCompletion)new Guarded(g.Last(), options), StringComparer.OrdinalIgnoreCase);

    public ITextCompletion? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>A provider as its callers see it: it refuses the content the privacy level of the repository keeps from it.</summary>
    private sealed class Guarded(ITextCompletion inner, CapatazOptions? options) : ITextCompletion
    {
        public string Name => inner.Name;
        public bool IsAvailable => DataScope.Refusal(Name) is null && inner.IsAvailable;
        public string? Unavailable(string? executable) => DataScope.Refusal(Name) ?? inner.Unavailable(executable);
        public bool UsesProcess => inner.UsesProcess;
        public bool AcceptsImages => inner.AcceptsImages;

        public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct) =>
            await DataScope.PassAsync(options, Name, request.Model).ConfigureAwait(false) is { } refusal
                ? TextCompletionResult.Skipped(refusal)
                : await inner.CompleteAsync(request, ct).ConfigureAwait(false);
    }
}
