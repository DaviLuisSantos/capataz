using Capataz.Client;

namespace Capataz.Tests;

/// <summary>The tray menu items, the grouped balloon and the notification pause of the desktop app.</summary>
public sealed class DesktopTrayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "capataz-tray-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    private string PauseFile => Path.Combine(_dir, "pause.txt");

    private NotificationPause Pause() => new(PauseFile, () => _now);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static JobSnapshot Job(string id, string status, bool terminal, string prompt = "fix the bug") => new()
    {
        Id = id,
        Status = status,
        IsTerminal = terminal,
        Prompt = prompt,
    };

    private static DesktopNotification Note(NotificationKind kind, string id, string title = "Job concluído", string? text = null) =>
        new(kind, id, title, text ?? "task " + id);

    private static readonly DesktopNotification[] OneOfEach =
    [
        Note(NotificationKind.Finished, "f"),
        Note(NotificationKind.Failed, "x", "Job falhou"),
        Note(NotificationKind.NeedsYou, "n", "Plano pronto: precisa de você"),
    ];

    // ---------------------------------------------------------------- tray items

    [Fact]
    public void Items_list_needs_you_before_running_with_id_title_and_label()
    {
        var state = DesktopMonitor.Aggregate(
        [
            Job("4", "running", false, "refactor"),
            Job("3", "planned", false, "add a feature\ndetails"),
            Job("2", "failed", true, "fix the test"),
            Job("1", "completed", true),
        ], []);

        Assert.Equal(
        [
            new TrayItem("3", "add a feature", JobAttention.NeedsYou, "Plano pronto: add a feature"),
            new TrayItem("2", "fix the test", JobAttention.NeedsYou, "Job falhou: fix the test"),
            new TrayItem("4", "refactor", JobAttention.Running, "Rodando: refactor"),
        ], state.Items);
    }

    [Fact]
    public void Items_are_at_most_five_and_drop_running_first()
    {
        var jobs = Enumerable.Range(0, 4).Select(i => Job("r" + i, "running", false))
            .Concat(Enumerable.Range(0, 3).Select(i => Job("p" + i, "planned", false)))
            .ToList();

        var state = DesktopMonitor.Aggregate(jobs, []);

        Assert.Equal(["p0", "p1", "p2", "r0", "r1"], state.Items.Select(i => i.JobId));
    }

    [Fact]
    public void Items_are_empty_when_offline()
    {
        Assert.Empty(DesktopMonitor.Offline().Items);
        Assert.Empty(new DesktopMonitor().Current().Items);
    }

    // ---------------------------------------------------------------- grouping

    [Fact]
    public void Grouping_nothing_is_null_and_one_is_kept()
    {
        Assert.Null(NotificationGrouping.Group([]));
        var one = Note(NotificationKind.Finished, "1");
        Assert.Equal(one, NotificationGrouping.Group([one]));
    }

    [Fact]
    public void Grouping_orders_by_kind_and_takes_the_first_job()
    {
        var group = NotificationGrouping.Group(OneOfEach)!;

        Assert.Equal("n", group.JobId);
        Assert.Equal(NotificationKind.NeedsYou, group.Kind);
        Assert.Equal("Plano pronto: task n\nJob falhou: task x\nJob concluído: task f", group.Text);
    }

    [Fact]
    public void Grouping_counts_the_rest()
    {
        var group = NotificationGrouping.Group([.. OneOfEach, Note(NotificationKind.Finished, "g"), Note(NotificationKind.Finished, "h")])!;

        var lines = group.Text.Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.Equal("+2", lines[3]);
    }

    [Fact]
    public void Grouped_text_fits_the_balloon()
    {
        var many = Enumerable.Range(0, 50)
            .Select(i => Note(NotificationKind.Failed, i.ToString(), "Job falhou", new string('x', 300)))
            .ToList();

        Assert.True(NotificationGrouping.Group(many)!.Text.Length <= 255);
        Assert.True(NotificationGrouping.Group([many[0]])!.Text.Length <= 255);
        Assert.EndsWith("+47", NotificationGrouping.Group(many)!.Text);
    }

    // ---------------------------------------------------------------- pause

    [Fact]
    public void Pause_for_an_hour_lets_only_needs_you_through_until_it_expires()
    {
        var pause = Pause();
        pause.PauseFor(TimeSpan.FromHours(1));

        Assert.True(pause.IsPaused);
        Assert.Equal(_now.AddHours(1), pause.Until);
        Assert.Equal("n", Assert.Single(pause.Filter(OneOfEach)).JobId);

        _now = _now.AddHours(1);
        Assert.False(pause.IsPaused);
        Assert.Null(pause.Until);
        Assert.Equal(OneOfEach, pause.Filter(OneOfEach));
    }

    [Fact]
    public void Pause_until_tomorrow_ends_at_eight_local()
    {
        var pause = Pause();
        pause.PauseUntilTomorrow();

        var until = pause.Until!.Value;
        Assert.Equal(_now.ToLocalTime().Date.AddDays(1).AddHours(8), until.DateTime);
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(until.DateTime), until.Offset);

        _now = until.AddMinutes(-1);
        Assert.Equal("n", Assert.Single(pause.Filter(OneOfEach)).JobId);

        _now = until;
        Assert.Equal(OneOfEach, pause.Filter(OneOfEach));
    }

    [Fact]
    public void Pause_survives_a_restart_and_resume_clears_it()
    {
        Pause().PauseFor(TimeSpan.FromHours(1));

        var reloaded = Pause();
        Assert.Equal(_now.AddHours(1), reloaded.Until);

        reloaded.Resume();
        Assert.False(reloaded.IsPaused);
        Assert.False(Pause().IsPaused);
    }

    [Fact]
    public void Missing_or_corrupt_file_means_not_paused()
    {
        Assert.False(Pause().IsPaused);

        Directory.CreateDirectory(_dir);
        File.WriteAllText(PauseFile, "{ not a date");
        Assert.False(Pause().IsPaused);
    }

    [Fact]
    public void Pause_io_errors_are_swallowed()
    {
        Directory.CreateDirectory(PauseFile); // a directory where the file should be

        var pause = Pause();
        pause.PauseFor(TimeSpan.FromHours(1));
        Assert.True(pause.IsPaused);

        pause.Resume();
        Assert.False(pause.IsPaused);
    }
}
