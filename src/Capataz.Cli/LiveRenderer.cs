using System.Diagnostics;
using System.Text.Json;
using Capataz.Client.I18n;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Cli;

/// <summary>
/// Renders a followed job: permanent lines for the milestones (plan ready, subtask ok/failed, integration, tests,
/// delivered/failed/escalated, via <see cref="EventRenderer"/>) and, on a live console, one status line with a spinner,
/// the elapsed time and the cost so far that is rewritten in place. Without a console only the permanent lines appear.
/// </summary>
public sealed class LiveRenderer(TextWriter output, bool live)
{
    private const int MaxActivity = 80;
    private static readonly string[] Spinner = ["|", "/", "-", "\\"];

    /// <summary>Durable events printed as a permanent line (through <see cref="EventRenderer"/>).</summary>
    public static readonly IReadOnlySet<string> Milestones = new HashSet<string>(StringComparer.Ordinal)
    {
        JobEventTypes.PlanCreated, JobEventTypes.PlanRejected, JobEventTypes.PlanApproved, JobEventTypes.PlanReplan, JobEventTypes.SwarmDecided, JobEventTypes.PlanAmended, JobEventTypes.SubtaskBlocked, JobEventTypes.SwarmNotice, JobEventTypes.WaveVerified,
        JobEventTypes.PlanEarlyDispatched, JobEventTypes.PlanEarlyDiscarded, JobEventTypes.PlanWaiting,
        JobEventTypes.SubtaskWaiting, JobEventTypes.SubtaskRetryRequested,
        EventTypes.WorkerSilent, EventTypes.WorkerResumed, EventTypes.WorkerNudged,
        EventTypes.TaskCompleted, EventTypes.TaskFailed, EventTypes.TaskCancelled,
        JobEventTypes.IntegrationMerged, JobEventTypes.IntegrationConflict, JobEventTypes.JobVerifyFinished,
        JobEventTypes.JobCompleted, JobEventTypes.JobFailed, JobEventTypes.JobCancelled,
        JobEventTypes.BudgetWarning, JobEventTypes.BudgetBlocked,
        JobEventTypes.JobAccepted, JobEventTypes.JobReady, JobEventTypes.JobDeferred, JobEventTypes.JobAdmitted, JobEventTypes.JobResumed,
        JobEventTypes.JobSyncStarted, JobEventTypes.JobSynced, JobEventTypes.JobAutoMerge, JobEventTypes.JobMerged,
        JobEventTypes.JobDiscarded, JobEventTypes.JobReviewed, JobEventTypes.JobRepro, JobEventTypes.JobTestStrength, JobEventTypes.AdvisorAnswered,JobEventTypes.SubtaskSteered,
        JobEventTypes.ApprovalRequested, JobEventTypes.ApprovalDecided, JobEventTypes.McpSkipped,
        JobEventTypes.WorkerQuestionAsked, JobEventTypes.WorkerQuestionAnswered, JobEventTypes.TestsUpdated,
        JobEventTypes.CriticFinished, JobEventTypes.ScoutFinished, JobEventTypes.WaveReviewed,
        JobEventTypes.RaceStarted, JobEventTypes.RaceFinished, JobEventTypes.DuelRecorded,
        JobEventTypes.RepairFinished, JobEventTypes.RepairWaiting, JobEventTypes.RepairUndone, JobEventTypes.EscalationStarted, JobEventTypes.CheckFinished,
        JobEventTypes.VisualFinished, JobEventTypes.TextFinished, JobEventTypes.ContractPrepared,
        JobEventTypes.FolderAdopted, JobEventTypes.ArtifactsExported,
        EventTypes.WorktreeSetup, EventTypes.DependenciesSynced, EventTypes.TestsGuarded, EventTypes.ContractGuarded,
        EventTypes.TrajectoryEscalated, EventTypes.CheckoutChanged,
        JobEventTypes.JobPauseRequested, JobEventTypes.JobPullRequest, JobEventTypes.JobPrRound, JobEventTypes.HookFinished,
    };

