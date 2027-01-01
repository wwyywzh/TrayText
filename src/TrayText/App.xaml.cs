using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using TrayText.Core.Services;
using TrayText.Services;

namespace TrayText;

public partial class App : Application
{
    private SingleInstanceManager? _singleInstance;
    private TrayIconService? _trayIcon;
    private KeepAwakeService? _keepAwake;
    private OpenAiCompatibleClient? _aiClient;
    private HistoryService? _historyService;
    private RecordingHistoryService? _recordingHistoryService;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // 纯文本与表单工具无需加载整套 Direct3D9 显卡驱动/着色器编译栈，可大幅降低常驻内存与线程数
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        base.OnStartup(e);

        // 提权原地升级接力（当程序位于 C:\traytext 或 Program Files 等受写保护目录时）
        if (InPlaceUpdateService.TryParseElevatedApplyArgs(e.Args, out var elevatedOldPid, out var targetExePath))
        {
            if (!InPlaceUpdateService.ExecuteElevatedApply(
                    Environment.ProcessPath ?? string.Empty,
                    elevatedOldPid,
                    targetExePath,
                    out var elevatedError,
                    enforceFallbackStagingDir: true))
            {
                MessageBox.Show(
                    string.IsNullOrWhiteSpace(elevatedError)
                        ? "Update failed. The existing executable was not modified."
                        : $"Update failed:\n{elevatedError}",
                    "TrayText",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            Shutdown(0);
            return;
        }

        // 非提权原地升级接力：由旧进程启动暂存的新版 EXE，等待旧进程彻底退出后再替换 TrayText.exe，
        // 避免在单文件 EXE 仍运行时改名/覆盖导致旧进程后续延迟加载程序集（如 NAudio.Core）失败。
        if (InPlaceUpdateService.TryParseHandoffApplyArgs(e.Args, out var handoffOldPid, out var handoffTargetExePath))
        {
            if (!InPlaceUpdateService.ExecuteElevatedApply(
                    Environment.ProcessPath ?? string.Empty,
                    handoffOldPid,
                    handoffTargetExePath,
                    out var handoffError,
                    enforceFallbackStagingDir: false))
            {
                MessageBox.Show(
                    string.IsNullOrWhiteSpace(handoffError)
                        ? "Update failed. The existing executable was not modified."
                        : $"Update failed:\n{handoffError}",
                    "TrayText",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            Shutdown(0);
            return;
        }

        // 原地升级接力：新版由旧版以 --wait-pid 启动，需先等旧进程退出再接管单实例与清理备份。
        // 暂存目录由新旧进程按固定规则推导（程序目录下 .traytext-update-staging），不从命令行接收。
        var appDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (InPlaceUpdateService.TryParseWaitPidArg(e.Args, out var oldProcessId))
        {
            InPlaceUpdateService.WaitForProcessExit(oldProcessId);
            InPlaceUpdateService.CleanupBackup(Environment.ProcessPath);
        }

        if (!string.IsNullOrWhiteSpace(appDir))
        {
            InPlaceUpdateService.CleanupStagingDirectory(Path.Combine(appDir, InPlaceUpdateService.StagingDirectoryName));
        }

        var fallbackStagingDir = InPlaceUpdateService.GetUserFallbackStagingDirectory();
        InPlaceUpdateService.CleanupStagingDirectory(fallbackStagingDir);
        if (Directory.Exists(fallbackStagingDir))
        {
            // 若刚刚由提权暂存进程通过 explorer.exe 拉起新版，提权进程可能仍在退出中，后台短暂重试清理
            _ = Task.Run(async () =>
            {
                for (var attempt = 0; attempt < 5 && Directory.Exists(fallbackStagingDir); attempt++)
                {
                    await Task.Delay(800);
                    InPlaceUpdateService.CleanupStagingDirectory(fallbackStagingDir);
                }
            });
        }

        _singleInstance = new SingleInstanceManager();
        if (!_singleInstance.TryAcquireOrSignalExisting())
        {
            Shutdown(0);
            return;
        }

        var settingsService = new SettingsService();
        var settings = settingsService.LoadSettings();
        L.SetLanguage(settings.UiLanguage);
        ThemeService.ApplyTheme(settings.ThemeMode);
        ThemeService.ApplyColorTheme(settings.ColorTheme);
        ThemeService.ApplyFontSize(settings.FontSizePreset);
        ThemeService.StartSystemThemeWatcher();

        _historyService = new HistoryService(settingsService.ConfigDirectory);
        _recordingHistoryService = new RecordingHistoryService(settingsService.ConfigDirectory);
        _recordingHistoryService.Load();
        var actions = settingsService.LoadActions(settings);
        _aiClient = new OpenAiCompatibleClient();
        var updateService = new UpdateService();

        _mainWindow = new MainWindow(
            settingsService,
            _historyService,
            _aiClient,
            updateService,
            settings,
            actions,
            _recordingHistoryService);
        MainWindow = _mainWindow;
        _ = Task.Run(MeetingAudioRecorder.CleanupOldTempRecordings);

        _keepAwake = new KeepAwakeService();

        _trayIcon = new TrayIconService();
        // 初始置空，待 MainWindow.AttachAndRegisterHotKey() 完成实际注册与冲突校验后通过事件同步
        _trayIcon.SetTextExtractorHotKeyLabel(null);
        _trayIcon.ToggleWindowRequested += (_, _) => _mainWindow.ToggleVisibilityFromTray();
        _trayIcon.ExtractScreenTextRequested += (_, _) => Dispatcher.BeginInvoke(() => _mainWindow.ExtractScreenTextFromTray());
        _trayIcon.ToggleRecordingRequested += (_, _) => _mainWindow.ToggleMeetingRecordingFromTray();
        _trayIcon.MenuOpening += (_, _) => _keepAwake.CheckExpiration();
        _trayIcon.KeepAwakeOffRequested += (_, _) => _keepAwake.TurnOff();
        _trayIcon.KeepAwakeIndefiniteRequested += (_, _) => _keepAwake.SetIndefinite();
        _trayIcon.KeepAwakeTimedRequested += (_, duration) => _keepAwake.SetTimed(duration);
        _trayIcon.KeepAwakeScreenOnChanged += (_, keepScreenOn) => _keepAwake.SetKeepScreenOn(keepScreenOn);
        _trayIcon.OpenSettingsRequested += (_, _) => _mainWindow.OpenSettingsFromTray();
        _trayIcon.CheckUpdatesRequested += (_, _) => _mainWindow.CheckUpdatesFromTray();
        _trayIcon.ExitRequested += (_, _) => Dispatcher.BeginInvoke(ExitApplication);

        _keepAwake.StateChanged += OnKeepAwakeStateChanged;
        _mainWindow.TrayBalloonRequested += OnTrayBalloonRequested;
        _mainWindow.RecordingStateChanged += OnRecordingStateChanged;
        _mainWindow.TextExtractorHotKeyChanged += (_, label) => _trayIcon.SetTextExtractorHotKeyLabel(label);

        _singleInstance.StartListening(() =>
        {
            Dispatcher.BeginInvoke(() => _mainWindow.ShowAndActivate(readClipboard: false));
        });

        var startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (startMinimized && settings.MinimizeToTray && !settings.NeedsInitialSetup())
        {
            _mainWindow.InitializeHiddenForTray();
        }
        else
        {
            _mainWindow.Show();
        }
    }

    private int _exiting;

    public void ExitApplication()
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0)
        {
            return;
        }

        // 原地升级交接时也复用此路径：立即退出，让出单实例锁与旧 EXE 文件句柄
        try
        {
            _mainWindow?.PrepareForExit();
        }
        catch
        {
        }

        Shutdown(0);
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        try
        {
            _mainWindow?.ReportUnhandledError(e.Exception.Message);
        }
        catch
        {
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
    }

    private void OnKeepAwakeStateChanged(object? sender, KeepAwakeState state) => _trayIcon?.SetKeepAwakeState(state);

    private void OnTrayBalloonRequested(object? sender, TrayBalloonArgs args) => _trayIcon?.ShowBalloonTip(args.Title, args.Message);

    private void OnRecordingStateChanged(object? sender, RecordingState state) => _trayIcon?.SetRecordingState(state);

    private static void SafeDispose(IDisposable? disposable)
    {
        try { disposable?.Dispose(); } catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        if (_keepAwake is not null)
        {
            _keepAwake.StateChanged -= OnKeepAwakeStateChanged;
        }

        if (_mainWindow is not null)
        {
            _mainWindow.TrayBalloonRequested -= OnTrayBalloonRequested;
            _mainWindow.RecordingStateChanged -= OnRecordingStateChanged;
        }

        try { ThemeService.StopSystemThemeWatcher(); } catch { }
        SafeDispose(_keepAwake);
        SafeDispose(_trayIcon);
        SafeDispose(_aiClient);
        SafeDispose(_historyService);
        SafeDispose(_recordingHistoryService);
        SafeDispose(_singleInstance);
        base.OnExit(e);
    }
}
