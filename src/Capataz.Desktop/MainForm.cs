using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Capataz.Client;
using Capataz.Client.I18n;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Capataz.Desktop;

/// <summary>
/// The window (the Web UI in WebView2), the tray icon and the global hotkey. The UI is the server's own: this form
/// starts the server when needed, polls <c>GET /jobs</c> for the tray, and drives the page through
/// <c>window.capataz</c> and small scripts; the page talks back with web messages.
/// </summary>
internal sealed class MainForm : Form
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0x4B; // 'K'
    private const uint ModNoRepeat = 0x4000;
    private const double ZoomStep = 1.1;
    private const int MaxMenuText = 70;
    private const string WebView2DownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ServerStartTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Opens the command palette (App.tsx listens for Ctrl+K on document); focuses it when already open.</summary>
    private const string PaletteScript = """
        (() => {
          const open = document.querySelector('.modal.palette');
          if (open) { document.querySelector('.palette-input')?.focus(); return 'focused'; }
          document.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', code: 'KeyK', ctrlKey: true, bubbles: true, cancelable: true }));
          return 'opened';
        })()
        """;

    /// <summary>
    /// Asks the host to hide the window on an Esc the page has no use for: not typed in a text field, with no modal,
    /// open drawer or maximized pane to close, and not prevented by the page. What is open is checked in the capture
    /// phase, before the page's handlers close it.
    /// </summary>
    private const string EscapeScript = """
        (() => {
          if (window.top !== window) return;
          const field = 'textarea, select, input:not([type=button]):not([type=checkbox]):not([type=radio]), [contenteditable]:not([contenteditable="false"])';
          window.addEventListener('keydown', (e) => {
            if (e.key !== 'Escape' || e.repeat || e.isComposing) return;
            if (e.target instanceof Element && e.target.closest(field)) return;
            if (document.querySelector('.modal-back, .modal, .pane.maximized, .side.open')) return;
            setTimeout(() => { if (!e.defaultPrevented) window.chrome?.webview?.postMessage({ type: 'hide' }); }, 0);
          }, true);
        })();
        """;

    private readonly DesktopOptions _options;
    private readonly StatusClient _client;
    private readonly DesktopMonitor _monitor = new();
    private readonly NotificationPause _pause = new(Path.Combine(Program.DataFolder, "pause.json"));
    private readonly StatusPanel _status = new();
    private readonly OfflineBanner _banner = new();
    private readonly NotifyIcon _tray = new();
    private readonly ContextMenuStrip _menu = new();
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = (int)PollInterval.TotalMilliseconds };
    private readonly EventWaitHandle _showEvent = new(false, EventResetMode.AutoReset, Program.ShowEventName);
    private readonly CancellationTokenSource _cts = new();

    private WebView2 _web;
    private DesktopTheme _theme = DesktopTheme.For(null);
    private TrayState _lastTray = DesktopMonitor.Offline();
    private bool _configPending;
    private string? _capatazExe;
    private double _zoom = 1;
    private bool _maximized;
    private bool _wasShown;
    private bool _exiting;
    private bool _allowVisible;
    private bool _hotkeyRegistered;
    private bool _started;
    private bool _polling;
    private bool _connecting;
    private bool _initializingWeb;
    private bool _webBroken;
    private bool _webReady;
    private bool _uiLoaded;
    private bool _navigating;
    private bool _toldAboutTray;
    private bool _disposed;
    private string? _pendingJob;
    private bool _pendingNewTask;
    private bool _pendingFocusNeeds;
    private const string UpdateBalloon = "\0update";
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromMinutes(10);
    private bool _versionMismatch;
    private DateTime _lastUpdateCheck = DateTime.MinValue;
    private string? _announcedUpdate;
    private string? _balloonJobId;
    private RegisteredWaitHandle? _showWait;

    private static string WindowFile => Path.Combine(Program.DataFolder, "window.json");

    /// <summary>The server's log: logs\server.log beside the desktop folder, in %LOCALAPPDATA%\Capataz.</summary>
    private static string ServerLog => Path.Combine(Path.GetDirectoryName(Program.DataFolder)!, "logs", "server.log");

    private bool DevToolsAllowed => _options.DevTools || Debugger.IsAttached;

    public MainForm(DesktopOptions options)
    {
        _options = options;
        _client = new StatusClient(options.BaseUri);
        _capatazExe = options.CapatazExe;
        _pendingJob = options.JobId;
        _pendingNewTask = options.NewTask;
        _pendingFocusNeeds = options.FocusNeeds;
        _allowVisible = !options.StartInTray;

        Text = "Capataz";
        Icon = TrayIcons.Window(_theme);
        Size = new Size(1280, 860);
        MinimumSize = new Size(WindowPlacement.MinWidth, WindowPlacement.MinHeight);
        StartPosition = FormStartPosition.CenterScreen;
        RestorePlacement();

        // The status panel covers the WebView until the UI has loaded; the banner takes a strip above it.
        _web = CreateWebView();
        Controls.Add(_web);
        Controls.Add(_banner);
        Controls.Add(_status);
        Controls.SetChildIndex(_banner, Controls.Count - 1);
        _status.BringToFront();
        _status.ShowProgress(Texts.T("desktop.mainform.connecting"));
        _status.RetryClicked += async (_, _) => await RetryAsync();
        _status.OpenLogClicked += (_, _) => OpenLog();
        _status.ChooseExeClicked += async (_, _) => await ChooseExeAsync();
        _status.OpenBrowserClicked += (_, _) => OpenExternal(_options.BaseUri.ToString());
        _banner.RestartClicked += async (_, _) =>
        {
            if (_versionMismatch) await RequestConfigRestartAsync();
            else await RestartServerAsync();
        };
        ApplyTheme(_theme);

        BuildMenu();
        _menu.Opening += (_, e) =>
        {
            BuildMenu();
            e.Cancel = false; // an empty menu starts cancelled
        };
        _tray.ContextMenuStrip = _menu;
        _tray.Icon = TrayIcons.For(TrayStatus.Offline, 0, _theme);
        _tray.Text = "Capataz";
        _tray.Visible = true;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowWindow(_monitor.Current().FocusJobId);
        };
        _tray.BalloonTipClicked += async (_, _) =>
        {
            if (_balloonJobId == UpdateBalloon) await RequestUpdateAsync();
            else ShowWindow(_balloonJobId);
        };

        _poll.Tick += async (_, _) => await PollAsync();
        Activated += (_, _) =>
        {
            _monitor.MarkSeen();
            ApplyTray(_monitor.Current());
        };

        // A second instance wakes this one (Program.cs).
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) =>
        {
            if (IsHandleCreated) BeginInvoke(OnActivationRequest);
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    // ------------------------------------------------------------------ startup

    /// <summary>With --tray the first Show keeps the window hidden; the tray icon is the way in.</summary>
    protected override void SetVisibleCore(bool value)
    {
        if (!_allowVisible)
        {
            value = false;
            if (!IsHandleCreated) CreateHandle();
        }
        base.SetVisibleCore(value);
    }

    protected override async void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DesktopTheme.ApplyTitleBar(Handle, _theme);
        RegisterHotkey();
        await StartAsync();
    }

    private async Task StartAsync()
    {
        if (_started) return;
        _started = true;
        if (Environment.ProcessPath is { } exe) JumpList.Install(exe);
        try
        {
            await ConnectAsync();
            await InitWebViewAsync();
            if (_disposed) return;
            _poll.Start();
            await PollAsync();
        }
        catch (OperationCanceledException) when (_exiting || _disposed)
        {
        }
    }

    private string? FindExe() => DesktopOptions.FindCapatazExe(_capatazExe, AppContext.BaseDirectory, File.Exists);

    private Task<ServerStartResult> EnsureServerAsync(string? exe) =>
        ServerBootstrap.EnsureAsync(
            _client.IsHealthyAsync,
            _ => Task.FromResult(exe is not null && ServerBootstrap.StartDetached(exe, ["serve"])),
            ServerStartTimeout,
            TimeSpan.FromMilliseconds(500),
            _cts.Token);

    /// <summary>The text for a start that did not work; null when the server is up.</summary>
    private string? StartFailure(ServerStartResult result, string? exe) => result switch
    {
        ServerStartResult.LaunchFailed when exe is null =>
            Texts.T("desktop.mainform.noExe", ("url", _options.BaseUri)),
        ServerStartResult.LaunchFailed => Texts.T("desktop.mainform.launchFailed", ("exe", exe)),
        ServerStartResult.TimedOut => Texts.T("desktop.mainform.startTimedOut"),
        _ => null,
    };

    /// <summary>Makes sure the server answers, starting it when needed, and shows the outcome on the status panel.</summary>
    private async Task ConnectAsync()
    {
        if (_connecting) return;
        _connecting = true;
        try
        {
            var exe = FindExe();
            _status.ShowProgress(exe is null ? Texts.T("desktop.mainform.connecting") : Texts.T("desktop.mainform.connectingStarting"));
            var result = await EnsureServerAsync(exe);
            if (!_disposed && StartFailure(result, exe) is { } failure)
                _status.ShowError(failure + "\n" + Texts.T("desktop.mainform.retrying"));
        }
        finally
        {
            _connecting = false;
        }
    }

    /// <summary>The retry button: starts the server if needed, rebuilds a broken WebView and loads the UI.</summary>
    private async Task RetryAsync()
    {
        if (_connecting || _initializingWeb || _exiting) return;
        try
        {
            if (_webBroken) RecreateWebView();
            await ConnectAsync();
            if (!_webReady) await InitWebViewAsync();
            if (!_disposed) await PollAsync();
        }
        catch (OperationCanceledException) when (_exiting || _disposed)
        {
        }
    }

    /// <summary>
    /// The tray menu action: the server publishes its checkout and restarts itself, quitting this app when it is
    /// ready (the updater opens it again in the tray). With jobs running the server schedules it for when they end.
    /// </summary>
    private async Task RequestUpdateAsync()
    {
        if (_exiting) return;
        if (_lastTray.Status == TrayStatus.Offline)
        {
            _balloonJobId = null;
            _tray.ShowBalloonTip(5_000, "Capataz", Texts.T("desktop.mainform.updateOffline"), ToolTipIcon.Warning);
            return;
        }

        var error = await _client.TryUpdateAsync(whenIdle: true, _cts.Token);
        if (_disposed) return;
        _balloonJobId = null;
        if (error is not null)
        {
            _tray.ShowBalloonTip(8_000, "Capataz", Texts.T("desktop.mainform.updateFailed", ("error", error)), ToolTipIcon.Error);
            return;
        }
        _tray.ShowBalloonTip(6_000, "Capataz", Texts.T("desktop.mainform.updateRequested"), ToolTipIcon.Info);
    }

    /// <summary>The tray menu action shown while a config edit waits: the server restarts once no job runs.</summary>
    private async Task RequestConfigRestartAsync()
    {
        if (_exiting) return;
        var error = await _client.TryRestartAsync(whenIdle: true, _cts.Token);
        if (_disposed) return;
        _balloonJobId = null;
        if (error is not null)
            _tray.ShowBalloonTip(8_000, "Capataz", Texts.T("desktop.mainform.restartFailed", ("error", error)), ToolTipIcon.Error);
        else
            _tray.ShowBalloonTip(6_000, "Capataz", Texts.T("desktop.mainform.restartRequested"), ToolTipIcon.Info);
    }

    private async Task RestartServerAsync()
    {
        if (_banner.Busy || _exiting) return;
        _banner.Busy = true;
        try
        {
            var exe = FindExe();
            var result = await EnsureServerAsync(exe);
            if (_disposed) return;
            if (StartFailure(result, exe) is { } failure)
                MessageBox.Show(this, failure, "Capataz", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else
                await PollAsync();
        }
        catch (OperationCanceledException) when (_exiting || _disposed)
        {
        }
        finally
        {
            if (!_disposed) _banner.Busy = false;
        }
    }

    private async Task ChooseExeAsync()
    {
        using var dialog = new OpenFileDialog
        {
            Title = Texts.T("desktop.mainform.chooseExeTitle"),
            Filter = $"capataz.exe|capataz.exe|{Texts.T("desktop.mainform.executables")} (*.exe)|*.exe",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _capatazExe = dialog.FileName; // used for every start and restart from now on
        await RetryAsync();
    }

    private void OpenLog()
    {
        if (!File.Exists(ServerLog))
        {
            MessageBox.Show(this, Texts.T("desktop.mainform.noLog", ("path", ServerLog)), "Capataz", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(ServerLog) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No program associated with .log files.
            try { Process.Start("notepad.exe", $"\"{ServerLog}\"").Dispose(); }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    // ------------------------------------------------------------------ WebView

    private WebView2 CreateWebView()
    {
        // The background is set before any navigation, so there is no white flash.
        var web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = _theme.Background };
        web.KeyDown += (_, e) =>
        {
            if (!HandleShortcut(e.KeyData)) return;
            e.Handled = true;
            e.SuppressKeyPress = true;
        };
        web.ZoomFactorChanged += (_, _) =>
        {
            if (_uiLoaded) _zoom = web.ZoomFactor;
        };
        return web;
    }

    private void RecreateWebView()
    {
        var old = _web;
        _webBroken = false;
        _webReady = false;
        _uiLoaded = false;
        _navigating = false;
        _web = CreateWebView();
        Controls.Add(_web);
        Controls.SetChildIndex(_web, 0);
        _status.BringToFront();
        Controls.Remove(old);
        old.Dispose();
    }

    private async Task InitWebViewAsync()
    {
        if (_initializingWeb || _webReady || _disposed) return;
        _initializingWeb = true;
        try
        {
            var web = _web;
            var userData = Path.Combine(Program.DataFolder, "webview2");
            Directory.CreateDirectory(userData);
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await web.EnsureCoreWebView2Async(env);
            if (_disposed) return;

            var core = web.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = DevToolsAllowed;
            // Only the Capataz UI lives in this window: other links open in the default browser.
            core.NavigationStarting += (_, e) =>
            {
                if (IsOwnUrl(e.Uri)) return;
                e.Cancel = true;
                OpenExternal(e.Uri);
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                OpenExternal(e.Uri);
            };
            core.DocumentTitleChanged += (_, _) => Text = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "Capataz" : core.DocumentTitle;
            core.NavigationCompleted += (_, e) => OnNavigationCompleted(e);
            core.WebMessageReceived += (_, e) => OnWebMessage(e);
            core.ProcessFailed += (_, e) => OnProcessFailed(e);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(EscapeScript);
            _webReady = true;
            if (await _client.IsHealthyAsync(_cts.Token)) Navigate();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            _webBroken = true;
            _status.ShowError(Texts.T("desktop.mainform.webviewMissing", ("url", WebView2DownloadUrl)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_disposed)
        {
            _webBroken = true;
            _webReady = false;
            _status.ShowError(Texts.T("desktop.mainform.webviewFailed", ("error", ex.Message)));
        }
        finally
        {
            _initializingWeb = false;
        }
    }

    private void OnNavigationCompleted(CoreWebView2NavigationCompletedEventArgs e)
    {
        // A link sent to the browser ends here as a cancelled navigation: the page did not change.
        if (!e.IsSuccess && e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
        var ours = _navigating;
        _navigating = false;
        if (!e.IsSuccess)
        {
            if (!ours) return;
            _uiLoaded = false;
            _banner.Visible = false;
            _status.ShowError(Texts.T("desktop.mainform.loadFailed"));
            _status.Visible = true;
            return;
        }
        if (_uiLoaded) return;
        _web.ZoomFactor = _zoom;
        _uiLoaded = true;
        _status.Visible = false;
        RunPending();
    }

    private void OnProcessFailed(CoreWebView2ProcessFailedEventArgs e)
    {
        // The other kinds (GPU, utility, frame) are restarted by WebView2 itself.
        if (e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive))
            return;
        _webBroken = true;
        _webReady = false; // the poll does not navigate a broken control
        _uiLoaded = false;
        _navigating = false;
        _banner.Visible = false;
        _status.ShowError(Texts.T("desktop.mainform.uiStopped"));
        _status.Visible = true;
        _status.BringToFront();
    }

    private void OnWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsOwnOrigin(e.Source)) return;
        string? type;
        DesktopTheme? theme = null;
        try
        {
            using var json = JsonDocument.Parse(e.WebMessageAsJson);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            type = ReadString(root, "type");
            if (type == "theme") theme = DesktopTheme.FromMessage(root);
        }
        catch (JsonException)
        {
            return;
        }

        switch (type)
        {
            case "theme":
                ApplyTheme(theme!);
                break;
            case "hide":
                BeginInvoke(HideToTray);
                break;
            case "drop":
                var folder = e.AdditionalObjects?.OfType<CoreWebView2File>().Select(f => f.Path).FirstOrDefault(Directory.Exists);
                if (folder is not null) RunScript($"window.capataz?.openFolder({JsonSerializer.Serialize(folder)})");
                break;
        }

        static string? ReadString(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    private void ApplyTheme(DesktopTheme theme)
    {
        _theme = theme;
        BackColor = theme.Background;
        _status.ApplyTheme(theme);
        _banner.ApplyTheme(theme);
        if (!_webBroken) _web.DefaultBackgroundColor = theme.Background;
        if (IsHandleCreated) DesktopTheme.ApplyTitleBar(Handle, theme);

        // The icons follow the theme's icon colors.
        Icon = TrayIcons.Window(theme);
        _tray.Icon = TrayIcons.For(_lastTray.Status, _lastTray.NeedsYou, theme);
    }

    private bool IsOwnOrigin(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u)
        && string.Equals(u.GetLeftPart(UriPartial.Authority), _options.BaseUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    private bool IsOwnUrl(string uri) => uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) || IsOwnOrigin(uri);

    private static void OpenExternal(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "mailto")) return;
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void Navigate()
    {
        if (_web.CoreWebView2 is null) return;
        _navigating = true;
        _web.CoreWebView2.Navigate(DesktopOptions.UiUrl(_options.BaseUri, null));
    }

    private async void RunScript(string script)
    {
        if (!_uiLoaded || _web.CoreWebView2 is null) return;
        try
        {
            await _web.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or ObjectDisposedException)
        {
            // The WebView failed or was replaced while the script was on its way.
            Debug.WriteLine($"Script not run: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ page actions

    /// <summary>What was asked before the UI had loaded.</summary>
    private void RunPending()
    {
        if (_pendingNewTask)
        {
            _pendingNewTask = false;
            NewTask();
        }
        if (_pendingJob is { } job)
        {
            _pendingJob = null;
            OpenJob(job);
        }
    }

    /// <summary>Opens a job's thread in the running page; waits for the UI when it has not loaded yet.</summary>
    private void OpenJob(string jobId)
    {
        if (!_uiLoaded)
        {
            _pendingJob = jobId;
            return;
        }
        RunScript($"window.capataz?.openJob({JsonSerializer.Serialize(jobId)})");
    }

    private void NewTask()
    {
        if (!_uiLoaded)
        {
            _pendingNewTask = true;
            return;
        }
        _web.Focus();
        RunScript("window.capataz?.newTask()");
    }

    private void FocusNeeds(TrayState state)
    {
        if (state.Items.FirstOrDefault(i => i.Attention == JobAttention.NeedsYou) is { } item)
            OpenJob(item.JobId);
    }

    private void ShowPalette()
    {
        ShowWindow(null);
        if (!_uiLoaded) return;
        _web.Focus();
        RunScript(PaletteScript);
    }

    // ------------------------------------------------------------------ polling and tray

    private async Task PollAsync()
    {
        if (_polling || _exiting || _disposed) return;
        _polling = true;
        try
        {
            var jobs = await _client.TryListJobsAsync(50, _cts.Token);
            if (_disposed) return;
            if (jobs is null)
            {
                _configPending = false;
                _versionMismatch = false;
                _banner.SetMessage(null);
                ApplyTray(DesktopMonitor.Offline());
                // Before the UI loads, the status panel already says what is wrong.
                _banner.Visible = _uiLoaded;
                return;
            }
            await CheckVersionsAsync();
            if (_disposed) return;

            // The server came up after us (or came back): load the UI now.
            if (_webReady && !_uiLoaded && !_navigating)
                Navigate();

            var update = _monitor.Update(jobs);
            ApplyTray(update.Tray);
            Notify(update.Notifications);
            _configPending = await _client.IsConfigRestartPendingAsync(_cts.Token);
            if (_disposed) return;
            if (_pendingFocusNeeds)
            {
                _pendingFocusNeeds = false;
                FocusNeeds(update.Tray);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _polling = false;
        }
    }

    private static string AppVersion()
    {
        var v = typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
            ?? typeof(MainForm).Assembly.GetName().Version?.ToString() ?? "";
        var plus = v.IndexOf('+');
        return plus >= 0 ? v[..plus] : v;
    }

    /// <summary>
    /// Server up: shows the strip when the server runs another version than this app, and announces (once per
    /// version) that a newer release exists. Hides the strip otherwise.
    /// </summary>
    private async Task CheckVersionsAsync()
    {
        var server = await _client.TryGetHealthVersionAsync(_cts.Token);
        if (_disposed) return;
        var app = AppVersion();
        var mismatch = server is not null && app.Length > 0 && !string.Equals(server, app, StringComparison.OrdinalIgnoreCase);
        _banner.SetMessage(mismatch ? Texts.T("desktop.mainform.versionMismatch", ("server", server), ("app", app)) : null);
        _banner.Visible = mismatch && _uiLoaded;
        _versionMismatch = mismatch;

        if (DateTime.UtcNow - _lastUpdateCheck < UpdateCheckInterval) return;
        _lastUpdateCheck = DateTime.UtcNow;
        var latest = await _client.TryGetUpdateAvailableAsync(_cts.Token);
        if (_disposed || latest is null || latest == _announcedUpdate) return;
        _announcedUpdate = latest;
        _balloonJobId = UpdateBalloon;
        _tray.ShowBalloonTip(10_000, "Capataz", Texts.T("desktop.mainform.updateAvailable", ("version", latest)), ToolTipIcon.Info);
    }

    private void ApplyTray(TrayState state)
    {
        _lastTray = state;
        _tray.Icon = TrayIcons.For(state.Status, state.NeedsYou, _theme);
        _tray.Text = state.Tooltip;
        if (IsHandleCreated) TaskbarProgress.Apply(Handle, state.Status);
    }

    private void BuildMenu()
    {
        var old = _menu.Items.Cast<ToolStripItem>().ToList();
        _menu.Items.Clear();
        foreach (var item in old) item.Dispose();

        var state = _lastTray;
        if (state.NeedsYou > 0)
        {
            AddHeader("● " + Texts.Plural("desktop.tray.needs", state.NeedsYou));
            foreach (var job in state.Items.Where(i => i.Attention == JobAttention.NeedsYou))
            {
                var id = job.JobId;
                _menu.Items.Add("    " + MenuText(job.Label), null, (_, _) => ShowWindow(id));
            }
        }
        if (state.Running > 0) AddHeader("● " + Texts.Plural("desktop.tray.running", state.Running));
        if (state.Status == TrayStatus.Offline) AddHeader(Texts.T("desktop.tray.serverDown"));
        if (_configPending) AddHeader(Texts.T("desktop.menu.configPending"));
        if (_menu.Items.Count > 0) _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add(Texts.T("desktop.menu.open"), null, (_, _) => ShowWindow(null));
        _menu.Items.Add(_options.Hotkey is { } h ? Texts.T("desktop.menu.paletteHotkey", ("hotkey", h.Display)) : Texts.T("desktop.menu.palette"), null, (_, _) => ShowPalette());
        _menu.Items.Add(Texts.T("desktop.menu.newTask"), null, (_, _) =>
        {
            ShowWindow(null);
            NewTask();
        });
        _menu.Items.Add(new ToolStripSeparator());

        var until = _pause.Until?.ToLocalTime();
        var pause = new ToolStripMenuItem(until is { } u ? Texts.T("desktop.menu.pausedUntil", ("time", u.ToString("HH:mm"))) : Texts.T("desktop.menu.pause"));
        pause.DropDownItems.Add(Texts.T("desktop.menu.pauseHour"), null, (_, _) => _pause.PauseFor(TimeSpan.FromHours(1)));
        pause.DropDownItems.Add(Texts.T("desktop.menu.pauseTomorrow"), null, (_, _) => _pause.PauseUntilTomorrow());
        var resume = pause.DropDownItems.Add(Texts.T("desktop.menu.resume"), null, (_, _) => _pause.Resume());
        resume.Enabled = until is not null;
        _menu.Items.Add(pause);

        var startup = new ToolStripMenuItem(Texts.T("desktop.menu.startWithWindows")) { Checked = StartupRegistration.IsEnabled() };
        startup.Click += (_, _) => StartupRegistration.Set(!StartupRegistration.IsEnabled());
        _menu.Items.Add(startup);
        _menu.Items.Add(new ToolStripSeparator());
        if (_configPending)
            _menu.Items.Add(Texts.T("desktop.menu.restartApply"), null, async (_, _) => await RequestConfigRestartAsync());
        var update = new ToolStripMenuItem(Texts.T("desktop.menu.update")) { Enabled = state.Status != TrayStatus.Offline };
        update.Click += async (_, _) => await RequestUpdateAsync();
        _menu.Items.Add(update);
        _menu.Items.Add(Texts.T("desktop.menu.quit"), null, (_, _) => ExitApp());

        void AddHeader(string text) => _menu.Items.Add(new ToolStripMenuItem(text) { Enabled = false });
    }

    /// <summary>Clipped for a menu, with "&amp;" escaped so it is not read as a mnemonic.</summary>
    private static string MenuText(string text) =>
        (text.Length <= MaxMenuText ? text : text[..(MaxMenuText - 1)] + "…").Replace("&", "&&");

    private void Notify(IReadOnlyList<DesktopNotification> notifications)
    {
        // Looking at the window already: the UI shows it.
        if (Visible && WindowState != FormWindowState.Minimized && ActiveForm == this) return;
        if (NotificationGrouping.Group(_pause.Filter(notifications)) is not { } balloon) return;

        _balloonJobId = balloon.JobId;
        var icon = balloon.Kind switch
        {
            NotificationKind.Failed => ToolTipIcon.Error,
            NotificationKind.NeedsYou => ToolTipIcon.Warning,
            _ => ToolTipIcon.Info,
        };
        _tray.ShowBalloonTip(10_000, balloon.Title, balloon.Text, icon);
    }

    // ------------------------------------------------------------------ window, shortcuts and hotkey

    private void OnActivationRequest()
    {
        string? request = null;
        try
        {
            if (File.Exists(Program.ActivationFile))
            {
                request = File.ReadAllText(Program.ActivationFile).Trim();
                File.Delete(Program.ActivationFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        switch (request)
        {
            case Program.QuitMarker:
                ExitApp();
                break;
            case Program.NewTaskMarker:
                ShowWindow(null);
                NewTask();
                break;
            case Program.FocusNeedsMarker:
                ShowWindow(null);
                // Without a snapshot of the server yet, the next successful poll does it.
                if (_lastTray.Status == TrayStatus.Offline) _pendingFocusNeeds = true;
                else FocusNeeds(_lastTray);
                break;
            default:
                ShowWindow(string.IsNullOrEmpty(request) ? null : request);
                break;
        }
    }

    private void ShowWindow(string? jobId)
    {
        _allowVisible = true;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = _maximized ? FormWindowState.Maximized : FormWindowState.Normal;
        Activate();
        BringToFront();
        if (jobId is not null) OpenJob(jobId);
        _web.Focus();
    }

    private void HideToTray()
    {
        SavePlacement();
        Hide();
        if (_toldAboutTray) return;
        _toldAboutTray = true;
        _balloonJobId = null;
        _tray.ShowBalloonTip(4_000, "Capataz", Texts.T("desktop.mainform.hiddenToTray"), ToolTipIcon.Info);
    }

    /// <summary>The host's shortcuts, from the WebView or from the form. True when the key was used.</summary>
    private bool HandleShortcut(Keys keys)
    {
        switch (keys)
        {
            case Keys.Control | Keys.Oemplus:
            case Keys.Control | Keys.Shift | Keys.Oemplus:
            case Keys.Control | Keys.Add:
                SetZoom(_zoom * ZoomStep);
                return true;
            case Keys.Control | Keys.OemMinus:
            case Keys.Control | Keys.Subtract:
                SetZoom(_zoom / ZoomStep);
                return true;
            case Keys.Control | Keys.D0:
            case Keys.Control | Keys.NumPad0:
                SetZoom(1);
                return true;
            case Keys.F5:
                BeginInvoke(ReloadUi);
                return true;
            case Keys.Control | Keys.W:
                BeginInvoke(HideToTray);
                return true;
            case Keys.F12:
                if (DevToolsAllowed) BeginInvoke(() => _web.CoreWebView2?.OpenDevToolsWindow());
                return true;
            default:
                return false;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // With the page loaded, Esc is the page's (EscapeScript asks to hide); on the status panel it hides at once.
        if (keyData == Keys.Escape && _status.Visible)
        {
            HideToTray();
            return true;
        }
        return HandleShortcut(keyData) || base.ProcessCmdKey(ref msg, keyData);
    }

    private void SetZoom(double zoom)
    {
        if (!_uiLoaded) return;
        _zoom = Math.Clamp(zoom, WindowPlacement.MinZoom, WindowPlacement.MaxZoom);
        _web.ZoomFactor = _zoom;
    }

    private async void ReloadUi()
    {
        if (_uiLoaded && _web.CoreWebView2 is { } core)
        {
            // Loaded again only when the navigation completes, so what is asked meanwhile waits for it.
            _uiLoaded = false;
            _navigating = true;
            core.Reload();
        }
        else if (!_navigating)
        {
            await RetryAsync();
        }
    }

    private void RestorePlacement()
    {
        if (WindowPlacement.Load(WindowFile) is not { } saved) return;
        var screens = Screen.AllScreens
            .OrderByDescending(s => s.Primary)
            .Select(s => new ScreenArea(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height))
            .ToList();
        var placement = saved.Fit(screens);
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(placement.X, placement.Y, placement.Width, placement.Height);
        _zoom = placement.Zoom;
        _maximized = placement.Maximized;
        if (_maximized) WindowState = FormWindowState.Maximized;
    }

    private void SavePlacement()
    {
        // A window never shown (--tray) has nothing new to remember.
        if (!_wasShown) return;
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        try
        {
            new WindowPlacement(bounds.X, bounds.Y, bounds.Width, bounds.Height, _maximized, _zoom).Save(WindowFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) _wasShown = true;
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        // Kept while minimized, so restoring (and the saved placement) goes back to it.
        if (Visible && WindowState != FormWindowState.Minimized)
            _maximized = WindowState == FormWindowState.Maximized;
    }

    private void RegisterHotkey()
    {
        if (_options.Hotkey is not { } h) return;
        _hotkeyRegistered = RegisterHotKey(Handle, HotkeyId, h.Modifiers | ModNoRepeat, h.VirtualKey);
        if (!_hotkeyRegistered)
        {
            _balloonJobId = null;
            _tray.ShowBalloonTip(5_000, "Capataz", Texts.T("desktop.mainform.hotkeyTaken", ("hotkey", h.Display)), ToolTipIcon.Warning);
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && m.WParam == HotkeyId)
        {
            ShowPalette();
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // The close button sends the window to the tray; Quit in the tray menu quits.
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        SavePlacement();
        base.OnFormClosing(e);
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_hotkeyRegistered) UnregisterHotKey(Handle, HotkeyId);
        _hotkeyRegistered = false;
        base.OnHandleDestroyed(e);
    }

    protected override void Dispose(bool disposing)
    {
        // Close() disposes the main form and Program's "using" disposes it again.
        if (disposing && !_disposed)
        {
            _disposed = true;
            _cts.Cancel();
            _poll.Dispose();
            _showWait?.Unregister(null);
            _showEvent.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _menu.Dispose();
            _client.Dispose();
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