    /// <summary>
    /// Durable events that only update the status line (or the cost), or that a milestone already covers. Together with
    /// <see cref="Milestones"/>, the two special cases in <see cref="Milestone"/> and <see cref="EventRenderer.Silent"/>,
    /// every event type has a decision here; a test fails when a new one has none.
    /// </summary>
    public static readonly IReadOnlySet<string> StatusOnly = new HashSet<string>(StringComparer.Ordinal)
    {
        JobEventTypes.PlanEdited, JobEventTypes.TeamCreated, JobEventTypes.TeamMemberAdded, JobEventTypes.TeamMemberRemoved,
        JobEventTypes.SubtaskReassigned, JobEventTypes.TeamTaskCreated, JobEventTypes.TeamTaskUpdated,
        JobEventTypes.TeamMessageSent, JobEventTypes.TeamMessageRead, JobEventTypes.TeamMemberSession,
        JobEventTypes.TaskVerdictRecorded, JobEventTypes.TeamHalted, JobEventTypes.TeamResumed, JobEventTypes.TeamEscalated,
        JobEventTypes.JobCreated, JobEventTypes.JobEscalated, // special lines in Milestone
        JobEventTypes.PlanRequested, JobEventTypes.SubtaskScheduled, JobEventTypes.SubtaskSkipped,
        JobEventTypes.ScoutStarted,
        EventTypes.TaskCreated, EventTypes.WorktreeCreated, EventTypes.WorkerStarted, EventTypes.WorkerFinished,
        EventTypes.ChangesCommitted, EventTypes.VerifyStarted, EventTypes.VerifyFinished,
        JobEventTypes.IntegrationStarted, JobEventTypes.JobVerifyStarted,
        JobEventTypes.RepairStarted, JobEventTypes.CriticStarted, EventTypes.WarmRepairStarted, JobEventTypes.CheckStarted, JobEventTypes.VisualStarted,
        JobEventTypes.TextStarted,
        JobEventTypes.JobRemoteBehind, // the delivery warnings show it at the end
        JobEventTypes.SubtaskClaimed, JobEventTypes.SubtaskProgress, JobEventTypes.SubtaskCompleted, JobEventTypes.SubtaskIntegrated, JobEventTypes.SubtaskFailed,
        // Bookkeeping of the repository memory: the job log has a line for each, the followed job stays quiet.
        JobEventTypes.MemoryInjected, JobEventTypes.MemoryFeedback, JobEventTypes.MemoryConsolidated,
        JobEventTypes.SessionsInjected, JobEventTypes.DataSent,
    };

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private string _status = Text("waiting");
    private decimal _cost;
    private decimal _leadCost;
    private int _frame;
    private int _shown;
    private bool _answerShown;
    private bool _answerOpen;
    private readonly HashSet<string> _questions = new(StringComparer.Ordinal);
    private readonly System.Text.StringBuilder _answer = new();

    /// <summary>True when a status line is being rewritten (a real console).</summary>
    public bool Live => live;

    /// <summary>Cost accumulated from the events seen so far (lead attempts, workers, repairs, reviews).</summary>
    public decimal CostUsd
    {
        get
        {
            lock (_gate) return _cost;
        }
    }

    public void Render(SseFrame frame)
    {
        lock (_gate)
        {
            if (!frame.Data.TryGetProperty("payload", out var p))
            {
                // Transient frames: the answer being written goes straight to the output; the worker activity feeds the
                // status line; raw output is too noisy.
                if (frame.Event == EventTypes.AnswerDelta && frame.Data.TryGetProperty("data", out var delta))
                {
                    WriteAnswerDelta(delta);
                    return;
                }
                if (frame.Event == EventTypes.WorkerActivity && frame.Data.TryGetProperty("data", out var activity))
                {
                    _status = SubtaskPrefix(frame) + ActivityText(activity);
                    Draw();
                }
                return;
            }

            Track(frame, p);
            var line = Milestone(frame, p);
            if (line is not null)
            {
                Erase();
                EndAnswerLine();
                foreach (var l in line.Split('\n'))
                    output.WriteLine(l);
            }
            Draw();
        }
    }

    /// <summary>Advances the spinner and redraws the status line (no-op without a console).</summary>
    public void Tick()
    {
        lock (_gate)
        {
            _frame++;
            Draw();
        }
    }

    /// <summary>Removes the status line so the next output starts on a clean line.</summary>
    public void Finish()
    {
        lock (_gate)
        {
            Erase();
            EndAnswerLine();
        }
    }

    /// <summary>True when the answer of a question was streamed to the output, so the final report need not print it again.</summary>
    public bool AnswerShown
    {
        get
        {
            lock (_gate) return _answerShown;
        }
    }

