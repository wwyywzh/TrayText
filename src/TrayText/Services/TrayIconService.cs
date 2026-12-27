using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using TrayText.Core.Models;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace TrayText.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private Drawing.Icon _normalIcon;
    private Drawing.Icon _recordingIcon;
    private AppColorTheme _iconColorTheme;
    private bool _iconIsDark;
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
        _iconColorTheme = ThemeService.CurrentColorTheme;
        _iconIsDark = ThemeService.IsDark;
        _normalIcon = CreateThemedAppIcon(_iconColorTheme, _iconIsDark);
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
        ThemeService.ThemeChanged += OnThemeChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RefreshLocalization();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        var theme = ThemeService.CurrentColorTheme;
        var dark = ThemeService.IsDark;
        if (theme == _iconColorTheme && dark == _iconIsDark)
        {
            return;
        }

        _iconColorTheme = theme;
        _iconIsDark = dark;

        var oldNormal = _normalIcon;
        var oldRecording = _recordingIcon;
        _normalIcon = CreateThemedAppIcon(theme, dark);
        _recordingIcon = CreateRecordingBadgeIcon(_normalIcon);

        try
        {
            _notifyIcon.Icon = _recordingState == RecordingState.Idle ? _normalIcon : _recordingIcon;
        }
        catch
        {
        }

        oldRecording.Dispose();
        oldNormal.Dispose();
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

    private static Drawing.Icon CreateThemedAppIcon(AppColorTheme theme, bool dark)
    {
        try
        {
            var palette = ThemeService.GetIconPalette(theme, dark);
            var topLeft = Drawing.Color.FromArgb(palette.TopLeft.R, palette.TopLeft.G, palette.TopLeft.B);
            var bottomRight = Drawing.Color.FromArgb(palette.BottomRight.R, palette.BottomRight.G, palette.BottomRight.B);
            var borderColor = Drawing.Color.FromArgb(95, palette.BorderTint.R, palette.BorderTint.G, palette.BorderTint.B);

            using var bmp = new Drawing.Bitmap(32, 32);
            using (var g = Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Drawing.Color.Transparent);

                using var path = CreateRoundedRectPath(1f, 1f, 30f, 30f, 7f);
                using var bgBrush = new Drawing.Drawing2D.LinearGradientBrush(
                    new Drawing.PointF(0f, 0f),
                    new Drawing.PointF(32f, 32f),
                    topLeft,
                    bottomRight);
                g.FillPath(bgBrush, path);

                using var rimPen = new Drawing.Pen(borderColor, 1f);
                g.DrawPath(rimPen, path);

                using var arrowPen = new Drawing.Pen(Drawing.Color.White, 3.0f)
                {
                    StartCap = Drawing.Drawing2D.LineCap.Round,
                    EndCap = Drawing.Drawing2D.LineCap.Round,
                    LineJoin = Drawing.Drawing2D.LineJoin.Round
                };

                // Top arrow pointing right (→)
                g.DrawLine(arrowPen, 7f, 10.75f, 24f, 10.75f);
                g.DrawLines(arrowPen,
                [
                    new Drawing.PointF(19.75f, 6.5f),
                    new Drawing.PointF(24.25f, 10.75f),
                    new Drawing.PointF(19.75f, 15f)
                ]);

                // Bottom arrow pointing left (←)
                g.DrawLine(arrowPen, 25f, 21.25f, 8f, 21.25f);
                g.DrawLines(arrowPen,
                [
                    new Drawing.PointF(12.25f, 17f),
                    new Drawing.PointF(7.75f, 21.25f),
                    new Drawing.PointF(12.25f, 25.5f)
                ]);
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
            return LoadAppIcon();
        }
    }

    private static Drawing.Drawing2D.GraphicsPath CreateRoundedRectPath(float x, float y, float w, float h, float r)
    {
        var path = new Drawing.Drawing2D.GraphicsPath();
        var d = r * 2f;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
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
        ThemeService.ThemeChanged -= OnThemeChanged;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _recordingIcon.Dispose();
        _normalIcon.Dispose();
    }
}
