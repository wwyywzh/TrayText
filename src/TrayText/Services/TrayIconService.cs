using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace TrayText.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly Drawing.Icon _normalIcon;
    private readonly Drawing.Icon _recordingIcon;
    private readonly WinForms.ToolStripMenuItem _openItem;
    private readonly WinForms.ToolStripMenuItem _recordItem;
    private readonly WinForms.ToolStripMenuItem _settingsItem;
    private readonly WinForms.ToolStripMenuItem _checkUpdatesItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;
    private RecordingState _recordingState = RecordingState.Idle;

    public event EventHandler? ToggleWindowRequested;
    public event EventHandler? ToggleRecordingRequested;
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler? CheckUpdatesRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        _normalIcon = LoadAppIcon();
        _recordingIcon = CreateRecordingBadgeIcon(_normalIcon);

        var menu = new WinForms.ContextMenuStrip();
        _openItem = new WinForms.ToolStripMenuItem();
        _openItem.Click += (_, _) => ToggleWindowRequested?.Invoke(this, EventArgs.Empty);

        _recordItem = new WinForms.ToolStripMenuItem();
        _recordItem.Click += (_, _) => ToggleRecordingRequested?.Invoke(this, EventArgs.Empty);

        _settingsItem = new WinForms.ToolStripMenuItem();
        _settingsItem.Click += (_, _) => OpenSettingsRequested?.Invoke(this, EventArgs.Empty);

        _checkUpdatesItem = new WinForms.ToolStripMenuItem();
        _checkUpdatesItem.Click += (_, _) => CheckUpdatesRequested?.Invoke(this, EventArgs.Empty);

        _exitItem = new WinForms.ToolStripMenuItem();
        _exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        menu.Items.Add(_openItem);
        menu.Items.Add(_recordItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_settingsItem);
        menu.Items.Add(_checkUpdatesItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _normalIcon,
            Text = "TrayText",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                ToggleWindowRequested?.Invoke(this, EventArgs.Empty);
            }
        };

        RefreshLocalization();
        L.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RefreshLocalization();
    }

    public void SetRecordingState(RecordingState state)
    {
        _recordingState = state;
        try
        {
            _notifyIcon.Icon = state == RecordingState.Idle ? _normalIcon : _recordingIcon;
            _notifyIcon.Text = state switch
            {
                RecordingState.Recording => L.Get("Tray.RecordingTooltip"),
                RecordingState.Paused => L.Get("Tray.PausedTooltip"),
                _ => "TrayText"
            };
        }
        catch
        {
        }

        RefreshLocalization();
    }

    public void RefreshLocalization()
    {
        _openItem.Text = L.Get("Tray.ShowWindow");
        _recordItem.Text = _recordingState == RecordingState.Idle
            ? L.Get("Tray.StartRecording")
            : L.Get("Tray.StopRecording");
        _settingsItem.Text = L.Get("Tray.Settings");
        _checkUpdatesItem.Text = L.Get("Tray.CheckUpdates");
        _exitItem.Text = L.Get("Tray.Exit");
    }

    public void ShowBalloonTip(string title, string text)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(2500, title, text, WinForms.ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    private static Drawing.Icon LoadAppIcon()
    {
        try
        {
            var resourceInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (resourceInfo?.Stream is not null)
            {
                using var ms = new MemoryStream();
                resourceInfo.Stream.CopyTo(ms);
                ms.Position = 0;
                return new Drawing.Icon(ms);
            }
        }
        catch
        {
        }

        return (Drawing.Icon)Drawing.SystemIcons.Application.Clone();
    }

    private static Drawing.Icon CreateRecordingBadgeIcon(Drawing.Icon baseIcon)
    {
        try
        {
            using var bmp = new Drawing.Bitmap(32, 32);
            using (var g = Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.DrawIcon(baseIcon, new Drawing.Rectangle(0, 0, 32, 32));
                using var border = new Drawing.SolidBrush(Drawing.Color.White);
                using var red = new Drawing.SolidBrush(Drawing.Color.FromArgb(239, 68, 68));
                g.FillEllipse(border, 16, 16, 15, 15);
                g.FillEllipse(red, 18, 18, 11, 11);
            }

            var hIcon = bmp.GetHicon();
            try
            {
                using var temp = Drawing.Icon.FromHandle(hIcon);
                return (Drawing.Icon)temp.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
        catch
        {
            return (Drawing.Icon)baseIcon.Clone();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        L.LanguageChanged -= OnLanguageChanged;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _recordingIcon.Dispose();
        _normalIcon.Dispose();
    }
}
