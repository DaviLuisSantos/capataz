namespace Capataz.Core.Jobs;

/// <summary>
/// Decides which subtasks of a plan still being streamed may start before the lead finishes (see
/// <see cref="LeadOptions.StreamPlan"/>). It is conservative: a subtask starts early only when
/// <list type="bullet">
/// <item>the plan's <c>atomic</c> flag has been written as false (a plan whose flag comes after the subtasks starts nothing
/// until the flag arrives),</item>
/// <item>a second subtask has begun, so the plan is not a single subtask (whose prompt says "the whole request"),</item>
/// <item>it passes the checks of <see cref="PlanValidator.SubtaskErrors"/>, has no <c>dependsOn</c> and an id not seen
/// before in the stream,</item>
/// <item>none of its files overlaps a file of an earlier subtask (the validator would make it depend on that one).</item>
/// </list>
/// A later subtask that shares a file with an early one is ordered after it by the validator, so the early one stays a root.
/// </summary>
public sealed class EarlySubtaskPicker(
    IReadOnlyCollection<string> allowedWorkers, int maxEarly = int.MaxValue, IReadOnlyDictionary<string, IReadOnlyList<string>>? exclusive = null)
{
    private readonly PlanStreamParser _parser = new();
    private readonly List<Subtask> _closed = [];
    private readonly List<Subtask> _waiting = [];
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private int _picked;

    /// <summary>Subtasks closed so far in the stream (all documents).</summary>
    public int Closed => _closed.Count;

    /// <summary>Subtasks begun in the current document of the stream.</summary>
    public int Started => _parser.SubtasksStarted;

    /// <summary>Feeds one line of the lead; returns the subtasks that may start now.</summary>
    public IReadOnlyList<Subtask> Feed(string line)
    {
        var documents = _parser.Documents;
        var closed = _parser.Feed(line);
        if (_parser.Documents != documents)
        {
            // The lead answers again: what waited from the earlier answer is no longer known to be in the plan.
            _waiting.Clear();
            _closed.Clear();
        }

        foreach (var s in closed)
        {
            var earlier = _closed.ToList();
            _closed.Add(s);
            if (s.Id is null || !_ids.Add(s.Id))
                continue; // a repeated id is never started twice (its branch would collide)
            if (PlanValidator.SubtaskErrors(s, _closed.Count - 1, allowedWorkers).Count > 0 || s.DependsOn is not { Count: 0 })
                continue;
            if (earlier.Any(e => SharesFile(e, s)))
                continue;
            _waiting.Add(s);
        }

        if (_waiting.Count == 0 || _parser.Atomic != false || _parser.SubtasksStarted < 2)
            return [];
        var ready = _waiting.Take(Math.Max(0, maxEarly - _picked)).ToList();
        _waiting.Clear();
        _picked += ready.Count;
        return ready;
    }

    private bool SharesFile(Subtask a, Subtask b) => ExclusiveResources.Shared(a.Files, b.Files, exclusive) is not null;
}

/// <summary>A subtask started while the lead was still writing the plan.</summary>
public sealed class EarlySubtask
{
    private int _subtaskCount;

    internal EarlySubtask(Subtask subtask, int attempt, long elapsedMs, CancellationTokenSource cts, int subtaskCount)
    {
        Subtask = subtask;
        Attempt = attempt;
        ElapsedMs = elapsedMs;
        Cancellation = cts;
        _subtaskCount = subtaskCount;
    }

    /// <summary>The subtask as the stream gave it.</summary>
    public Subtask Subtask { get; }

    /// <summary>The plan attempt whose stream started it.</summary>
    public int Attempt { get; }

    /// <summary>Time from the start of the plan attempt to the start of this subtask.</summary>
    public long ElapsedMs { get; }

    internal CancellationTokenSource Cancellation { get; }

    internal Task<JobScheduler.Attempt> Run { get; set; } = null!;

    /// <summary>The number of subtasks of the plan, as known so far; the final plan sets it.</summary>
    internal int SubtaskCount
    {
        get => Volatile.Read(ref _subtaskCount);
        set => Volatile.Write(ref _subtaskCount, value);
    }

    /// <summary>Cancels the run and waits for it to stop.</summary>
    internal async Task StopAsync()
    {
        try
        {
            await Cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        try
        {
            await Run.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The run reports its own failure; a stopped early subtask is discarded anyway.
        }
    }
}

/// <summary>Why an early subtask is discarded; written in <see cref="Events.EarlySubtaskDiscarded"/>.</summary>
public static class EarlyDiscardReasons
{
    /// <summary>The final plan has the subtask with other content (or another worker).</summary>
    public const string Changed = "changed";

    /// <summary>The final plan has no subtask with that id.</summary>
    public const string Vanished = "vanished";

    /// <summary>The final plan makes the subtask wait for another one (its own or an added dependency).</summary>
    public const string NotRoot = "not_root";

    /// <summary>The final plan is atomic or has a single subtask: the subtask's prompt would have said otherwise.</summary>
    public const string WholeJob = "whole_job";

    /// <summary>The attempt gave no valid plan.</summary>
    public const string PlanInvalid = "plan_invalid";

    /// <summary>The job stopped while planning (cancelled or crashed).</summary>
    public const string Stopped = "stopped";

    /// <summary>
    /// Null when the final, validated <paramref name="plan"/> has <paramref name="early"/> unchanged and still a root;
    /// otherwise the reason to discard it.
    /// </summary>
    public static string? Verdict(Subtask early, Plan plan)
    {
        if (plan.Atomic || plan.Subtasks.Count < 2)
            return WholeJob;
        var final = plan.Subtasks.FirstOrDefault(s => s.Id == early.Id);
        if (final is null)
            return Vanished;
        if (!Same(early, final))
            return Changed;
        return final.DependsOn.Count == 0 ? null : NotRoot;
    }

    private static bool Same(Subtask a, Subtask b) =>
        a.Title == b.Title
        && a.Description == b.Description
        && a.Acceptance == b.Acceptance
        && string.Equals(a.Worker, b.Worker, StringComparison.OrdinalIgnoreCase)
        && a.VerifyAlone == b.VerifyAlone
        && (a.Files ?? []).SequenceEqual(b.Files ?? [])
        && (a.Decisions ?? []).SequenceEqual(b.Decisions ?? []);
}
