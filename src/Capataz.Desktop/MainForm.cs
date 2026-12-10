using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Capataz.Client;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Capataz.Desktop;

/// <summary>
/// The window (the Web UI in WebView2), the tray icon and the global hotkey. The UI is the server's own: this form
/// only starts the server when needed, polls <c>GET /jobs</c> for the tray, and drives the page with small scripts.
/// </summary>
internal sealed class MainForm : Form
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0x4B; // 'K'
    private const uint ModNoRepeat = 0x4000;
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

    private readonly DesktopOptions _options;
    private readonly StatusClient _client;
    private readonly DesktopMonitor _monitor = new();
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 11f) };
    private readonly NotifyIcon _tray = new();
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = (int)PollInterval.TotalMilliseconds };
    private readonly EventWaitHandle _showEvent = new(false, EventResetMode.AutoReset, Program.ShowEventName);
    private readonly CancellationTokenSource _cts = new();

    private bool _exiting;
    private bool _allowVisible;
    private bool _hotkeyRegistered;
    private bool _polling;
    private bool _webReady;
    private bool _uiLoaded;
    private bool _navigating;
    private bool _toldAboutTray;
    private bool _disposed;
    private string? _pendingJob;
    private string? _balloonJobId;
    private RegisteredWaitHandle? _showWait;

    public MainForm(DesktopOptions options)
    {
        _options = options;
        _client = new StatusClient(options.BaseUri);
        _pendingJob = options.JobId;
        _allowVisible = !options.StartInTray;

        Text = "Capataz";
        Icon = TrayIcons.For(TrayStatus.Idle);
        Size = new Size(1280, 860);
        MinimumSize = new Size(640, 420);
        StartPosition = FormStartPosition.CenterScreen;
        _status.Text = "Conectando ao servidor do Capataz…";
        // The status text covers the WebView until the UI has loaded.
        Controls.Add(_web);
        Controls.Add(_status);
        _status.BringToFront();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir Capataz", null, (_, _) => ShowWindow(null));
        menu.Items.Add(PaletteMenuText(), null, (_, _) => ShowPalette());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        _tray.Icon = TrayIcons.For(TrayStatus.Offline);
        _tray.Text = "Capataz";
        _tray.Visible = true;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowWindow(_monitor.Current().FocusJobId);
        };
        _tray.BalloonTipClicked += (_, _) => ShowWindow(_balloonJobId);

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

    private string PaletteMenuText() =>
        _options.Hotkey is { } h ? $"Paleta de comandos ({h.Display})" : "Paleta de comandos";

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
        RegisterHotkey();
        await StartAsync();
    }

    private bool _started;

    private async Task StartAsync()
    {
        if (_started) return;
        _started = true;
        var ct = _cts.Token;
        try
        {
            var exe = DesktopOptions.FindCapatazExe(_options.CapatazExe, AppContext.BaseDirectory, File.Exists);
            var result = await ServerBootstrap.EnsureAsync(
                _client.IsHealthyAsync,
                _ =>
                {
                    if (exe is null) return Task.FromResult(false);
                    BeginInvoke(() => _status.Text = "Iniciando o servidor do Capataz…");
                    return Task.FromResult(ServerBootstrap.StartDetached(exe, ["serve"]));
                },
                ServerStartTimeout,
                TimeSpan.FromMilliseconds(500),
                ct);

            if (result is ServerStartResult.LaunchFailed)
            {
                _status.Text = exe is null
                    ? $"O servidor não responde em {_options.BaseUri} e capataz.exe não foi encontrado ao lado de {Path.GetFileName(Environment.ProcessPath)}.\nRode 'capataz serve' (ou passe --capataz <caminho>). Tentando de novo a cada 3 s…"
                    : $"Não foi possível iniciar {exe}. Rode 'capataz serve'. Tentando de novo a cada 3 s…";
            }
            else if (result is ServerStartResult.TimedOut)
            {
                _status.Text = "O servidor não ficou pronto a tempo. Veja o server.log em %LOCALAPPDATA%\\Capataz\\logs. Tentando de novo a cada 3 s…";
            }

            await InitWebViewAsync();
            _poll.Start();
            await PollAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task InitWebViewAsync()
    {
        try
        {
            var userData = Path.Combine(Program.DataFolder, "webview2");
            Directory.CreateDirectory(userData);
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            _status.Text = "O WebView2 Runtime não está instalado. Instale em https://go.microsoft.com/fwlink/p/?LinkId=2124703 ou abra " + _options.BaseUri + " no navegador.";
            return;
        }

        var core = _web.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = Debugger.IsAttached;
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
        core.NavigationCompleted += (_, e) =>
        {
            _navigating = false;
            if (!e.IsSuccess || _uiLoaded) return;
            _uiLoaded = true;
            _status.Visible = false;
            if (_pendingJob is { } job) OpenJob(job);
        };
        _webReady = true;
        if (await _client.IsHealthyAsync(_cts.Token)) Navigate(_pendingJob);
    }

    private bool IsOwnUrl(string uri) =>
        uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
        || (Uri.TryCreate(uri, UriKind.Absolute, out var u)
            && string.Equals(u.GetLeftPart(UriPartial.Authority), _options.BaseUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase));

    private static void OpenExternal(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "mailto")) return;
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void Navigate(string? jobId)
    {
        if (_web.CoreWebView2 is null) return;
        _pendingJob = null;
        _navigating = true;
        _web.CoreWebView2.Navigate(DesktopOptions.UiUrl(_options.BaseUri, jobId));
    }

    // ------------------------------------------------------------------ polling and tray

    private async Task PollAsync()
    {
        if (_polling || _exiting) return;
        _polling = true;
        try
        {
            var jobs = await _client.TryListJobsAsync(50, _cts.Token);
            if (jobs is null)
            {
                ApplyTray(DesktopMonitor.Offline());
                return;
            }

            // The server came up after us (or came back): load the UI now.
            if (_webReady && !_uiLoaded && !_navigating)
                Navigate(_pendingJob);

            var update = _monitor.Update(jobs);
            ApplyTray(update.Tray);
            Notify(update.Notifications);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _polling = false;
        }
    }

    private void ApplyTray(TrayState state)
    {
        _tray.Icon = TrayIcons.For(state.Status);
        _tray.Text = state.Tooltip;
    }

    private void Notify(IReadOnlyList<DesktopNotification> notifications)
    {
        if (notifications.Count == 0) return;
        // Looking at the window already: the UI shows it.
        if (Visible && WindowState != FormWindowState.Minimized && ActiveForm == this) return;

        // NeedsYou first, then failures, then the rest; one balloon at a time (Windows shows only the last).
        var first = notifications.OrderByDescending(n => n.Kind == NotificationKind.NeedsYou).ThenByDescending(n => n.Kind == NotificationKind.Failed).First();
        var title = notifications.Count == 1 ? first.Title : $"{first.Title} (+{notifications.Count - 1})";
        _balloonJobId = first.JobId;
        var icon = first.Kind switch
        {
            NotificationKind.Failed => ToolTipIcon.Error,
            NotificationKind.NeedsYou => ToolTipIcon.Warning,
            _ => ToolTipIcon.Info,
        };
        _tray.ShowBalloonTip(10_000, title, first.Text, icon);
    }

    // ------------------------------------------------------------------ window and hotkey

    private void OnActivationRequest()
    {
        string? job = null;
        try
        {
            if (File.Exists(Program.ActivationFile))
            {
                job = File.ReadAllText(Program.ActivationFile).Trim();
                File.Delete(Program.ActivationFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        if (job == Program.QuitMarker)
        {
            ExitApp();
            return;
        }
        ShowWindow(string.IsNullOrEmpty(job) ? null : job);
    }

    private void ShowWindow(string? jobId)
    {
        _allowVisible = true;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
        if (jobId is not null) OpenJob(jobId);
        _web.Focus();
    }

    /// <summary>Opens a job's thread: the UI reads #/job/&lt;id&gt; when it loads (store.ts restoreLayout).</summary>
    private async void OpenJob(string jobId)
    {
        if (!_uiLoaded || _web.CoreWebView2 is null)
        {
            _pendingJob = jobId;
            return;
        }
        var hash = JsonSerializer.Serialize("#/job/" + Uri.EscapeDataString(jobId));
        await _web.CoreWebView2.ExecuteScriptAsync($"location.hash = {hash}; location.reload();");
    }

    private async void ShowPalette()
    {
        ShowWindow(null);
        if (!_uiLoaded || _web.CoreWebView2 is null) return;
        _web.Focus();
        await _web.CoreWebView2.ExecuteScriptAsync(PaletteScript);
    }

    private void RegisterHotkey()
    {
        if (_options.Hotkey is not { } h) return;
        _hotkeyRegistered = RegisterHotKey(Handle, HotkeyId, h.Modifiers | ModNoRepeat, h.VirtualKey);
        if (!_hotkeyRegistered)
            _tray.ShowBalloonTip(5_000, "Capataz", $"O atalho {h.Display} já está em uso por outro programa. Use --hotkey para escolher outro.", ToolTipIcon.Warning);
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
        // The close button sends the window to the tray; "Sair" in the tray menu quits.
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                _tray.ShowBalloonTip(4_000, "Capataz", "Continua na bandeja. Clique no ícone para abrir; Sair fica no menu.", ToolTipIcon.Info);
            }
            return;
        }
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
