using System.Net;
using System.Text;
using Capataz.Client;

namespace Capataz.Tests;

/// <summary>The non-UI logic of the desktop app (Capataz.Client): tray state, notifications, hotkey, options, server start.</summary>
public class DesktopClientTests
{
    private static JobSnapshot Job(string id, string status, bool terminal, string prompt = "fix the bug") => new()
    {
        Id = id,
        Status = status,
        IsTerminal = terminal,
        Prompt = prompt,
    };

    // ---------------------------------------------------------------- classification and tray state

    [Fact]
    public void Classify_mirrors_the_web_ui_attention_classes()
    {
        Assert.Equal(JobAttention.Running, DesktopMonitor.Classify(Job("a", "running", false)));
        Assert.Equal(JobAttention.Running, DesktopMonitor.Classify(Job("a", "planning", false)));
        Assert.Equal(JobAttention.Idle, DesktopMonitor.Classify(Job("a", "preparing", false) with { Deferred = true }));
        Assert.Equal(JobAttention.Idle, DesktopMonitor.Classify(Job("a", "failed", true) with { Paired = true }));
        Assert.Null(DesktopMonitor.NotificationFor(Job("a", "failed", true) with { Paired = true }));
        Assert.Equal(JobAttention.NeedsYou, DesktopMonitor.Classify(Job("a", "planned", false)));
        Assert.Equal(JobAttention.NeedsYou, DesktopMonitor.Classify(Job("a", "planned", true)));
        Assert.Equal(JobAttention.NeedsYou, DesktopMonitor.Classify(Job("a", "failed", true)));
        Assert.Equal(JobAttention.Idle, DesktopMonitor.Classify(Job("a", "failed", true) with { EscalatedTo = "b" }));
        Assert.Equal(JobAttention.NeedsYou, DesktopMonitor.Classify(Job("a", "completed", true) with { Partial = "2 of 3" }));
        Assert.Equal(JobAttention.NeedsYou, DesktopMonitor.Classify(Job("a", "completed", true) with { Warning = "step limit" }));
        Assert.Equal(JobAttention.Idle, DesktopMonitor.Classify(Job("a", "completed", true) with { Warning = "no files changed" }));
        Assert.Equal(JobAttention.ReadyMerge, DesktopMonitor.Classify(Job("a", "completed", true) with { IntegrationBranch = "capataz/x" }));
        Assert.Equal(JobAttention.Idle, DesktopMonitor.Classify(Job("a", "completed", true) with { IntegrationBranch = "capataz/x", Merged = true }));
        Assert.Equal(JobAttention.Idle, DesktopMonitor.Classify(Job("a", "cancelled", true)));
    }

    [Fact]
    public void Waiting_approval_needs_you_and_notifies_once_per_wait()
    {
        var running = Job("a", "running", false);
        var waiting = running with { WaitingApproval = true };
        Assert.Equal(JobAttention.NeedsYou, DesktopMonitor.Classify(waiting));
        var note = DesktopMonitor.NotificationFor(waiting);
        Assert.Equal(NotificationKind.NeedsYou, note!.Kind);
        Assert.Null(DesktopMonitor.NotificationFor(running));

        var monitor = new DesktopMonitor();
        monitor.Update([running]);
        Assert.Single(monitor.Update([waiting]).Notifications);
        Assert.Empty(monitor.Update([waiting]).Notifications);
        monitor.Update([running]);
        Assert.Single(monitor.Update([waiting]).Notifications);
    }

    [Fact]
    public void Aggregate_prefers_needs_you_over_running_and_counts_only_thread_leaves()
    {
        var jobs = new[]
        {
            Job("3", "running", false),
            Job("2", "completed", true) with { ContinuesFrom = "1" },
            Job("1", "failed", true),                     // continued by 2: not a leaf, does not need you
            Job("0", "planned", false, "add a feature"),
        };
        var state = DesktopMonitor.Aggregate(jobs, []);

        Assert.Equal(TrayStatus.NeedsYou, state.Status);
        Assert.Equal(1, state.Running);
        Assert.Equal(1, state.NeedsYou);
        Assert.Equal("0", state.FocusJobId);
        Assert.Equal("Capataz: 1 needs you · 1 running", state.Tooltip);
    }

