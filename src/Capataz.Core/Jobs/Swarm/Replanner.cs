using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

public enum ReplanAction
{
    /// <summary>The subtask ended as it did.</summary>
    None,
    /// <summary>A rule already has the change.</summary>
    Amend,
    /// <summary>A lead has to write the new subtasks.</summary>
    Ask,
    Block,
}

/// <param name="Trigger">One of <see cref="AmendmentTriggers"/>; null with <see cref="ReplanAction.None"/>.</param>
/// <param name="Asked">What the worker asked for, or why the subtask failed.</param>
/// <param name="BlockReason">One of <see cref="BlockReasons"/>, with <see cref="ReplanAction.Block"/>.</param>
public sealed record ReplanDecision(
    ReplanAction Action, string? Trigger = null, string Asked = "", PlanAmendment? Amendment = null, string? BlockReason = null)
{
    public static readonly ReplanDecision Nothing = new(ReplanAction.None);
}

/// <summary>
/// Decides, by rule, what a subtask that ended changes in the plan of its job, and keeps the job within its limits. A model only
/// writes subtasks, when <see cref="ReplanAction.Ask"/> says so, and what it wrote never asks a model again.
/// One per job, used only by the loop of <see cref="JobScheduler"/>.
/// </summary>
public sealed class Replanner
{
    /// <summary>The most subtasks a lead writes in one change.</summary>
    public const int MaxWritten = 3;

    /// <summary>A subtask with this many files is split when it fails.</summary>
    private const int LargeFiles = 3;

    private readonly int _maxAmendments;
    private readonly int _maxAdded;
    private readonly Func<string, bool> _isProtected;
    private readonly bool _shrink;
    private readonly bool _reorders;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>>? _exclusive;
    private readonly HashSet<string> _usedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _writtenByModel = new(StringComparer.Ordinal);
    private readonly HashSet<(string Subtask, string File)> _granted = [];
    private int _number;
    private int _added;
    // Asked of a lead: those under way and those that came to nothing also spend the limit.
    private int _asked;

    /// <param name="isProtected">Whether the workers may not change a path in this job.</param>
    /// <param name="earlier">The events of the job, whose changes count when it was resumed.</param>
    /// <param name="shrink">A subtask too large for its worker is split when it fails.</param>
    /// <param name="shrinkOnly">Nothing else changes the plan: the job was not split by the swarm.</param>
    /// <param name="reorders">A change outside the files of a subtask may change the order of the plan (<see cref="Reorder"/>).</param>
    /// <param name="exclusive">What the repository lets only one subtask at a time use (<see cref="ExclusiveResources.Of"/>).</param>
    public Replanner(int maxAmendments, int maxAdded, Func<string, bool>? isProtected = null, IEnumerable<TaskEvent>? earlier = null,
        bool shrink = false, bool shrinkOnly = false, bool reorders = false, IReadOnlyDictionary<string, IReadOnlyList<string>>? exclusive = null)
    {
        _reorders = reorders && !shrinkOnly;
        _exclusive = exclusive;
        _shrink = shrink || shrinkOnly;
        ShrinkOnly = shrinkOnly;
        _maxAmendments = maxAmendments;
        _maxAdded = maxAdded;
        _isProtected = isProtected ?? (_ => false);
        foreach (var e in earlier ?? [])
        {
            if (e.Type == JobEventTypes.PlanAmended)
                Record(e.GetPayload<PlanAmendment>());
            else if (e.Type == JobEventTypes.SubtaskBlocked && e.GetPayload<SubtaskBlocked>().Usage is not null)
                _asked++;
        }
    }

    /// <summary>The job may still change its plan. Read also by the runs of the subtasks.</summary>
    public bool HasRoom => Volatile.Read(ref _number) + Volatile.Read(ref _asked) < _maxAmendments;

    /// <summary>What the workers ask for changes nothing: only the failure of a large subtask does.</summary>
    public bool ShrinkOnly { get; }

