using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TrayText.Core.Models;
using Microsoft.Win32;

namespace TrayText.Services;

/// <summary>
/// 管理 Windows 11 Fluent 浅色/深色动态主题与原生 DWM 标题栏配色同步（零额外依赖）。
/// </summary>
public static class ThemeService
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;

    private static AppThemeMode _currentMode = AppThemeMode.System;
    private static AppColorTheme _currentColorTheme = AppColorTheme.Monochrome;
    private static AppFontSizePreset _currentFontSizePreset = AppFontSizePreset.Normal;
    private static bool _isDark;
    private static bool _themeApplied;
    private static bool _fontSizeApplied;
    private static bool _watcherStarted;
    private static readonly Dictionary<(AppColorTheme Theme, bool Dark), ImageSource> IconCache = [];

    internal static Func<bool>? SystemDarkThemeDetectorOverride { get; set; }

    public static AppThemeMode CurrentMode => _currentMode;
    public static AppColorTheme CurrentColorTheme => _currentColorTheme;
    public static AppFontSizePreset CurrentFontSizePreset => _currentFontSizePreset;
    public static bool IsDark => _isDark;

    public static event EventHandler? ThemeChanged;

    public readonly record struct FontMetrics(
        double Editor,
        double Placeholder,
        double Reasoning,
        double Code,
        double LineHeight,
        double Heading1,
        double Heading2,
        double Heading3,
        double HistoryInput,
        double HistoryOutput);

    public static FontMetrics GetFontMetrics(AppFontSizePreset preset)
    {
        return preset switch
        {
            AppFontSizePreset.Small => new FontMetrics(12.5, 12.0, 11.5, 11.5, 20.5, 15.5, 14.0, 13.0, 11.5, 11.0),
            AppFontSizePreset.Large => new FontMetrics(16.0, 15.5, 14.0, 14.5, 27.0, 20.0, 17.5, 16.5, 13.0, 12.5),
            AppFontSizePreset.ExtraLarge => new FontMetrics(18.5, 17.5, 15.5, 16.5, 31.0, 23.0, 20.0, 19.0, 14.0, 13.5),
            _ => new FontMetrics(14.0, 13.5, 12.5, 13.0, 23.5, 17.5, 15.5, 14.5, 12.0, 11.5)
        };
    }

    public static void ApplyFontSize(AppFontSizePreset preset)
    {
        if (_fontSizeApplied && _currentFontSizePreset == preset)
        {
            return;
        }

        _currentFontSizePreset = preset;
        _fontSizeApplied = true;
        var m = GetFontMetrics(preset);

        if (Application.Current is { Resources: { } resources } app && app.Dispatcher.CheckAccess())
        {
            resources["EditorFontSize"] = m.Editor;
            resources["PlaceholderFontSize"] = m.Placeholder;
            resources["ReasoningFontSize"] = m.Reasoning;
            resources["HistoryInputFontSize"] = m.HistoryInput;
            resources["HistoryOutputFontSize"] = m.HistoryOutput;
        }

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void StartSystemThemeWatcher()
    {
        if (_watcherStarted || !OperatingSystem.IsWindows())
        {
            return;
        }

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _watcherStarted = true;
    }

    public static void StopSystemThemeWatcher()
    {
        if (!_watcherStarted || !OperatingSystem.IsWindows())
        {
            return;
        }

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _watcherStarted = false;
    }

    public static void RefreshSystemThemeIfFollowing()
    {
        if (_currentMode != AppThemeMode.System)
        {
            return;
        }

        var systemDark = DetectSystemDarkTheme();
        if (systemDark != _isDark)
        {
            ApplyTheme(AppThemeMode.System);
        }
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General || _currentMode != AppThemeMode.System)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = dispatcher.BeginInvoke(RefreshSystemThemeIfFollowing);
    }

    public static bool DetectSystemDarkTheme()
    {
        if (SystemDarkThemeDetectorOverride is not null)
        {
            return SystemDarkThemeDetectorOverride();
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
            {
                return value == 0;
            }
        }
        catch
        {
        }

        return false;
    }

    public static void ApplyTheme(AppThemeMode mode)
    {
        var dark = mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => DetectSystemDarkTheme()
        };

        if (_themeApplied && _currentMode == mode && _isDark == dark)
        {
            return;
        }

        var visualChanged = !_themeApplied || _isDark != dark;
        _currentMode = mode;
        _isDark = dark;
        _themeApplied = true;

        if (!visualChanged)
        {
            return;
        }

        if (Application.Current is { Resources: { } resources } app && app.Dispatcher.CheckAccess())
        {
            if (dark)
            {
                ApplyDarkResources(resources);
            }
            else
            {
                ApplyLightResources(resources);
            }

            foreach (Window win in app.Windows)
            {
                ApplyWindowChrome(win);
            }
        }

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyWindowChrome(Window window)
    {
        ApplyWindowIcon(window);

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var helper = new WindowInteropHelper(window);
        if (helper.Handle == IntPtr.Zero)
        {
            window.SourceInitialized -= OnWindowSourceInitialized;
            window.SourceInitialized += OnWindowSourceInitialized;
            return;
        }

        ApplyDwmAttributes(helper.Handle, _isDark);
    }

    private static void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        if (sender is Window win)
        {
            win.SourceInitialized -= OnWindowSourceInitialized;
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd != IntPtr.Zero)
            {
                ApplyDwmAttributes(hwnd, _isDark);
            }
        }
    }

    private static void ApplyDwmAttributes(IntPtr hwnd, bool dark)
    {
        try
        {
            int useDark = dark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));

            // COLORREF 格式为 0x00BBGGRR，与 CanvasBgBrush 严格一致，让 Windows 11 原生标题栏与界面无缝融合
            int captionColorRef = dark
                ? ToColorRef(0x1C, 0x1E, 0x22)
                : ToColorRef(0xF3, 0xF5, 0xF8);
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColorRef, sizeof(int));
        }
        catch
        {
            // Windows 10 旧版忽略 DWMWA_CAPTION_COLOR
        }
    }

    private static int ToColorRef(byte r, byte g, byte b) => r | (g << 8) | (b << 16);

    public static void ApplyColorTheme(AppColorTheme colorTheme)
    {
        if (_themeApplied && _currentColorTheme == colorTheme)
        {
            return;
        }

        _currentColorTheme = colorTheme;
        if (Application.Current is { Resources: { } resources } app && app.Dispatcher.CheckAccess())
        {
            ApplyAccentPalette(resources, _currentColorTheme, _isDark);
            foreach (Window win in app.Windows)
            {
                ApplyWindowIcon(win);
            }
        }

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public readonly record struct AppIconPalette(
        Color TopLeft,
        Color BottomRight,
        Color BorderTint);

    public static AppIconPalette GetIconPalette(AppColorTheme theme, bool dark)
    {
        return theme switch
        {
            AppColorTheme.Monochrome => dark
                ? new AppIconPalette(Color.FromRgb(0x63, 0x63, 0x6B), Color.FromRgb(0x3A, 0x3A, 0x40), Color.FromRgb(0xE4, 0xE4, 0xE7))
                : new AppIconPalette(Color.FromRgb(0x3F, 0x3F, 0x46), Color.FromRgb(0x18, 0x18, 0x1B), Color.FromRgb(0xD4, 0xD4, 0xD8)),
            AppColorTheme.Azure => dark
                ? new AppIconPalette(Color.FromRgb(0x38, 0xBD, 0xF8), Color.FromRgb(0x02, 0x84, 0xC7), Color.FromRgb(0xE0, 0xF2, 0xFE))
                : new AppIconPalette(Color.FromRgb(0x0E, 0xA5, 0xE9), Color.FromRgb(0x02, 0x84, 0xC7), Color.FromRgb(0xBA, 0xE6, 0xFD)),
            AppColorTheme.Emerald => dark
                ? new AppIconPalette(Color.FromRgb(0x34, 0xD3, 0x99), Color.FromRgb(0x05, 0x96, 0x69), Color.FromRgb(0xD1, 0xFA, 0xE5))
                : new AppIconPalette(Color.FromRgb(0x10, 0xB9, 0x81), Color.FromRgb(0x05, 0x96, 0x69), Color.FromRgb(0xA7, 0xF3, 0xD0)),
            AppColorTheme.Violet => dark
                ? new AppIconPalette(Color.FromRgb(0xA7, 0x8B, 0xFA), Color.FromRgb(0x7C, 0x3A, 0xED), Color.FromRgb(0xED, 0xE9, 0xFE))
                : new AppIconPalette(Color.FromRgb(0x8B, 0x5C, 0xF6), Color.FromRgb(0x7C, 0x3A, 0xED), Color.FromRgb(0xDD, 0xD6, 0xFE)),
            AppColorTheme.Rose => dark
                ? new AppIconPalette(Color.FromRgb(0xFB, 0x71, 0x85), Color.FromRgb(0xE1, 0x1D, 0x48), Color.FromRgb(0xFF, 0xE4, 0xE6))
                : new AppIconPalette(Color.FromRgb(0xF4, 0x3F, 0x5E), Color.FromRgb(0xE1, 0x1D, 0x48), Color.FromRgb(0xFE, 0xCD, 0xD3)),
            AppColorTheme.Slate => dark
                ? new AppIconPalette(Color.FromRgb(0x94, 0xA3, 0xB8), Color.FromRgb(0x47, 0x55, 0x69), Color.FromRgb(0xE2, 0xE8, 0xF0))
                : new AppIconPalette(Color.FromRgb(0x64, 0x74, 0x8B), Color.FromRgb(0x47, 0x55, 0x69), Color.FromRgb(0xCB, 0xD5, 0xE1)),
            _ => dark
                ? new AppIconPalette(Color.FromRgb(0xFB, 0xBF, 0x24), Color.FromRgb(0xD9, 0x77, 0x06), Color.FromRgb(0xFE, 0xF3, 0xC7))
                : new AppIconPalette(Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0xD9, 0x77, 0x06), Color.FromRgb(0xFD, 0xE6, 0x8A))
        };
    }

    public static ImageSource GetThemedAppIconImageSource() =>
        GetThemedAppIconImageSource(_currentColorTheme, _isDark);

    public static ImageSource GetThemedAppIconImageSource(AppColorTheme theme, bool dark)
    {
        lock (IconCache)
        {
            if (IconCache.TryGetValue((theme, dark), out var cached))
            {
                return cached;
            }

            var rendered = RenderThemedAppIcon(theme, dark);
            IconCache[(theme, dark)] = rendered;
            return rendered;
        }
    }

    public static void ApplyWindowIcon(Window window)
    {
        try
        {
            window.Icon = GetThemedAppIconImageSource();
        }
        catch
        {
        }
    }

    private static ImageSource RenderThemedAppIcon(AppColorTheme theme, bool dark)
    {
        const int size = 64;
        var palette = GetIconPalette(theme, dark);

        var bgBrush = new LinearGradientBrush(palette.TopLeft, palette.BottomRight, new Point(0, 0), new Point(1, 1));
        bgBrush.Freeze();

        var rimBrush = new SolidColorBrush(Color.FromArgb(95, palette.BorderTint.R, palette.BorderTint.G, palette.BorderTint.B));
        rimBrush.Freeze();
        var rimPen = new Pen(rimBrush, 1.5);
        rimPen.Freeze();

        var arrowPen = new Pen(Brushes.White, 6.0)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        arrowPen.Freeze();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRoundedRectangle(bgBrush, rimPen, new Rect(2, 2, size - 4, size - 4), 14, 14);

            // Top arrow pointing right (→)
            dc.DrawLine(arrowPen, new Point(14, 21.5), new Point(48, 21.5));
            var rightHead = new StreamGeometry();
            using (var ctx = rightHead.Open())
            {
                ctx.BeginFigure(new Point(39.5, 13), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(48.5, 21.5), isStroked: true, isSmoothJoin: true);
                ctx.LineTo(new Point(39.5, 30), isStroked: true, isSmoothJoin: true);
            }
            rightHead.Freeze();
            dc.DrawGeometry(null, arrowPen, rightHead);

            // Bottom arrow pointing left (←)
            dc.DrawLine(arrowPen, new Point(50, 42.5), new Point(16, 42.5));
            var leftHead = new StreamGeometry();
            using (var ctx = leftHead.Open())
            {
                ctx.BeginFigure(new Point(24.5, 34), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(15.5, 42.5), isStroked: true, isSmoothJoin: true);
                ctx.LineTo(new Point(24.5, 51), isStroked: true, isSmoothJoin: true);
            }
            leftHead.Freeze();
            dc.DrawGeometry(null, arrowPen, leftHead);
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        ms.Position = 0;

        var frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }

    private static void ApplyLightResources(ResourceDictionary r)
    {
        ApplyAccentPalette(r, _currentColorTheme, dark: false);
        SetBrush(r, "ErrorFgBrush", 0xDC, 0x26, 0x26);

        SetBrush(r, "CanvasBgBrush", 0xFA, 0xFA, 0xFA);
        SetBrush(r, "NavBgBrush", 0xFA, 0xFA, 0xFA);
        SetBrush(r, "CardBgBrush", 0xFF, 0xFF, 0xFF);
        SetBrush(r, "CardSubtleBgBrush", 0xF4, 0xF4, 0xF5);
        SetBrush(r, "BorderBrushLight", 0xE8, 0xE8, 0xEB);
        SetBrush(r, "BorderHairlineBrush", 0xED, 0xED, 0xEF);
        SetBrush(r, "BorderStrongBrush", 0xD4, 0xD4, 0xD8);

        SetBrush(r, "TextPrimaryBrush", 0x18, 0x18, 0x1B);
        SetBrush(r, "TextSecondaryBrush", 0x71, 0x71, 0x7A);
        SetBrush(r, "TextMutedBrush", 0xA1, 0xA1, 0xAA);

        SetBrush(r, "SubtleBgBrush", 0xF4, 0xF4, 0xF6);
        SetBrush(r, "SubtleHoverBrush", 0xEF, 0xEF, 0xF1);
        SetBrush(r, "InputBgBrush", 0xFF, 0xFF, 0xFF);
        SetBrush(r, "InputDisabledBgBrush", 0xF4, 0xF4, 0xF5);

        SetBrush(r, "SuccessBgBrush", 0xEC, 0xFD, 0xF5);
        SetBrush(r, "SuccessHoverBrush", 0xD1, 0xFA, 0xE5);
        SetBrush(r, "SuccessBorderBrush", 0xA7, 0xF3, 0xD0);
        SetBrush(r, "SuccessFgBrush", 0x15, 0x80, 0x3D);
        SetBrush(r, "StatusDotOkBrush", 0x22, 0xC5, 0x5E);
        SetBrush(r, "StarActiveBrush", 0xD9, 0x77, 0x06);

        SetBrush(r, "ToggleTrackOffBrush", 0xD4, 0xD4, 0xD8);
        SetBrush(r, "ScrollThumbBrush", 0xD4, 0xD4, 0xD8);
        SetBrush(r, "ScrollThumbHoverBrush", 0xA1, 0xA1, 0xAA);
    }

    private static void ApplyDarkResources(ResourceDictionary r)
    {
        ApplyAccentPalette(r, _currentColorTheme, dark: true);
        SetBrush(r, "ErrorFgBrush", 0xF8, 0x71, 0x71);

        SetBrush(r, "CanvasBgBrush", 0x14, 0x14, 0x16);
        SetBrush(r, "NavBgBrush", 0x11, 0x11, 0x13);
        SetBrush(r, "CardBgBrush", 0x1C, 0x1C, 0x1F);
        SetBrush(r, "CardSubtleBgBrush", 0x22, 0x22, 0x26);
        SetBrush(r, "BorderBrushLight", 0x2C, 0x2C, 0x32);
        SetBrush(r, "BorderHairlineBrush", 0x27, 0x27, 0x2B);
        SetBrush(r, "BorderStrongBrush", 0x3F, 0x3F, 0x46);

        SetBrush(r, "TextPrimaryBrush", 0xF4, 0xF4, 0xF5);
        SetBrush(r, "TextSecondaryBrush", 0xA1, 0xA1, 0xAA);
        SetBrush(r, "TextMutedBrush", 0x71, 0x71, 0x7A);

        SetBrush(r, "SubtleBgBrush", 0x23, 0x23, 0x27);
        SetBrush(r, "SubtleHoverBrush", 0x2C, 0x2C, 0x32);
        SetBrush(r, "InputBgBrush", 0x18, 0x18, 0x1B);
        SetBrush(r, "InputDisabledBgBrush", 0x20, 0x20, 0x24);

        SetBrush(r, "SuccessBgBrush", 0x18, 0x33, 0x24);
        SetBrush(r, "SuccessHoverBrush", 0x1E, 0x42, 0x2E);
        SetBrush(r, "SuccessBorderBrush", 0x28, 0x5E, 0x3E);
        SetBrush(r, "SuccessFgBrush", 0x4A, 0xDE, 0x80);
        SetBrush(r, "StatusDotOkBrush", 0x4A, 0xDE, 0x80);
        SetBrush(r, "StarActiveBrush", 0xFB, 0xBF, 0x24);

        SetBrush(r, "ToggleTrackOffBrush", 0x3F, 0x3F, 0x46);
        SetBrush(r, "ScrollThumbBrush", 0x3F, 0x3F, 0x46);
        SetBrush(r, "ScrollThumbHoverBrush", 0x71, 0x71, 0x7A);
    }

    private static void ApplyAccentPalette(ResourceDictionary r, AppColorTheme theme, bool dark)
    {
        // Default primary button foreground is white; dark Monochrome inverts to dark charcoal text on light zinc bg.
        SetBrush(r, "PrimaryButtonFgBrush", 0xFF, 0xFF, 0xFF);

        switch (theme)
        {
            case AppColorTheme.Monochrome:
                if (dark)
                {
                    SetBrush(r, "AccentBrush", 0xF4, 0xF4, 0xF5);
                    SetBrush(r, "AccentHoverBrush", 0xE4, 0xE4, 0xE7);
                    SetBrush(r, "AccentPressedBrush", 0xD4, 0xD4, 0xD8);
                    SetBrush(r, "PrimaryButtonFgBrush", 0x18, 0x18, 0x1B);
                    SetBrush(r, "AccentSoftBgBrush", 0x27, 0x27, 0x2A);
                    SetBrush(r, "AccentSoftBorderBrush", 0x3F, 0x3F, 0x46);
                    SetBrush(r, "AccentGuideTextBrush", 0xE4, 0xE4, 0xE7);
                }
                else
                {
                    SetBrush(r, "AccentBrush", 0x18, 0x18, 0x1B);
                    SetBrush(r, "AccentHoverBrush", 0x27, 0x27, 0x2A);
                    SetBrush(r, "AccentPressedBrush", 0x3F, 0x3F, 0x46);
                    SetBrush(r, "AccentSoftBgBrush", 0xF4, 0xF4, 0xF5);
                    SetBrush(r, "AccentSoftBorderBrush", 0xE4, 0xE4, 0xE7);
                    SetBrush(r, "AccentGuideTextBrush", 0x3F, 0x3F, 0x46);
                }
                break;

            case AppColorTheme.Azure:
                if (dark)
                {
                    SetBrush(r, "AccentBrush", 0x0E, 0xA5, 0xE9);
                    SetBrush(r, "AccentHoverBrush", 0x02, 0x84, 0xC7);
                    SetBrush(r, "AccentPressedBrush", 0x03, 0x69, 0xA1);
                    SetBrush(r, "AccentSoftBgBrush", 0x0C, 0x25, 0x38);
                    SetBrush(r, "AccentSoftBorderBrush", 0x1D, 0x4F, 0x73);
                    SetBrush(r, "AccentGuideTextBrush", 0x7D, 0xD3, 0xFC);
                }
                else
                {
                    SetBrush(r, "AccentBrush", 0x02, 0x84, 0xC7);
                    SetBrush(r, "AccentHoverBrush", 0x03, 0x69, 0xA1);
                    SetBrush(r, "AccentPressedBrush", 0x07, 0x59, 0x85);
                    SetBrush(r, "AccentSoftBgBrush", 0xF0, 0xF9, 0xFF);
                    SetBrush(r, "AccentSoftBorderBrush", 0xBA, 0xE6, 0xFD);
                    SetBrush(r, "AccentGuideTextBrush", 0x0C, 0x4A, 0x6E);
                }
                break;

            case AppColorTheme.Emerald:
                if (dark)
                {
                    SetBrush(r, "AccentBrush", 0x10, 0xB9, 0x81);
                    SetBrush(r, "AccentHoverBrush", 0x05, 0x96, 0x69);
                    SetBrush(r, "AccentPressedBrush", 0x04, 0x78, 0x57);
                    SetBrush(r, "AccentSoftBgBrush", 0x0B, 0x2E, 0x22);
                    SetBrush(r, "AccentSoftBorderBrush", 0x1A, 0x5C, 0x44);
                    SetBrush(r, "AccentGuideTextBrush", 0x6E, 0xE7, 0xB7);
                }
                else
                {
                    SetBrush(r, "AccentBrush", 0x05, 0x96, 0x69);
                    SetBrush(r, "AccentHoverBrush", 0x04, 0x78, 0x57);
                    SetBrush(r, "AccentPressedBrush", 0x06, 0x5F, 0x46);
                    SetBrush(r, "AccentSoftBgBrush", 0xEC, 0xFD, 0xF5);
                    SetBrush(r, "AccentSoftBorderBrush", 0xA7, 0xF3, 0xD0);
                    SetBrush(r, "AccentGuideTextBrush", 0x06, 0x5F, 0x46);
                }
                break;

            case AppColorTheme.Violet:
                if (dark)
                {
                    SetBrush(r, "AccentBrush", 0x8B, 0x5C, 0xF6);
                    SetBrush(r, "AccentHoverBrush", 0x7C, 0x3A, 0xED);
                    SetBrush(r, "AccentPressedBrush", 0x6D, 0x28, 0xD9);
                    SetBrush(r, "AccentSoftBgBrush", 0x23, 0x19, 0x3B);
                    SetBrush(r, "AccentSoftBorderBrush", 0x4C, 0x33, 0x80);
                    SetBrush(r, "AccentGuideTextBrush", 0xC4, 0xB5, 0xFD);
                }
                else
                {
                    SetBrush(r, "AccentBrush", 0x7C, 0x3A, 0xED);
                    SetBrush(r, "AccentHoverBrush", 0x6D, 0x28, 0xD9);
                    SetBrush(r, "AccentPressedBrush", 0x5B, 0x21, 0xB6);
                    SetBrush(r, "AccentSoftBgBrush", 0xF5, 0xF3, 0xFF);
                    SetBrush(r, "AccentSoftBorderBrush", 0xDD, 0xD6, 0xFE);
                    SetBrush(r, "AccentGuideTextBrush", 0x4C, 0x1D, 0x95);
                }
                break;

            case AppColorTheme.Rose:
                if (dark)
                {
                    SetBrush(r, "AccentBrush", 0xF4, 0x3F, 0x5E);
                    SetBrush(r, "AccentHoverBrush", 0xE1, 0x1D, 0x48);
                    SetBrush(r, "AccentPressedBrush", 0xBE, 0x12, 0x3C);
                    SetBrush(r, "AccentSoftBgBrush", 0x38, 0x14, 0x1E);
                    SetBrush(r, "AccentSoftBorderBrush", 0x7A, 0x24, 0x3B);
                    SetBrush(r, "AccentGuideTextBrush", 0xFD, 0xA4, 0xAF);
                }
                else
                {
                    SetBrush(r, "AccentBrush", 0xE1, 0x1D, 0x48);
                    SetBrush(r, "AccentHoverBrush", 0xBE, 0x12, 0x3C);
                    SetBrush(r, "AccentPressedBrush", 0x9F, 0x12, 0x39);
                    SetBrush(r, "AccentSoftBgBrush", 0xFF, 0xF1, 0xF2);
                    SetBrush(r, "AccentSoftBorderBrush", 0xFE, 0xCD, 0xD3);
                    SetBrush(r, "AccentGuideTextBrush", 0x88, 0x13, 0x37);
                }
                break;

            case AppColorTheme.Slate:
                if (dark)
                {
                    SetBrush(r, "AccentBrush", 0x64, 0x74, 0x8B);
                    SetBrush(r, "AccentHoverBrush", 0x47, 0x55, 0x69);
                    SetBrush(r, "AccentPressedBrush", 0x33, 0x41, 0x55);
                    SetBrush(r, "AccentSoftBgBrush", 0x1E, 0x25, 0x30);
                    SetBrush(r, "AccentSoftBorderBrush", 0x3D, 0x49, 0x5C);
                    SetBrush(r, "AccentGuideTextBrush", 0xCB, 0xD5, 0xE1);
                }
                else
                {
                    SetBrush(r, "AccentBrush", 0x47, 0x55, 0x69);
                    SetBrush(r, "AccentHoverBrush", 0x33, 0x41, 0x55);
                    SetBrush(r, "AccentPressedBrush", 0x1E, 0x29, 0x3B);
                    SetBrush(r, "AccentSoftBgBrush", 0xF1, 0xF5, 0xF9);
                    SetBrush(r, "AccentSoftBorderBrush", 0xCB, 0xD5, 0xE1);
                    SetBrush(r, "AccentGuideTextBrush", 0x1E, 0x29, 0x3B);
                }
                break;

            case AppColorTheme.Amber:
            default:
                if (dark)
                {
                    SetBrush(r, "AccentBrush", 0xF5, 0x9E, 0x0B);
                    SetBrush(r, "AccentHoverBrush", 0xD9, 0x77, 0x06);
                    SetBrush(r, "AccentPressedBrush", 0xB4, 0x53, 0x09);
                    SetBrush(r, "AccentSoftBgBrush", 0x33, 0x24, 0x0C);
                    SetBrush(r, "AccentSoftBorderBrush", 0x78, 0x4A, 0x12);
                    SetBrush(r, "AccentGuideTextBrush", 0xFD, 0xE6, 0x8A);
                }
                else
                {
                    SetBrush(r, "AccentBrush", 0xD9, 0x77, 0x06);
                    SetBrush(r, "AccentHoverBrush", 0xB4, 0x53, 0x09);
                    SetBrush(r, "AccentPressedBrush", 0x92, 0x40, 0x0E);
                    SetBrush(r, "AccentSoftBgBrush", 0xFF, 0xFB, 0xEB);
                    SetBrush(r, "AccentSoftBorderBrush", 0xFD, 0xE6, 0x8A);
                    SetBrush(r, "AccentGuideTextBrush", 0x78, 0x35, 0x0F);
                }
                break;
        }
    }

    private static void SetBrush(ResourceDictionary r, string key, byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        r[key] = brush;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);
}
