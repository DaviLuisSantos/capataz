using System.Text;
using System.Text.Json;
using Capataz.Core.Completions;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public sealed record RaceTieEntry(string Id, string Worker, string Diff);

/// <summary>The candidates arrive already shuffled. <paramref name="ExcludedWorkers"/> are the contestants' workers: the judge must come from another family.</summary>
public sealed record RaceTieRequest(
    string RepoPath, string Prompt, IReadOnlyList<RaceTieEntry> Candidates, IReadOnlyList<string> ExcludedWorkers);

public sealed record RaceTieVerdict(string WinnerId, string Judge, string Reason);

public interface IRaceTieJudge
{
    /// <summary>Null = it did not decide.</summary>
    Task<RaceTieVerdict?> PickAsync(RaceTieRequest request, CancellationToken ct);
}

/// <summary>Runs <paramref name="prompt"/> read-only on <paramref name="provider"/> and returns its raw answer; null on any failure.</summary>
public delegate Task<string?> ReadOnlyJsonRunner(
    string provider, string repoPath, string prompt, string schema, CancellationToken ct);

/// <summary>
/// Picks the best of the tied candidates with a read-only run on a provider of a family none of the contestants
/// belongs to. Any failure or unreadable answer yields null: the arbiter then falls back to its own order.
/// </summary>
public sealed class RaceTieJudge : IRaceTieJudge
{
    private static readonly string[] KnownProviders = ["codex", "claude", "dsh"];

    private static readonly string Schema = JsonSerializer.Serialize(new
    {
        type = "object",
        additionalProperties = false,
        properties = new Dictionary<string, object>
        {
            ["winner"] = new { type = "string" },
            ["reason"] = new { type = "string" },
        },
        required = new[] { "winner", "reason" },
    });

    private readonly IOptions<CapatazOptions> _options;
    private readonly ReadOnlyJsonRunner _run;
    private readonly ILogger? _logger;

    public RaceTieJudge(
        IOptions<CapatazOptions> options,
        ReadOnlyJsonRunner run,
        ILogger<RaceTieJudge> logger)
    {
        _options = options;
        _run = run;
        _logger = logger;
    }

    public RaceTieJudge(IOptions<CapatazOptions> options, DiffCritic critic, ILogger<RaceTieJudge> logger)
        : this(options, critic.RunReadOnlyAsync, logger)
    {
    }

    public async Task<RaceTieVerdict?> PickAsync(RaceTieRequest request, CancellationToken ct)
    {
        if (request.Candidates.Count == 0)
            return null;

        var judge = ChooseJudge(request.ExcludedWorkers);
        if (judge is null)
        {
            _logger?.LogInformation("RaceTieJudge skipped: no provider from a family outside the contestants.");
            return null;
        }

        try
        {
            var raw = await _run(judge, request.RepoPath, BuildPrompt(request), Schema, ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(raw) ? null : Parse(raw, request.Candidates, judge);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning(ex, "RaceTieJudge ({Judge}) failed; the arbiter keeps its own order.", judge);
            return null;
        }
    }

    /// <summary>The first known provider (critic's own first) whose family differs from every excluded worker's.</summary>
    private string? ChooseJudge(IReadOnlyList<string> excludedWorkers)
    {
        var o = _options.Value;
        var knownList = new List<string>(KnownProviders);
        if (o.Gemini.Enabled) knownList.Add("gemini");
        if (o.Ollama.Enabled) knownList.Add("ollama");
        if (o.OpenRouter.Enabled) knownList.Add("openrouter");
        var known = knownList.ToArray();
        var excluded = excludedWorkers
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .Select(w =>
            {
                var (worker, model) = ArmIds.Parse(w);
                return ModelFamilies.Of(WorkerDefaults.Resolve(worker, o), model);
            })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var order = new[] { o.Critic.Provider, o.Critic.FallbackProvider }
            .Concat(known)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().ToLowerInvariant())
            .Where(p => known.Contains(p))
            .Distinct();

        foreach (var provider in order)
            if (WorkerDefaults.IsEnabled(provider, o) && !excluded.Contains(DiffCritic.FamilyOf(provider, o)))
                return provider;
        return null;
    }

    private static string Label(int index) => ((char)('A' + index)).ToString();

    public static string BuildPrompt(RaceTieRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are an independent senior engineer. Several coding agents solved the same request; their diffs are labeled below.");
        sb.AppendLine("Pick the single best one: it must fulfill the request fully and correctly, with the smallest and cleanest change.");
        sb.AppendLine("Do not favor a candidate for being listed first. Respond ONLY with JSON: {\"winner\":\"<label>\",\"reason\":\"<one sentence>\"}.");
        sb.AppendLine();
        sb.AppendLine("## Original request");
        sb.AppendLine(request.Prompt.Trim());
        for (var i = 0; i < request.Candidates.Count; i++)
        {
            sb.AppendLine();
            sb.AppendLine($"## Candidate {Label(i)}");
            sb.AppendLine("```diff");
            sb.AppendLine(request.Candidates[i].Diff);
            sb.AppendLine("```");
        }
        return sb.ToString();
    }

    private static RaceTieVerdict? Parse(string raw, IReadOnlyList<RaceTieEntry> candidates, string judge)
    {
        try
        {
            var json = JsonText.Extract(raw);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            // The claude CLI wraps the answer in an envelope.
            if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
                return ParseObject(structured, candidates, judge);
            if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String
                && result.GetString() is { Length: > 0 } inner)
            {
                using var innerDoc = JsonDocument.Parse(JsonText.Extract(inner));
                return ParseObject(innerDoc.RootElement, candidates, judge);
            }
            return ParseObject(root, candidates, judge);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RaceTieVerdict? ParseObject(JsonElement root, IReadOnlyList<RaceTieEntry> candidates, string judge)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("winner", out var w) || w.ValueKind != JsonValueKind.String)
            return null;

        var label = (w.GetString() ?? "").Trim().Trim('"', '.', ':').Replace("Candidate", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (label.Length != 1)
            return null;
        var index = char.ToUpperInvariant(label[0]) - 'A';
        if (index < 0 || index >= candidates.Count)
            return null;

        var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
            ? r.GetString()?.Trim() ?? ""
            : "";
        return new RaceTieVerdict(candidates[index].Id, judge, reason);
    }
}