    /// <summary>What the end of a subtask, still marked as running in <paramref name="board"/>, asks of the plan.</summary>
    public ReplanDecision Decide(Plan plan, SwarmBoard board, string subtaskId, SubtaskOutcome outcome)
    {
        var subtask = plan.Subtasks.First(s => s.Id == subtaskId);
        // Without a list of files the worker may edit any: there is nothing to give it.
        var needs = ShrinkOnly || subtask.Files.Count == 0 ? [] : (outcome.Handoff?.Needs ?? [])
            .Where(n => ContextPacket.IsSafe(n.Subject) && outcome.ChangedFiles?.Any(f => PlanValidator.Overlaps(f, n.Subject)) != true)
            .ToList();
        var repeated = needs.Where(n => _granted.Contains((subtaskId, Key(n.Subject)))).ToList();
        needs.RemoveAll(n => subtask.Files.Any(f => PlanValidator.Overlaps(f, n.Subject)));
        if (needs.Count == 0 && repeated.Count > 0)
            return Blocked(BlockReasons.Repeated, AmendmentTriggers.FreeFile, Describe(repeated));
        if (needs.Count > 0 && needs.TrueForAll(n => _isProtected(n.Subject)))
            return Blocked(BlockReasons.Protected, AmendmentTriggers.FreeFile, Describe(needs));
        needs.RemoveAll(n => _isProtected(n.Subject));

        if (needs.Count > 0 && ForFiles(plan, board, subtask, outcome, needs) is { } files)
            return files;

        if (_writtenByModel.Contains(subtaskId))
            return ReplanDecision.Nothing;
        string trigger, asked;
        if (!outcome.Succeeded && outcome.Reason is { } reason && ShouldShrink(subtask, outcome, reason))
        {
            (trigger, asked) = (AmendmentTriggers.Shrink, reason);
        }
        else if (ShrinkOnly)
        {
            return ReplanDecision.Nothing;
        }
        else if (!outcome.Succeeded)
        {
            // Nobody waits for it, or the provider refused the call: other subtasks would not change that.
            if (board.DependentsOf(subtaskId).Count == 0 || outcome.Reason is null || IsOfProvider(outcome.Reason))
                return ReplanDecision.Nothing;
            (trigger, asked) = (AmendmentTriggers.Failure, outcome.Reason);
        }
        else if (outcome.Partial is { } left)
        {
            (trigger, asked) = (AmendmentTriggers.Partial, string.Join("; ", [left, .. outcome.Handoff?.Tasks ?? []]));
        }
        else if (outcome.Handoff?.Tasks is { Count: > 0 } tasks)
        {
            (trigger, asked) = (AmendmentTriggers.MissingTask, string.Join("; ", tasks));
        }
        else
        {
            return ReplanDecision.Nothing;
        }
        return HasRoom && _added < _maxAdded && plan.Subtasks.Count < PlanSchema.MaxSubtasks
            ? new ReplanDecision(ReplanAction.Ask, trigger, asked)
            : Blocked(BlockReasons.Limit, trigger, asked);
    }

    /// <summary>
    /// The change after <paramref name="subtaskId"/> wrote files it had not declared: whoever did not start yet and has one of them, or
    /// writes the same resource, waits for its work instead of starting without it. Null when nobody does, or the plan may not change.
    /// </summary>
    public PlanAmendment? Reorder(Plan plan, SwarmBoard board, string subtaskId, IReadOnlyList<string> outside)
    {
        if (!_reorders || !HasRoom || outside.Count == 0)
            return null;
        var after = board.DependentsOf(subtaskId);
        var waiting = plan.Subtasks
            .Where(s => s.Id != subtaskId && board.IsPending(s.Id) && !after.Contains(s.Id)
                && ExclusiveResources.Shared(outside, s.Files, _exclusive) is not null)
            .Select(s => s with { DependsOn = [.. s.DependsOn, subtaskId] })
            .ToList();
        return waiting.Count == 0 ? null : Validate(plan, board, new PlanAmendment(
            _number + 1, AmendmentTriggers.OutsideScope, [], waiting, [], string.Join(", ", outside), Subtask: subtaskId), []).Amendment;
    }

    /// <summary>It ran out of time or steps, or has many files: smaller parts may pass where it did not.</summary>
    private bool ShouldShrink(Subtask subtask, SubtaskOutcome outcome, string reason)
    {
        if (!_shrink || outcome.NeedsUser)
            return false;
        // A timeout reads as a failure of the provider, which it is for whoever picks another worker.
        var ranOut = reason.StartsWith(WorkerFailures.MaxSteps, StringComparison.Ordinal)
            || reason.StartsWith("worker timed out", StringComparison.OrdinalIgnoreCase);
        return ranOut || (!IsOfProvider(reason) && (subtask.Files.Count >= LargeFiles || outcome.ChangedFiles?.Count >= LargeFiles));
    }

