using System.Globalization;
using System.Text;
using System.Text.Json;
using Capataz.Core.Completions;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Reviews the contact sheet of a delivery on the first configured provider that accepts images; when it fails or answers
/// nonsense, on the other one. A provider with an open circuit or without budget is not asked. With no answer the review is
/// skipped: it never approves and never fails the job.
/// </summary>
public sealed class VisualCritic(
    TextCompletionRegistry completions,
    IOptions<CapatazOptions> options,
    ILogger<VisualCritic> logger,
    IWorkerHealth health,
    IBudgetGuard budget) : IVisualCritic
{
    private const string Name = "visual critic";

    private static readonly string ReviewSchema = CriticAnswer.Schema(("scene", "string"), ("timeSeconds", "number"));

    private readonly CriticProviders _providers = new(Name, completions, () => Settings(options.Value.VisualCritic), () => options.Value,
        logger, health, budget);

    private static CriticSettings Settings(VisualCriticOptions o) =>
        new(o.Enabled, o.Provider, o.FallbackProvider, o.Model, c => c.AcceptsImages, "no available provider takes images");

    public (string Provider, string? Model)? Choose() => _providers.Choose();

    public Task<CriticVerdict> ReviewAsync(VisualRequest request, CancellationToken ct) => _providers.ReviewAsync(
        () => new TextCompletionRequest(
            BuildPrompt(request),
            ReviewSchema,
            TimeSpan.FromSeconds(Math.Max(5, options.Value.VisualCritic.TimeoutSeconds)),
            StablePrefix: true,
            Images: [.. new[] { request.SheetPath }.Concat(request.References ?? []).Select(p => new CompletionImage(p, MimeOf(p)))]),
        (json, provider, result) => CriticAnswer.Parse(json, provider, result, Finding), ct);

    private static CriticFinding Finding(JsonElement item, string severity, string message) => new(
        severity,
        CriticAnswer.Text(item, "criterion"),
        message,
        item.TryGetProperty("timeSeconds", out var time) && time.ValueKind == JsonValueKind.Number ? time.GetDouble() : null,
        CriticAnswer.Text(item, "scene") is { Length: > 0 } scene ? scene : null);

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
        if (request.Outlined)
            sb.AppendLine("The light gray line around each still is the edge of the frame. The label above it and the dark space between stills are not part of the film: judge position, margins and balance only by the distances to that line.");
        if (request.References is { Count: > 0 } references)
            sb.AppendLine($"The other {references.Count} attached are reference images from the user (a logo, a style): compare the result with them where the request asks for it; they are not frames, and nothing in them is a finding.");
        sb.AppendLine("Give each criterion of the rubric a binary verdict: it passes or it does not. Judge only what the frames show.");
        if (request.Frames.Any(f => f.IsEntrance))
            sb.AppendLine("A frame marked \"entrance\" was taken while its scene is still coming in, not in the middle of it: its text may be missing, incomplete or faint, and that alone is never a reason to reject. Judge the scene by its settled frames, the ones without that mark.");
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
        if (request.Unseen is { } unseen)
        {
            sb.AppendLine("## Not shown to you");
            if (unseen.Count == 0)
                sb.AppendLine("Nothing: the writers were given only the request.");
            else
                sb.AppendLine("The names of what exists and the writers could read. A fact may come from there: that you do not see it is no proof that it was invented.");
            foreach (var item in unseen)
                sb.Append("- ").AppendLine(string.Concat(item.Select(c => char.IsControl(c) ? ' ' : c)));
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
                $"{i + 1}. scene \"{frame.SceneId}\", {frame.Seconds:0.###}s ({frame.Moment})"));
        }
        return sb.ToString();
    }
}
