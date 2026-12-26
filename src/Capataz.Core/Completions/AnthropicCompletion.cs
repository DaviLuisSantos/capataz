using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using Capataz.Core.Workers;

namespace Capataz.Core.Completions;

/// <summary>
/// The Anthropic API, billed per token to the configured key (the <c>claude</c> provider is the subscription). Off until
/// <see cref="AnthropicOptions.Enabled"/>; no call starts when its highest cost does not fit in what is left of the limit.
/// </summary>
public sealed class AnthropicCompletion(
    AnthropicOptions options, AnthropicSpend spend, Func<string, string?> env, HttpClient? http = null) : ITextCompletion
{
    /// <summary>Highest answer of a call without streaming, thinking included.</summary>
    internal const int MaxTokens = 16_000;

    /// <summary>Above what the models write: bounds the cost of a call that was cut off and reported no usage.</summary>
    private const int MostTokensPerSecond = 200;

    private static readonly JsonSerializerOptions Raw = new();

    public string Name => AnthropicOptions.ProviderName;

    public bool IsAvailable => options.Enabled && Key is not null;

    public bool UsesProcess => false;

    public bool AcceptsImages => true;

    private string? Key => WorkerValues.Clean(env(options.ApiKeyVariable));

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        if (!options.Enabled)
            return TextCompletionResult.Skipped("the Anthropic API is switched off");
        if (Key is not { } key)
            return TextCompletionResult.Skipped($"the Anthropic API has no key ({options.ApiKeyVariable})");

        var model = AnthropicPricing.ModelId(WorkerValues.Clean(request.Model) ?? options.Model);
        // At least two characters per token, and about 5000 tokens for the largest image.
        var input = (request.Prompt.Length + (request.SystemPrompt?.Length ?? 0) + request.JsonSchema.Length) / 2 + 5_000L * (request.Images?.Count ?? 0) + 1_000;
        decimal Most(long output) => AnthropicPricing.Cost(model, new TokenUsage(input, 0, 0, output, 0));
        using var room = spend.Reserve(Most(MaxTokens), partial: false, out var refusal);
        if (room is null)
            return TextCompletionResult.Skipped(refusal!);

        var watch = Stopwatch.StartNew();
        TextCompletionResult Failed(string error, TokenUsage? tokens = null, decimal? cost = null) =>
            new(false, null, tokens, cost, error, null, model, watch.ElapsedMilliseconds);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(request.Timeout);
        var client = new AnthropicClient { ApiKey = key, Timeout = request.Timeout };
        if (http is not null)
            client = new AnthropicClient { ApiKey = key, Timeout = request.Timeout, HttpClient = http, MaxRetries = 0 };
        try
        {
            var images = await ImagesAsync(request.Images, limit.Token).ConfigureAwait(false);
            BetaMessage message;
            try
            {
                message = await client.Beta.Messages.Create(
                    Params(model, request.SystemPrompt, request.Prompt, images, request.Effort, Schema(request.JsonSchema)),
                    limit.Token).ConfigureAwait(false);
            }
            catch (AnthropicApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest
                && ex.Message.Contains("schema", StringComparison.OrdinalIgnoreCase))
            {
                // The API refuses schemas that are too complex (a refused request costs nothing): the schema goes in the prompt.
                message = await client.Beta.Messages.Create(
                    Params(model, request.SystemPrompt, JsonText.WithSchema(request.Prompt, request.JsonSchema), images,
                        request.Effort, null),
                    limit.Token).ConfigureAwait(false);
            }

            var (tokens, cost, served) = Usage(message, model);
            room.Settle(cost);
            var stop = message.StopReason?.Raw();
            if (stop is not ("end_turn" or "stop_sequence"))
                return Failed(stop switch
                {
                    "refusal" => "the Anthropic API declined the request (safety)",
                    "max_tokens" => $"the answer passed {MaxTokens} tokens and was cut off",
                    "schema_enforcement_failed" => "the answer did not follow the schema",
                    _ => $"the Anthropic API stopped early ({stop ?? "no reason"})",
                }, tokens, cost);
            var text = message.Content.Select(b => b.Value).OfType<BetaTextBlock>().LastOrDefault()?.Text;
            return TextCompletionResult.FromAnswer(text, null, tokens, cost, served, watch.ElapsedMilliseconds);
        }
        catch (AnthropicApiException ex)
        {
            return Failed(Describe(ex));
        }
        catch (Exception ex) when (ex is OperationCanceledException or AnthropicException or HttpRequestException or IOException)
        {
            // The request may have been answered and billed: it counts for the most it can have written in this time.
            var seconds = (long)Math.Ceiling(watch.Elapsed.TotalSeconds);
            var cost = Math.Min(room.HeldUsd, Most(Math.Min(MaxTokens, seconds * MostTokensPerSecond)));
            room.Settle(cost);
            return Failed(ct.IsCancellationRequested ? "cancelled"
                : limit.IsCancellationRequested ? $"no answer in {request.Timeout.TotalSeconds:0}s"
                : $"the Anthropic API could not be reached: {ex.Message}", cost: cost);
        }
    }

    private static MessageCreateParams Params(
        string model, string? system, string prompt, List<BetaContentBlockParam> images, string? effort, BetaJsonOutputFormat? format)
    {
        var output = new BetaOutputConfig();
        if (format is not null)
            output = output with { Format = format };
        if (Enum.TryParse<Effort>(effort, ignoreCase: true, out var level))
            output = output with { Effort = level };
        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = MaxTokens,
            Messages =
            [
                new BetaUserMessageParam
                {
                    Content = new List<BetaContentBlockParam>([.. images, new BetaTextBlockParam { Text = prompt }]),
                },
            ],
        };
        // The cache mark ends the prefix that calls with the same system prompt share.
        if (!string.IsNullOrWhiteSpace(system))
            parameters = parameters with
            {
                System = new List<BetaTextBlockParam>
                {
                    new() { Text = system, CacheControl = new BetaCacheControlEphemeral() },
                },
            };
        if (format is not null || effort is not null)
            parameters = parameters with { OutputConfig = output };
        // A request the safety classifiers decline is answered by the model Anthropic recommends, in the same call.
        return FallsBack(model)
            ? parameters with { Fallbacks = new Default(), Betas = ["server-side-fallback-2026-07-01"] }
            : parameters;
    }

    private static bool FallsBack(string model) =>
        model.StartsWith("claude-opus-5", StringComparison.Ordinal) || model.StartsWith("claude-fable-5", StringComparison.Ordinal)
        || model.StartsWith("claude-sonnet-5-5", StringComparison.Ordinal) || model.StartsWith("claude-sonnet-5-6", StringComparison.Ordinal);

    private static async Task<List<BetaContentBlockParam>> ImagesAsync(IReadOnlyList<CompletionImage>? images, CancellationToken ct)
    {
        var blocks = new List<BetaContentBlockParam>();
        foreach (var image in images ?? [])
        {
            blocks.Add(new BetaImageBlockParam
            {
                Source = new BetaBase64ImageSource
                {
                    Data = Convert.ToBase64String(await File.ReadAllBytesAsync(image.Path, ct).ConfigureAwait(false)),
                    MediaType = image.Mime.ToLowerInvariant() switch
                    {
                        "image/jpeg" or "image/jpg" => MediaType.ImageJpeg,
                        "image/gif" => MediaType.ImageGif,
                        "image/webp" => MediaType.ImageWebP,
                        _ => MediaType.ImagePng,
                    },
                },
            });
        }
        return blocks;
    }

    /// <summary>The tokens of every attempt of the call (a declined one and its fallback bill apart) and what they cost.</summary>
    private static (TokenUsage Tokens, decimal Cost, string Model) Usage(BetaMessage message, string asked)
    {
        var served = message.Model.Raw() ?? asked;
        var usage = JsonSerializer.SerializeToElement(message.Usage.RawData, Raw);
        if (usage.TryGetProperty("iterations", out var iterations) && iterations.ValueKind == JsonValueKind.Array && iterations.GetArrayLength() > 0)
        {
            var (sum, cost) = (new TokenUsage(0, 0, 0, 0, 0), 0m);
            foreach (var attempt in iterations.EnumerateArray())
            {
                var tokens = AnthropicPricing.Tokens(attempt);
                var model = attempt.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : served;
                sum = sum.Add(tokens);
                cost += AnthropicPricing.Cost(model, tokens);
            }
            return (sum, cost, served);
        }
        var whole = AnthropicPricing.Tokens(usage);
        return (whole, AnthropicPricing.Cost(served, whole), served);
    }

    private static string Describe(AnthropicApiException ex) => (int)ex.StatusCode switch
    {
        401 => "the Anthropic API refused the key (401): check it in Settings > Providers",
        429 => $"Anthropic API rate limit (429): {ex.ApiMessage}",
        529 => "the Anthropic API is overloaded (529)",
        var status => $"Anthropic API error {status}: {ex.ApiMessage}",
    };

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "type", "properties", "required", "items", "enum", "const", "anyOf", "allOf", "$ref", "$defs", "definitions",
        "title", "description", "additionalProperties",
    };

    /// <summary>
    /// The schema with only what structured outputs accept: no limits on size or value, and closed objects. Null (the
    /// schema then goes in the prompt) when it is not one or has an object with free keys, which would come back empty.
    /// </summary>
    internal static BetaJsonOutputFormat? Schema(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || !Clean(root))
                return null;
            return new BetaJsonOutputFormat
            {
                Schema = root.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Clean(JsonObject schema)
    {
        foreach (var name in schema.Select(p => p.Key).Where(k => !Keywords.Contains(k)).ToList())
            schema.Remove(name);
        if (schema["additionalProperties"] is JsonObject)
            return false;
        if (schema["properties"] is JsonObject properties)
        {
            schema["additionalProperties"] = false;
            if (!properties.All(p => p.Value is JsonObject child && Clean(child)))
                return false;
        }
        else if (schema["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name == "object")
        {
            return false;
        }
        foreach (var key in new[] { "$defs", "definitions" })
            if (schema[key] is JsonObject defs && !defs.All(p => p.Value is JsonObject child && Clean(child)))
                return false;
        foreach (var key in new[] { "anyOf", "allOf" })
            if (schema[key] is JsonArray options && !options.All(o => o is JsonObject child && Clean(child)))
                return false;
        return schema["items"] is not JsonObject items || Clean(items);
    }
}