    /// <summary>Files outside the list of the subtask. Null when only a lead can solve it.</summary>
    private ReplanDecision? ForFiles(Plan plan, SwarmBoard board, Subtask subtask, SubtaskOutcome outcome, List<HandoffNote> needs)
    {
        var asked = Describe(needs);
        var owners = plan.Subtasks
            .Where(s => s.Id != subtask.Id && !board.Lost(s.Id) && s.Files.Any(f => needs.Any(n => PlanValidator.Overlaps(f, n.Subject))))
            .Select(s => s.Id)
            .ToList();
        var joined = owners.Any(o => board.DependentsOf(subtask.Id).Contains(o));
        var trigger = joined ? AmendmentTriggers.JoinedFile : owners.Count > 0 ? AmendmentTriggers.OwnedFile : AmendmentTriggers.FreeFile;
        // Without accepted work there is nothing to join.
        if (joined && !outcome.Succeeded)
            return null;
        if (!HasRoom || (joined && (_added >= _maxAdded || plan.Subtasks.Count >= PlanSchema.MaxSubtasks)))
            return Blocked(BlockReasons.Limit, trigger, asked);

        var files = needs.Select(n => n.Subject).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        PlanAmendment amendment;
        if (joined)
        {
            var rest = subtask with
            {
                Id = NewId(subtask.Id),
                Description = $"Finish what the subtask \"{subtask.Title}\" could not: it needed files of other subtasks ({asked}). "
                    + $"What it and they did is already in your working copy; do only what is missing.\n\nWhat that subtask had to do:\n{subtask.Description}",
                Files = [.. files, .. subtask.Files],
                DependsOn = [subtask.Id, .. owners],
            };
            amendment = new PlanAmendment(_number + 1, trigger, [rest], [], [], asked, Subtask: subtask.Id);
        }
        else
        {
            var wider = subtask with
            {
                Files = [.. subtask.Files, .. files],
                DependsOn = [.. subtask.DependsOn.Union(owners)],
                ContextFiles = subtask.ContextFiles?.Where(c => !files.Any(f => PlanValidator.Overlaps(f, c))).ToList(),
            };
            amendment = new PlanAmendment(_number + 1, trigger, [], [wider], [], asked, Subtask: subtask.Id);
        }
        var (valid, _) = Validate(plan, board, amendment, []);
        return valid is null ? Blocked(BlockReasons.Invalid, trigger, asked) : new ReplanDecision(ReplanAction.Amend, trigger, asked, valid);
    }

    /// <summary>A lead is being asked: until <see cref="Finish"/>, the call takes the place of a change.</summary>
    public void AskBegins() => Interlocked.Increment(ref _asked);

    /// <summary>
    /// The change made of what the lead wrote for <paramref name="decision"/>, on the plan as it is now; or what is wrong with it.
    /// </summary>
    public (PlanAmendment? Amendment, string? Error) Finish(
        Plan plan, SwarmBoard board, ReplanDecision decision, string subtaskId, IReadOnlyList<Subtask> written, LeadUsage? usage,
        IReadOnlyCollection<string> workers)
    {
        if (written.Count > MaxWritten)
            return (null, $"{written.Count} subtasks, {MaxWritten} at most");
        if (_added + written.Count > _maxAdded)
            return (null, $"{written.Count} subtasks, but the job may add only {_maxAdded - _added} more");
        if (written.Any(s => s is null || string.IsNullOrWhiteSpace(s.Id) || s.Files is null || s.DependsOn is null))
            return (null, "a subtask without id, files or dependsOn");
        if (written.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != written.Count)
            return (null, "two subtasks with the same id");

        var subtask = plan.Subtasks.First(s => s.Id == subtaskId);
        var failed = AmendmentTriggers.Replaces(decision.Trigger);
        if (decision.Trigger == AmendmentTriggers.Shrink)
        {
            if (written.Count < 2)
                return (null, "the subtask was not split: 2 subtasks at least");
            // One after the other, unless the lead said what each one needs.
            if (written.All(s => s.DependsOn.All(d => written.All(w => w.Id != d))))
                written = [.. written.Select((s, i) => i == 0 ? s : s with { DependsOn = [.. s.DependsOn, written[i - 1].Id] })];
        }
        // What already waits for the subtask cannot come before the new ones.
        var after = board.DependentsOf(subtaskId);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in written)
            ids[s.Id] = NewId(s.Id, ids.Values);
        IReadOnlyList<string> roots = failed ? subtask.DependsOn : [subtaskId];
        var added = written.Select(s => s with
        {
            Id = ids[s.Id],
            DependsOn =
            [
                .. s.DependsOn
                    .Select(d => ids.GetValueOrDefault(d) ?? d)
                    .Where(d => ids.ContainsValue(d)
                        || (d != subtaskId && plan.Subtasks.Any(p => p.Id == d) && !board.Lost(d) && !after.Contains(d)))
                    .Union(roots),
            ],
        }).ToList();

