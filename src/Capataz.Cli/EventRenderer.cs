using System.Globalization;
using System.Text.Json;
using Capataz.Client.I18n;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Workers;

namespace Capataz.Cli;

/// <summary>Turns the durable events of a job (or single task) into one readable terminal line each.</summary>
public sealed class EventRenderer(TextWriter output)
{
    /// <summary>
    /// Event types the terminal deliberately shows nothing for: streamed output (too noisy, or handled by
    /// <see cref="LiveRenderer"/>) and the quota readings of the "quota" stream. Every other type has its own line in
    /// <see cref="Describe"/>; a test fails when a new type gets neither.
    /// </summary>
    public static readonly IReadOnlySet<string> Silent = new HashSet<string>(StringComparer.Ordinal)
    {
        EventTypes.QuotaRead,
        EventTypes.FreeQuotaUsage,
        EventTypes.WorkerOutput,
        EventTypes.VerifyOutput,
        EventTypes.WorkerActivity,
        EventTypes.AnswerDelta,
        EventTypes.ToolCall,
        // A diagnostic record of the route selector in shadow; it is not a step of the job.
        Capataz.Core.Routing.EventStoreRouteShadowSink.EventType,
        // Bookkeeping of the artifact store; `capataz artifacts` and the job's report list what a job produced.
        JobEventTypes.ArtifactStored,
        JobEventTypes.ArtifactPruned,
    };

    /// <summary>Writes one line (or a few, for a plan) per durable frame; live worker output is skipped.</summary>
    public void Render(SseFrame frame)
    {
        var root = frame.Data;
        // Live worker output has no payload (it carries "data") and is far too noisy for the terminal.
        if (!root.TryGetProperty("payload", out var p))
            return;

        var prefix = root.TryGetProperty("subtaskId", out var sid) && sid.ValueKind == JsonValueKind.String
            ? $"[{sid.GetString()}] " : "";
        var line = Describe(frame.Event, p);
        // An empty line is an event with nothing to add to the ones around it.
        if (string.IsNullOrEmpty(line)) return;
        // How to answer needs the job id, which is on the frame and not in the payload.
        if (frame.Event == JobEventTypes.WorkerQuestionAsked)
            line += "\n" + Event("questionReply",
                ("job", Str(root, "jobId") is { Length: > 0 } job ? job : "<jobId>"), ("questionId", Str(p, "questionId")));
        foreach (var l in line.Split('\n'))
            output.WriteLine($"{prefix}{l}");
    }

