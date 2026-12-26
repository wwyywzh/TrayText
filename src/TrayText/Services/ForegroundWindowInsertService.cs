using System.Runtime.InteropServices;

namespace TrayText.Services;

/// <summary>
/// 记录呼出 TrayText 前的外部前台窗口句柄，并支持一键将处理结果回填/替换回原窗口（通过 Win32 SetForegroundWindow + SendInput Ctrl+V）。
/// </summary>
public static class ForegroundWindowInsertService
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const ushort VkControl = 0x11;
    private const ushort VkV = 0x56;
    private const uint CurrentProcessIgnore = 0;

    public static IntPtr CaptureExternalForegroundWindow(IntPtr ownWindowHandle)
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == ownWindowHandle)
            {
                return IntPtr.Zero;
            }

            _ = GetWindowThreadProcessId(fg, out var pid);
            if (pid == CurrentProcessIgnore || pid == (uint)Environment.ProcessId)
            {
                return IntPtr.Zero;
            }

            return fg;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    public static bool IsValidExternalWindow(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (!IsWindow(hwnd) || !IsWindowVisible(hwnd))
            {
                return false;
            }

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            return pid != 0 && pid != (uint)Environment.ProcessId;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> PasteIntoWindowAsync(IntPtr targetHwnd)
    {
        if (!IsValidExternalWindow(targetHwnd))
        {
            return false;
        }

        try
        {
            if (IsIconic(targetHwnd))
            {
                _ = ShowWindow(targetHwnd, 9); // SW_RESTORE
            }

            _ = SetForegroundWindow(targetHwnd);
            await Task.Delay(90);

            // 再次确认目标窗口有效且已成功获得前台焦点，避免将 Ctrl+V 发到错误窗口
            if (!IsWindow(targetHwnd) || GetForegroundWindow() != targetHwnd)
            {
                return false;
            }

            return SendCtrlV();
        }
        catch
        {
            return false;
        }
    }

    private static bool SendCtrlV()
    {
        var inputs = new INPUT[]
        {
            CreateKeyInput(VkControl, keyUp: false),
            CreateKeyInput(VkV, keyUp: false),
            CreateKeyInput(VkV, keyUp: true),
            CreateKeyInput(VkControl, keyUp: true)
        };

        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == (uint)inputs.Length;
    }

    private static INPUT CreateKeyInput(ushort vk, bool keyUp)
    {
        return new INPUT
        {
            type = InputKeyboard,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = keyUp ? KeyEventFKeyUp : 0,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
