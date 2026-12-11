using System.Globalization;

namespace Capataz.Client;

/// <summary>
/// "Pause notifications": until a given time only <see cref="NotificationKind.NeedsYou"/> gets through. The end time is
/// kept in a file so the pause survives a restart; a missing or unreadable file means not paused. IO errors are
/// swallowed, leaving the pause in memory only.
/// </summary>
public sealed class NotificationPause
{
    private readonly string _filePath;
    private readonly Func<DateTimeOffset> _clock;
    private DateTimeOffset? _until;

    public NotificationPause(string filePath, Func<DateTimeOffset>? clock = null)
    {
        _filePath = filePath;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _until = Load();
    }

    public bool IsPaused => Until is not null;

    /// <summary>When the current pause ends; null when not paused.</summary>
    public DateTimeOffset? Until => _until > _clock() ? _until : null;

    public void PauseFor(TimeSpan duration) => Set(_clock() + duration);

    /// <summary>Pauses until 08:00 local time of the next day.</summary>
    public void PauseUntilTomorrow()
    {
        var morning = _clock().ToLocalTime().Date.AddDays(1).AddHours(8);
        Set(new DateTimeOffset(morning, TimeZoneInfo.Local.GetUtcOffset(morning)));
    }

    public void Resume()
    {
        _until = null;
        try
        {
            File.Delete(_filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The notifications to show now.</summary>
    public IReadOnlyList<DesktopNotification> Filter(IReadOnlyList<DesktopNotification> notifications) =>
        IsPaused ? notifications.Where(n => n.Kind == NotificationKind.NeedsYou).ToList() : notifications;

    private void Set(DateTimeOffset until)
    {
        _until = until;
        try
        {
            if (Path.GetDirectoryName(_filePath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            File.WriteAllText(_filePath, until.ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private DateTimeOffset? Load()
    {
        try
        {
            var text = File.ReadAllText(_filePath).Trim();
            return DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var until)
                ? until
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
