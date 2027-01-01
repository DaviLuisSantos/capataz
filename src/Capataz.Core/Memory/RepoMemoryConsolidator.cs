using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Memory;

/// <summary>
/// Turns what a finished job taught (repairs, blocking critic findings) into at most two repo memories: a negative one
/// (what failed) and a positive one (what fixed it). The lessons are written by the first provider of
/// <c>Memory:Providers</c> whose client is enabled and answers; without one, only the blocking critic findings are kept.
/// Every lesson passes <see cref="MemoryGate"/> and cites files of the commit of the job.
/// </summary>
public sealed partial class RepoMemoryConsolidator(
    IEventStore store,
    IRepoMemoryStore memory,
    IOptions<CapatazOptions> options,
    TimeProvider time,
    TextCompletionRegistry completions)
{
    /// <summary>The providers that synthesize a memory; the others of <c>Memory:Providers</c> are skipped.</summary>
    private static readonly string[] Synthesizers = ["openrouter", "ollama", AnthropicOptions.ProviderName];

    /// <summary>The only one for the repositories of <c>Memory:LocalOnlyRepos</c>.</summary>
    private const string LocalSynthesizer = "ollama";

    private const int MaxFiles = 10;
    private const int MaxFindings = 2;
    private const int MaxMessageLength = 160;
    private const int MaxTextLength = 400;

    private static readonly string MemorySchema = JsonSerializer.Serialize(new
    {
        type = "object",
        additionalProperties = false,
        properties = new Dictionary<string, object>
        {
            ["negative"] = new { type = new[] { "string", "null" } },
            ["positive"] = new { type = new[] { "string", "null" } },
            ["kind"] = new
            {
                type = new[] { "string", "null" },
                @enum = new[] { MemoryKinds.Fact, MemoryKinds.Decision, MemoryKinds.Pitfall, null },
            },
            ["reason"] = new { type = new[] { "string", "null" } },
        },
        // Strict schemas list every property; the optional ones are those that accept null.
        required = new[] { "negative", "positive", "kind", "reason" },
    });

    private readonly GitClient _git = new();

    private sealed record Synthesis(string Provider, string? Negative, string? Positive, string? Kind, string? Reason);

    /// <summary>A lesson before the gate. Trigger is that of the repair it came from, null for a critic finding.</summary>
    private sealed record Candidate(
        string Polarity, string Text, IReadOnlyList<string> Files, string Kind, string? Reason, string Origin, string? Trigger);

    private sealed record Job(
        string Id,
        JobCreated Created,
        string RepoKey,
        string Commit,
        List<SubtaskScheduled> Scheduled,
        List<(string? SubtaskId, string TaskId, IReadOnlyList<string> Files)> Committed,
        Dictionary<(string Target, int Rung, int Attempt), string> Triggers,
        List<RepairFinished> Repairs,
        List<CriticFinding> Blocking,
        RepairFinished? FixedBy,
        bool Verified);

    public async Task ConsolidateAsync(string jobId, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.Count == 0)
            return;

        var terminal = false;
        var consolidated = false;
        JobCreated? created = null;
        string? lastCommit = null;
        var scheduled = new List<SubtaskScheduled>();
        var committed = new List<(string? SubtaskId, string TaskId, IReadOnlyList<string> Files)>();
        var triggers = new Dictionary<(string Target, int Rung, int Attempt), string>();
        var repairs = new List<RepairFinished>();
        var blocking = new List<CriticFinding>();
        var fixes = new List<RepairFinished>();
        var verified = false;

        foreach (var e in events)
        {
            switch (e.Type)
            {
                case JobEventTypes.JobCreated:
                    created ??= e.GetPayload<JobCreated>();
                    break;
                case JobEventTypes.JobCompleted or JobEventTypes.JobFailed or JobEventTypes.JobCancelled:
                    terminal = true;
                    consolidated = false;
                    break;
                case JobEventTypes.JobResumed or JobEventTypes.PlanApproved:
                    terminal = false;
                    break;
                case JobEventTypes.MemoryConsolidated:
                    consolidated = true;
                    break;
                case JobEventTypes.SubtaskScheduled:
                    scheduled.Add(e.GetPayload<SubtaskScheduled>());
                    break;
                case EventTypes.ChangesCommitted:
                    var changes = e.GetPayload<ChangesCommitted>();
                    committed.Add((e.SubtaskId, e.TaskId, changes.Files));
                    lastCommit = changes.Commit;
                    break;
                case JobEventTypes.RepairStarted:
                    var started = e.GetPayload<RepairStarted>();
                    triggers[(started.Target, started.Rung, started.Attempt)] = started.Trigger;
                    break;
                case JobEventTypes.RepairFinished:
                    var repair = e.GetPayload<RepairFinished>();
                    repairs.Add(repair);
                    if (repair.Succeeded)
                        fixes.Add(repair);
                    break;
                case JobEventTypes.RepairUndone:
                    // What was taken off the branch fixed nothing.
                    for (var left = e.GetPayload<RepairUndone>().Repairs; left > 0; left--)
                    {
                        var last = fixes.FindLastIndex(f => f.Target == "integration");
                        if (last < 0)
                            break;
                        fixes.RemoveAt(last);
                    }
                    verified &= fixes.Count > 0;
                    break;
                case JobEventTypes.JobVerifyFinished:
                    // Only a verification after the repair says anything about it.
                    if (fixes.Count > 0)
                        verified = e.GetPayload<JobVerifyFinished>().Passed;
                    break;
                case JobEventTypes.CriticFinished:
                    var finished = e.GetPayload<CriticFinished>();
                    if (finished.Skipped is null && finished.Review?.Findings is { } findings)
                        blocking.AddRange(findings.Where(f =>
                            string.Equals(f.Severity, "blocking", StringComparison.OrdinalIgnoreCase)));
                    break;
            }
        }

        if (!terminal || consolidated || created is null)
            return;

        var added = 0;
        var rejected = new List<string>();
        var repoKey = ArmStatistics.RepoKey(created.RepoPath);
        // The work of a paired run is thrown away: what it learned is not about the repository as it is.
        if (created.Paired is null && repoKey.Length > 0 && (repairs.Count > 0 || blocking.Count > 0))
        {
            var job = new Job(jobId, created, repoKey, lastCommit ?? created.BaseCommit,
                scheduled, committed, triggers, repairs, blocking, fixes.FirstOrDefault(), verified);
            added = await LearnAsync(job, rejected, ct).ConfigureAwait(false);
        }

        await store.AppendAsync(jobId, JobEventTypes.MemoryConsolidated,
            new MemoryConsolidated(added, rejected), new EventScope(jobId, null), ct).ConfigureAwait(false);
    }

    /// <summary>Stores the lessons of the job that pass the gate; fills <paramref name="rejected"/> with the reasons of the others.</summary>
    private async Task<int> LearnAsync(Job job, List<string> rejected, CancellationToken ct)
    {
        var findingFiles = Distinct(job.Blocking.Select(f => NormalizePath(f.File)));
        var negativeFiles = findingFiles;
        if (job.Blocking.Count == 0 && job.Repairs.Count > 0)
            negativeFiles = FilesOfTarget(job.Repairs[0].Target, job.Scheduled, job.Committed);
        IReadOnlyList<string> positiveFiles = [];
        if (job.FixedBy is { } repaired)
        {
            positiveFiles = FilesOfTarget(repaired.Target, job.Scheduled, job.Committed);
            if (positiveFiles.Count == 0)
                positiveFiles = findingFiles;
        }

        var blobs = await MemoryCitations.BlobsAsync(
            _git, job.Created.RepoPath, job.Commit, [.. negativeFiles, .. positiveFiles, .. findingFiles], ct).ConfigureAwait(false);
        List<MemoryCitation> Cite(IEnumerable<string> files) =>
            [.. files.Where(blobs.ContainsKey).Select(f => new MemoryCitation(f, Blob: blobs[f]))];

        var synthesis = await SynthesizeAsync(job, ct).ConfigureAwait(false);

        var candidates = new List<Candidate>();
        if (synthesis?.Negative is { } negative)
        {
            var first = job.Blocking.Count == 0 ? job.Repairs.FirstOrDefault() : null;
            candidates.Add(new Candidate("negative", negative, negativeFiles, synthesis.Kind ?? MemoryKinds.Pitfall,
                synthesis.Reason, "synthesis:" + synthesis.Provider, first is null ? null : TriggerOf(job, first)));
        }
        else if (FromFindings(job, blobs, Cite, rejected) is { } found)
        {
            candidates.Add(found);
        }

        if (synthesis?.Positive is { } positive && job.FixedBy is { } fix)
        {
            candidates.Add(new Candidate("positive", positive, positiveFiles, synthesis.Kind ?? MemoryKinds.Fact,
                synthesis.Reason, "synthesis:" + synthesis.Provider, TriggerOf(job, fix)));
        }

        var now = time.GetUtcNow();
        var expires = now.AddDays(Math.Max(1, options.Value.Memory.TtlDays));
        // Proven: the job ran its tests and they passed after the repair.
        var proven = job.FixedBy is not null && job.Verified && !string.IsNullOrWhiteSpace(job.Created.TestCommand);
        var external = IsExternal(job.Created);

        var added = 0;
        foreach (var candidate in candidates)
        {
            var citations = Cite(candidate.Files);
            var lesson = candidate.Reason is null ? candidate.Text : candidate.Text + "\n" + candidate.Reason;
            if (MemoryGate.Reject(lesson, citations, job.Created.Prompt, candidate.Trigger) is { } why)
            {
                rejected.Add(why);
                continue;
            }

            var active = proven && !external && candidate.Kind is MemoryKinds.Fact or MemoryKinds.Pitfall;
            await memory.AddAsync(new RepoMemoryItem(
                job.RepoKey, candidate.Polarity, Cap(candidate.Text, MaxTextLength), [.. citations.Select(c => c.Path)],
                job.Id, now, expires, job.Created.WorkspaceId,
                Kind: candidate.Kind,
                Reason: candidate.Reason is null ? null : Cap(candidate.Reason, MaxTextLength),
                Citations: citations,
                Status: active ? MemoryStatuses.Active : MemoryStatuses.Candidate,
                Origin: candidate.Origin), ct).ConfigureAwait(false);
            added++;
        }

        return added;
    }

    /// <summary>
    /// The blocking findings that pass the gate, joined in one lesson; each is judged alone, so that one finding about
    /// the request does not take the others with it.
    /// </summary>
    private static Candidate? FromFindings(
        Job job,
        IReadOnlyDictionary<string, string> blobs,
        Func<IEnumerable<string>, List<MemoryCitation>> cite,
        List<string> rejected)
    {
        var picked = new List<(string File, string Message)>();
        foreach (var finding in job.Blocking
            .Select(f => (File: NormalizePath(f.File), Message: f.Message?.Trim() ?? ""))
            .Where(f => f.Message.Length > 0)
            .Distinct())
        {
            if (MemoryGate.Reject(finding.Message, cite([finding.File]), job.Created.Prompt) is { } why)
                rejected.Add(why);
            else if (picked.Count < MaxFindings)
                picked.Add((finding.File, Short(finding.Message)));
        }

        if (picked.Count == 0)
            return null;
        var text = string.Join("; ", picked.Select(f => $"{f.File}: {f.Message}"));
        return new Candidate("negative", text, Distinct(picked.Select(f => f.File).Where(blobs.ContainsKey)),
            MemoryKinds.Pitfall, null, "critic", null);
    }

    /// <summary>The lessons written by the first provider that answers; null when none does.</summary>
    private async Task<Synthesis?> SynthesizeAsync(Job job, CancellationToken ct)
    {
        using var privacy = Privacy.DataScope.Enter(options.Value, job.Created.RepoPath,
            sent => store.AppendAsync(job.Id, JobEventTypes.DataSent, sent, new EventScope(job.Id, null), CancellationToken.None));
        var localOnly = IsLocalOnly(options.Value.Memory, job.RepoKey);
        foreach (var provider in options.Value.Memory.EffectiveProviders)
        {
            if (localOnly && provider != LocalSynthesizer)
                continue;
            if (!(Synthesizers.Contains(provider) || options.Value.CompatibleProvider(provider) is not null)
                || completions.Find(provider) is not { IsAvailable: true } completion)
                continue;

            if (await TrySynthesizeAsync(completion, job, ct).ConfigureAwait(false) is { } synthesis)
                return synthesis;
        }

        return null;
    }

    private async Task<Synthesis?> TrySynthesizeAsync(ITextCompletion completion, Job job, CancellationToken ct)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Extraia até duas lições curtas e acionáveis para futuros agentes neste repositório, respondendo apenas JSON.");
            sb.AppendLine("negative: causa raiz ou erro concreto a evitar (<= 300 chars), ou null se não houver.");
            sb.AppendLine("positive: o que corrigiu ou padrão confirmado (<= 300 chars), ou null se não houve reparo bem-sucedido.");
            sb.AppendLine("kind: fact (fato verificável do código), pitfall (armadilha) ou decision (decisão ou preferência de quem pede), ou null.");
            sb.AppendLine("reason: por que a lição vale, em uma frase, ou null.");
            sb.AppendLine("Restrição do pedido (o que não mexer, onde focar) não é lição.");
            sb.AppendLine("Falha de operação (cota, rede, 503, timeout, nenhuma mudança, limite de passos, cancelamento) não é lição.");
            sb.AppendLine("Sem lição real sobre o repositório, o certo é devolver null.");
            sb.AppendLine();
            sb.AppendLine($"Pedido: {Short(job.Created.Prompt)}");
            foreach (var f in job.Blocking.Take(MaxFindings))
                sb.AppendLine($"- Critic [{f.File}]: {Short(f.Message)}");
            foreach (var r in job.Repairs.Take(4))
                sb.AppendLine($"- Repair rung {r.Rung} ({r.Worker}) {TriggerOf(job, r)} ok={r.Succeeded}: {Short(r.Reason)}");
            var files = Distinct(job.Committed.SelectMany(c => c.Files));
            if (files.Count > 0)
                sb.AppendLine($"Arquivos alterados: {string.Join(", ", files)}");

            var timeout = TimeSpan.FromSeconds(Math.Max(5,
                completion.Name == "openrouter" ? options.Value.OpenRouter.TimeoutSeconds
                : options.Value.CompatibleProvider(completion.Name) is { } compatible ? compatible.TimeoutSeconds
                : options.Value.Ollama.TimeoutSeconds));
            var result = await completion.CompleteAsync(
                new TextCompletionRequest(sb.ToString(), MemorySchema, timeout, Model: completion.Name == AnthropicOptions.ProviderName ? options.Value.Anthropic.EffectiveTextModel() : null,
                    Think: false), ct).ConfigureAwait(false);
            if (!result.Success || string.IsNullOrWhiteSpace(result.Json))
                return null;

            using var doc = JsonDocument.Parse(result.Json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            string? ReadField(string name) =>
                root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                && el.GetString()?.Trim() is { Length: > 0 } val
                    ? val
                    : null;

            var kind = ReadField("kind")?.ToLowerInvariant();
            return new Synthesis(completion.Name, ReadField("negative"), ReadField("positive"),
                kind is MemoryKinds.Fact or MemoryKinds.Decision or MemoryKinds.Pitfall ? kind : null, ReadField("reason"));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static bool IsLocalOnly(RepoMemoryOptions memory, string repoKey) =>
        memory.LocalOnlyRepos
            .Select(entry => entry?.Trim() ?? "")
            .Where(entry => entry.Length > 0)
            // A full path or just the folder name: a privacy limit should not be missed for how it was written.
            .Any(entry => ArmStatistics.RepoKey(entry) == repoKey
                || string.Equals(entry, Path.GetFileName(repoKey), StringComparison.OrdinalIgnoreCase));

    /// <summary>Text from outside the machine reached the job: the issues it cites or a page named in the request.</summary>
    private static bool IsExternal(JobCreated created) =>
        !string.IsNullOrWhiteSpace(created.Issues)
        || created.Prompt.Contains("http://", StringComparison.OrdinalIgnoreCase)
        || created.Prompt.Contains("https://", StringComparison.OrdinalIgnoreCase);

    private static string TriggerOf(Job job, RepairFinished repair) =>
        job.Triggers.TryGetValue((repair.Target, repair.Rung, repair.Attempt), out var trigger) ? trigger : "falha";

    /// <summary>Files committed by the subtask a repair target ("subtask:{id}") points at; empty for the integration.</summary>
    private static IReadOnlyList<string> FilesOfTarget(
        string target,
        IReadOnlyList<SubtaskScheduled> scheduled,
        IReadOnlyList<(string? SubtaskId, string TaskId, IReadOnlyList<string> Files)> committed)
    {
        const string prefix = "subtask:";
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return [];
        var id = target[prefix.Length..];
        var taskIds = scheduled.Where(s => s.SubtaskId == id).Select(s => s.TaskId).ToHashSet(StringComparer.Ordinal);
        return Distinct(committed
            .Where(c => c.SubtaskId == id || taskIds.Contains(c.TaskId))
            .SelectMany(c => c.Files)
            .Select(NormalizePath));
    }

    /// <summary>A cited file as git names it: forward slashes, no "./" and no ":line" after it.</summary>
    private static string NormalizePath(string? file)
    {
        var path = LineSuffix().Replace((file ?? "").Trim().Replace('\\', '/'), "");
        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        return path;
    }

    [GeneratedRegex(@"(?::\d+)+$")]
    private static partial Regex LineSuffix();

    private static IReadOnlyList<string> Distinct(IEnumerable<string?> files) =>
        files.Select(f => f?.Trim() ?? "")
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxFiles)
            .ToList();

    /// <summary>One line, whitespace collapsed, cut at a fixed length.</summary>
    private static string Short(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }
            if (space && sb.Length > 0)
                sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        return Cap(sb.ToString(), MaxMessageLength);
    }

    private static string Cap(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
}
