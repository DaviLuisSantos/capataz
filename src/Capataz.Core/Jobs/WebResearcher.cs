using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public interface IWebResearcher
{
    Task<string?> ResearchAsync(string prompt, CancellationToken ct);
}

/// <summary>
/// Uses Gemini + Google Search grounding before planning when a request explicitly asks for online research or cites
/// a URL, and Google Search is enabled. Never fails the job if unavailable or inconclusive.
/// </summary>
public sealed partial class GeminiWebResearcher(IGeminiClient gemini, IOptions<CapatazOptions> options) : IWebResearcher
{
    private const int MaxSources = 8;

    public static bool NeedsExternalResearch(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return false;
        return ExternalUrlRegex().IsMatch(prompt) || ExternalCueRegex().IsMatch(prompt);
    }

    public async Task<string?> ResearchAsync(string prompt, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.Lead.WebResearch || !o.Lead.GeminiGoogleSearch || !gemini.IsAvailable || !NeedsExternalResearch(prompt)
            || await Privacy.DataScope.PassAsync(o, "gemini", gemini.ResearchModel).ConfigureAwait(false) is not null)
            return null;

        var researchPrompt = BuildPrompt(prompt);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(o.Gemini.TimeoutSeconds, 10, 45));
        var resp = await gemini.GenerateAsync(
            researchPrompt,
            jsonSchema: null,
            timeout: timeout,
            ct: ct,
            model: gemini.ResearchModel,
            googleSearch: true).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(resp.Content))
            return null;

        return FormatResult(resp.Content, resp.Sources, o.Lead.WebResearchMaxChars);
    }

    internal static string FormatResult(
        string content, IReadOnlyList<GeminiGroundingSource> sources, int maxChars)
    {
        var limit = Math.Max(500, maxChars);
        var body = content.Trim();
        if (body.Length > limit)
            body = body[..limit].TrimEnd() + "\n...[truncated]";

        var sb = new StringBuilder();
        sb.AppendLine("External web research (Gemini + Google Search):");
        sb.AppendLine(body);
        if (sources.Count > 0)
        {
            sb.AppendLine("Sources:");
            foreach (var s in sources.Take(MaxSources))
                sb.AppendLine($"- {s.Title}: {s.Uri}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildPrompt(string userPrompt)
    {
        var clipped = userPrompt.Trim();
        if (clipped.Length > 2000)
            clipped = clipped[..2000];

        var sb = new StringBuilder();
        sb.AppendLine("Use Google Search to gather only verified, up-to-date facts relevant to implementing this engineering task.");
        sb.AppendLine("Focus strictly on official API endpoints, SDK/library signatures, package versions, breaking changes or configuration keys.");
        sb.AppendLine("Answer in concise bullet points (no preamble, no long code dumps). If no external facts are needed or nothing authoritative is found, state that briefly.");
        sb.AppendLine();
        sb.AppendLine("Task:");
        sb.AppendLine(clipped);
        return sb.ToString();
    }

    [GeneratedRegex(@"https?://", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalUrlRegex();

    [GeneratedRegex(
        @"\b(pesquis\w*|busque|procure\s+na\s+(web|internet)|search\s+(the\s+)?(web|online|internet)|look\s+up|consult\w*\s+(a\s+|the\s+)?doc\w*|vers[aã]o\s+mais\s+recente|latest\s+version|release\s+notes|changelog|breaking\s+change|cve-\d{4})\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ExternalCueRegex();
}
