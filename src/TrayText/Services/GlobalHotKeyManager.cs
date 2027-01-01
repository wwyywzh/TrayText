using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace TrayText.Services;

public sealed class GlobalHotKeyManager : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const int HotKeyId = 0x5A11;
    private const int TextExtractorHotKeyId = 0x5A12;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _isRegistered;
    private bool _isTextExtractorRegistered;

    public event EventHandler? HotKeyPressed;
    public event EventHandler? TextExtractorHotKeyPressed;

    public void Attach(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
    }

    public (bool Success, string? Error) Register(bool enabled, string? hotkeyText)
    {
        Unregister();
        return RegisterById(HotKeyId, enabled, hotkeyText, ref _isRegistered);
    }

    public (bool Success, string? Error) RegisterTextExtractor(bool enabled, string? hotkeyText)
    {
        UnregisterTextExtractor();
        return RegisterById(TextExtractorHotKeyId, enabled, hotkeyText, ref _isTextExtractorRegistered);
    }

    private (bool Success, string? Error) RegisterById(int id, bool enabled, string? hotkeyText, ref bool registeredFlag)
    {
        if (!enabled || string.IsNullOrWhiteSpace(hotkeyText) || _hwnd == IntPtr.Zero)
        {
            return (true, null);
        }

        if (!TryParseHotKey(hotkeyText, out var modifiers, out var virtualKey))
        {
            return (false, L.IsEnglish
                ? $"Invalid hotkey format: {hotkeyText}"
                : $"快捷键格式无效：{hotkeyText}");
        }

        var ok = RegisterHotKey(_hwnd, id, modifiers | ModNoRepeat, virtualKey);
        if (!ok)
        {
            return (false, L.IsEnglish
                ? $"Hotkey {hotkeyText} is already in use by another app. Please change it in Settings."
                : $"快捷键 {hotkeyText} 已被其他程序占用，请在设置中更换。");
        }

        registeredFlag = true;
        return (true, null);
    }

    public void Unregister()
    {
        if (_isRegistered && _hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HotKeyId);
            _isRegistered = false;
        }
    }

    public void UnregisterTextExtractor()
    {
        if (_isTextExtractorRegistered && _hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, TextExtractorHotKeyId);
            _isTextExtractorRegistered = false;
        }
    }

    public static bool AreSameHotKey(string? first, string? second)
    {
        return TryParseHotKey(first, out var mod1, out var vk1) &&
               TryParseHotKey(second, out var mod2, out var vk2) &&
               mod1 == mod2 &&
               vk1 == vk2;
    }

    public static bool TryParseHotKey(string? text, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        Key key = Key.None;
        foreach (var raw in parts)
        {
            var token = raw.ToUpperInvariant();
            switch (token)
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModControl;
                    break;
                case "ALT":
                    modifiers |= ModAlt;
                    break;
                case "SHIFT":
                    modifiers |= ModShift;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= ModWin;
                    break;
                default:
                    if (!TryParseKey(raw, out key))
                    {
                        return false;
                    }
                    break;
            }
        }

        if (modifiers == 0 || key == Key.None)
        {
            return false;
        }

        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0)
        {
            return false;
        }

        virtualKey = (uint)vk;
        return true;
    }

    public static string? FormatHotKey(ModifierKeys modifiers, Key key)
    {
        if (modifiers == ModifierKeys.None)
        {
            return null;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None)
        {
            return null;
        }

        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");

        var keyName = key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
            Key.OemTilde => "`",
            Key.Space => "Space",
            _ => key.ToString()
        };

        parts.Add(keyName);
        return string.Join("+", parts);
    }

    private static bool TryParseKey(string raw, out Key key)
    {
        if (raw.Length == 1 && char.IsDigit(raw[0]))
        {
            key = Key.D0 + (raw[0] - '0');
            return true;
        }

        if (raw == "`")
        {
            key = Key.OemTilde;
            return true;
        }

        return Enum.TryParse(raw, ignoreCase: true, out key);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            var id = wParam.ToInt32();
            if (id == HotKeyId)
            {
                HotKeyPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else if (id == TextExtractorHotKeyId)
            {
                TextExtractorHotKeyPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Unregister();
        UnregisterTextExtractor();
        _source?.RemoveHook(WndProc);
        _source = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
