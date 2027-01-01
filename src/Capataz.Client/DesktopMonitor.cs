using Capataz.Client.I18n;

namespace Capataz.Client;

/// <summary>How a job counts for the tray: the same classes as the Web UI's attention inbox (derive.ts attentionOf).</summary>
public enum JobAttention { Idle, Running, NeedsYou, ReadyMerge }

/// <summary>The tray icon's state, by priority: NeedsYou over Running over Done over Idle.</summary>
public enum TrayStatus { Offline, Idle, Done, Running, NeedsYou }

public sealed record TrayState(TrayStatus Status, int Running, int NeedsYou, int Done, string Tooltip, string? FocusJobId)
{
    /// <summary>The jobs to list in the tray menu: those that need the user, then the running ones.</summary>
    public IReadOnlyList<TrayItem> Items { get; init; } = [];
}

/// <summary>A job in the tray menu: <see cref="Label"/> is the menu text and a click opens <see cref="JobId"/>.</summary>
public sealed record TrayItem(string JobId, string Title, JobAttention Attention, string Label);

public enum NotificationKind { Finished, Failed, NeedsYou }

/// <summary>A native notification to show; clicking it opens <see cref="JobId"/>.</summary>
public sealed record DesktopNotification(NotificationKind Kind, string JobId, string Title, string Text);

public sealed record MonitorUpdate(TrayState Tray, IReadOnlyList<DesktopNotification> Notifications);

/// <summary>
/// Turns successive <c>GET /jobs</c> snapshots into the tray state and the notifications to show. The first snapshot is
/// the baseline (nothing that was already finished is announced); afterwards a job is announced when it reaches a
/// state that needs the user (plan ready, failed, partial delivery, step limit) or finishes well. "Done" lasts until
/// <see cref="MarkSeen"/> (the window was looked at).
/// </summary>
public sealed class DesktopMonitor
{
    /// <summary>NotifyIcon.Text is limited to 127 characters.</summary>
    public const int MaxTooltip = 127;

    /// <summary>How many jobs <see cref="TrayState.Items"/> holds at most.</summary>
    public const int MaxTrayItems = 5;

    private Dictionary<string, JobSnapshot>? _previous;
    private readonly List<string> _unseenDone = [];

    /// <summary>Mirrors derive.ts attentionOf for one job (the last of its thread).</summary>
    public static JobAttention Classify(JobSnapshot job)
    {
        if (job.WaitingApproval && !job.IsTerminal) return JobAttention.NeedsYou;
        if (job.Deferred || (job.Paired && job.IsTerminal)) return JobAttention.Idle;
        if (!job.IsTerminal && !Is(job, "planned")) return JobAttention.Running;
        if (Is(job, "planned") || (Is(job, "failed") && job.EscalatedTo is null) || job.Partial is not null || StepLimited(job.Warning))
            return JobAttention.NeedsYou;
        if (Is(job, "completed") && job.IntegrationBranch is not null && !job.Merged && !job.Discarded)
            return JobAttention.ReadyMerge;
        return JobAttention.Idle;
    }

    /// <summary>Same rule as fmt.ts stepLimited: a warning other than a job that changed no file, with or without the reason.</summary>
    public static bool StepLimited(string? warning) => !string.IsNullOrEmpty(warning)
        && !warning.StartsWith("no files changed", StringComparison.Ordinal)
        && !warning.StartsWith("done outside the repository", StringComparison.Ordinal);

    /// <summary>
    /// The jobs that end their thread: a job continued by another (continuesFrom) or replanned (escalatedTo) is
    /// represented by its successor, as in the Web UI's threads.
    /// </summary>
    public static IEnumerable<JobSnapshot> Leaves(IReadOnlyList<JobSnapshot> jobs)
    {
        var continued = jobs.Where(j => j.ContinuesFrom is not null).Select(j => j.ContinuesFrom!).ToHashSet(StringComparer.Ordinal);
        return jobs.Where(j => !continued.Contains(j.Id) && j.EscalatedTo is null && !j.Discarded);
    }

    /// <summary>The notification a job deserves in its current state (null for none), ignoring whether it was shown.</summary>
    public static DesktopNotification? NotificationFor(JobSnapshot job)
    {
        if (job.Discarded || job.Merged || (job.Paired && job.IsTerminal)) return null;
        var what = Title(job.Prompt);
        if (job.WaitingApproval && !job.IsTerminal)
            return new(NotificationKind.NeedsYou, job.Id, Texts.T("desktop.note.approval"), what);
        if (Is(job, "planned"))
            return new(NotificationKind.NeedsYou, job.Id, Texts.T("desktop.note.planReady"), what);
        if (!job.IsTerminal) return null;
        if (Is(job, "failed"))
        {
            if (job.EscalatedTo is not null) return null; // replanned: the new job will speak for it
            return job.FailureKind == "needs_human"
                ? new(NotificationKind.NeedsYou, job.Id, Texts.T("desktop.item.needsYou"), what)
                : new(NotificationKind.Failed, job.Id, Texts.T("desktop.note.failed"), what + Suffix(job.Reason));
        }
        if (Is(job, "completed"))
        {
            if (job.Partial is not null) return new(NotificationKind.NeedsYou, job.Id, Texts.T("desktop.note.partial"), what);
            if (StepLimited(job.Warning)) return new(NotificationKind.NeedsYou, job.Id, Texts.T("desktop.note.warning"), what);
            return new(NotificationKind.Finished, job.Id, job.Question || job.NoChanges ? Texts.T("desktop.note.answered") : Texts.T("desktop.note.finished"), what);
        }
        return null; // cancelled: the user did it
    }

