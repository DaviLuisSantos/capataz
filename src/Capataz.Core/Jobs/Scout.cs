using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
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
            using var doc = JsonDocument.Parse(DshLead.ExtractJson(output));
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
/// ran, gives no handoff. Every run is recorded as <see cref="JobEventTypes.ScoutFinished"/>.
/// </summary>
public sealed class Scout(
    IEventStore store,
    WorkerRegistry workers,
    IWorkerCatalog catalog,
    IOptions<CapatazOptions> options,
    TimeProvider time,
    ILogger<Scout> logger,
    IWorkerHealth? health = null,
    IBudgetGuard? budget = null,
    ProcessSlots? slots = null) : IScout
{
    public const string RepoChangedReason = "o repositório mudou durante o scout";
    public const string NoWorkerReason = "nenhum worker disponível para o scout";
    public const string InvalidOutputReason = "resposta do scout sem JSON válido";

    private readonly GitClient _git = new();

    private sealed record Snapshot(string Head, string Status);

    public async Task<ScoutHandoff?> ScoutAsync(
        string jobId, JobCreated job, Subtask subtask, string? repoMap, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        var workerName = "";
        decimal cost = 0m;
        try
        {
            var chosen = await ChooseWorkerAsync(jobId, subtask, job, ct).ConfigureAwait(false);
            if (chosen is null)
            {
                await RecordAsync(jobId, subtask, workerName, false, 0, cost, started, NoWorkerReason).ConfigureAwait(false);
                return null;
            }

            var (worker, entry) = chosen.Value;
            workerName = worker.Name;
            var o = options.Value.Scout;
            var timeout = TimeSpan.FromSeconds(Math.Max(5, o.TimeoutSeconds));
            var settings = entry.Efforts.Contains("low", StringComparer.OrdinalIgnoreCase) ? new WorkerSettings(null, "low") : null;

            var before = await SnapshotAsync(job.RepoPath, ct).ConfigureAwait(false);
            WorkerResult result;
            using (slots is null ? null : await slots.AcquireAsync(ct).ConfigureAwait(false))
            {
                result = await worker.RunAsync(
                    job.RepoPath, BuildPrompt(job, subtask, repoMap), timeout,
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
            ScoutHandoff? handoff = null;
            if (failure is null)
            {
                handoff = ScoutHandoffFormat.Parse(WorkerStatus.Parse(result.FinalMessage).Message ?? "");
                if (handoff is null)
                    failure = InvalidOutputReason;
            }

            // Checked after a failed run too: a change in the user's folder matters more than why the worker failed.
            try
            {
                if (await SnapshotAsync(job.RepoPath, CancellationToken.None).ConfigureAwait(false) != before)
                {
                    failure = RepoChangedReason;
                    handoff = null;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Job {JobId}: could not check {Repo} after the scout", jobId, job.RepoPath);
                failure = $"could not check the repository after the scout: {ex.Message}";
                handoff = null;
            }

            RecordHealth(worker.Name, failure, result.TimedOut);
            await RecordAsync(jobId, subtask, worker.Name, failure is null, handoff?.Files.Count ?? 0, cost, started, failure)
                .ConfigureAwait(false);
            return failure is null ? handoff : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryRecordAsync(jobId, subtask, workerName, cost, started, "cancelled").ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId}: the scout of subtask {Subtask} failed", jobId, subtask.Id);
            await TryRecordAsync(jobId, subtask, workerName, cost, started, $"Unexpected error: {ex.Message}").ConfigureAwait(false);
            return null;
        }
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
        string jobId, Subtask subtask, JobCreated job, CancellationToken ct)
    {
        var configured = options.Value.Scout.Worker;
        IEnumerable<WorkerEntry> candidates = !string.IsNullOrWhiteSpace(configured)
            ? new[] { catalog.Get(configured.Trim()) }
            : job.AllowedWorkers
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(catalog.Get)
                .Where(e => e.AnswersInPlace)
                .OrderBy(e => e.CostRank)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in candidates)
        {
            if (workers.Find(entry.Name) is not { } worker
                || (worker is IExecutableWorker cli && ExecutableResolver.Resolve(cli.Executable) is null)
                || (health is not null && !health.TryAcquire(worker.Name)))
                continue;

            if (budget is not null)
            {
                try
                {
                    var decision = await budget.CheckWorkerAsync(worker.Name, [worker.Name], jobId, subtask.Id, job.ForceClaude, ct)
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
            return $"{WorkerFailures.Denied}: {result.FailureReason}";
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

    private Task RecordAsync(
        string jobId, Subtask subtask, string worker, bool ok, int files, decimal cost, long started, string? reason) =>
        store.AppendAsync(jobId, JobEventTypes.ScoutFinished,
            new ScoutFinished(subtask.Id, worker, ok, files, cost, (long)time.GetElapsedTime(started).TotalMilliseconds, reason),
            new EventScope(jobId, subtask.Id), CancellationToken.None);

    private async Task TryRecordAsync(
        string jobId, Subtask subtask, string worker, decimal cost, long started, string reason)
    {
        try
        {
            await RecordAsync(jobId, subtask, worker, false, 0, cost, started, reason).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId}: could not record the scout of subtask {Subtask}", jobId, subtask.Id);
        }
    }
}
