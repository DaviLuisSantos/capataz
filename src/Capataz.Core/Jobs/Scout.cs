using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Telemetry;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public sealed record ScoutHandoff(IReadOnlyList<string> Files, string? Repro, string Notes);

public interface IScout
{
    /// <summary>Null when the scout fails or is not useful; never throws.</summary>
    Task<ScoutHandoff?> ScoutAsync(string jobId, JobCreated job, Subtask subtask, string? repoMap, CancellationToken ct);
}

/// <summary>What a read-only explorer found before the lead (see <see cref="CapatazOptions"/> Lead:Explorer).</summary>
public sealed record ExplorerHandoff(
    IReadOnlyList<string> Files, IReadOnlyList<string> EntryPoints, IReadOnlyList<string> TestCommands,
    IReadOnlyList<string> Risks, string Notes);

/// <summary>Explores the repository read-only before the lead of a planned job.</summary>
public interface ILeadExplorer
{
    /// <summary>
    /// Runs <paramref name="worker"/> read-only in <paramref name="directory"/> (the lead's checkout). Null when it fails
    /// or is not useful; never throws for a failure of the worker.
    /// </summary>
    /// <param name="focus">What this one looks for when several explore the same job; null = everything.</param>
    Task<ExplorerHandoff?> ExploreAsync(
        string jobId, JobCreated job, string directory, string worker, string? repoMap, CancellationToken ct,
        ExplorerFocus? focus = null);
}

/// <summary>One explorer among several of a job.</summary>
/// <param name="Id">The subtask id of its <see cref="ScoutFinished"/> (see <see cref="Scout.ExplorerId"/>).</param>
/// <param name="Key">The short name of a built-in focus, recorded in <see cref="ScoutStarted"/>; null for a focus from a plan.</param>
public sealed record ExplorerFocus(string Id, string Text, string? Key = null);

public static class ExplorerHandoffFormat
{
    private const string Marker = "\n...[truncated]";

    /// <summary>The header of the lead prompt section that carries the handoff.</summary>
    public const string Header = "## Explorer handoff";