    [Fact]
    public void Aggregate_without_jobs_is_idle()
    {
        var state = DesktopMonitor.Aggregate([], []);
        Assert.Equal(TrayStatus.Idle, state.Status);
        Assert.Null(state.FocusJobId);
        Assert.Equal("Capataz: nothing running", state.Tooltip);
        Assert.True(state.Tooltip.Length <= DesktopMonitor.MaxTooltip);
    }

    // ---------------------------------------------------------------- notifications

    [Fact]
    public void First_snapshot_is_the_baseline_and_announces_nothing()
    {
        var monitor = new DesktopMonitor();
        var update = monitor.Update([Job("1", "completed", true), Job("2", "failed", true), Job("3", "planned", false)]);
        Assert.Empty(update.Notifications);
        Assert.Equal(TrayStatus.NeedsYou, update.Tray.Status);
    }

    [Fact]
    public void A_job_that_finishes_is_announced_once_and_lights_done_until_seen()
    {
        var monitor = new DesktopMonitor();
        monitor.Update([Job("1", "running", false)]);

        var finished = monitor.Update([Job("1", "completed", true, "add the login page")]);
        var n = Assert.Single(finished.Notifications);
        Assert.Equal(NotificationKind.Finished, n.Kind);
        Assert.Equal("1", n.JobId);
        Assert.Equal("Job finished", n.Title);
        Assert.Equal("add the login page", n.Text);
        Assert.Equal(TrayStatus.Done, finished.Tray.Status);
        Assert.Equal("1", finished.Tray.FocusJobId);

        // Same state on the next poll: no repeat.
        Assert.Empty(monitor.Update([Job("1", "completed", true, "add the login page")]).Notifications);

        monitor.MarkSeen();
        Assert.Equal(TrayStatus.Idle, monitor.Current().Status);
    }

    [Fact]
    public void Plan_approval_failure_and_needs_human_are_decisions_for_the_user()
    {
        var monitor = new DesktopMonitor();
        monitor.Update([Job("3", "planning", false), Job("2", "running", false), Job("1", "running", false)]);

        var update = monitor.Update(
        [
            Job("3", "planned", false),
            Job("2", "failed", true) with { FailureKind = "needs_human" },
            Job("1", "failed", true) with { Reason = "tests failed\nmore detail" },
        ]);

        Assert.Equal(3, update.Notifications.Count);
        Assert.Equal(NotificationKind.NeedsYou, update.Notifications[0].Kind);
        Assert.Equal("Plan ready: needs you", update.Notifications[0].Title);
        Assert.Equal(NotificationKind.NeedsYou, update.Notifications[1].Kind);
        Assert.Equal(NotificationKind.Failed, update.Notifications[2].Kind);
        Assert.Equal("fix the bug — tests failed", update.Notifications[2].Text);
        Assert.Equal(TrayStatus.NeedsYou, update.Tray.Status);
    }

    [Fact]
    public void Plan_then_run_then_finish_announces_each_step()
    {
        var monitor = new DesktopMonitor();
        monitor.Update([Job("1", "planning", false)]);
        Assert.Equal(NotificationKind.NeedsYou, Assert.Single(monitor.Update([Job("1", "planned", false)]).Notifications).Kind);
        Assert.Empty(monitor.Update([Job("1", "running", false)]).Notifications);
        Assert.Equal(NotificationKind.Finished, Assert.Single(monitor.Update([Job("1", "completed", true)]).Notifications).Kind);
    }

    [Fact]
    public void Cancelled_replanned_and_discarded_jobs_are_not_announced()
    {
        var monitor = new DesktopMonitor();
        monitor.Update([Job("3", "running", false), Job("2", "running", false), Job("1", "running", false)]);
        var update = monitor.Update(
        [
            Job("3", "cancelled", true),
            Job("2", "failed", true) with { EscalatedTo = "4" },
            Job("1", "failed", true) with { Discarded = true },
        ]);
        Assert.Empty(update.Notifications);
    }

    [Fact]
    public void A_new_job_that_already_finished_between_polls_is_announced()
    {
        var monitor = new DesktopMonitor();
        monitor.Update([]);
        var update = monitor.Update([Job("9", "completed", true) with { Question = true }]);
        Assert.Equal("Answered", Assert.Single(update.Notifications).Title);
    }

    [Fact]
    public void Partial_delivery_is_announced_as_needing_you()
    {
        var monitor = new DesktopMonitor();
        monitor.Update([Job("1", "running", false)]);
        var n = Assert.Single(monitor.Update([Job("1", "completed", true) with { Partial = "1 of 2" }]).Notifications);
        Assert.Equal(NotificationKind.NeedsYou, n.Kind);
        Assert.Equal("Partially delivered", n.Title);
    }