    /// <summary>
    /// Writes a piece of the answer as running text; a reset starts a new attempt on a fresh line. One whose text goes on from
    /// what is already written is the server telling the whole answer to a connection that came back: only the rest is written.
    /// </summary>
    private void WriteAnswerDelta(JsonElement delta)
    {
        var text = Str(delta, "text");
        if (delta.ValueKind == JsonValueKind.Object && delta.TryGetProperty("reset", out var reset) && reset.ValueKind == JsonValueKind.True)
        {
            if (text.Length > 0 && text.StartsWith(_answer.ToString(), StringComparison.Ordinal))
            {
                text = text[_answer.Length..];
            }
            else
            {
                Erase();
                EndAnswerLine();
                if (_answerShown)
                    output.WriteLine(Text("newAttempt"));
                _answer.Clear();
            }
        }

        if (text.Length == 0) return;
        _answer.Append(text);
        Erase();
        output.Write(text);
        output.Flush();
        _answerShown = true;
        _answerOpen = !text.EndsWith('\n');
    }

    /// <summary>Closes the line of streamed answer text so the next output starts on its own line.</summary>
    private void EndAnswerLine()
    {
        if (!_answerOpen) return;
        output.WriteLine();
        _answerOpen = false;
    }

    private string? Milestone(SseFrame frame, JsonElement p)
    {
        switch (frame.Event)
        {
            case JobEventTypes.JobCreated:
                return EventRenderer.Decision(p);
            case JobEventTypes.JobEscalated:
                return Text("replanned", ("id", Str(p, "newJobId")), ("reason", Str(p, "reason")));
            case var type when Milestones.Contains(type):
                var buffer = new StringWriter();
                new EventRenderer(buffer).Render(frame);
                var text = buffer.ToString().TrimEnd('\r', '\n');
                return text.Length == 0 ? null : text.ReplaceLineEndings("\n");
            default:
                return null;
        }
    }