        // Whoever waited for the subtask waits for what completes it. New work it only found holds nobody.
        List<Subtask> replaced = decision.Trigger == AmendmentTriggers.MissingTask || added.Count == 0 ? [] :
        [
            .. plan.Subtasks.Where(s => board.IsPending(s.Id) && s.DependsOn.Contains(subtaskId)).Select(s => s with
            {
                DependsOn = [.. s.DependsOn.Where(d => !failed || d != subtaskId).Union(ids.Values)],
            }),
        ];
        if (failed && added.Count == 0)
            return (null, "no subtask to replace the one that failed");
        var (valid, error) = Validate(plan, board, new PlanAmendment(
            _number + 1, decision.Trigger!, added, replaced, failed ? [subtaskId] : [], decision.Asked, usage, subtaskId), workers);
        if (valid is null)
            return (null, error);
        // The place it held is now the one of the change.
        Interlocked.Decrement(ref _asked);
        return (valid, null);
    }

    /// <summary>Counts a change that was made.</summary>
    public void Record(PlanAmendment amendment)
    {
        _number = Math.Max(_number, amendment.Number);
        _added += amendment.Added.Count;
        _usedIds.UnionWith(amendment.Dropped);
        foreach (var s in amendment.Added)
        {
            _usedIds.Add(s.Id);
            if (AmendmentTriggers.ByModel(amendment.Trigger))
                _writtenByModel.Add(s.Id);
        }
        if (amendment.Trigger is AmendmentTriggers.FreeFile or AmendmentTriggers.OwnedFile)
            foreach (var s in amendment.Replaced.Where(s => s.Id == amendment.Subtask))
                foreach (var file in s.Files)
                    _granted.Add((s.Id, Key(file)));
    }

    /// <summary>
    /// The change as <see cref="PlanValidator"/> leaves it, with the order it adds between subtasks of the same file. The subtasks
    /// that will not run are left out: nothing may wait for them.
    /// </summary>
    private (PlanAmendment? Amendment, string? Error) Validate(
        Plan plan, SwarmBoard board, PlanAmendment amendment, IReadOnlyCollection<string> workers)
    {
        var live = PlanAmender.Apply(plan, amendment) is var next
            ? next with { Subtasks = [.. next.Subtasks.Where(s => !board.Lost(s.Id))] } : plan;
        if (live.Subtasks.Count > PlanSchema.MaxSubtasks)
            return (null, $"the plan would have more than {PlanSchema.MaxSubtasks} subtasks");
        var result = PlanValidator.Validate(live, [.. plan.Subtasks.Select(s => s.Worker), .. workers], exclusive: _exclusive);
        if (!result.IsValid || result.Plan is not { } valid)
            return (null, string.Join("; ", result.Errors));

        var before = plan.Subtasks.ToDictionary(s => s.Id);
        var named = amendment.Replaced.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        return (amendment with
        {
            Added = [.. valid.Subtasks.Where(s => !before.ContainsKey(s.Id))],
            Replaced =
            [
                .. valid.Subtasks.Where(s => named.Contains(s.Id)
                    || (board.IsPending(s.Id) && !s.DependsOn.ToHashSet().SetEquals(before[s.Id].DependsOn))),
            ],
        }, null);
    }

    private string NewId(string id, IEnumerable<string>? also = null)
    {
        var prefix = $"a{_number + 1}-";
        var wanted = prefix + (id.Length + prefix.Length > PlanSchema.MaxIdChars ? id[..(PlanSchema.MaxIdChars - prefix.Length)] : id);
        var free = wanted;
        for (var i = 2; _usedIds.Contains(free) || also?.Contains(free) == true; i++)
            free = $"{wanted[..Math.Min(wanted.Length, PlanSchema.MaxIdChars - 4)]}-{i}";
        return free;
    }

    private static ReplanDecision Blocked(string reason, string trigger, string asked) => new(ReplanAction.Block, trigger, asked, BlockReason: reason);

    private static string Describe(IEnumerable<HandoffNote> needs) => string.Join("; ", needs.Select(n => $"{n.Subject} - {n.Text}"));

    private static string Key(string file) => PlanValidator.Normalize([file]).FirstOrDefault() ?? "";

    /// <summary>Quota, credit or login: a rejected build is never one of them, whatever its output says.</summary>
    private static bool IsOfProvider(string reason) =>
        !reason.StartsWith("build failed:", StringComparison.Ordinal)
        && (reason.StartsWith(JobScheduler.NoWorkerWithQuota, StringComparison.Ordinal) || JobScheduler.IsProviderFailure(reason)
            || WorkerFailures.SaysOutOfCredit(reason) || reason == WorkerFailures.ClaudeLoginExpired);
}
