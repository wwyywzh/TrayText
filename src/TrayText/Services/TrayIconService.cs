using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using TrayText.Core.Models;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace TrayText.Services;

public sealed class TrayIconService : IDisposable
{
    private const int MaxNotifyIconTextLength = 63;

    private readonly Dispatcher? _dispatcher;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _contextMenu;
    private Drawing.Icon _normalIcon;
    private Drawing.Icon _awakeIcon;
    private Drawing.Icon _recordingIcon;
    private Drawing.Icon _recordingAwakeIcon;
    private AppColorTheme _iconColorTheme;
    private bool _iconIsDark;
    private bool _disposed;

    private readonly WinForms.ToolStripMenuItem _openItem;
    private readonly WinForms.ToolStripMenuItem _screenOcrItem;
    private readonly WinForms.ToolStripMenuItem _recordItem;
    private readonly WinForms.ToolStripMenuItem _awakeMenuItem;
    private readonly WinForms.ToolStripMenuItem _awakeOffItem;
    private readonly WinForms.ToolStripMenuItem _awakeIndefiniteItem;
    private readonly WinForms.ToolStripMenuItem _awake30mItem;
    private readonly WinForms.ToolStripMenuItem _awake1hItem;
    private readonly WinForms.ToolStripMenuItem _awake2hItem;
    private readonly WinForms.ToolStripMenuItem _awake4hItem;
    private readonly WinForms.ToolStripMenuItem _awakeKeepScreenOnItem;
    private readonly WinForms.ToolStripMenuItem _settingsItem;
    private readonly WinForms.ToolStripMenuItem _checkUpdatesItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;

    private RecordingState _recordingState = RecordingState.Idle;
    private KeepAwakeState _keepAwakeState = new(KeepAwakeMode.Off, KeepScreenOn: true, ExpiresAtUtc: null, Duration: null);
    private string? _textExtractorHotKeyDisplay;

    public event EventHandler? ToggleWindowRequested;
    public event EventHandler? ExtractScreenTextRequested;
    public event EventHandler? ToggleRecordingRequested;
    public event EventHandler? MenuOpening;
    public event EventHandler? KeepAwakeOffRequested;
    public event EventHandler? KeepAwakeIndefiniteRequested;
    public event EventHandler<TimeSpan>? KeepAwakeTimedRequested;
    public event EventHandler<bool>? KeepAwakeScreenOnChanged;
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler? CheckUpdatesRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        _dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
        _iconColorTheme = ThemeService.CurrentColorTheme;
        _iconIsDark = ThemeService.IsDark;
        (_normalIcon, _awakeIcon, _recordingIcon, _recordingAwakeIcon) = CreateIconSet(_iconColorTheme, _iconIsDark);

        _contextMenu = new WinForms.ContextMenuStrip();
        _contextMenu.Opening += (_, _) =>
        {
            if (_disposed) return;
            try { MenuOpening?.Invoke(this, EventArgs.Empty); } catch { }
            RefreshLocalization();
        };

        _openItem = new WinForms.ToolStripMenuItem();
        _openItem.Click += (_, _) => ToggleWindowRequested?.Invoke(this, EventArgs.Empty);

        _screenOcrItem = new WinForms.ToolStripMenuItem();
        _screenOcrItem.Click += (_, _) => ExtractScreenTextRequested?.Invoke(this, EventArgs.Empty);

        _recordItem = new WinForms.ToolStripMenuItem();
        _recordItem.Click += (_, _) => ToggleRecordingRequested?.Invoke(this, EventArgs.Empty);

        _awakeMenuItem = new WinForms.ToolStripMenuItem();

        _awakeOffItem = new WinForms.ToolStripMenuItem();
        _awakeOffItem.Click += (_, _) => KeepAwakeOffRequested?.Invoke(this, EventArgs.Empty);

        _awakeIndefiniteItem = new WinForms.ToolStripMenuItem();
        _awakeIndefiniteItem.Click += (_, _) => KeepAwakeIndefiniteRequested?.Invoke(this, EventArgs.Empty);

