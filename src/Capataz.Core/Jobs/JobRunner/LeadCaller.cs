using System.Diagnostics;
using Capataz.Core.Budget;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Privacy;
using Capataz.Core.Streaming;
using Capataz.Core.Telemetry;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Makes one planning call to a lead, with its output on the live stream and its tool calls in the activity log.</summary>
internal sealed class LeadCaller(
    EarlySubtasks early, TaskEventHub? hub, ToolCallRecorder? recorder, IWorkerCatalog? catalog, IKindRegistry kinds,
    IOptions<CapatazOptions> options, ILogger logger, Func<JobCreated, CancellationToken, Task<IReadOnlyList<WorkspaceAttachment>>> attachments)
{
    /// <summary>What the lead answered; a lead that throws gives a result with the error and no plan.</summary>
    /// <param name="outOfTurns">The attempt before ran out of turns: the lead is told to answer without exploring.</param>
    /// <param name="live">Receives the subtasks started while the plan is streamed; null = the plan is not streamed.</param>
    /// <param name="clock">Runs since the start of the attempt.</param>
    /// <param name="amendment">See <see cref="LeadRequest.Amendment"/>.</param>
    internal async Task<LeadResult> AskAsync(
        string jobId, JobCreated job, LeadInputs inputs, ILead active, string? model, string? effort, int attempt,
        string? previousError, bool outOfTurns, List<EarlySubtask>? live, Stopwatch clock, CancellationToken ct,
        string? amendment = null)
    {
        if (await DataScope.PassAsync(options.Value, active.Name, model ?? active.ConfiguredModel(options.Value)).ConfigureAwait(false) is { } refusal)
            return new LeadResult(null, refusal, new LeadUsage(null, null, 0, null, inputs.Lean));
        var onLine = LeadLineSink(jobId, quietDeltas: live is not null);
        // The lead's span, and the one around it: what starts while the lead still answers belongs to the outer one.
        Activity? span = null;
        var outer = Activity.Current;
        if (live is not null)
        {
            var picker = new EarlySubtaskPicker(inputs.Workers, exclusive: ExclusiveResources.Of(job.RepoPath));
            var sink = onLine;
            onLine = async line =>
            {
                if (sink is not null)
                    await sink(line).ConfigureAwait(false);
                foreach (var subtask in picker.Feed(line))
                {
                    if (span is not null)
                        Activity.Current = outer;
                    await early.StartAsync(
                        jobId, job, live, subtask, attempt, clock.ElapsedMilliseconds, Math.Max(2, picker.Started),
                        inputs.Context, inputs.Memory, inputs.Sessions, ct).ConfigureAwait(false);
                }
            };
        }

        // One recorded run per planning attempt: the lead's tool calls go to the job's activity log.
        var calls = recorder?.Begin(jobId, jobId, JobRunner.LeadSubtaskId, ToolCallSource.Lead, active.Name);
        if (calls is not null)
        {
            var inner = onLine;
            onLine = line =>
            {
                calls.Feed(line);
                return inner is null ? ValueTask.CompletedTask : inner(line);
            };
        }

        // Only the first attempt goes without tools: a retry can look for what was missing.
        var singleShot = outOfTurns
            || (attempt == 1
                && ((!string.IsNullOrWhiteSpace(inputs.Explorer) && options.Value.Lead.ExplorerSingleShot)
                    || (inputs.HasLikelyFiles && options.Value.Lead.LexicalSingleShot)));
        // A lead without free calls left is not a paused job yet: the selector looks for another free one.
        using var role = FreeCallScope.EnterRole(FreeCallRoles.Plan);
        using var routes = FreeCallScope.Current?.WatchRoutes();
        using var lead = span = CapatazTelemetry.StartAgent(
            "lead", jobId, JobRunner.LeadSubtaskId, active.Name, model ?? active.ConfiguredModel(options.Value));
        try
        {
            var result = await active.PlanAsync(
                new LeadRequest(
                    inputs.Directory, inputs.Prompt, inputs.Workers, job.BuildCommand, outOfTurns ? null : previousError,
                    model, inputs.RepoMap, job.PriorFailure, inputs.Signals, ReproTest: job.ReproTest, Effort: effort,
                    OnLine: onLine, Memory: inputs.Memory, OutOfTurns: outOfTurns, Explorer: inputs.Explorer,
                    ProtectedPaths: ProtectedFiles.Describe(ProtectedFiles.For(options.Value.ProtectedFiles, job.Prompt)),
                    SingleShot: singleShot,
                    WebResearch: inputs.WebResearch,
                    ExecutesPlan: job.ExecutesPlan,
                    SimpleWorkers: catalog is null ? null : [.. inputs.Workers.Where(w => catalog.Get(w).SimpleOnly)],
                    Complexity: job.Decision?.Complexity,
                    ReferencedFiles: inputs.ReferencedFiles,
                    ProjectContext: WorkspaceAttachments.WorktreeNote(await attachments(job, ct).ConfigureAwait(false), inputs.HasTexts),
                    KindRules: kinds.Resolve(JobKinds.Normalize(job.Kind), null).LeadRules,
                    CentralFiles: inputs.CentralFiles,
                    Team: job.Team,
                    Amendment: amendment,
                    // Read from the base checkout, never from a worktree a worker may have edited.
                    Standards: !job.Question && RepoStandardsLoader.Load(job.RepoPath, options.Value.RepoStandards) is { } standards
                        ? RepoStandardsLoader.Catalog(standards)
                        : null,
                    Sessions: inputs.Sessions),
                ct).ConfigureAwait(false);
            CapatazTelemetry.FinishAgent(span, result.Usage.Tokens, result.Usage.CostUsd, result.Usage.Model, result.Error);
            if (result.Plan is null && routes?.Refusal is { } limit)
            {
                FreeCallScope.Current?.LeadOut(limit);
                result = result with { ModelOnly = true };
            }
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            CapatazTelemetry.FinishAgent(span, null, null, null, "cancelled");
            throw;
        }
        catch (Exception ex)
        {
            CapatazTelemetry.FinishAgent(span, null, null, null, $"lead failed: {ex.Message}");
            return new LeadResult(null, $"lead failed: {ex.Message}", new LeadUsage(null, null, 0, null, inputs.Lean));
        }
        finally
        {
            calls?.Dispose();
        }
    }

    /// <summary>
    /// Publishes each stdout line of the lead as worker.output and, when it is a tool call, as worker.activity, on the
    /// job's live stream with the subtask id "lead". Null without a hub. A new sink per attempt: the parser keeps the step.
    /// </summary>
    /// <param name="quietDeltas">
    /// Leaves out the <c>stream_event</c> lines of <c>--include-partial-messages</c>: they are chunks of messages that also
    /// arrive whole.
    /// </param>
    private Func<string, ValueTask>? LeadLineSink(string jobId, bool quietDeltas = false)
    {
        if (hub is null)
            return null;
        var activities = new WorkerActivityParser();
        return line =>
        {
            // The pieces of a REST lead's answer are not output of their own: they are only for PlanStreamParser.
            if (line.StartsWith(PlanStreamParser.DeltaLineStart, StringComparison.Ordinal)
                || quietDeltas && line.StartsWith("{\"type\":\"stream_event\"", StringComparison.Ordinal))
                return ValueTask.CompletedTask;
            try
            {
                var now = DateTimeOffset.UtcNow;
                hub.Publish(StreamEvent.Transient(jobId, EventTypes.WorkerOutput, now, new { stream = "stdout", line }, jobId, JobRunner.LeadSubtaskId));
                if (activities.Feed(line) is { } activity)
                    hub.Publish(StreamEvent.Transient(
                        jobId, EventTypes.WorkerActivity, now,
                        System.Text.Json.JsonSerializer.SerializeToElement(activity, System.Text.Json.JsonSerializerOptions.Web),
                        jobId, JobRunner.LeadSubtaskId));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not publish a line of the lead");
            }
            return ValueTask.CompletedTask;
        };
    }
}

/// <summary>What every planning attempt of a job gives the lead.</summary>
/// <param name="Directory">The checkout the lead reads.</param>
/// <param name="Prompt">The request followed by the earlier <paramref name="Context"/>.</param>
/// <param name="Signals">The quota and history of the workers.</param>
/// <param name="HasLikelyFiles">The search of the request (<see cref="LexicalPrefetch"/>) found files.</param>
/// <param name="CentralFiles">See <see cref="LeadRequest.CentralFiles"/>.</param>
/// <param name="Sessions">See <see cref="LeadRequest.Sessions"/>.</param>
/// <param name="HasTexts">The texts attached to the project are in <paramref name="Directory"/>.</param>
internal sealed record LeadInputs(
    string Directory, string Prompt, string? Context, IReadOnlyList<string> Workers, string? Signals, string? RepoMap, string? Memory,
    string? WebResearch, string? Explorer, string? ReferencedFiles, bool Lean, bool HasLikelyFiles, bool HasTexts,
    IReadOnlyList<string>? CentralFiles = null, string? Sessions = null);