    [Fact]
    public void Title_uses_the_first_line_and_clips()
    {
        Assert.Equal("first", DesktopMonitor.Title("  first\nsecond"));
        Assert.Equal("(no description)", DesktopMonitor.Title("  "));
        Assert.Equal(120, DesktopMonitor.Title(new string('x', 300)).Length);
    }

    // ---------------------------------------------------------------- hotkey

    [Theory]
    [InlineData("Ctrl+Alt+K", HotkeyBinding.ModControl | HotkeyBinding.ModAlt, 0x4B, "Ctrl+Alt+K")]
    [InlineData("alt + ctrl + k", HotkeyBinding.ModControl | HotkeyBinding.ModAlt, 0x4B, "Ctrl+Alt+K")]
    [InlineData("Ctrl+Shift+Space", HotkeyBinding.ModControl | HotkeyBinding.ModShift, 0x20, "Ctrl+Shift+Space")]
    [InlineData("Win+F12", HotkeyBinding.ModWin, 0x7B, "Win+F12")]
    [InlineData("F9", 0u, 0x78, "F9")]
    [InlineData("Control+1", HotkeyBinding.ModControl, 0x31, "Ctrl+1")]
    public void Hotkey_parses(string text, uint mods, uint vk, string display)
    {
        Assert.True(HotkeyBinding.TryParse(text, out var binding, out var error), error);
        Assert.NotNull(binding);
        Assert.Equal(mods, binding.Modifiers);
        Assert.Equal(vk, binding.VirtualKey);
        Assert.Equal(display, binding.Display);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("none")]
    [InlineData("")]
    public void Hotkey_can_be_disabled(string text)
    {
        Assert.True(HotkeyBinding.TryParse(text, out var binding, out _));
        Assert.Null(binding);
    }