        _awake30mItem = CreateTimedAwakeMenuItem(TimeSpan.FromMinutes(30));
        _awake1hItem = CreateTimedAwakeMenuItem(TimeSpan.FromHours(1));
        _awake2hItem = CreateTimedAwakeMenuItem(TimeSpan.FromHours(2));
        _awake4hItem = CreateTimedAwakeMenuItem(TimeSpan.FromHours(4));

        _awakeKeepScreenOnItem = new WinForms.ToolStripMenuItem
        {
            CheckOnClick = false,
            Checked = true
        };
        _awakeKeepScreenOnItem.Click += (_, _) =>
            KeepAwakeScreenOnChanged?.Invoke(this, !_keepAwakeState.KeepScreenOn);

        _awakeMenuItem.DropDownItems.Add(_awakeOffItem);
        _awakeMenuItem.DropDownItems.Add(_awakeIndefiniteItem);
        _awakeMenuItem.DropDownItems.Add(_awake30mItem);
        _awakeMenuItem.DropDownItems.Add(_awake1hItem);
        _awakeMenuItem.DropDownItems.Add(_awake2hItem);
        _awakeMenuItem.DropDownItems.Add(_awake4hItem);
        _awakeMenuItem.DropDownItems.Add(new WinForms.ToolStripSeparator());
        _awakeMenuItem.DropDownItems.Add(_awakeKeepScreenOnItem);

        _settingsItem = new WinForms.ToolStripMenuItem();
        _settingsItem.Click += (_, _) => OpenSettingsRequested?.Invoke(this, EventArgs.Empty);

        _checkUpdatesItem = new WinForms.ToolStripMenuItem();
        _checkUpdatesItem.Click += (_, _) => CheckUpdatesRequested?.Invoke(this, EventArgs.Empty);