    /// <summary>The "Explorer handoff" section of the lead prompt, cut at <paramref name="maxChars"/>.</summary>
    public static string Render(ExplorerHandoff h, int maxChars)
    {
        if (maxChars <= 0)
            return "";

        var sb = new StringBuilder();
        sb.AppendLine(Header);
        sb.AppendLine("A read-only explorer already looked at the repository for this job. Start from what it found and open only what you still need to confirm; these are hints, not requirements.");
        void List(string title, IReadOnlyList<string> items)
        {
            if (items.Count == 0)
                return;
            sb.AppendLine();
            sb.AppendLine(title);
            foreach (var item in items)
                sb.AppendLine($"- {item}");
        }
        List("Relevant files:", h.Files);
        List("Entry points:", h.EntryPoints);
        List("Test commands:", h.TestCommands);
        if (!string.IsNullOrWhiteSpace(h.Notes))
        {
            sb.AppendLine();
            sb.AppendLine("Notes:");
            sb.AppendLine(h.Notes.Trim());
        }
        // Last: they are opinions, the first to go when the text is cut.
        List("Risks:", h.Risks);

        var text = sb.ToString().TrimEnd();
        if (text.Length <= maxChars)
            return text;
        return maxChars <= Marker.Length ? text[..maxChars] : text[..(maxChars - Marker.Length)] + Marker;
    }

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".pdb", ".so", ".dylib", ".class", ".jar",
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".svg", ".pdf",
        ".zip", ".gz", ".tar", ".7z", ".rar",
        ".woff", ".woff2", ".ttf", ".eot", ".otf",
        ".mp3", ".mp4", ".mov", ".avi", ".wav", ".bin", ".lock",
    };

    /// <summary>
    /// Renders the explorer handoff plus deterministic excerpts from <see cref="ExplorerHandoff.Files"/> under
    /// <paramref name="directory"/>, capped at <paramref name="maxContextChars"/>, so a single-shot lead can plan
    /// without running its own file-reading turns.
    /// </summary>
    public static string RenderWithContext(
        ExplorerHandoff h, string directory, int maxHandoffChars, int maxContextChars)
    {
        var baseText = Render(h, maxHandoffChars);
        if (string.IsNullOrWhiteSpace(baseText) || maxContextChars <= 0 || h.Files.Count == 0
            || string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return baseText;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        var excerpts = new StringBuilder();
        var header = "\n\n## Relevant file excerpts";
        var remaining = maxContextChars - header.Length;
        var count = 0;

        for (var i = 0; i < h.Files.Count && remaining > 200; i++)
        {
            var rel = h.Files[i]?.Trim();
            if (string.IsNullOrEmpty(rel) || Path.IsPathRooted(rel))
                continue;

            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(root, rel));
            }
            catch (Exception)
            {
                continue;
            }

            if (!full.StartsWith(root, comparison) || !File.Exists(full))
                continue;

            if (BinaryExtensions.Contains(Path.GetExtension(full)) || HasNullByte(full))
                continue;

            var filesLeft = h.Files.Count - i;
            var budget = Math.Min(remaining, Math.Max(1200, remaining / filesLeft));
            var sectionPrefix = $"\n\n### {rel.Replace('\\', '/')}\n```\n";
            var sectionSuffix = "\n```";
            var contentBudget = budget - sectionPrefix.Length - sectionSuffix.Length;
            if (contentBudget <= 80)
                continue;

            var excerpt = ReadClippedText(full, contentBudget);
            if (excerpt is null)
                continue;

            var block = sectionPrefix + excerpt + sectionSuffix;
            if (block.Length > remaining)
                continue;

            excerpts.Append(block);
            remaining -= block.Length;
            count++;
        }

        return count == 0 ? baseText : baseText + header + excerpts;
    }

    private static bool HasNullByte(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> buf = stackalloc byte[1024];
            var read = fs.Read(buf);
            return read > 0 && buf[..read].Contains((byte)0);
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string? ReadClippedText(string path, int maxChars)
    {
        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buf = new char[maxChars + 1];
            var total = 0;
            while (total < buf.Length)
            {
                var n = reader.Read(buf, total, buf.Length - total);
                if (n == 0) break;
                total += n;
            }
            if (total == 0)
                return null;
            if (total <= maxChars)
                return new string(buf, 0, total).TrimEnd('\r', '\n');

            var cut = Math.Max(0, maxChars - Marker.Length);
            return new string(buf, 0, cut).TrimEnd('\r', '\n') + Marker;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the JSON object of the explorer's answer; text and code fences around it are tolerated. Null when there is
    /// none or it says nothing.
    /// </summary>
    public static ExplorerHandoff? Parse(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(JsonText.Extract(output));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            List<string> Strings(string name, bool path)
            {
                var list = new List<string>();
                if (!root.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
                    return list;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString()?.Trim() is not { Length: > 0 } text)
                        continue;
                    if (path)
                        text = text.Replace('\\', '/');
                    if (!list.Contains(text, StringComparer.OrdinalIgnoreCase))
                        list.Add(text);
                }
                return list;
            }

            var notes = root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString()?.Trim() ?? ""
                : "";
            var handoff = new ExplorerHandoff(
                Strings("files", path: true), Strings("entryPoints", path: false), Strings("testCommands", path: false),
                Strings("risks", path: false), notes);
            return handoff.Files.Count + handoff.EntryPoints.Count + handoff.TestCommands.Count + handoff.Risks.Count == 0
                && notes.Length == 0
                    ? null
                    : handoff;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public static class ScoutHandoffFormat
{
    private const string Marker = "\n...[truncated]";

    /// <summary>The "Scout handoff" section of a subtask prompt, cut at <paramref name="maxChars"/>.</summary>
    public static string Render(ScoutHandoff h, int maxChars)
    {
        if (maxChars <= 0)
            return "";

        var sb = new StringBuilder();
        sb.AppendLine("## Scout handoff");
        sb.AppendLine("A read-only scout looked at the repository for this subtask. These are hints to start from, not requirements.");
        if (h.Files.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Relevant files:");
            foreach (var file in h.Files)
                sb.AppendLine($"- {file}");
        }
        if (!string.IsNullOrWhiteSpace(h.Repro))
        {
            sb.AppendLine();
            sb.AppendLine("Reproduction:");
            sb.AppendLine(h.Repro.Trim());
        }
        if (!string.IsNullOrWhiteSpace(h.Notes))
        {
            sb.AppendLine();
            sb.AppendLine("Notes:");
            sb.AppendLine(h.Notes.Trim());
        }

        var text = sb.ToString().TrimEnd();
        if (text.Length <= maxChars)
            return text;
        return maxChars <= Marker.Length ? text[..maxChars] : text[..(maxChars - Marker.Length)] + Marker;
    }

    /// <summary>Reads the JSON object of the scout's answer; text and code fences around it are tolerated. Null when there is none.</summary>
    public static ScoutHandoff? Parse(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(JsonText.Extract(output));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var files = new List<string>();
            if (root.TryGetProperty("files", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString()?.Trim().Replace('\\', '/') is not { Length: > 0 } file)
                        continue;
                    if (!files.Contains(file, StringComparer.OrdinalIgnoreCase))
                        files.Add(file);
                }
            }

            var repro = root.TryGetProperty("repro", out var r) && r.ValueKind == JsonValueKind.String
                && r.GetString()?.Trim() is { Length: > 0 } reproText
                    ? reproText
                    : null;
            var notes = root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString()?.Trim() ?? ""
                : "";
            return new ScoutHandoff(files, repro, notes);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Looks at the repository before a subtask is written: a read-only worker, in the repository folder, that names the
/// relevant files and how to reproduce the problem. It fails closed: any failure, or a change in the folder while it
/// ran, gives no handoff. Every run is recorded as <see cref="JobEventTypes.ScoutFinished"/>, after a
/// <see cref="JobEventTypes.ScoutStarted"/> when a worker was found.
/// The same read-only run explores a planned job before its lead (<see cref="ILeadExplorer"/>), in the lead's checkout;
/// that run is recorded with the subtask id <see cref="ExplorerSubtaskId"/>.
/// </summary>
public sealed class Scout(
    IEventStore store,
    WorkerRegistry workers,
    IWorkerCatalog catalog,
    IOptions<CapatazOptions> options,
    TimeProvider time,
    ILogger<Scout> logger,
    IWorkerHealth health,
    IBudgetGuard budget,
    ProcessSlots slots) : IScout, ILeadExplorer
{
    public const string RepoChangedReason = "o repositório mudou durante o scout";
    public const string NoWorkerReason = "nenhum worker disponível para o scout";
    public const string InvalidOutputReason = "resposta do scout sem JSON válido";

    /// <summary>The subtask id of the explorer's <see cref="ScoutFinished"/>: it runs before there are subtasks.</summary>
    public const string ExplorerSubtaskId = "explorer";

    /// <summary>The id of the explorer at <paramref name="index"/> (0-based): "explorer", "explorer-2"...</summary>
    public static string ExplorerId(int index) => index == 0 ? ExplorerSubtaskId : $"{ExplorerSubtaskId}-{index + 1}";

    /// <summary>The run explored the job before its lead, alone or among others.</summary>
    public static bool IsExplorer(string? subtaskId) =>
        subtaskId == ExplorerSubtaskId
        || subtaskId?.StartsWith(ExplorerSubtaskId + "-", StringComparison.Ordinal) == true
            && int.TryParse(subtaskId.AsSpan(ExplorerSubtaskId.Length + 1), out _);

    private readonly GitClient _git = new();

    private sealed record Snapshot(string Head, string Status);

    public Task<ScoutHandoff?> ScoutAsync(
        string jobId, JobCreated job, Subtask subtask, string? repoMap, CancellationToken ct)
    {
        var o = options.Value.Scout;
        return RunAsync(
            jobId, job, subtask.Id, new EventScope(jobId, subtask.Id), job.RepoPath, o.Worker, allowFallback: true,
            BuildPrompt(job, subtask, repoMap), o.TimeoutSeconds, ScoutHandoffFormat.Parse, h => h.Files.Count, null, ct);
    }

    public Task<ExplorerHandoff?> ExploreAsync(
        string jobId, JobCreated job, string directory, string worker, string? repoMap, CancellationToken ct,
        ExplorerFocus? focus = null) =>
        RunAsync(
            jobId, job, focus?.Id ?? ExplorerSubtaskId, new EventScope(jobId, null), directory, worker, allowFallback: false,
            BuildExplorerPrompt(job, repoMap, focus?.Text), options.Value.Lead.ExplorerTimeoutSeconds, ExplorerHandoffFormat.Parse,
            h => h.Files.Count, focus, ct);

    /// <summary>
    /// One read-only run in <paramref name="directory"/>: chooses the worker, runs it, parses its answer and checks the
    /// folder did not change. Never throws for a failure; every run is recorded.
    /// </summary>
    private async Task<T?> RunAsync<T>(
        string jobId, JobCreated job, string id, EventScope scope, string directory, string? configured, bool allowFallback,
        string prompt, int timeoutSeconds, Func<string, T?> parse, Func<T, int> count, ExplorerFocus? focus,
        CancellationToken ct)
        where T : class
    {
        var started = time.GetTimestamp();
        var workerName = "";
        decimal cost = 0m;
        Activity? span = null;
        try
        {
            var chosen = await ChooseWorkerAsync(jobId, id, job, configured, allowFallback, ct).ConfigureAwait(false);
            if (chosen is null)
            {
                await RecordAsync(jobId, id, scope, workerName, false, 0, cost, started, NoWorkerReason).ConfigureAwait(false);
                return null;
            }

            var (worker, entry) = chosen.Value;
            workerName = worker.Name;
            await TryRecordStartAsync(jobId, id, scope, worker.Name, focus).ConfigureAwait(false);
            // No tokens: the event of this run carries none.
            span = CapatazTelemetry.StartAgent("scout", jobId, id, worker.Name, null);
            var timeout = TimeSpan.FromSeconds(Math.Max(5, timeoutSeconds));
            var settings = entry.Efforts.Contains("low", StringComparer.OrdinalIgnoreCase) ? new WorkerSettings(null, "low") : null;

            var before = await SnapshotAsync(directory, ct).ConfigureAwait(false);
            WorkerResult result;
            using (slots is null ? null : await slots.AcquireAsync(ct).ConfigureAwait(false))
            {
                result = await Privacy.DataScope.PassAsync(options.Value, worker.Name, null).ConfigureAwait(false) is { } refusal
                    ? new WorkerResult(-1, null, null, false, false, TimeSpan.Zero, FailureReason: refusal)
                    : await worker.RunAsync(
                    directory, prompt, timeout,
                    line =>
                    {
                        // Live quota/rate-limit signals open the circuit before the run ends, as in TaskOrchestrator.
                        QuotaSignalParser.Report(health, worker.Name, null, line.Text);
                        return ValueTask.CompletedTask;
                    },
                    ct, settings)
                    .ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            cost = result.EstimatedCostUsd ?? 0m;

            var failure = FailureOf(result, (int)timeout.TotalSeconds);
            T? handoff = null;
            if (failure is null)
            {
                handoff = parse(WorkerStatus.Parse(result.FinalMessage).Message ?? "");
                if (handoff is null)
                    failure = InvalidOutputReason;
            }

            // Checked after a failed run too: a change in the folder matters more than why the worker failed.
            try
            {
                if (await SnapshotAsync(directory, CancellationToken.None).ConfigureAwait(false) != before)
                {
                    failure = RepoChangedReason;
                    handoff = null;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Job {JobId}: could not check {Repo} after the read-only run {Id}", jobId, directory, id);
                failure = $"could not check the repository after the scout: {ex.Message}";
                handoff = null;
            }

            RecordHealth(worker.Name, failure, result.TimedOut);
            CapatazTelemetry.FinishAgent(span, null, cost, null, failure);
            await RecordAsync(jobId, id, scope, worker.Name, failure is null, handoff is null ? 0 : count(handoff), cost, started, failure)
                .ConfigureAwait(false);
            return failure is null ? handoff : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            CapatazTelemetry.FinishAgent(span, null, cost, null, "cancelled");
            await TryRecordAsync(jobId, id, scope, workerName, cost, started, "cancelled").ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId}: the read-only run {Id} failed", jobId, id);
            CapatazTelemetry.FinishAgent(span, null, cost, null, $"Unexpected error: {ex.Message}");
            await TryRecordAsync(jobId, id, scope, workerName, cost, started, $"Unexpected error: {ex.Message}").ConfigureAwait(false);
            return null;
        }
        finally
        {
            span?.Dispose();
        }
    }

    public static string BuildExplorerPrompt(JobCreated job, string? repoMap, string? focus = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are an explorer. Before a technical lead plans the job below, find what the lead needs to know to plan it without exploring again.");
        sb.AppendLine("Read and search with your file tools (read, grep, glob). Do not change anything.");
        sb.AppendLine();
        sb.AppendLine("## Answer format");
        sb.AppendLine("Your final message must be only one JSON object, with no text or code fences around it:");
        sb.AppendLine("{\"files\":[\"relative/path\", ...],\"entryPoints\":[\"type, method or command where the change starts\", ...],\"testCommands\":[\"command that tests this part\", ...],\"risks\":[\"what could break or is easy to miss\", ...],\"notes\":\"conventions to follow and anything else the lead needs\"}");
        sb.AppendLine("- files: the files the job will create, edit or must read (paths relative to the repository root), most important first, at most 20.");
        sb.AppendLine("- entryPoints: the types, methods, endpoints or commands where the change starts, with their file.");
        sb.AppendLine("- testCommands: the commands that build and test the affected part; an empty list when you found none.");
        sb.AppendLine("- risks: callers, overloads, documents and tests that must change together, and traps.");
        sb.AppendLine("- Keep it short and concrete: no plan and no code.");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(repoMap))
        {
            sb.AppendLine("## Repository map");
            sb.AppendLine(repoMap);
            sb.AppendLine();
        }
        sb.AppendLine("## Job");
        sb.AppendLine(job.Prompt.Trim());
        if (!string.IsNullOrWhiteSpace(job.Issues))
        {
            sb.AppendLine();
            sb.AppendLine("## Issues");
            sb.AppendLine(job.Issues.Trim());
        }
        if (!string.IsNullOrWhiteSpace(focus))
        {
            sb.AppendLine();
            sb.AppendLine("## Your part");
            sb.AppendLine("Other explorers look at the rest of this job at the same time. Look only for this, and leave the fields it says nothing about empty:");
            sb.AppendLine(focus.Trim());
        }
        sb.AppendLine();
        sb.Append(WorkerPrompts.ReadOnly);
        return sb.ToString();
    }

    internal static string BuildPrompt(JobCreated job, Subtask subtask, string? repoMap)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are a scout. Before another agent edits this repository, find what that agent needs to know for the subtask below.");
        sb.AppendLine("Read and search with your file tools (read, grep, glob). Do not change anything.");
        sb.AppendLine();
        sb.AppendLine("## Answer format");
        sb.AppendLine("Your final message must be only one JSON object, with no text or code fences around it:");
        sb.AppendLine("{\"files\":[\"relative/path\", ...],\"repro\":\"command or steps to reproduce or check the problem, or null\",\"notes\":\"what matters: where the change goes, conventions to follow, traps\"}");
        sb.AppendLine("- files: the files relevant to the subtask (to edit or to read), most important first, at most 12.");
        sb.AppendLine("- repro: null when there is nothing to reproduce.");
        sb.AppendLine("- notes: short and concrete.");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(repoMap))
        {
            sb.AppendLine("## Repository map");
            sb.AppendLine(repoMap);
            sb.AppendLine();
        }
        sb.AppendLine("## Job");
        sb.AppendLine(job.Prompt.Trim());
        sb.AppendLine();
        sb.AppendLine("## Subtask");
        sb.AppendLine($"{subtask.Id}: {subtask.Title}");
        if (!string.IsNullOrWhiteSpace(subtask.Description))
            sb.AppendLine(subtask.Description.Trim());
        if (subtask.Files.Count > 0)
            sb.AppendLine($"Planned files: {string.Join(", ", subtask.Files)}");
        if (!string.IsNullOrWhiteSpace(subtask.Acceptance))
            sb.AppendLine($"Done when: {subtask.Acceptance.Trim()}");
        sb.AppendLine();
        sb.Append(WorkerPrompts.ReadOnly);
        return sb.ToString();
    }

    /// <summary>
    /// The configured worker, or the cheapest allowed one that answers in place (read-only), is registered, has its
    /// executable, a closed circuit and budget. Null when none can run.
    /// </summary>
    private async Task<(IWorker Worker, WorkerEntry Entry)?> ChooseWorkerAsync(
        string jobId, string id, JobCreated job, string? configured, bool allowFallback, CancellationToken ct)
    {
        IEnumerable<WorkerEntry> candidates = !string.IsNullOrWhiteSpace(configured)
            ? new[] { catalog.Get(configured.Trim()) }
            : !allowFallback ? []
            : job.AllowedWorkers
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(catalog.Get)
                .Where(e => e.AnswersInPlace)
                .OrderBy(e => e.CostRank)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in candidates)
        {
            if (!entry.Enabled)
                continue;
            if (workers.Find(entry.Name) is not { } worker
                || (worker is IExecutableWorker cli && ExecutableResolver.Resolve(cli.Executable) is null)
                || (health is not null && !health.TryAcquire(worker.Name)))
                continue;

            if (budget is not null)
            {
                try
                {
                    var decision = await budget.CheckWorkerAsync(worker.Name, [worker.Name], jobId, id, job.ForceClaude, ct)
                        .ConfigureAwait(false);
                    if (decision.Action == BudgetAction.Refuse)
                        continue;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not check the budget of {Worker} for the scout", worker.Name);
                    continue;
                }
            }
            return (worker, entry);
        }
        return null;
    }

    private void RecordHealth(string worker, string? failure, bool timedOut)
    {
        if (health is null)
            return;
        if (failure is null)
        {
            health.RecordSuccess(worker);
            return;
        }
        // The folder changing or an unreadable answer say nothing about the worker's provider.
        if (failure is RepoChangedReason or InvalidOutputReason)
            return;
        var failureClass = FailureClassifier.Classify(failure, timedOut).Class;
        if (FailureClassifier.PunishesHealth(failureClass) || failureClass == FailureClass.QuotaExhausted)
            health.RecordFailure(worker, failure);
    }

    private static string? FailureOf(WorkerResult result, int timeoutSeconds)
    {
        if (result.TimedOut)
            return $"Worker timed out after {timeoutSeconds}s; process tree killed.";
        if (result.StepLimitHit)
            return $"{WorkerFailures.MaxSteps}: step limit reached";
        if (result.FailureReason is not null)
        {
            return WorkerFailures.IsPermissionDenial(result.FailureReason)
                ? $"{WorkerFailures.Denied}: {result.FailureReason}"
                : result.FailureReason;
        }
        if (result.ExitCode != 0)
            return $"Worker exited with code {result.ExitCode}.";
        return string.IsNullOrWhiteSpace(result.FinalMessage) ? "Worker finished without an answer." : null;
    }

    private async Task<Snapshot> SnapshotAsync(string repo, CancellationToken ct)
    {
        var head = await _git.RunCheckedAsync(repo, ["rev-parse", "HEAD"], ct).ConfigureAwait(false);
        // No optional locks: reading must not rewrite the user's index. Every untracked file is listed.
        var status = await _git.RunCheckedAsync(
            repo, ["--no-optional-locks", "status", "--porcelain", "--untracked-files=all"], ct).ConfigureAwait(false);
        return new Snapshot(head.Trim(), status);
    }

    private async Task TryRecordStartAsync(string jobId, string id, EventScope scope, string worker, ExplorerFocus? focus)
    {
        try
        {
            await store.AppendAsync(jobId, JobEventTypes.ScoutStarted, new ScoutStarted(id, worker, focus?.Text, focus?.Key),
                scope, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId}: could not record the start of the read-only run {Id}", jobId, id);
        }
    }

    private Task RecordAsync(
        string jobId, string id, EventScope scope, string worker, bool ok, int files, decimal cost, long started, string? reason) =>
        store.AppendAsync(jobId, JobEventTypes.ScoutFinished,
            new ScoutFinished(id, worker, ok, files, cost, (long)time.GetElapsedTime(started).TotalMilliseconds, reason),
            scope, CancellationToken.None);

    private async Task TryRecordAsync(
        string jobId, string id, EventScope scope, string worker, decimal cost, long started, string reason)
    {
        try
        {
            await RecordAsync(jobId, id, scope, worker, false, 0, cost, started, reason).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId}: could not record the read-only run {Id}", jobId, id);
        }
    }
}
