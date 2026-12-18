using System.Text;
using System.Text.Json;
using Capataz.Core.Completions;

namespace Capataz.Core.Workers;

/// <summary>
/// A provider that speaks the OpenAI <c>chat/completions</c> API (Cerebras, Groq...), failing over through its models.
/// Made by the registration for each entry of <see cref="CapatazOptions.OpenAiCompatible"/>, not resolved from the container.
/// </summary>
public sealed class OpenAiCompatibleClient(
    string name, OpenAiCompatibleOptions options, TimeProvider time, Func<string, string?> environment, HttpClient http)
{
    private readonly RequestRateWindow _rate = new(time);

    /// <param name="TryNext">The next model may answer: this one is missing, rate limited or failing.</param>
    private sealed record Attempt(ChatCompletion? Answer, string? Error, bool TryNext);

    public string Name { get; } = name;

    /// <summary>Enabled in the options and the API key is present.</summary>
    public bool IsAvailable => options.Enabled && ResolveApiKey() is not null;

    /// <summary>With <paramref name="model"/>, that one is tried first and then the rest of the list.</summary>
    public async Task<OpenRouterResponse> ChatAsync(
        string prompt, string jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null)
    {
        var started = time.GetTimestamp();
        if (!options.Enabled)
            return Failure($"{Name} is not enabled", null, started);

        if (ResolveApiKey() is not { } apiKey)
            return Failure($"{Name} API key not found in environment variable '{options.ApiKeyVariable}'", null, started);

        var jsonObject = string.Equals(options.SchemaMode, ChatCompletionsProtocol.JsonObjectMode, StringComparison.OrdinalIgnoreCase);
        var text = jsonObject && !string.IsNullOrWhiteSpace(jsonSchema) ? JsonText.WithSchema(prompt, jsonSchema) : prompt;
        if (options.MaxContextTokens is { } max && max > 0 && text.Length / 4 > max)
            return Failure($"{Name} prompt of about {text.Length / 4} tokens is above the limit of {max}", null, started);

        var candidates = Candidates(model);
        if (candidates.Count == 0)
            return Failure($"{Name} has no model configured", null, started);

        var configured = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds));
        var total = timeout > TimeSpan.Zero ? timeout : configured;
        // A long call needs more than the limit of the short ones, and still leaves time for another model.
        var perAttempt = configured > total / 2 ? configured : total / 2;
        var endpoint = $"{options.BaseUrl.Trim().TrimEnd('/')}/chat/completions";

        string? lastModel = null;
        string? lastError = null;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();

            var remaining = total - time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return Failure($"{Name} timed out after {(int)total.TotalSeconds}s", lastModel, started);

            if (!_rate.TryTake(options.MaxRequestsPerMinute))
                return Failure(
                    $"{Name} limit of {options.MaxRequestsPerMinute} requests per minute reached",
                    lastModel, started, exhausted: true);

            lastModel = candidate;
            var attempt = await SendAsync(
                endpoint, apiKey, candidate, text, jsonSchema, remaining < perAttempt ? remaining : perAttempt, ct)
                .ConfigureAwait(false);

            if (attempt.Answer is { } answer)
                return new OpenRouterResponse(
                    answer.Content, answer.Tokens, ElapsedMs(started), answer.Model ?? candidate, null, false);

            if (!attempt.TryNext)
                return Failure(attempt.Error!, candidate, started);

            lastError = attempt.Error;
        }

        return Failure($"{Name}: no model available; last error: {lastError}", lastModel, started, exhausted: true);
    }

    private async Task<Attempt> SendAsync(
        string endpoint, string apiKey, string model, string prompt, string jsonSchema, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var body = ChatCompletionsProtocol.Body(model, prompt, jsonSchema, options.SchemaMode);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("Authorization", $"Bearer {apiKey}");

            using var resp = await http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
                return new Attempt(null, $"{Name} HTTP {(int)resp.StatusCode} ({model}): {ChatCompletionsProtocol.Clip(text)}",
                    ChatCompletionsProtocol.IsRetryable(resp.StatusCode));

            var parsed = ChatCompletionsProtocol.Parse(text);
            if (parsed.Error is not null)
                return new Attempt(null, $"{Name} error ({model}): {ChatCompletionsProtocol.Clip(parsed.Error)}", TryNext: true);
            if (string.IsNullOrWhiteSpace(parsed.Content))
                return new Attempt(null, $"{Name} returned empty content ({model})", TryNext: true);
            return new Attempt(parsed, null, false);
        }
        catch (JsonException ex) when (!ct.IsCancellationRequested)
        {
            return new Attempt(null, $"{Name} could not read JSON ({model}): {ex.Message}", TryNext: false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Attempt(null, $"{Name} timed out after {(int)timeout.TotalSeconds}s ({model})", TryNext: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new Attempt(null, $"{Name} failed ({model}): {ex.Message}", ex is HttpRequestException or IOException);
        }
    }

    private List<string> Candidates(string? preferred) =>
        new[] { preferred }
            .Concat(options.Models)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private string? ResolveApiKey() =>
        string.IsNullOrWhiteSpace(options.ApiKeyVariable) || environment(options.ApiKeyVariable.Trim()) is not { } key
            || string.IsNullOrWhiteSpace(key)
                ? null
                : key.Trim();

    private OpenRouterResponse Failure(string error, string? model, long started, bool exhausted = false) =>
        new(null, null, ElapsedMs(started), model, error, exhausted);

    private long ElapsedMs(long started) => Math.Max(0, (long)time.GetElapsedTime(started).TotalMilliseconds);
}
