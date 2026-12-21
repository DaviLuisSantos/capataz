using System.ComponentModel;
using Capataz.Client.I18n;

namespace Capataz.Desktop;

/// <summary>
/// A strip at the top of the window saying the server is down, with a button to restart it. Starts hidden; the host
/// shows and hides it, handles <see cref="RestartClicked"/> and sets <see cref="Busy"/> while restarting.
/// </summary>
internal sealed class OfflineBanner : Panel
{
    private static string RestartText => Texts.T("desktop.banner.restart");

    private readonly Label _message = new()
    {
        Text = OfflineText,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        Font = new Font("Segoe UI", 10f),
        AutoEllipsis = true,
    };

    private readonly Button _restart = new()
    {
        Text = RestartText,
        Anchor = AnchorStyles.Right,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        FlatStyle = FlatStyle.Flat,
        Font = new Font("Segoe UI", 9f),
        Cursor = Cursors.Hand,
        UseVisualStyleBackColor = false,
    };

    private static string OfflineText => Texts.T("desktop.banner.offline");

    private bool _busy;

    public event EventHandler? RestartClicked;

    /// <summary>Message of the strip; null goes back to the "server down" text.</summary>
    public void SetMessage(string? text) => _message.Text = text ?? OfflineText;

    /// <summary>While true the button is disabled and reads that it is restarting.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Busy
    {
        get => _busy;
        set
        {
            _busy = value;
            _restart.Enabled = !value;
            _restart.Text = value ? Texts.T("desktop.banner.restarting") : RestartText;
        }
    }

    public OfflineBanner()
    {
        Dock = DockStyle.Top;
        Visible = false;
        Height = LogicalToDeviceUnits(40);
        Padding = new Padding(LogicalToDeviceUnits(12), 0, LogicalToDeviceUnits(8), 0);

        _restart.Click += (_, _) => RestartClicked?.Invoke(this, EventArgs.Empty);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(_message, 0, 0);
        layout.Controls.Add(_restart, 1, 0);
        Controls.Add(layout);

        ApplyTheme(DesktopTheme.For(null));
    }

    /// <summary>The strip is filled with the accent color so it stands out from the page below.</summary>
    public void ApplyTheme(DesktopTheme t)
    {
        BackColor = t.Accent;
        ForeColor = t.Background;
        _restart.BackColor = t.Background;
        _restart.ForeColor = t.Foreground;
        _restart.FlatAppearance.BorderColor = t.Foreground;
    }
}
