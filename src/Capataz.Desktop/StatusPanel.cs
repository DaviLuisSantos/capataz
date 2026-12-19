using System.Drawing.Drawing2D;
using Capataz.Client.I18n;

namespace Capataz.Desktop;

/// <summary>
/// The screen shown in place of the Web UI: the logo and a message, with an indeterminate progress bar while waiting
/// or the recovery buttons after an error. The host handles the button events and controls its visibility.
/// </summary>
internal sealed class StatusPanel : Panel
{
    private readonly Logo _logo = new() { Anchor = AnchorStyles.None };

    private readonly Label _message = new()
    {
        Anchor = AnchorStyles.None,
        AutoSize = true,
        Font = new Font("Segoe UI", 11f),
        TextAlign = ContentAlignment.MiddleCenter,
        UseMnemonic = false,
    };

    private readonly ProgressBar _progress = new()
    {
        Anchor = AnchorStyles.None,
        Style = ProgressBarStyle.Marquee,
        MarqueeAnimationSpeed = 30,
    };

    private readonly FlowLayoutPanel _actions = new()
    {
        Anchor = AnchorStyles.None,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        WrapContents = true,
        Visible = false,
    };

    private readonly Button _retry = NewButton(Texts.T("desktop.status.retry"));
    private readonly Button _openLog = NewButton(Texts.T("desktop.status.openLog"));
    private readonly Button _chooseExe = NewButton(Texts.T("desktop.status.chooseExe"));
    private readonly Button _openBrowser = NewButton(Texts.T("desktop.status.openBrowser"));

    public event EventHandler? RetryClicked;
    public event EventHandler? OpenLogClicked;
    public event EventHandler? ChooseExeClicked;
    public event EventHandler? OpenBrowserClicked;

    public StatusPanel()
    {
        Dock = DockStyle.Fill;
        _logo.Size = LogicalToDeviceUnits(new Size(72, 72));
        _logo.Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(16));
        _message.Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(16));
        _progress.Size = LogicalToDeviceUnits(new Size(240, 6));

        _retry.Click += (_, _) => RetryClicked?.Invoke(this, EventArgs.Empty);
        _openLog.Click += (_, _) => OpenLogClicked?.Invoke(this, EventArgs.Empty);
        _chooseExe.Click += (_, _) => ChooseExeClicked?.Invoke(this, EventArgs.Empty);
        _openBrowser.Click += (_, _) => OpenBrowserClicked?.Invoke(this, EventArgs.Empty);
        _actions.Controls.AddRange([_retry, _openLog, _chooseExe, _openBrowser]);

        // The two percentage rows keep the content vertically centered.
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        for (var i = 0; i < 4; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        layout.Controls.Add(_logo, 0, 1);
        layout.Controls.Add(_message, 0, 2);
        layout.Controls.Add(_progress, 0, 3);
        layout.Controls.Add(_actions, 0, 4);
        Controls.Add(layout);

        ApplyTheme(DesktopTheme.For(null));
    }

    /// <summary>Waiting state: the message and the progress bar, no buttons.</summary>
    public void ShowProgress(string message)
    {
        _message.Text = message;
        _actions.Visible = false;
        _progress.Visible = true;
    }

    /// <summary>Error state: the message and the recovery buttons, no progress bar.</summary>
    public void ShowError(string message)
    {
        _message.Text = message;
        _progress.Visible = false;
        _actions.Visible = true;
    }

    public void ApplyTheme(DesktopTheme t)
    {
        BackColor = t.Background;
        ForeColor = t.Foreground;
        _logo.SetColors(t.Accent, t.Background);
        foreach (var button in new[] { _retry, _openLog, _chooseExe, _openBrowser })
        {
            var primary = button == _retry;
            button.BackColor = primary ? t.Accent : t.Background;
            button.ForeColor = primary ? t.Background : t.Foreground;
            button.FlatAppearance.BorderColor = t.Accent;
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        // Long messages and the button row wrap instead of being clipped in a narrow window.
        var width = Math.Max(1, ClientSize.Width - LogicalToDeviceUnits(48));
        _message.MaximumSize = new Size(width, 0);
        _actions.MaximumSize = new Size(width, 0);
    }

    private static Button NewButton(string text) => new()
    {
        Text = text,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        FlatStyle = FlatStyle.Flat,
        Font = new Font("Segoe UI", 9.5f),
        Padding = new Padding(8, 3, 8, 3),
        Margin = new Padding(4),
        Cursor = Cursors.Hand,
        UseVisualStyleBackColor = false,
    };

    /// <summary>A "C" on a filled disc.</summary>
    private sealed class Logo : Control
    {
        private Color _disc;
        private Color _letter;

        public Logo() => SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        public void SetColors(Color disc, Color letter)
        {
            _disc = disc;
            _letter = letter;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(_disc);
            g.FillEllipse(brush, 0, 0, Width - 1, Height - 1);
            using var font = new Font("Segoe UI", Math.Max(1f, Height * 0.55f), FontStyle.Bold, GraphicsUnit.Pixel);
            TextRenderer.DrawText(g, "C", font, ClientRectangle, _letter, _disc,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }
}
