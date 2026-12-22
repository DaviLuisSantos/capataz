using System.Globalization;
using System.Text;
using System.Text.Json;
using Capataz.Core.Completions;
using Capataz.Core.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Reviews the contact sheet of a delivery on the first configured provider that accepts images; when it fails or answers
/// nonsense, on the other one. With no answer the review is skipped: it never approves and never fails the job.
/// </summary>
public sealed class VisualCritic(
    TextCompletionRegistry completions,
    IOptions<CapatazOptions> options,
    ILogger<VisualCritic> logger) : IVisualCritic
{
    private static readonly string ReviewSchema = JsonSerializer.Serialize(new
    {
        type = "object",
        additionalProperties = false,
        properties = new Dictionary<string, object>
        {
            ["approved"] = new { type = "boolean" },
            ["summary"] = new { type = "string" },
            ["findings"] = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    properties = new Dictionary<string, object>
                    {
                        ["severity"] = new { type = "string", @enum = new[] { "blocking", "warning", "note" } },
                        ["criterion"] = new { type = "string" },
                        ["scene"] = new { type = "string" },
                        ["timeSeconds"] = new { type = "number" },
                        ["message"] = new { type = "string" },
                    },
                    required = new[] { "severity", "criterion", "scene", "timeSeconds", "message" },
                },
            },
        },
        required = new[] { "approved", "summary", "findings" },
    });

    public (string Provider, string? Model)? Choose() => Candidates().Select(c => ((string, string?)?)c).FirstOrDefault();

    private List<(string Provider, string? Model)> Candidates()
    {
        var o = options.Value.VisualCritic;
        if (!o.Enabled)
            return [];
        return new[] { o.Provider, o.FallbackProvider }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim().ToLowerInvariant())
            .Distinct()
            .Where(name => completions.Find(name) is { IsAvailable: true, AcceptsImages: true })
            .Select(name => (name, string.IsNullOrWhiteSpace(o.Model) ? null : o.Model.Trim()))
            .ToList();
    }

    public async Task<VisualVerdict> ReviewAsync(VisualRequest request, CancellationToken ct)
    {
        var candidates = Candidates();
        VisualVerdict? first = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var (provider, model) = candidates[i];
            // The configured model belongs to the provider asked first.
            var verdict = await AskAsync(completions.Find(provider)!, provider, i == 0 ? model : null, request, ct).ConfigureAwait(false);
            if (verdict.Review is not null)
                return verdict;
            first = first is null ? verdict : first with { Skipped = $"{first.Skipped}; {provider}: {verdict.Skipped}" };
        }
        return first ?? new VisualVerdict(null, null, null, "no available provider takes images");
    }

    private async Task<VisualVerdict> AskAsync(
        ITextCompletion completion, string provider, string? model, VisualRequest request, CancellationToken ct)
    {
        try
        {
            var result = await completion.CompleteAsync(
                new TextCompletionRequest(
                    BuildPrompt(request),
                    ReviewSchema,
                    TimeSpan.FromSeconds(Math.Max(5, options.Value.VisualCritic.TimeoutSeconds)),
                    Model: model,
                    StablePrefix: true,
                    Images: [.. new[] { request.SheetPath }.Concat(request.References ?? []).Select(p => new CompletionImage(p, MimeOf(p)))]),
                ct).ConfigureAwait(false);
            // A cancelled CLI comes back as a failed call, which is not a skipped review.
            ct.ThrowIfCancellationRequested();

            var answered = result.Model ?? model;
            if (!result.Success || (result.Json ?? result.Raw) is not { } json)
                return Skip(provider, answered, result.Error ?? "the visual critic gave no answer");

            return ParseReview(json, provider, result.DurationMs, result.Usage, result.CostUsd) is { } review
                ? new VisualVerdict(review, provider, answered, null)
                : Skip(provider, answered, "the visual critic's answer is not a review");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "VisualCritic ({Provider}) failed.", provider);
            return Skip(provider, model, ex.Message);
        }
    }

    private VisualVerdict Skip(string provider, string? model, string reason)
    {
        logger.LogInformation("VisualCritic skipped on '{Provider}': {Reason}.", provider, reason);
        return new VisualVerdict(null, provider, model, reason);
    }

    private static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => "image/png",
    };

    public static string BuildPrompt(VisualRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are an independent art director reviewing what a delivery looks like.");
        sb.AppendLine("The first attached image is a contact sheet: stills of the rendered result, read left to right and top to bottom, in the order listed below.");
        if (request.References is { Count: > 0 } references)
            sb.AppendLine($"The other {references.Count} attached are reference images from the user (a logo, a style): compare the result with them where the request asks for it; they are not frames, and nothing in them is a finding.");
        sb.AppendLine("Give each criterion of the rubric a binary verdict: it passes or it does not. Judge only what the frames show.");
        sb.AppendLine("Report each criterion that does not pass as a 'blocking' finding, with the criterion name, and the scene and time in seconds of the frame that is the evidence. Use 'warning' or 'note' for remarks that do not fail a criterion.");
        sb.AppendLine("Set approved=false only if there is at least one 'blocking' finding.");
        sb.AppendLine();
        sb.AppendLine("## Original request");
        sb.AppendLine(request.Prompt.Trim());
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(request.Contract))
        {
            sb.AppendLine("## Design contract (DESIGN.md)");
            sb.AppendLine(request.Contract.Trim());
            sb.AppendLine();
        }
        sb.AppendLine("## Rubric");
        sb.AppendLine(request.Rubric.Trim());
        sb.AppendLine();
        sb.AppendLine("## Frames of the sheet, in order");
        for (var i = 0; i < request.Frames.Count; i++)
        {
            var frame = request.Frames[i];
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{i + 1}. scene \"{frame.SceneId}\", {frame.Seconds:0.###}s ({frame.Reason})"));
        }
        return sb.ToString();
    }

    /// <summary>Null when the answer is not JSON or does not say whether it approves.</summary>
    public static CriticReview? ParseReview(
        string json, string provider, long durationMs, TokenUsage? tokens, decimal? cost)
    {
        try
        {
            using var doc = JsonDocument.Parse(JsonText.Extract(json));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("approved", out var approved)
                || approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return null;

            var findings = new List<CriticFinding>();
            if (root.TryGetProperty("findings", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || Text(item, "message") is not { Length: > 0 } message)
                        continue;
                    var severity = Text(item, "severity").ToLowerInvariant();
                    var scene = Text(item, "scene");
                    findings.Add(new CriticFinding(
                        severity is "blocking" or "warning" ? severity : "note",
                        Text(item, "criterion"),
                        message,
                        item.TryGetProperty("timeSeconds", out var time) && time.ValueKind == JsonValueKind.Number
                            ? time.GetDouble()
                            : null,
                        scene.Length > 0 ? scene : null));
                }
            }

            return new CriticReview(
                approved.GetBoolean(), Text(root, "summary"), findings, provider, durationMs, tokens, cost);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";
}