    /// <summary>Updates the status text and the running cost from one frame.</summary>
    private void Track(SseFrame frame, JsonElement p)
    {
        var sub = SubtaskPrefix(frame);
        switch (frame.Event)
        {
            case JobEventTypes.WorkerQuestionAsked:
                _questions.Add(Str(p, "questionId"));
                break;
            case JobEventTypes.WorkerQuestionAnswered:
                _questions.Remove(Str(p, "questionId"));
                break;
            case JobEventTypes.PlanRequested:
                _status = Text("leadPlanning");
                break;
            case JobEventTypes.PlanCreated:
                _status = Text("planReady");
                AddAttemptsCost(p);
                break;
            case JobEventTypes.PlanRejected:
                _status = Text("planRejected");
                AddAttemptsCost(p);
                break;
            case JobEventTypes.PlanAmended or JobEventTypes.SubtaskBlocked:
                if (p.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    _cost += Dec(usage, "costUsd");
                break;
            case JobEventTypes.SubtaskScheduled:
                _status = Text("queued", ("id", Str(p, "subtaskId")), ("worker", Str(p, "worker")));
                break;
            case EventTypes.WorkerStarted:
                _status = sub + Text("working", ("worker", Str(p, "worker")));
                break;
            case EventTypes.WorkerFinished:
                _cost += Dec(p, "estimatedCostUsd");
                break;
            case EventTypes.VerifyStarted:
                _status = sub + Text("verifying");
                break;
            case JobEventTypes.IntegrationStarted:
                _status = Text("integrating");
                break;
            case JobEventTypes.JobVerifyStarted:
                _status = Text("testingIntegration");
                break;
            case JobEventTypes.RepairStarted:
                _status = Text("repairing", ("target", Str(p, "target")));
                break;
            case JobEventTypes.RepairFinished:
                _cost += Dec(p, "costUsd");
                break;
            case JobEventTypes.JobAccepted:
                _status = Text(p.TryGetProperty("request", out var accepted) && accepted.TryGetProperty("waitFor", out var waitFor)
                    && waitFor.ValueKind == JsonValueKind.Array ? "waitingJobs" : "preparing");
                break;
            case JobEventTypes.JobReady:
                _status = Text("preparing");
                break;
            case JobEventTypes.JobSyncStarted:
                _status = Text("syncing");
                break;
            case JobEventTypes.JobDeferred when Str(p, "reason") == ProjectGate.Paused:
                _status = Text("waitingProject");
                break;
            case JobEventTypes.PlanWaiting:
            case JobEventTypes.RepairWaiting:
            case JobEventTypes.JobDeferred:
                _status = Text("waitingQuota");
                break;
            case JobEventTypes.SubtaskWaiting:
                _status = sub + Text("waitingQuota");
                break;
            case JobEventTypes.JobAdmitted:
                _status = Text("admitted");
                break;
            case JobEventTypes.RaceStarted:
                _status = Text("race");
                break;
            case JobEventTypes.EscalationStarted:
                _status = Text("escalating", ("target", Str(p, "target")), ("worker", Str(p, "worker")));
                break;
            case JobEventTypes.ScoutFinished:
                _cost += Dec(p, "costUsd");
                break;
            case JobEventTypes.CriticStarted:
                _status = Text("criticReviewing");
                break;
            case JobEventTypes.CriticFinished:
                if (p.TryGetProperty("review", out var review))
                    _cost += Dec(review, "costUsd");
                break;
            case JobEventTypes.VisualStarted:
                _status = Text("visualReviewing");
                break;
            case JobEventTypes.TextStarted:
                _status = Text("textReviewing");
                break;
            case JobEventTypes.VisualFinished:
            case JobEventTypes.TextFinished:
                if (p.TryGetProperty("review", out var delivery))
                    _cost += Dec(delivery, "costUsd");
                if (p.TryGetProperty("unused", out var unused) && unused.ValueKind == JsonValueKind.Array)
                    _cost += unused.EnumerateArray().Sum(call => Dec(call, "costUsd"));
                break;
        }
    }

    private static string SubtaskPrefix(SseFrame frame) =>
        Str(frame.Data, "subtaskId") is { Length: > 0 } id ? id + " " : "";

    /// <summary>One line describing a worker's tool call, e.g. "step 3 - reading src/a.cs".</summary>
    private static string ActivityText(JsonElement a)
    {
        var tool = Str(a, "tool");
        var target = Str(a, "target");
        var scope = Str(a, "scope");
        var description = Str(a, "description");
        var text = tool switch
        {
            "read" => Text("reading", ("target", target)),
            "grep" => scope.Length == 0 ? Text("searching", ("target", target)) : Text("searchingIn", ("target", target), ("scope", scope)),
            "glob" => Text("listing", ("target", target)),
            "pwsh" or "bash" or "shell" => description.Length == 0 ? Text("runningCommand") : description,
            _ => tool,
        };
        if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("step", out var step) && step.ValueKind == JsonValueKind.Number)
            text = Text("step", ("step", step.GetRawText()), ("activity", text));
        // A line break or a wrapped line would defeat the in-place rewrite.
        text = text.ReplaceLineEndings(" ");
        return text.Length <= MaxActivity ? text : text[..(MaxActivity - 3)] + "...";
    }

    private void AddAttemptsCost(JsonElement p)
    {
        // plan.created / plan.rejected carry every lead attempt so far: replace, do not add up.
        if (!p.TryGetProperty("attempts", out var attempts) || attempts.ValueKind != JsonValueKind.Array)
            return;
        var lead = 0m;
        foreach (var a in attempts.EnumerateArray())
            lead += Dec(a, "costUsd");
        _cost += lead - _leadCost;
        _leadCost = lead;
    }

    private void Draw()
    {
        // No status line while the answer is being written: it would overwrite the open line.
        if (!live || _answerOpen) return;
        // A pending question outranks the activity of the other workers: the job waits for an answer.
        var status = _questions.Count > 0 ? Text("waitingUser") : _status;
        var text = $"{Spinner[_frame % Spinner.Length]} {status} | {EventRenderer.Duration(_clock.ElapsedMilliseconds)} | {EventRenderer.Usd(_cost)}";
        var pad = Math.Max(0, _shown - text.Length);
        output.Write("\r" + text + new string(' ', pad));
        output.Flush();
        _shown = text.Length;
    }

    private void Erase()
    {
        if (!live || _shown == 0) return;
        output.Write("\r" + new string(' ', _shown) + "\r");
        _shown = 0;
    }

    private static string Text(string name, params (string Name, object? Value)[] args) =>
        Texts.T("cli-events.live." + name, args);

    private static string Str(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static decimal Dec(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)
            ? d : 0m;
}