    /// <summary>The line(s) for one event; null for a <see cref="Silent"/> type; the raw type for one this CLI does not know.</summary>
    public static string? Describe(string type, JsonElement p)
    {
        if (type.StartsWith("team.", StringComparison.Ordinal) || type is JobEventTypes.PlanEdited or JobEventTypes.SubtaskReassigned)
            return Event("teamChanged", ("event", type));
        if (Silent.Contains(type))
            return null;
        switch (type)
        {
            case EventTypes.TaskCreated:
                return Event("taskCreated", ("worker", Str(p, "worker")))
                    + (Str(p, "title") is { Length: > 0 } taskTitle ? $": {taskTitle.ReplaceLineEndings(" ")}" : "");
            case EventTypes.WorktreeCreated:
                return Event("worktreeReady", ("branch", Str(p, "branch")))
                    + (Count(p, "mergedBranches") > 0 ? " " + Event("mergedBranches", ("branches", string.Join(", ", Strings(p, "mergedBranches")))) : "");
            case EventTypes.WorktreeSetup:
                return Bool(p, "succeeded")
                    ? Event("setupDone", ("files", Count(p, "copiedFiles")),
                        ("directories", Count(p, "directories") > 0 ? Event("setupDirectories", ("dirs", Count(p, "directories"))) : ""),
                        ("duration", Duration(Long(p, "durationMs"))))
                    : Event("setupFailed", ("error", Str(p, "error").ReplaceLineEndings(" ")));
            case EventTypes.DependenciesSynced:
                return Bool(p, "succeeded")
                    ? Event("dependenciesSynced", ("directory", Str(p, "directory")), ("command", Str(p, "command")))
                    : Event("dependenciesFailed", ("directory", Str(p, "directory")), ("code", Int(p, "exitCode")), ("timedOut", TimedOut(p)));
            case EventTypes.TestsGuarded:
                return Count(p, "findings") > 0
                    ? Event("testGuard", ("findings", string.Join("; ", Strings(p, "findings"))))
                    : Event("testGuardRestored", ("files", string.Join(", ", Strings(p, "restored"))));
            case EventTypes.ContractGuarded:
                return Event("contractGuardRestored", ("files", string.Join(", ", Strings(p, "restored"))));
            case JobEventTypes.RepairUndone:
                return Event("repairUndone", ("commit", Short(Str(p, "commit"))));
            case JobEventTypes.ContractPrepared:
                return Event("contractPrepared", ("scenes", Int(p, "scenes")), ("duration", Duration(SecondsAsMs(p, "durationSeconds"))),
                    ("commit", Short(Str(p, "commit"))))
                    + (SecondsAsMs(p, "requestedSeconds") is > 0 and var requested
                        ? Event("contractDuration", ("requested", Duration(requested)), ("duration", Duration(SecondsAsMs(p, "durationSeconds"))))
                        : "");
            case JobEventTypes.FolderAdopted:
                return Event("folderAdopted", ("root", Str(p, "root")), ("commit", Short(Str(p, "commit"))),
                    ("large", Int(p, "largeFiles")));
            case JobEventTypes.ArtifactsExported:
                return Event("artifactsExported", ("files", Count(p, "files")), ("kept", Count(p, "kept")),
                    ("skipped", Count(p, "skipped")));
            case JobEventTypes.JobCreated:
                return Event("jobCreated", ("base", Str(p, "baseRef")))
                    + (Decision(p) is { } decision ? $"\n{decision}" : "");
            case JobEventTypes.PlanRequested:
                return Event("planRequested", ("attempt", Int(p, "attempt")));
            case JobEventTypes.PlanCreated:
                return DescribePlan(p);
            case JobEventTypes.PlanRejected:
                return Event("planRejected", ("reason", Str(p, "reason")));
            case JobEventTypes.PlanWaiting:
                return Until(p) is { } until
                    ? Event("planWaiting", ("lead", Str(p, "lead")), ("until", until))
                    : Event("planWaitingUnknown", ("lead", Str(p, "lead")));
            case JobEventTypes.PlanEarlyDispatched:
                return Event("planEarlyDispatched",
                    ("id", p.ValueKind == JsonValueKind.Object && p.TryGetProperty("subtask", out var early) ? Str(early, "id") : ""),
                    ("ms", Long(p, "elapsedMs")));
            case JobEventTypes.PlanEarlyDiscarded:
                return Event("planEarlyDiscarded", ("id", Str(p, "subtaskId")), ("reason", Str(p, "reason")));
            case JobEventTypes.SwarmDecided:
                return Bool(p, "split")
                    ? Event("swarmSplit", ("n", Int(p, "workers")), ("speedup", Speedup(p)))
                    : Event("swarmInSequence", ("reason", Event("swarm." + Str(p, "reason"), ("speedup", Speedup(p)))));
            case JobEventTypes.PlanAmended:
                var trigger = Count(p, "added") == 0 && Count(p, "replaced") == 0 ? "nothing" : Str(p, "trigger");
                return Event("amended." + trigger, ("id", Str(p, "subtask")), ("n", Count(p, "added")));
            case JobEventTypes.SubtaskBlocked:
                return Event("blocked", ("id", Str(p, "subtaskId")), ("reason", Event("blocked." + Str(p, "reason"))), ("asked", Str(p, "asked")));
            case JobEventTypes.SubtaskIntegrated:
                return Event(Bool(p, "repaired") ? "integratedRepaired" : "integrated", ("id", Str(p, "subtaskId")));
            case JobEventTypes.SwarmNotice:
                return Event("notice." + Str(p, "kind"), ("id", Str(p, "subtaskId")), ("files", string.Join(", ", Strings(p, "files"))),
                    ("with", string.Join(", ", Strings(p, "with"))));
            case JobEventTypes.PlanReplan:
                return Event("planReplan", ("attempt", Int(p, "attempt")));
            case JobEventTypes.SubtaskScheduled:
                return Str(p, "continuesFrom") is { Length: > 0 } scheduledAfter
                    ? Event("scheduledContinues", ("worker", Str(p, "worker")), ("previous", scheduledAfter))
                    : Event("scheduled", ("worker", Str(p, "worker")));
            case JobEventTypes.SubtaskSkipped:
                return Event("skipped", ("reason", Str(p, "reason")));
            case JobEventTypes.SubtaskWaiting:
                return Until(p) is { } back
                    ? Event("subtaskWaiting", ("worker", Str(p, "worker")), ("until", back))
                    : Event("subtaskWaitingUnknown", ("worker", Str(p, "worker")));
            case EventTypes.WorkerStarted:
                return Event("workerStarted", ("worker", Str(p, "worker")));
            case EventTypes.WorkerSilent:
                return Event("workerSilent");
            case EventTypes.WorkerResumed:
                return Event("workerResumed");
            case EventTypes.WorkerNudged:
                return Event("workerNudged", ("text", Str(p, "text")));
            case JobEventTypes.SubtaskRetryRequested:
                return Event("retryRequested", ("id", Str(p, "subtaskId")),
                    ("worker", Str(p, "worker") is { Length: > 0 } retryWorker ? Event("retryWorker", ("worker", retryWorker)) : ""),
                    ("scratch", Bool(p, "fromScratch") ? Event("retryFromScratch") : ""));
            case EventTypes.WorkerFinished:
                return Event("workerFinished", ("code", Int(p, "exitCode")), ("cost", Cost(p, "estimatedCostUsd")),
                    ("duration", Duration(Long(p, "durationMs"))),
                    ("extra", TimedOut(p) + (Bool(p, "stepLimitHit") ? Event("stepLimit") : "") + QuotaMove(p)));
            case EventTypes.ChangesCommitted:
                return Event("filesChanged", ("n", Count(p, "files")));
            case EventTypes.VerifyStarted:
                return Event("verifying");
            case EventTypes.VerifyFinished:
                return Bool(p, "passed") ? Event("testsPassed") : Event("testsFailed", ("code", Int(p, "exitCode")), ("timedOut", TimedOut(p)));
            case EventTypes.TaskCompleted:
                return Event(Bool(p, "approved") ? "doneApproved" : "doneRejected")
                    + (Str(p, "partial") is { Length: > 0 } left ? " " + Event("partial", ("left", left.ReplaceLineEndings(" "))) : "");
            case EventTypes.TaskFailed:
                return Event("failed", ("reason", Reason(Str(p, "reason"))));
            case EventTypes.TaskCancelled:
                return Event("cancelled", ("reason", Str(p, "reason")));
            case EventTypes.TrajectoryEscalated:
                return Event("escalatingEarly", ("reason", Str(p, "reason")));
            case EventTypes.WarmRepairStarted:
                return Event("warmRepair", ("attempt", Int(p, "attempt")), ("command", Str(p, "command")));
            case JobEventTypes.JobRemoteBehind:
                return Reports.BehindMessage(new RemoteBehind(Str(p, "upstream"), Str(p, "remoteCommit")));
            case JobEventTypes.IntegrationStarted:
                return Event("integrationStarted", ("n", Count(p, "branches")), ("branch", Str(p, "branch")));
            case JobEventTypes.IntegrationMerged:
                return Event("integrationMerged", ("commit", Short(Str(p, "commit"))));
            case JobEventTypes.IntegrationConflict:
                return Event("integrationConflict", ("files", string.Join(", ", Strings(p, "conflictFiles"))));
            case JobEventTypes.JobVerifyStarted:
                return Event("jobVerifyStarted", ("command", Str(p, "command")));
            case JobEventTypes.JobVerifyFinished:
                return Bool(p, "passed") ? Event("integrationTestsPassed") : Event("integrationTestsFailed", ("code", Int(p, "exitCode")));
            case JobEventTypes.CheckStarted:
                return Event("checkStarted", ("stage", Str(p, "stage")));
            case JobEventTypes.CheckFinished:
                return Event(Bool(p, "passed") ? "checkPassed" : "checkFailed", ("stage", Str(p, "stage")),
                    ("blocking", Items(p, "findings").Count(f => Str(f, "severity") == "blocking")));
            case JobEventTypes.RepairStarted:
                return Event("repairStarted", ("rung", Int(p, "rung")), ("attempt", Int(p, "attempt")), ("target", Str(p, "target")),
                    ("worker", Str(p, "worker")), ("trigger", Str(p, "trigger")));
            case JobEventTypes.RepairWaiting:
                return Until(p) is { } retry
                    ? Event("repairWaiting", ("until", retry))
                    : Event("repairWaitingUnknown");
            case JobEventTypes.RepairFinished:
                return Event(Bool(p, "succeeded") ? "repairSucceeded" : "repairFailed", ("rung", Int(p, "rung")), ("cost", Cost(p, "costUsd")))
                    + (!Bool(p, "succeeded") && Str(p, "reason") is { Length: > 0 } repairWhy ? $": {Clip(Reason(repairWhy))}" : "")
                    + (!Bool(p, "succeeded") && Str(p, "said") is { Length: > 0 } repairSaid ? $" ({Clip(repairSaid)})" : "");
            case JobEventTypes.EscalationStarted:
                return Event("escalationStarted", ("target", Str(p, "target")), ("from", Int(p, "fromRung")), ("to", Int(p, "toRung")),
                    ("worker", Str(p, "worker")));
            case JobEventTypes.BudgetWarning:
                return Event("budgetWarning", ("kind", Str(p, "kind")), ("used", Dec(p, "used")), ("limit", Dec(p, "limit")), ("percent", Frac(p)));
            case JobEventTypes.BudgetBlocked:
                return Event("budgetBlocked", ("kind", Str(p, "kind")), ("action", Str(p, "action")))
                    + (Str(p, "fromWorker") is { Length: > 0 } source ? $" {source} -> {Str(p, "toWorker")}" : "");
            case JobEventTypes.RaceStarted:
                return Event("raceStarted",
                    ("contestants", string.Join(", ", Items(p, "contestants").Select(c => $"{Str(c, "worker")} ({Str(c, "family")})"))));
            case JobEventTypes.DuelRecorded:
                return Event("duel", ("winner", Str(p, "winner")), ("loser", Str(p, "loser")));
            case JobEventTypes.RaceFinished:
                return (Str(p, "winner") is { Length: > 0 } winner
                    ? Event("raceWinner", ("winner", winner))
                    : Event("raceNoWinner"))
                    + (Str(p, "reason") is { Length: > 0 } why ? $" ({why})" : "")
                    + (Str(p, "layer") is { Length: > 0 } layer ? " " + Event("raceLayer", ("layer", layer)) : "");
            case JobEventTypes.ScoutStarted:
                return Event("scoutStarted",
                    ("role", Event(Capataz.Core.Jobs.Scout.IsExplorer(Str(p, "subtaskId")) ? "explorerRole" : "scoutRole")),
                    ("worker", Str(p, "worker")));
            case JobEventTypes.ScoutFinished:
                var scoutRole = Event(Capataz.Core.Jobs.Scout.IsExplorer(Str(p, "subtaskId")) ? "explorerRole" : "scoutRole");
                return Bool(p, "ok")
                    ? Event("scoutDone", ("role", scoutRole), ("worker", Str(p, "worker")), ("files", Int(p, "files")),
                        ("cost", Cost(p, "costUsd")), ("duration", Duration(Long(p, "durationMs"))))
                    : Event("scoutFailed", ("role", scoutRole), ("worker", Str(p, "worker")))
                        + (Str(p, "reason") is { Length: > 0 } scoutWhy ? $": {scoutWhy.ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.WaveReviewed:
                return Event("waveReview", ("critic", Str(p, "critic") is { Length: > 0 } waveCritic ? $" ({waveCritic})" : ""),
                        ("blocking", Int(p, "blocking")))
                    + (Bool(p, "repaired") ? Event("repaired") : "")
                    + (Str(p, "reason") is { Length: > 0 } waveWhy ? $" - {Reason(waveWhy).ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.WaveVerified:
                return Event("waveCheck", ("wave", Int(p, "wave")), ("subtasks", string.Join(", ", Strings(p, "subtasks"))),
                    ("result", Str(p, "skipped") is { Length: > 0 } waveSkipped
                        ? Event("waveSkipped", ("reason", waveSkipped.ReplaceLineEndings(" ")))
                        : Bool(p, "passed") ? Event("wavePassed")
                        : Bool(p, "timedOut") ? Event("waveTimedOut")
                        : Event("waveFailed", ("code", Int(p, "exitCode")))));
            case JobEventTypes.JobRepro:
                return Event("repro", ("outcome", Str(p, "outcome")))
                    + (Str(p, "message") is { Length: > 0 } msg ? $" - {msg.ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.JobTestStrength:
                return Event("testStrength", ("outcome", Str(p, "outcome")), ("caught", Int(p, "caught")), ("tried", Int(p, "tried")))
                    + (Str(p, "message") is { Length: > 0 } strengthMsg ? $" - {strengthMsg.ReplaceLineEndings(" ")}" : "")
                    + (string.Join("; ", Strings(p, "survivors")) is { Length: > 0 } survivors
                        ? Event("testSurvivors", ("survivors", survivors))
                        : "");
            case JobEventTypes.JobAccepted:
                return p.TryGetProperty("request", out var accepted) && Strings(accepted, "waitFor") is { Count: > 0 } waitsFor
                    ? Event("jobWaiting", ("jobs", string.Join(", ", waitsFor)),
                        ("until", Reports.WaitLabel(Str(accepted, "waitUntil") ?? WaitConditions.Completed)))
                    : Event("jobAccepted");
            case JobEventTypes.JobReady:
                return Event(Str(p, "reason") switch { JobChain.Released => "jobReleased", ProjectGate.Resumed => "projectResumed", _ => "jobReady" },
                    ("duration", Duration(Long(p, "waitedSeconds") * 1000)));
            case JobEventTypes.JobDeferred:
                return Str(p, "reason") switch
                {
                    "busy" => Event("deferredBusy"),
                    "no_idle_quota" => Event("deferredQuota"),
                    ProjectGate.Paused => Event("deferredProject"),
                    var other => Event("deferredOther", ("reason", other)),
                };
            case JobEventTypes.JobAdmitted:
                return Event("jobAdmitted", ("duration", Duration(Long(p, "waitedSeconds") * 1000)), ("reason", Str(p, "reason")));
            case JobEventTypes.JobEscalated:
                return Event("jobEscalated", ("id", Str(p, "newJobId")), ("reason", Str(p, "reason")));
            case JobEventTypes.JobResumed:
                return Event("jobResumed", ("n", Count(p, "reusedSubtasks")));
            case JobEventTypes.JobSyncStarted:
                return Event("syncStarted");
            case JobEventTypes.JobSynced:
                return Event("synced", ("base", Str(p, "baseRef")), ("commit", Short(Str(p, "integrationCommit"))))
                    + (Bool(p, "repaired") ? Event("repaired") : "")
                    + (Bool(p, "verified") ? Event("verified") : "")
                    + (Str(p, "reason") is { Length: > 0 } syncReason ? $" - {syncReason.ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.JobAutoMerge:
                return Event("autoMerge", ("status", Str(p, "status")))
                    + (Str(p, "branch") is { Length: > 0 } mergeBranch ? $" ({mergeBranch})" : "")
                    + (Str(p, "message") is { Length: > 0 } mergeMsg ? $" - {MergeNotice.Translate(mergeMsg).ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.JobMerged:
                return Event("merged")
                    + (Str(p, "commit") is { Length: > 0 } mergedCommit ? $" ({Short(mergedCommit)})" : "")
                    + (Str(p, "source") is { Length: > 0 } mergedBy ? " " + Event("mergedVia", ("source", mergedBy)) : "")
                    + (MergeNotice.Of(Str(p, "message")) is { Length: > 0 } renamed ? $" - {renamed}" : "");
            case JobEventTypes.JobDiscarded:
                return Count(p, "deleted") == 0
                    ? Event("discardedNothing")
                    : Event("discarded", ("branches", string.Join(", ", Strings(p, "deleted"))));
            case JobEventTypes.JobReviewed:
                return Event("reviewed", ("verdict", Str(p, "verdict")))
                    + (Str(p, "note") is { Length: > 0 } reviewNote ? $" - {reviewNote.ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.JobPauseRequested:
                return Event("pauseRequested", ("source", Str(p, "source")));
            case JobEventTypes.JobPullRequest:
                return Event(Str(p, "action") == "updated" ? "prUpdated" : "prOpened", ("number", Int(p, "number")), ("url", Str(p, "url")));
            case JobEventTypes.JobPrRound:
                return Event("prRound", ("number", Int(p, "number")), ("round", Int(p, "round")), ("cause", Str(p, "cause")))
                    + (Str(p, "jobId") is { Length: > 0 } roundJob ? $" ({roundJob})" : "");
            case JobEventTypes.HookFinished:
                return Int(p, "exitCode") == 0 && !Bool(p, "timedOut")
                    ? Event("hookPassed", ("hook", Str(p, "hook")), ("command", Str(p, "command")), ("duration", Duration(Long(p, "durationMs"))))
                    : Event("hookFailed", ("hook", Str(p, "hook")), ("command", Str(p, "command")), ("code", Int(p, "exitCode")),
                        ("timedOut", TimedOut(p)));
            case JobEventTypes.AdvisorAnswered:
                return Str(p, "answer") is { Length: > 0 }
                    ? Event("advisorAnswered", ("id", Str(p, "subtaskId")))
                    : Event("advisorNoAnswer", ("id", Str(p, "subtaskId")), ("error", Str(p, "error")));
            case JobEventTypes.ApprovalRequested:
                return Event("approvalRequested", ("server", Str(p, "server")), ("tool", Str(p, "tool")));
            case JobEventTypes.ApprovalDecided:
                return Event(Bool(p, "allowed") ? "approved" : "refused", ("server", Str(p, "server")), ("tool", Str(p, "tool")));
            case JobEventTypes.WorkerQuestionAsked:
                return Event("questionAsked", ("id", Str(p, "subtaskId")), ("questionId", Str(p, "questionId")),
                        ("question", Clip(Str(p, "question").ReplaceLineEndings(" "))))
                    + (Strings(p, "options") is { Count: > 0 } choices
                        ? " " + Event("questionOptions", ("options", string.Join(" | ", choices).ReplaceLineEndings(" "))) : "");
            case JobEventTypes.WorkerQuestionAnswered:
                return Bool(p, "timedOut")
                    ? Event("questionTimedOut", ("id", Str(p, "subtaskId")))
                    : Event("questionAnswered", ("id", Str(p, "subtaskId")), ("answer", Clip(Str(p, "answer").ReplaceLineEndings(" "))));
            case JobEventTypes.TestsUpdated:
                return Event("testsUpdated", ("files", string.Join(", ", Strings(p, "files"))));
            case EventTypes.CheckoutChanged:
                // The payload carries at most 20 files; "total" counts all of them.
                var listed = Strings(p, "files");
                return Event("checkoutChanged", ("worker", Str(p, "worker")), ("files", string.Join(", ", listed)),
                    ("more", Int(p, "total") - listed.Count is > 0 and var rest ? " " + Event("checkoutMore", ("n", rest)) : ""));
            case JobEventTypes.McpSkipped:
                return Event("mcpSkipped", ("worker", Str(p, "worker")), ("servers", string.Join(", ", Strings(p, "servers"))));
            case JobEventTypes.SubtaskSteered:
                return Event("steered", ("id", Str(p, "subtaskId"))) + (Str(p, "method") switch
                {
                    "turn_interrupt" => " " + Event("turnInterrupted"),
                    "session_cancel" => " " + Event("promptCancelled"),
                    "restart" => " " + Event("workerRestarted"),
                    { Length: > 0 } other => $" ({other})",
                    _ => "",
                }) + (Str(p, "text") is { Length: > 0 } steerText ? $": {Clip(steerText.ReplaceLineEndings(" "))}" : "");
            case JobEventTypes.SubtaskClaimed:
                return Str(p, "workerName") is { Length: > 0 } claimedBy ? Event("subtaskClaimed", ("worker", claimedBy)) : "";
            // Without a note or a report these two only repeat the lines of the task itself: an empty line, which is not printed.
            case JobEventTypes.SubtaskProgress:
                return Str(p, "note") is { Length: > 0 } progressNote
                    ? Event("subtaskProgress", ("message", Clip(progressNote.ReplaceLineEndings(" ")))) : "";
            case JobEventTypes.SubtaskCompleted:
                return Str(p, "report") is { Length: > 0 } doneReport
                    ? Event("subtaskCompleted", ("summary", Clip(doneReport.ReplaceLineEndings(" ")))) : "";
            case JobEventTypes.SubtaskFailed:
                return Event("subtaskFailed", ("reason", Str(p, "reason")));
            case JobEventTypes.MemoryInjected:
                return Bool(p, "heldOut")
                    ? Event("memoryHeldOut")
                    : Event(Str(p, "target") == "repair" ? "memoryInjectedRepair" : "memoryInjected", ("n", Count(p, "items")));
            case JobEventTypes.SessionsInjected:
                return Event("sessionsInjected", ("n", Count(p, "jobIds")));
            case JobEventTypes.DataSent:
                return Event("dataSent", ("provider", Str(p, "provider")), ("model", Str(p, "model") is { Length: > 0 } sentModel ? $" ({sentModel})" : ""));
            case JobEventTypes.MemoryFeedback:
                var votes = Items(p, "votes");
                var useful = votes.Count(v => Bool(v, "useful"));
                return Event("memoryFeedback", ("useful", useful), ("wrong", votes.Count - useful));
            case JobEventTypes.MemoryConsolidated:
                return Event("memoryConsolidated", ("added", Int(p, "added")), ("rejected", Count(p, "rejected")));
            case JobEventTypes.PlanApproved:
                return DescribeApproval(p);
            case JobEventTypes.CriticStarted:
                return Event("criticStarted", ("provider", Str(p, "provider"))) + (Str(p, "model") is { Length: > 0 } cm ? $" ({cm})" : "");
            case JobEventTypes.CriticFinished:
                return DescribeCritic(p);
            case JobEventTypes.VisualStarted:
                return Event("visualStarted", ("provider", Str(p, "provider"))) + (Str(p, "model") is { Length: > 0 } vm ? $" ({vm})" : "");
            case JobEventTypes.VisualFinished:
                return DescribeReview(p, "visual");
            case JobEventTypes.TextStarted:
                return Event("textStarted", ("provider", Str(p, "provider"))) + (Str(p, "model") is { Length: > 0 } tm ? $" ({tm})" : "");
            case JobEventTypes.TextFinished:
                return DescribeReview(p, "text") + (Count(p, "cut") is > 0 and var cut ? Event("textCut", ("n", cut)) : "");
            case JobEventTypes.JobCompleted:
                return Event(Bool(p, "planOnly") ? "planReady" : "jobCompleted");
            case JobEventTypes.JobFailed:
                return Event("jobFailed", ("reason", Reason(Str(p, "reason"))))
                    + (Str(p, "detail") is { Length: > 0 } detail ? $" - {Reason(detail).ReplaceLineEndings(" ")}" : "");
            case JobEventTypes.JobCancelled:
                return Event(p.TryGetProperty("paused", out var paused) && paused.ValueKind == JsonValueKind.True
                    ? "jobPaused" : "jobCancelled", ("reason", Str(p, "reason")));
            default:
                return type;
        }
    }

    /// <summary>The decision line of a <c>job.created</c> payload; null when it carries no decision.</summary>
    public static string? Decision(JsonElement p) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty("decision", out var d) && d.ValueKind == JsonValueKind.Object
            ? Reports.DecisionLine(Bool(d, "question"), Str(d, "worker"), Str(d, "model"), Str(d, "effort"), Bool(d, "plan"), Str(d, "source"))
            : null;

    private static string Speedup(JsonElement p) =>
        (p.TryGetProperty("speedup", out var x) && x.TryGetDouble(out var v) ? v : 1).ToString("0.##", CultureInfo.InvariantCulture);

    private static string DescribePlan(JsonElement p)
    {
        var lines = new List<string>();
        if (!p.TryGetProperty("plan", out var plan) || !plan.TryGetProperty("subtasks", out var subtasks)
            || subtasks.ValueKind != JsonValueKind.Array)
            return Event("planCreated");
        var reused = p.TryGetProperty("reusedFrom", out var from) && from.ValueKind == JsonValueKind.String
            ? " " + Event("planReused", ("id", from.GetString()))
            : "";
        lines.Add(Event("planSubtasks", ("n", subtasks.GetArrayLength()), ("reused", reused)));
        foreach (var s in subtasks.EnumerateArray())
        {
            var deps = Strings(s, "dependsOn");
            lines.Add($"  {Str(s, "id")} [{Str(s, "worker")}] {Str(s, "title")}"
                + (deps.Count > 0 ? " " + Event("after", ("dependencies", string.Join(", ", deps))) : ""));
        }
        return string.Join('\n', lines);
    }

    private static string DescribeApproval(JsonElement p)
    {
        var line = Event("planApproved");
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("workers", out var workers) && workers.ValueKind == JsonValueKind.Object)
        {
            var swaps = workers.EnumerateObject()
                .Where(w => w.Value.ValueKind == JsonValueKind.String)
                .Select(w => $"{w.Name}={w.Value.GetString()}").ToList();
            if (swaps.Count > 0)
                line += $" (workers: {string.Join(", ", swaps)})";
        }
        return line;
    }

    private static string DescribeCritic(JsonElement p)
    {
        if (Str(p, "skipped") is { Length: > 0 } skipped)
            return Event("criticSkipped", ("reason", Reason(skipped).ReplaceLineEndings(" ")));
        if (!p.TryGetProperty("review", out var review) || review.ValueKind != JsonValueKind.Object)
            return Event("criticFinished");
        var findings = Items(review, "findings");
        var line = Event(Bool(review, "approved") ? "criticApproved" : "criticRequestedChanges");
        if (findings.Count > 0)
            line += " " + Event("findings", ("n", findings.Count));
        if (Str(review, "summary") is { Length: > 0 } summary)
            line += $": {summary.ReplaceLineEndings(" ")}";
        foreach (var f in findings)
            line += $"\n  [{Str(f, "severity")}] {Str(f, "file")}: {Str(f, "message").ReplaceLineEndings(" ")}";
        return line;
    }

    /// <param name="name">The start of the keys: visual or text.</param>
    private static string DescribeReview(JsonElement p, string name)
    {
        if (Str(p, "skipped") is { Length: > 0 } skipped)
            return Event(name + "Skipped", ("reason", skipped.ReplaceLineEndings(" ")));
        if (!p.TryGetProperty("review", out var review) || review.ValueKind != JsonValueKind.Object)
            return Event(name + "Finished");
        var blocking = Items(review, "findings").Count(f => Str(f, "severity") == "blocking");
        return Event(Bool(review, "approved") && blocking == 0 ? name + "Approved" : name + "Rejected", ("blocking", blocking));
    }

    /// <summary>", 5h 41%->43%" from a worker's quota delta; empty without one.</summary>
    private static string QuotaMove(JsonElement p)
    {
        if (!p.TryGetProperty("quota", out var q) || q.ValueKind != JsonValueKind.Object
            || !q.TryGetProperty("fiveHourAfter", out var after) || after.ValueKind != JsonValueKind.Number)
            return "";
        var before = q.TryGetProperty("fiveHourBefore", out var b) && b.ValueKind == JsonValueKind.Number
            ? Percent(b.GetDouble()) + "->" : "";
        return $", 5h {before}{Percent(after.GetDouble())}";
    }

    /// <summary>Utilization as a percentage; the provider reports a fraction (0..1).</summary>
    private static string Percent(double fraction) =>
        (fraction * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    /// <summary>A server reason with the texts of an expired Claude login and of a missing voice in the user's language.</summary>
    internal static string Reason(string text)
    {
        text = text.Replace(WorkerFailures.ClaudeLoginExpired, Event("claudeLoginExpired"), StringComparison.Ordinal);
        foreach (var missing in new[] { NarrationVoice.Packages, NarrationVoice.Python })
            text = text.Replace(NarrationVoice.Message(missing),
                Event("voiceMissing", ("missing", VoiceMissing(missing)), ("command", NarrationVoice.Install)), StringComparison.Ordinal);
        return text;
    }

    /// <summary>What <see cref="NarrationVoice.MissingAsync"/> found, in the user's language.</summary>
    internal static string VoiceMissing(string missing) => Event(missing == NarrationVoice.Packages ? "voicePackages" : "voicePython");

    private static string Clip(string text)
    {
        text = text.ReplaceLineEndings(" ");
        return text.Length <= 160 ? text : text[..157] + "...";
    }

    /// <summary>When the quota comes back, in local time, with the date when it is not today; null when unknown.</summary>
    private static string? Until(JsonElement p)
    {
        if (!p.TryGetProperty("until", out var v) || v.ValueKind != JsonValueKind.String || !v.TryGetDateTimeOffset(out var until))
            return null;
        var local = until.ToLocalTime();
        return local.ToString(local.Date == DateTimeOffset.Now.Date ? "HH:mm" : "dd/MM HH:mm", CultureInfo.InvariantCulture);
    }

    private static string Short(string sha) => sha.Length > 10 ? sha[..10] : sha;

    public static string Duration(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalMinutes >= 1
            ? $"{(int)t.TotalMinutes}m{t.Seconds:00}s"
            : $"{t.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)}s";
    }

    public static string Usd(decimal value) =>
        "$" + value.ToString("0.0000", CultureInfo.InvariantCulture);

    private static string Cost(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)
            ? $", {Usd(d)}" : "";

    private static string Event(string name, params (string Name, object? Value)[] args) =>
        Texts.T("cli-events.event." + name, args);

    private static string TimedOut(JsonElement p) => Bool(p, "timedOut") ? Event("timedOut") : "";

    private static string Str(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static int Int(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private static long Long(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static long SecondsAsMs(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? (long)(v.GetDouble() * 1000) : 0;

    private static string Dec(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)
            ? d.ToString("0.##", CultureInfo.InvariantCulture) : "?";

    private static string Frac(JsonElement p) =>
        p.TryGetProperty("fraction", out var v) && v.ValueKind == JsonValueKind.Number
            ? (v.GetDouble() * 100).ToString("0", CultureInfo.InvariantCulture) : "?";

    private static bool Bool(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static int Count(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0;

    private static List<JsonElement> Items(JsonElement p, string name)
    {
        var list = new List<JsonElement>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object) list.Add(item);
        return list;
    }

    private static List<string> Strings(JsonElement p, string name)
    {
        var list = new List<string>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) list.Add(item.GetString() ?? "");
        return list;
    }
}
