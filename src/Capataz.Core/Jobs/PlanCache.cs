using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Core.Jobs;

/// <summary>
/// Reuse of plans: a plan is stored in its plan.created event with a key made of the request (normalized), the repository, the base
/// commit, the plan schema version, the allowed workers, the lead, the rules of the kind and the texts attached to the project. A later job with the same key reuses the latest
/// such plan instead of calling the lead, unless the job that plan came from failed.
/// </summary>
public static partial class PlanCache
{
    /// <summary>How many candidates are looked at, newest first.</summary>
    private const int MaxCandidates = 5;

    /// <summary>
    /// The key of a planning request; the same request on the same commit of the same repository (<paramref name="repo"/>,
    /// a repository key) gives the same key.
    /// </summary>
    public static string Key(
        string prompt, string baseCommit, IEnumerable<string> allowedWorkers, string lead, string? leadModel,
        string? buildCommand = null, string? priorFailure = null, bool reproTest = false, bool question = false,
        string? repo = null, bool executesPlan = false, string? kind = null, string? kindRules = null, string? texts = null, string? swarm = null)
    {
        var workers = allowedWorkers
            .Select(w => w.Trim().ToLowerInvariant())
            .Where(w => w.Length > 0)
            .Distinct()
            .Order(StringComparer.Ordinal);
        var parts = new[]
        {
            $"schema:{PlanSchema.Version}",
            $"repo:{repo?.Trim()}",
            $"commit:{baseCommit.Trim().ToLowerInvariant()}",
            $"workers:{string.Join(",", workers)}",
            $"lead:{lead.Trim().ToLowerInvariant()}/{leadModel?.Trim().ToLowerInvariant()}",
            $"build:{Normalize(buildCommand)}",
            $"repro:{reproTest}",
            $"question:{question}",
            $"prior:{Normalize(priorFailure)}",
            $"prompt:{Normalize(prompt)}",
        };
        // Added only when set, so the keys of every other plan stay as they were.
        if (executesPlan) parts = [.. parts, "executes-plan:True"];
        if (JobKinds.Normalize(kind) is var name && name != JobKinds.Code) parts = [.. parts, $"kind:{name}"];
        // The rules the lead plans by: a plan made under older rules is not the answer to this request any more.
        if (!string.IsNullOrEmpty(kindRules)) parts = [.. parts, $"rules:{Normalize(kindRules)}"];
        // The lead read these: figures of the old ones may be in the plan.
        if (!string.IsNullOrEmpty(texts)) parts = [.. parts, $"texts:{texts}"];
        // The lead is told how to split.
        if (SwarmModes.Normalize(swarm) is var mode && mode != SwarmModes.Off) parts = [.. parts, $"swarm:{mode}"];
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n\0", parts)));
        return "plan-" + Convert.ToHexStringLower(hash)[..32];
    }

    /// <summary>Same line endings, no trailing spaces, runs of spaces and blank lines collapsed, trimmed.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var t = text.Replace("\r\n", "\n").Replace('\r', '\n');
        t = Spaces().Replace(t, " ");
        t = TrailingSpaces().Replace(t, "\n");
        t = BlankLines().Replace(t, "\n\n");
        return t.Trim();
    }

    /// <summary>
    /// The plan.created event to reuse for <paramref name="key"/>: the newest one since <paramref name="from"/> that
    /// belongs to another job, when that job did not fail. Null when there is none.
    /// </summary>
    public static async Task<(PlanCreated Plan, string JobId)?> FindAsync(
        IEventStore store, string key, string jobId, DateTimeOffset from, CancellationToken ct)
    {
        var candidates = await store.FindByPayloadAsync(
            JobEventTypes.PlanCreated, $"\"{key}\"", from, MaxCandidates, ct).ConfigureAwait(false);
        foreach (var e in candidates)
        {
            var source = e.JobId ?? e.TaskId;
            if (source == jobId)
                continue;
            var created = e.GetPayload<PlanCreated>();
            if (created.CacheKey != key)
                continue;
            // The newest plan for this request decides: when its job failed or was cancelled, the request is planned again.
            var events = await store.ReadJobAsync(source, 0, ct).ConfigureAwait(false);
            var terminal = events.LastOrDefault(x => JobEventTypes.IsTerminal(x.Type));
            return terminal?.Type is JobEventTypes.JobFailed or JobEventTypes.JobCancelled ? null : (created, source);
        }
        return null;
    }

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@" \n")]
    private static partial Regex TrailingSpaces();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLines();
}