    [Theory]
    [InlineData("K")]            // no modifier
    [InlineData("Ctrl+Alt")]     // no key
    [InlineData("Ctrl+K+J")]     // two keys
    [InlineData("Ctrl+Banana")]  // unknown key
    [InlineData("Ctrl++K")]
    public void Hotkey_rejects_invalid_text(string text)
    {
        Assert.False(HotkeyBinding.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    // ---------------------------------------------------------------- options and launch

    [Fact]
    public void Options_default_to_ctrl_alt_k_and_the_default_url()
    {
        var o = DesktopOptions.Parse([], _ => null, out var error);
        Assert.Null(error);
        Assert.Equal("Ctrl+Alt+K", o.Hotkey!.Display);
        Assert.Equal("http://127.0.0.1:5317/", o.BaseUri.ToString());
        Assert.False(o.StartInTray);
        Assert.Null(o.JobId);
    }

    [Fact]
    public void Options_read_arguments_and_environment()
    {
        var env = new Dictionary<string, string> { ["CAPATAZ_URL"] = "http://localhost:6000", ["CAPATAZ_DESKTOP_HOTKEY"] = "Ctrl+Shift+J" };
        var o = DesktopOptions.Parse(["--capataz", @"C:\x\capataz.exe", "--job", "abc", "--tray"], k => env.GetValueOrDefault(k), out var error);
        Assert.Null(error);
        Assert.Equal(@"C:\x\capataz.exe", o.CapatazExe);
        Assert.Equal("abc", o.JobId);
        Assert.True(o.StartInTray);
        Assert.False(o.Quit);
        Assert.True(DesktopOptions.Parse(["--quit"], _ => null, out _).Quit);
        Assert.Equal("Ctrl+Shift+J", o.Hotkey!.Display);
        Assert.Equal("http://localhost:6000/", o.BaseUri.ToString());

        var explicitHotkey = DesktopOptions.Parse(["--hotkey", "off"], k => env.GetValueOrDefault(k), out _);
        Assert.Null(explicitHotkey.Hotkey);
    }

    [Fact]
    public void Options_report_errors_and_keep_the_default_hotkey()
    {
        var o = DesktopOptions.Parse(["--hotkey", "K", "--bogus"], _ => null, out var error);
        Assert.NotNull(error);
        Assert.Equal("Ctrl+Alt+K", o.Hotkey!.Display);
        DesktopOptions.Parse(["--job"], _ => null, out var missing);
        Assert.Contains("needs a value", missing);
    }

    [Fact]
    public void Ui_url_opens_the_job_thread_by_hash()
    {
        var b = new Uri("http://127.0.0.1:5317/");
        Assert.Equal("http://127.0.0.1:5317/", DesktopOptions.UiUrl(b, null));
        Assert.Equal("http://127.0.0.1:5317/#/job/a%2Fb", DesktopOptions.UiUrl(b, "a/b"));
    }

    [Fact]
    public void Capataz_exe_is_the_explicit_one_or_the_one_beside_the_desktop()
    {
        var dir = Path.Combine("app");
        var beside = Path.Combine(dir, "capataz.exe");
        Assert.Equal(beside, DesktopOptions.FindCapatazExe(null, dir, p => p == beside));
        Assert.Null(DesktopOptions.FindCapatazExe(null, dir, _ => false));
        Assert.Equal("x.exe", DesktopOptions.FindCapatazExe("x.exe", dir, p => p == "x.exe"));
        Assert.Null(DesktopOptions.FindCapatazExe("missing.exe", dir, p => p == beside));
    }

    [Fact]
    public void Desktop_launcher_finds_the_exe_and_passes_options()
    {
        var found = Path.Combine("b", DesktopLauncher.ExeName);
        Assert.Equal(found, DesktopLauncher.Find([null, "a", "b"], p => p == found));
        Assert.Null(DesktopLauncher.Find(["a"], _ => false));

        var exe = Path.Combine(Path.GetTempPath(), "c", "capataz.exe");
        Assert.Equal(["--capataz", exe, "--job", "j1", "--hotkey", "Ctrl+Alt+J", "--tray"],
            DesktopLauncher.Arguments(exe, "j1", "Ctrl+Alt+J", tray: true));
        // Under "dotnet capataz.dll" the host is not the server exe: let the desktop look beside itself.
        Assert.Empty(DesktopLauncher.Arguments(Path.Combine(Path.GetTempPath(), "dotnet", "dotnet.exe"), null, null, tray: false));
    }

    [Fact]
    public void Desktop_is_a_client_command_with_its_own_options()
    {
        string[] args = ["desktop", "--job", "j1", "--hotkey", "Ctrl+Alt+J", "--tray"];
        Assert.True(Capataz.Cli.CliArgs.IsClientCommand(args));
        var parsed = Capataz.Cli.CliArgs.Parse(args);
        Assert.Null(parsed.Error);
        Assert.Equal("j1", parsed.Get("job"));
        Assert.Equal("Ctrl+Alt+J", parsed.Get("hotkey"));
        Assert.True(parsed.Has("tray"));
        Assert.NotNull(Capataz.Cli.CliArgs.Parse(["run", "x", "--tray"]).Error);
    }

    [Fact]
    public void Serve_command_runs_the_exe_or_the_entry_assembly_under_dotnet()
    {
        var root = Path.GetTempPath();
        var exe = Path.Combine(root, "c", "capataz.exe");
        var dll = Path.Combine(root, "c", "capataz.dll");
        var dotnet = Path.Combine(root, "dotnet", "dotnet.exe");
        var direct = ServerBootstrap.ServeCommand(exe, null)!.Value;
        Assert.Equal(exe, direct.Exe);
        Assert.Equal(["serve"], direct.Args);

        var hosted = ServerBootstrap.ServeCommand(dotnet, dll)!.Value;
        Assert.Equal([dll, "serve"], hosted.Args);

        Assert.Null(ServerBootstrap.ServeCommand(null, null));
        Assert.Null(ServerBootstrap.ServeCommand(dotnet, null));
    }

    // ---------------------------------------------------------------- server start

    [Fact]
    public async Task Ensure_does_not_launch_when_the_server_answers()
    {
        var launched = 0;
        var result = await ServerBootstrap.EnsureAsync(_ => Task.FromResult(true), _ => { launched++; return Task.FromResult(true); },
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10), CancellationToken.None);
        Assert.Equal(ServerStartResult.AlreadyRunning, result);
        Assert.Equal(0, launched);
    }

    [Fact]
    public async Task Ensure_launches_once_and_waits_for_health()
    {
        var launched = 0;
        var checks = 0;
        var result = await ServerBootstrap.EnsureAsync(
            _ => Task.FromResult(++checks >= 4),
            _ => { launched++; return Task.FromResult(true); },
            TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(5), CancellationToken.None);
        Assert.Equal(ServerStartResult.Started, result);
        Assert.Equal(1, launched);
    }

    [Fact]
    public async Task Ensure_reports_launch_failure_and_timeout()
    {
        Assert.Equal(ServerStartResult.LaunchFailed, await ServerBootstrap.EnsureAsync(
            _ => Task.FromResult(false), _ => Task.FromResult(false),
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(5), CancellationToken.None));
        Assert.Equal(ServerStartResult.TimedOut, await ServerBootstrap.EnsureAsync(
            _ => Task.FromResult(false), _ => Task.FromResult(true),
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5), CancellationToken.None));
    }