    /// <summary>Folds a new snapshot (newest first, as the server lists them).</summary>
    public MonitorUpdate Update(IReadOnlyList<JobSnapshot> jobs)
    {
        var notifications = new List<DesktopNotification>();
        if (_previous is not null)
        {
            foreach (var job in jobs)
            {
                if (NotificationFor(job) is not { } now) continue;
                var before = _previous.TryGetValue(job.Id, out var p) ? NotificationFor(p) : null;
                if (before is not null && before.Kind == now.Kind && before.Title == now.Title) continue;
                notifications.Add(now);
                if (now.Kind == NotificationKind.Finished && !_unseenDone.Contains(job.Id))
                    _unseenDone.Add(job.Id);
            }
        }
        _previous = jobs.ToDictionary(j => j.Id, StringComparer.Ordinal);

        // A done job that is gone from the page or since continued stops counting.
        _unseenDone.RemoveAll(id => !_previous.ContainsKey(id) || jobs.Any(j => j.ContinuesFrom == id));
        return new MonitorUpdate(Aggregate(jobs, _unseenDone), notifications);
    }

    /// <summary>The user looked at the window: finished jobs no longer light the tray.</summary>
    public void MarkSeen() => _unseenDone.Clear();

    /// <summary>Recomputes the tray state from the last snapshot (after <see cref="MarkSeen"/>).</summary>
    public TrayState Current() =>
        _previous is null ? Offline() : Aggregate(_previous.Values.OrderByDescending(j => j.Id, StringComparer.Ordinal).ToList(), _unseenDone);

    public static TrayState Offline() => new(TrayStatus.Offline, 0, 0, 0, Texts.T("desktop.tray.offline"), null);

    /// <summary>Counts the thread leaves by attention and picks the state and the job a click should open.</summary>
    public static TrayState Aggregate(IReadOnlyList<JobSnapshot> jobs, IReadOnlyCollection<string> unseenDone)
    {
        var leaves = Leaves(jobs).ToList();
        var running = leaves.Where(j => Classify(j) == JobAttention.Running).ToList();
        var needs = leaves.Where(j => Classify(j) == JobAttention.NeedsYou).ToList();
        var done = jobs.Where(j => unseenDone.Contains(j.Id)).ToList();

        var status = needs.Count > 0 ? TrayStatus.NeedsYou
            : running.Count > 0 ? TrayStatus.Running
            : done.Count > 0 ? TrayStatus.Done
            : TrayStatus.Idle;

        var parts = new List<string>();
        if (needs.Count > 0) parts.Add(Texts.Plural("desktop.tray.needs", needs.Count));
        if (running.Count > 0) parts.Add(Texts.Plural("desktop.tray.running", running.Count));
        if (done.Count > 0) parts.Add(Texts.Plural("desktop.tray.done", done.Count));
        var tooltip = "Capataz: " + (parts.Count == 0 ? Texts.T("desktop.tray.nothing") : string.Join(" · ", parts));
        if (tooltip.Length > MaxTooltip) tooltip = tooltip[..(MaxTooltip - 1)] + "…";

        var focus = needs.FirstOrDefault()?.Id ?? done.FirstOrDefault()?.Id ?? running.FirstOrDefault()?.Id;
        var items = needs.Select(j => Item(j, JobAttention.NeedsYou))
            .Concat(running.Select(j => Item(j, JobAttention.Running)))
            .Take(MaxTrayItems)
            .ToList();
        return new TrayState(status, running.Count, needs.Count, done.Count, tooltip, focus) { Items = items };
    }

    private static TrayItem Item(JobSnapshot job, JobAttention attention)
    {
        var title = Title(job.Prompt);
        // A job can need the user without deserving a notification (e.g. merged with a warning).
        var headline = attention == JobAttention.Running ? Texts.T("desktop.item.running") : NotificationFor(job)?.Title ?? Texts.T("desktop.item.needsYou");
        return new TrayItem(job.Id, title, attention, Headline(headline, title));
    }

    /// <summary>"Plan ready: needs you" + subject becomes "Plan ready: subject".</summary>
    internal static string Headline(string notificationTitle, string subject) =>
        $"{notificationTitle.Split(':', 2)[0]}: {subject}";

    private static bool Is(JobSnapshot job, string status) => string.Equals(job.Status, status, StringComparison.OrdinalIgnoreCase);

    /// <summary>The first line of the request, clipped for a notification body.</summary>
    public static string Title(string prompt)
    {
        var line = (prompt ?? "").Trim().Split('\n', 2)[0].Trim();
        if (line.Length == 0) return Texts.T("desktop.note.noDescription");
        return line.Length <= 120 ? line : line[..119] + "…";
    }

    private static string Suffix(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "";
        var r = reason.Trim().Split('\n', 2)[0];
        return " — " + (r.Length <= 80 ? r : r[..79] + "…");
    }
}
