namespace Capataz.Client;

/// <summary>Folds the notifications of one poll into a single balloon.</summary>
public static class NotificationGrouping
{
    /// <summary>NotifyIcon.BalloonTipText is limited to 255 characters.</summary>
    public const int MaxText = 255;

    private const int MaxLines = 3;

    /// <summary>Short enough for <see cref="MaxLines"/> lines plus the "+N" line to fit in <see cref="MaxText"/>.</summary>
    private const int MaxLine = 78;

    /// <summary>
    /// Null for none; a single notification keeps its title and text (clipped to <see cref="MaxText"/>). Several become
    /// one that lists up to three of them (needs you, then failed, then finished) and "+N" for the rest, with the kind
    /// and job of the first listed.
    /// </summary>
    public static DesktopNotification? Group(IReadOnlyList<DesktopNotification> n)
    {
        if (n.Count == 0) return null;
        if (n.Count == 1) return n[0] with { Text = Clip(n[0].Text, MaxText) };

        var ordered = n.OrderBy(x => Priority(x.Kind)).ToList(); // stable: ties keep their order
        var lines = ordered.Take(MaxLines).Select(x => Clip(DesktopMonitor.Headline(x.Title, x.Text), MaxLine)).ToList();
        if (ordered.Count > MaxLines) lines.Add($"+{ordered.Count - MaxLines}");

        var first = ordered[0];
        return new DesktopNotification(first.Kind, first.JobId, I18n.Texts.T("desktop.notifications.group", ("n", n.Count)), string.Join('\n', lines));
    }

    private static int Priority(NotificationKind kind) => kind switch
    {
        NotificationKind.NeedsYou => 0,
        NotificationKind.Failed => 1,
        _ => 2,
    };

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