    // ---------------------------------------------------------------- status client

    [Fact]
    public async Task Status_client_reads_the_server_job_list()
    {
        const string body = """
            [{"id":"019a","status":"planned","repoPath":"C:/r","prompt":"do it","estimatedCostUsd":0.1,"durationMs":5,
              "createdAt":"2026-12-10T10:00:00+00:00","isTerminal":false,"skipPlan":false,"continuesFrom":"0199",
              "decision":{"kind":"x"},"merged":false}]
            """;
        using var handler = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/health" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") },
            "/jobs" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new StatusClient(new Uri("http://127.0.0.1:5317/"), handler);

        Assert.True(await client.IsHealthyAsync(CancellationToken.None));
        var jobs = await client.TryListJobsAsync(50, CancellationToken.None);
        var job = Assert.Single(jobs!);
        Assert.Equal("planned", job.Status);
        Assert.Equal("0199", job.ContinuesFrom);
        Assert.Equal(JobAttention.NeedsYou, DesktopMonitor.Classify(job));
        Assert.Equal("/jobs?limit=50", handler.LastPathAndQuery);
    }

    [Fact]
    public async Task Status_client_returns_null_when_the_server_is_down()
    {
        using var handler = new StubHandler(_ => throw new HttpRequestException("refused"));
        using var client = new StatusClient(new Uri("http://127.0.0.1:5317/"), handler);
        Assert.False(await client.IsHealthyAsync(CancellationToken.None));
        Assert.Null(await client.TryListJobsAsync(50, CancellationToken.None));
    }

    [Theory]
    [InlineData("""{"status":"ok","configPendingRestart":true}""", true)]
    [InlineData("""{"status":"ok","configPendingRestart":false}""", false)]
    [InlineData("""{"status":"ok"}""", false)]
    [InlineData("not json", false)]
    public async Task Status_client_reads_whether_a_config_edit_waits_for_a_restart(string health, bool expected)
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(health) });
        using var client = new StatusClient(new Uri("http://127.0.0.1:5317/"), handler);
        Assert.Equal(expected, await client.IsConfigRestartPendingAsync(CancellationToken.None));
        Assert.Equal("/health", handler.LastPathAndQuery);
    }

    [Fact]
    public async Task Status_client_reads_the_server_version_and_the_available_update()
    {
        using var handler = new StubHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(req.RequestUri!.AbsolutePath == "/health"
                ? """{"status":"ok","version":"0.1.0-beta.1"}"""
                : """{"current":"0.1.0-beta.1","latest":"0.1.0-beta.2","channel":"beta","available":true,"checkedAt":null}"""),
        });
        using var client = new StatusClient(new Uri("http://127.0.0.1:5317/"), handler);

        Assert.Equal("0.1.0-beta.1", await client.TryGetHealthVersionAsync(CancellationToken.None));
        Assert.Equal("0.1.0-beta.2", await client.TryGetUpdateAvailableAsync(CancellationToken.None));
        Assert.Equal("/admin/update/available", handler.LastPathAndQuery);
    }

    [Fact]
    public async Task Status_client_asks_for_a_restart_and_returns_the_reason_of_a_refusal()
    {
        var status = HttpStatusCode.OK;
        using var handler = new StubHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(status == HttpStatusCode.OK ? "{}" : """{"title":"Inválida.","detail":"config.json: x"}"""),
        });
        using var client = new StatusClient(new Uri("http://127.0.0.1:5317/"), handler);

        Assert.Null(await client.TryRestartAsync(whenIdle: true, CancellationToken.None));
        Assert.Equal("/config/apply?whenIdle=true", handler.LastPathAndQuery);

        status = HttpStatusCode.Conflict;
        Assert.Equal("Inválida. config.json: x", await client.TryRestartAsync(whenIdle: true, CancellationToken.None));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public string? LastPathAndQuery { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastPathAndQuery = request.RequestUri!.PathAndQuery;
            return Task.FromResult(respond(request));
        }
    }
}