        _exitItem = new WinForms.ToolStripMenuItem();
        _exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        _contextMenu.Items.Add(_openItem);
        _contextMenu.Items.Add(_screenOcrItem);
        _contextMenu.Items.Add(_recordItem);
        _contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        _contextMenu.Items.Add(_awakeMenuItem);
        _contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        _contextMenu.Items.Add(_settingsItem);
        _contextMenu.Items.Add(_checkUpdatesItem);
        _contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        _contextMenu.Items.Add(_exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _normalIcon,
            Text = "TrayText",
            Visible = true,
            ContextMenuStrip = _contextMenu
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

    private WinForms.ToolStripMenuItem CreateTimedAwakeMenuItem(TimeSpan duration)
    {
        var item = new WinForms.ToolStripMenuItem();
        item.Click += (_, _) => KeepAwakeTimedRequested?.Invoke(this, duration);
        return item;
    }

    private void MarshalToUi(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            if (!_disposed)
            {
                action();
            }

            return;
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    action();
                }
            });
        }
        catch
        {
            // 退出阶段忽略 Dispatcher 不可用异常
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        MarshalToUi(() =>
        {
            RefreshLocalization();
            ApplyVisualState();
        });
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        MarshalToUi(() =>
        {
            var theme = ThemeService.CurrentColorTheme;
            var dark = ThemeService.IsDark;
            if (theme == _iconColorTheme && dark == _iconIsDark)
            {
                return;
            }

            Drawing.Icon newNormal, newAwake, newRecording, newRecordingAwake;
            try
            {
                (newNormal, newAwake, newRecording, newRecordingAwake) = CreateIconSet(theme, dark);
            }
            catch
            {
                return;
            }

            var oldNormal = _normalIcon;
            var oldAwake = _awakeIcon;
            var oldRecording = _recordingIcon;
            var oldRecordingAwake = _recordingAwakeIcon;

            _iconColorTheme = theme;
            _iconIsDark = dark;
            _normalIcon = newNormal;
            _awakeIcon = newAwake;
            _recordingIcon = newRecording;
            _recordingAwakeIcon = newRecordingAwake;

            ApplyVisualState();

            SafeDispose(oldRecordingAwake);
            SafeDispose(oldRecording);
            SafeDispose(oldAwake);
            SafeDispose(oldNormal);
        });
    }

    public void SetRecordingState(RecordingState state)
    {
        MarshalToUi(() =>
        {
            _recordingState = state;
            ApplyVisualState();
            RefreshLocalization();
        });
    }

    public void SetKeepAwakeState(KeepAwakeState state)
    {
        MarshalToUi(() =>
        {
            _keepAwakeState = state;
            ApplyVisualState();
            RefreshLocalization();
        });
    }

    private void ApplyVisualState()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var isRecording = _recordingState != RecordingState.Idle;
            var isAwake = _keepAwakeState.IsActive;
            _notifyIcon.Icon = (isRecording, isAwake) switch
            {
                (true, true) => _recordingAwakeIcon,
                (true, false) => _recordingIcon,
                (false, true) => _awakeIcon,
                _ => _normalIcon
            };
            _notifyIcon.Text = BuildTooltipText(_recordingState, _keepAwakeState);
        }
        catch
        {
        }
    }

    internal static string BuildTooltipText(
        RecordingState recordingState,
        KeepAwakeState keepAwakeState,
        DateTimeOffset? nowUtc = null)
    {
        string raw;
        if (recordingState == RecordingState.Recording)
        {
            raw = keepAwakeState.IsActive
                ? L.Get("Tray.RecordingAwakeTooltip")
                : L.Get("Tray.RecordingTooltip");
        }
        else if (recordingState == RecordingState.Paused)
        {
            raw = keepAwakeState.IsActive
                ? L.Get("Tray.PausedAwakeTooltip")
                : L.Get("Tray.PausedTooltip");
        }
        else if (!keepAwakeState.IsActive)
        {
            raw = "TrayText";
        }
        else if (keepAwakeState.Mode == KeepAwakeMode.Timed)
        {
            var rem = FormatRemainingDuration(keepAwakeState.GetRemaining(nowUtc));
            raw = keepAwakeState.KeepScreenOn
                ? L.Format("Tray.AwakeTimedTooltip", rem)
                : L.Format("Tray.AwakeSystemTimedTooltip", rem);
        }
        else
        {
            raw = keepAwakeState.KeepScreenOn
                ? L.Get("Tray.AwakeTooltip")
                : L.Get("Tray.AwakeSystemTooltip");
        }

        return raw.Length <= MaxNotifyIconTextLength
            ? raw
            : raw[..(MaxNotifyIconTextLength - 1)] + "…";
    }

    internal static string FormatRemainingDuration(TimeSpan? remaining)
    {
        if (remaining is null || remaining.Value <= TimeSpan.Zero || remaining.Value < TimeSpan.FromMinutes(1))
        {
            return L.Get("Tray.AwakeLessThanMinute");
        }

        var totalMinutes = (long)Math.Ceiling(remaining.Value.TotalMinutes);
        var hours = totalMinutes / 60;
        var mins = totalMinutes % 60;
        if (hours > 0 && mins > 0)
        {
            return L.Format("Tray.AwakeDurationHoursMinutes", hours, mins);
        }

        if (hours > 0)
        {
            return L.Format("Tray.AwakeDurationHours", hours);
        }

        return L.Format("Tray.AwakeDurationMinutes", mins);
    }

    public void SetTextExtractorHotKeyLabel(string? hotkeyText)
    {
        MarshalToUi(() =>
        {
            _textExtractorHotKeyDisplay = string.IsNullOrWhiteSpace(hotkeyText) ? null : hotkeyText.Trim();
            RefreshLocalization();
        });
    }

    public void RefreshLocalization()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            SetMenuItem(_openItem, L.Get("Tray.ShowWindow"));
            SetMenuItem(_screenOcrItem, !string.IsNullOrWhiteSpace(_textExtractorHotKeyDisplay)
                ? L.Format("Tray.ScreenOcrWithHotKey", _textExtractorHotKeyDisplay)
                : L.Get("Tray.ScreenOcr"));
            SetMenuItem(_recordItem, _recordingState == RecordingState.Idle
                ? L.Get("Tray.StartRecording")
                : L.Get("Tray.StopRecording"));

            string awakeHeaderText;
            if (_keepAwakeState.Mode == KeepAwakeMode.Timed)
            {
                var rem = FormatRemainingDuration(_keepAwakeState.GetRemaining());
                awakeHeaderText = _keepAwakeState.KeepScreenOn
                    ? L.Format("Tray.KeepAwakeActiveTimed", rem)
                    : L.Format("Tray.KeepAwakeSystemActiveTimed", rem);
            }
            else if (_keepAwakeState.Mode == KeepAwakeMode.Indefinite)
            {
                awakeHeaderText = _keepAwakeState.KeepScreenOn
                    ? L.Get("Tray.KeepAwakeActive")
                    : L.Get("Tray.KeepAwakeSystemActive");
            }
            else
            {
                awakeHeaderText = L.Get("Tray.KeepAwake");
            }

            SetMenuItem(_awakeMenuItem, awakeHeaderText, _keepAwakeState.IsActive);
            SetMenuItem(_awakeOffItem, L.Get("Tray.KeepAwakeOff"), _keepAwakeState.Mode == KeepAwakeMode.Off);
            SetMenuItem(_awakeIndefiniteItem, L.Get("Tray.KeepAwakeIndefinite"), _keepAwakeState.Mode == KeepAwakeMode.Indefinite);

            var timedDur = _keepAwakeState.Mode == KeepAwakeMode.Timed ? _keepAwakeState.Duration : null;
            SetMenuItem(_awake30mItem, L.Get("Tray.KeepAwake30m"), timedDur == TimeSpan.FromMinutes(30));
            SetMenuItem(_awake1hItem, L.Get("Tray.KeepAwake1h"), timedDur == TimeSpan.FromHours(1));
            SetMenuItem(_awake2hItem, L.Get("Tray.KeepAwake2h"), timedDur == TimeSpan.FromHours(2));
            SetMenuItem(_awake4hItem, L.Get("Tray.KeepAwake4h"), timedDur == TimeSpan.FromHours(4));
            SetMenuItem(_awakeKeepScreenOnItem, L.Get("Tray.KeepAwakeScreenOn"), _keepAwakeState.KeepScreenOn);

            SetMenuItem(_settingsItem, L.Get("Tray.Settings"));
            SetMenuItem(_checkUpdatesItem, L.Get("Tray.CheckUpdates"));
            SetMenuItem(_exitItem, L.Get("Tray.Exit"));
        }
        catch
        {
        }
    }

    private static void SetMenuItem(WinForms.ToolStripMenuItem item, string text, bool? isChecked = null)
    {
        if (!string.Equals(item.Text, text, StringComparison.Ordinal))
        {
            item.Text = text;
        }

        if (isChecked.HasValue && item.Checked != isChecked.Value)
        {
            item.Checked = isChecked.Value;
        }
    }

    public void ShowBalloonTip(string title, string text)
    {
        MarshalToUi(() =>
        {
            try
            {
                _notifyIcon.ShowBalloonTip(2500, title, text, WinForms.ToolTipIcon.Info);
            }
            catch
            {
            }
        });
    }

    private static (Drawing.Icon Normal, Drawing.Icon Awake, Drawing.Icon Recording, Drawing.Icon RecordingAwake) CreateIconSet(
        AppColorTheme theme,
        bool dark)
    {
        Drawing.Icon? normal = null;
        Drawing.Icon? awake = null;
        Drawing.Icon? recording = null;
        Drawing.Icon? recordingAwake = null;
        try
        {
            normal = CreateIconFromBitmap(RenderTrayIconBitmap(theme, dark, isRecording: false, isAwake: false));
            awake = CreateIconFromBitmap(RenderTrayIconBitmap(theme, dark, isRecording: false, isAwake: true));
            recording = CreateIconFromBitmap(RenderTrayIconBitmap(theme, dark, isRecording: true, isAwake: false));
            recordingAwake = CreateIconFromBitmap(RenderTrayIconBitmap(theme, dark, isRecording: true, isAwake: true));
            return (normal, awake, recording, recordingAwake);
        }
        catch
        {
            SafeDispose(recordingAwake);
            SafeDispose(recording);
            SafeDispose(awake);
            SafeDispose(normal);
            throw;
        }
    }

    /// <summary>
    /// 渲染 32×32 托盘图标位图：
    /// - 开启「保持常亮」时在右上角绘制高对比深色描边 + 暖金（琥珀主题下为翡翠绿）状态圆点，
    ///   在浅色与深色任务栏、16×16 缩放下均清晰可辨，且与白色箭头保持明确分隔；
    /// - 开启「会议录音」时在右下角绘制红色状态圆点，两者互不遮挡可同时显示。
    /// </summary>
    internal static Drawing.Bitmap RenderTrayIconBitmap(AppColorTheme theme, bool dark, bool isRecording, bool isAwake)
    {
        var palette = ThemeService.GetIconPalette(theme, dark);
        var topLeft = Drawing.Color.FromArgb(palette.TopLeft.R, palette.TopLeft.G, palette.TopLeft.B);
        var bottomRight = Drawing.Color.FromArgb(palette.BottomRight.R, palette.BottomRight.G, palette.BottomRight.B);
        var borderColor = Drawing.Color.FromArgb(95, palette.BorderTint.R, palette.BorderTint.G, palette.BorderTint.B);

        var bmp = new Drawing.Bitmap(32, 32);
        try
        {
            using var g = Drawing.Graphics.FromImage(bmp);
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

            if (isAwake)
            {
                // 右上角微妙常亮指示灯：高对比深炭灰外环 + 饱和暖金点（琥珀金主题下改用高对比翡翠绿）
                var dotColor = theme == AppColorTheme.Amber
                    ? Drawing.Color.FromArgb(16, 185, 129)
                    : Drawing.Color.FromArgb(245, 158, 11);
                var highlightColor = theme == AppColorTheme.Amber
                    ? Drawing.Color.FromArgb(110, 231, 183)
                    : Drawing.Color.FromArgb(253, 224, 71);
                using var darkRing = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 24, 24, 27));
                using var dot = new Drawing.SolidBrush(dotColor);
                using var spec = new Drawing.SolidBrush(highlightColor);
                g.FillEllipse(darkRing, 19.5f, 0.5f, 12f, 12f);
                g.FillEllipse(dot, 21.5f, 2.5f, 8f, 8f);
                g.FillEllipse(spec, 23.2f, 3.8f, 3.2f, 3.2f);
            }

            if (isRecording)
            {
                // 右下角录音红点
                using var border = new Drawing.SolidBrush(Drawing.Color.White);
                using var red = new Drawing.SolidBrush(Drawing.Color.FromArgb(239, 68, 68));
                g.FillEllipse(border, 16, 16, 15, 15);
                g.FillEllipse(red, 18, 18, 11, 11);
            }

            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    private static Drawing.Icon CreateIconFromBitmap(Drawing.Bitmap bitmap)
    {
        using (bitmap)
        {
            try
            {
                var hIcon = bitmap.GetHicon();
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

    private static void SafeDispose(IDisposable? disposable)
    {
        try { disposable?.Dispose(); } catch { }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        L.LanguageChanged -= OnLanguageChanged;
        ThemeService.ThemeChanged -= OnThemeChanged;

        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Icon = null;
        }
        catch
        {
        }

        SafeDispose(_notifyIcon);
        SafeDispose(_contextMenu);
        SafeDispose(_recordingAwakeIcon);
        SafeDispose(_recordingIcon);
        SafeDispose(_awakeIcon);
        SafeDispose(_normalIcon);
    }
}
