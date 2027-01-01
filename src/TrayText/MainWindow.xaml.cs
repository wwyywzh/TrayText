using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TrayText.Core.Models;
using TrayText.Core.Services;
using TrayText.Services;
using Microsoft.Win32;

namespace TrayText;

public readonly record struct TrayBalloonArgs(string Title, string Message);

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush OverlayScrimLightBrush = CreateFrozenBrush(Color.FromArgb(0x34, 0, 0, 0));
    private static readonly SolidColorBrush OverlayScrimDarkBrush = CreateFrozenBrush(Color.FromArgb(0x66, 0, 0, 0));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private sealed class HistoryDisplayItem(
        HistoryEntry entry,
        string timeLabel,
        string copyLabel,
        string deleteLabel,
        string starToolTip) : INotifyPropertyChanged
    {
        private string _starToolTip = starToolTip;

        public event PropertyChangedEventHandler? PropertyChanged;

        public HistoryEntry Entry { get; } = entry;
        public string ActionName => string.IsNullOrWhiteSpace(Entry.ActionName) ? "-" : Entry.ActionName;
        public string TimeLabel { get; } = timeLabel;
        public string InputPreview { get; } = ToSingleLinePreview(entry.InputText, 120);
        public string OutputPreview { get; } = ToSingleLinePreview(entry.OutputText, 140);
        public string CopyButtonLabel { get; } = copyLabel;
        public string DeleteButtonLabel { get; } = deleteLabel;
        public bool IsStarred => Entry.IsStarred;
        public string StarGlyph => Entry.IsStarred ? "★" : "☆";
        public string StarToolTip => _starToolTip;

        public void SetStarredState(bool isStarred, string newToolTip)
        {
            Entry.IsStarred = isStarred;
            _starToolTip = newToolTip;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsStarred)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StarGlyph)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StarToolTip)));
        }

        private static string ToSingleLinePreview(string? text, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var compact = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
            return compact.Length <= maxLen ? compact : compact[..maxLen] + "...";
        }
    }

    private sealed class RecordingDisplayItem(
        RecordingEntry entry,
        string timeLabel,
        string audioMeta,
        bool hasAudioFile,
        string contentPreview,
        string renameLabel,
        string exportLabel,
        string deleteLabel)
    {
        public RecordingEntry Entry { get; } = entry;
        public string Title => string.IsNullOrWhiteSpace(Entry.Title) ? Entry.AudioFileName : Entry.Title;
        public string AudioFileName => Entry.AudioFileName;
        public string TimeLabel { get; } = timeLabel;
        public string AudioMeta { get; } = audioMeta;
        public bool HasAudioFile { get; } = hasAudioFile;
        public string ContentPreview { get; } = contentPreview;
        public string RenameButtonLabel { get; } = renameLabel;
        public string ExportButtonLabel { get; } = exportLabel;
        public string DeleteButtonLabel { get; } = deleteLabel;
    }

    private readonly SettingsService _settingsService;
    private readonly HistoryService _historyService;
    private readonly RecordingHistoryService _recordingHistoryService;
    private readonly bool _ownsRecordingHistoryService;
    private readonly OpenAiCompatibleClient _aiClient;
    private readonly UpdateService _updateService;
    private readonly GlobalHotKeyManager _hotKeyManager = new();
    private readonly MemoryTrimService _memoryTrimService = new();
    private readonly SpeechService _speechService = new();
    private readonly AudioPlaybackService _audioPlayback;
    private readonly bool _ownsAudioPlayback;
    private readonly DispatcherTimer _audioPlaybackTimer;
    private readonly MeetingAudioRecorder _audioRecorder = new();
    private readonly AudioTranscriptionClient _sttClient = new();
    private readonly DispatcherTimer _renderTimer;
    private readonly StringBuilder _answerBuilder = new();
    private readonly StringBuilder _reasoningBuilder = new();

    private AppSettings _settings;
    private List<TextAction> _actions;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _updateCheckCts;
    private CancellationTokenSource? _updateDownloadCts;
    private CancellationTokenSource? _screenCaptureCts;
    private bool _isCapturingScreen;
    private UpdateCheckResult? _availableUpdate;
    private bool _isUpdatingInPlace;
    private TextAction? _lastOutputAction;
    private string? _lastOutputActionNameOverride;
    private bool _showDiff;
    private string? _lastDiffSourceText;
    private bool _isExiting;
    private bool _isStreaming;
    private volatile bool _outputDirty;
    private DateTime _lastDiffRenderUtc = DateTime.MinValue;
    private bool _shownTrayTipThisSession;
    private bool _hotKeyAttached;
    private bool _isTextExtractorHotKeyActive;
    private bool _initialSetupChecked;
    private bool _autoUpdateCheckScheduled;
    private bool _isHistoryDrawerOpen;
    private bool _historyStarredOnly;
    private double? _historyAutoExpandedBaseWidth;
    private double? _historyAutoExpandedBaseLeft;
    private double? _historyAutoExpandedTargetLeft;
    private double? _historyAutoExpandedTargetWidth;
    private bool _suppressAutoExpandClearOnResize;
    internal Func<Rect>? WorkAreaProviderOverride { get; set; }
    internal Func<string, CancellationToken, Task<ScreenCaptureResult>>? ScreenCaptureProviderOverride { get; set; }
    private int _activeHistoryTab;
    private bool _suppressHistorySelection;
    private bool _suppressRecordingSelection;
    private bool _themeRenderPending;
    private HistoryEntry? _reclickCandidateEntry;
    private RecordingEntry? _reclickCandidateRecording;
    private string? _restoredTranscriptPrefilledRecordingId;
    private ImageInput? _attachedImage;
    private BitmapSource? _attachedImageThumb;
    private AudioAttachment? _attachedAudio;
    private bool _isStoppingRecording;
    private bool _isExportingAudio;
    private bool _isUpdatingPlaybackSlider;
    private bool _isDraggingPlaybackSlider;
    private TimeSpan? _pendingPlaybackDragTarget;
    private RecordingState _lastReportedRecordingState = RecordingState.Idle;
    private int _imageLoadGeneration;

    public bool IsRecordingActive => _audioRecorder.IsActive || _isStoppingRecording;

    public event EventHandler<TrayBalloonArgs>? TrayBalloonRequested;
    public event EventHandler<RecordingState>? RecordingStateChanged;
    public event EventHandler<string?>? TextExtractorHotKeyChanged;

    public void ReportUnhandledError(string message)
    {
        if (_isExiting) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isExiting)
            {
                SetStatus(L.Format("Main.Failed", string.IsNullOrWhiteSpace(message) ? "Unexpected error" : message), isError: true);
            }
        });
    }

    public MainWindow(
        SettingsService settingsService,
        HistoryService historyService,
        OpenAiCompatibleClient aiClient,
        UpdateService updateService,
        AppSettings settings,
        List<TextAction> actions,
        RecordingHistoryService? recordingHistoryService = null,
        AudioPlaybackService? audioPlaybackService = null)
    {
        InitializeComponent();

        _settingsService = settingsService;
        _historyService = historyService;
        if (recordingHistoryService is not null)
        {
            _recordingHistoryService = recordingHistoryService;
        }
        else
        {
            _recordingHistoryService = new RecordingHistoryService(_settingsService.ConfigDirectory);
            _recordingHistoryService.Load();
            _ownsRecordingHistoryService = true;
        }
        if (audioPlaybackService is not null)
        {
            _audioPlayback = audioPlaybackService;
        }
        else
        {
            _audioPlayback = new AudioPlaybackService();
            _ownsAudioPlayback = true;
        }
        _audioPlayback.StateChanged += OnAudioPlaybackStateChanged;
        _audioPlayback.PlaybackFailed += OnAudioPlaybackFailed;
        _audioPlaybackTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _audioPlaybackTimer.Tick += (_, _) => RefreshAudioPlaybackUi();
        _aiClient = aiClient;
        _updateService = updateService;
        _settings = settings;
        _settings.EnsureProfilesInitialized();
        _actions = actions;

        _speechService.SpeakingChanged += OnSpeechStateChanged;
        _audioRecorder.StatusUpdated += OnRecordingStatusUpdated;
        _audioRecorder.WarningOccurred += OnRecordingWarningOccurred;

        _historyService.Load(_settings.HistoryRetentionDays, _settings.PersistHistory);

        _renderTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(65)
        };
        _renderTimer.Tick += (_, _) =>
        {
            if (_outputDirty)
            {
                FlushOutputToUi();
            }
        };

        _hotKeyManager.HotKeyPressed += (_, _) =>
        {
            Dispatcher.BeginInvoke(() => ShowAndActivate(readClipboard: _settings.AutoReadClipboardOnHotKey));
        };
        _hotKeyManager.TextExtractorHotKeyPressed += (_, _) =>
        {
            Dispatcher.BeginInvoke(() => _ = StartScreenTextExtractionAsync(initiatedFromMainWindow: false));
        };

        ThemeService.ThemeChanged += OnThemeChanged;
        ThemeService.ApplyWindowChrome(this);

        ApplyLocalization();
        ApplySettingsToUi();
        RebuildActionButtons();
        var loadWarnings = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(_settingsService.LastLoadWarning))
        {
            loadWarnings.Add(_settingsService.LastLoadWarning);
        }

        if (!string.IsNullOrWhiteSpace(_recordingHistoryService.LastLoadWarning))
        {
            loadWarnings.Add(_recordingHistoryService.LastLoadWarning);
        }

        if (!string.IsNullOrWhiteSpace(_historyService.LastLoadWarning))
        {
            loadWarnings.Add(_historyService.LastLoadWarning);
        }

        if (loadWarnings.Count > 0)
        {
            SetStatus(L.Format("Main.Failed", string.Join("; ", loadWarnings)), isError: true);
        }
        else
        {
            SetStatus(L.Get("Main.Ready"));
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_isExiting)
        {
            return;
        }

        if (_isHistoryDrawerOpen)
        {
            UpdateHistoryDrawerLayout();
        }

        if (!_settings.RenderMarkdown || _themeRenderPending)
        {
            return;
        }

        bool hasAnswer;
        lock (_answerBuilder)
        {
            hasAnswer = _answerBuilder.Length > 0;
        }

        if (!hasAnswer)
        {
            return;
        }

        _themeRenderPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _themeRenderPending = false;
            if (!_isExiting && _settings.RenderMarkdown)
            {
                FlushOutputToUi();
            }
        });
    }

    public void InitializeHiddenForTray()
    {
        ShowInTaskbar = false;
        AttachAndRegisterHotKey();
        _memoryTrimService.ScheduleTrim(400);
        ScheduleAutoUpdateCheck();
    }

    private int _exitPrepared;

    private static void SafeDisposeCts(ref CancellationTokenSource? ctsField)
    {
        var cts = Interlocked.Exchange(ref ctsField, null);
        if (cts is null)
        {
            return;
        }

        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    public void PrepareForExit()
    {
        if (Interlocked.Exchange(ref _exitPrepared, 1) != 0)
        {
            return;
        }

        _isExiting = true;
        ThemeService.ThemeChanged -= OnThemeChanged;
        SafeDisposeCts(ref _activeCts);
        SafeDisposeCts(ref _updateCheckCts);
        SafeDisposeCts(ref _updateDownloadCts);
        SafeDisposeCts(ref _screenCaptureCts);
        try { _renderTimer.Stop(); } catch { }
        try { _audioPlaybackTimer.Stop(); } catch { }
        _speechService.SpeakingChanged -= OnSpeechStateChanged;
        try { _speechService.Dispose(); } catch { }
        _audioPlayback.StateChanged -= OnAudioPlaybackStateChanged;
        _audioPlayback.PlaybackFailed -= OnAudioPlaybackFailed;
        try { _audioPlayback.Stop(); } catch { }
        try { _audioPlayback.SetSource(null); } catch { }
        if (_ownsAudioPlayback)
        {
            try { _audioPlayback.Dispose(); } catch { }
        }
        _audioRecorder.StatusUpdated -= OnRecordingStatusUpdated;
        _audioRecorder.WarningOccurred -= OnRecordingWarningOccurred;
        try { _audioRecorder.Dispose(); } catch { }
        try { CleanupTemporaryAudioFile(_attachedAudio); } catch { }
        _attachedAudio = null;
        if (_ownsRecordingHistoryService)
        {
            try { _recordingHistoryService.Dispose(); } catch { }
        }
        try { _memoryTrimService.Dispose(); } catch { }
        try { _hotKeyManager.Dispose(); } catch { }
    }

    public static string GetCurrentAppVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            return UpdateService.NormalizeVersionDisplay(infoVer);
        }

        var ver = asm.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "1.0.0";
    }

    public void ToggleVisibilityFromTray()
    {
        if (IsVisible && WindowState != WindowState.Minimized && IsActive)
        {
            if (_settings.MinimizeToTray)
            {
                HideToTray(showTip: false);
            }
            else
            {
                WindowState = WindowState.Minimized;
            }
        }
        else
        {
            ShowAndActivate(readClipboard: false);
        }
    }

    public void OpenSettingsFromTray()
    {
        ShowAndActivate(readClipboard: false);
        OpenSettingsDialog();
    }

    public void ExtractScreenTextFromTray()
    {
        _ = StartScreenTextExtractionAsync(initiatedFromMainWindow: false, delayBeforeCaptureMs: 180);
    }

    public async void ToggleMeetingRecordingFromTray()
    {
        try
        {
            if (_audioRecorder.IsActive)
            {
                ShowAndActivate(readClipboard: false);
                await StopMeetingRecordingAsync();
            }
            else
            {
                StartMeetingRecording();
                if (!IsVisible && _audioRecorder.IsActive)
                {
                    TrayBalloonRequested?.Invoke(
                        this,
                        new TrayBalloonArgs("TrayText", L.Get("Main.RecordingStartedTrayTip")));
                }
            }
        }
        catch
        {
        }
    }

    public async void CheckUpdatesFromTray()
    {
        try
        {
            ShowAndActivate(readClipboard: false);
            await RunManualUpdateCheckAsync();
        }
        catch
        {
        }
    }

    public void ShowAndActivate(bool readClipboard)
    {
        _memoryTrimService.CancelPendingTrim();
        ThemeService.RefreshSystemThemeIfFollowing();
        ShowInTaskbar = true;

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // 确保窗口从后台可靠置前
        var wasTopmost = Topmost;
        Topmost = true;
        Activate();
        Topmost = wasTopmost;

        if (readClipboard)
        {
            TryPopulateFromClipboard(isAutoHotKey: true);
        }

        InputTextBox.Focus();
        InputTextBox.CaretIndex = InputTextBox.Text.Length;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        ThemeService.ApplyWindowChrome(this);
        AttachAndRegisterHotKey();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_suppressAutoExpandClearOnResize &&
            _historyAutoExpandedTargetWidth.HasValue &&
            Math.Abs(Width - _historyAutoExpandedTargetWidth.Value) >= 2.0)
        {
            // 用户手动拖拽调整过窗口宽度，关闭历史抽屉时不再强行恢复旧宽度
            ClearHistoryAutoExpandState();
        }

        if (_isHistoryDrawerOpen)
        {
            UpdateHistoryDrawerLayout();
        }
    }

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        if (!_suppressAutoExpandClearOnResize &&
            _historyAutoExpandedTargetLeft.HasValue &&
            Math.Abs(Left - _historyAutoExpandedTargetLeft.Value) >= 2.0)
        {
            // 用户手动拖动过窗口位置，收起历史抽屉时不再恢复原 Left 坐标
            _historyAutoExpandedBaseLeft = null;
            _historyAutoExpandedTargetLeft = null;
        }
    }

    private void Window_ContentRendered(object? sender, EventArgs e)
    {
        if (!_initialSetupChecked)
        {
            _initialSetupChecked = true;
            if (_settings.NeedsInitialSetup())
            {
                OpenInitialSetupDialog();
            }
        }

        ScheduleAutoUpdateCheck();
    }

    private void ScheduleAutoUpdateCheck()
    {
        if (_autoUpdateCheckScheduled || !_settings.AutoCheckUpdates)
        {
            return;
        }

        if (_settings.LastUpdateCheckUtc.HasValue &&
            DateTimeOffset.UtcNow - _settings.LastUpdateCheckUtc.Value < TimeSpan.FromHours(24))
        {
            return;
        }

        _autoUpdateCheckScheduled = true;
        SafeDisposeCts(ref _updateCheckCts);
        var cts = new CancellationTokenSource();
        _updateCheckCts = cts;
        var token = cts.Token;
        var settingsSnapshot = _settings.Clone();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4), token);
                var result = await _updateService.CheckForUpdatesAsync(settingsSnapshot, GetCurrentAppVersion(), token);
                if (!result.Success || token.IsCancellationRequested || _isExiting)
                {
                    return;
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isExiting || token.IsCancellationRequested)
                    {
                        return;
                    }

                    _settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
                    try
                    {
                        _settingsService.SaveSettings(_settings);
                    }
                    catch
                    {
                    }

                    if (result.HasUpdate)
                    {
                        ApplyAvailableUpdate(result);
                    }
                });
            }
            catch
            {
                // 静默后台检查失败不打扰用户
            }
        }, token);
    }

    private async Task RunManualUpdateCheckAsync()
    {
        if (!_isStreaming)
        {
            SetStatus(L.Get("Main.CheckingUpdates"));
        }

        SafeDisposeCts(ref _updateCheckCts);
        var cts = new CancellationTokenSource();
        _updateCheckCts = cts;
        var settingsSnapshot = _settings.Clone();

        var result = await _updateService.CheckForUpdatesAsync(settingsSnapshot, GetCurrentAppVersion(), cts.Token);
        if (_isExiting || cts != _updateCheckCts || cts.IsCancellationRequested)
        {
            return;
        }

        if (result.Success)
        {
            _settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
            try
            {
                _settingsService.SaveSettings(_settings);
            }
            catch
            {
            }
        }

        if (!_isStreaming)
        {
            SetStatus(result.Message, isError: !result.Success);
        }

        if (result.Success && result.HasUpdate)
        {
            ApplyAvailableUpdate(result);
            await StartInlineUpdateAsync(result);
        }
    }

    private void ApplyAvailableUpdate(UpdateCheckResult result)
    {
        _availableUpdate = result;
        UpdateBadgeText.Text = L.Format("Main.UpdateBadge", result.LatestVersion);
        UpdateBadgeButton.ToolTip = L.Format("Main.UpdateBadgeTip", result.LatestVersion);
        UpdateBadgeButton.Visibility = Visibility.Visible;
    }

    private async void UpdateBadgeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_availableUpdate is not null)
            {
                await StartInlineUpdateAsync(_availableUpdate);
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    private void CancelUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        _updateDownloadCts?.Cancel();
    }

    private async Task StartInlineUpdateAsync(UpdateCheckResult release)
    {
        if (_isUpdatingInPlace)
        {
            return;
        }

        if (IsRecordingActive)
        {
            SetStatus(L.Get("Main.UpdateBlockedRecording"), isError: true);
            return;
        }

        var preferStandalone = UpdateService.DetectIsStandaloneBuild();
        var asset = UpdateService.SelectPreferredAsset(release.Assets, preferStandalone);
        if (asset is null)
        {
            SetStatus(L.Get("Update.Failed"), isError: true);
            return;
        }

        _isUpdatingInPlace = true;
        SafeDisposeCts(ref _updateDownloadCts);
        _updateDownloadCts = new CancellationTokenSource();
        var ct = _updateDownloadCts.Token;

        var currentExePath = Environment.ProcessPath ?? string.Empty;
        var stagingDir = InPlaceUpdateService.GetStagingDirectory(currentExePath);

        UpdateBadgeButton.IsEnabled = false;
        CancelUpdateButton.Content = L.Get("Update.CancelDownload");
        CancelUpdateButton.IsEnabled = true;
        UpdateProgressBar.IsIndeterminate = asset.Size <= 0;
        UpdateProgressBar.Value = 0;
        UpdateProgressText.Text = L.Get("Update.Downloading");
        UpdateProgressBanner.Visibility = Visibility.Visible;

        var progress = new Progress<double>(pct =>
        {
            if (!_isUpdatingInPlace || ct.IsCancellationRequested) return;
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = pct;
            UpdateProgressText.Text = L.Format("Update.DownloadingProgress", pct);
        });

        var handoffStarted = false;
        try
        {
            var plan = await InPlaceUpdateService.StageAsync(
                _settings, _updateService, release, asset,
                currentExePath, stagingDir, progress, ct,
                stageMsg => Dispatcher.BeginInvoke(() =>
                {
                    if (!_isUpdatingInPlace || ct.IsCancellationRequested) return;
                    UpdateProgressBar.IsIndeterminate = true;
                    UpdateProgressText.Text = stageMsg;
                }));

            if (ct.IsCancellationRequested)
            {
                SetStatus(L.Get("Update.Cancelled"));
                return;
            }

            if (!plan.Success || plan.StagedExePath is null)
            {
                var err = plan.Message ?? L.Get("Update.Failed");
                ShowInlineUpdateFailure(err, release.ReleaseUrl);
                return;
            }

            handoffStarted = true;
            UpdateProgressBar.IsIndeterminate = true;
            UpdateProgressText.Text = plan.RequiresElevation
                ? (L.IsEnglish ? "Requesting administrator permission to replace & restart..." : "下载完成，正在请求管理员权限以替换并重启...")
                : L.Get("Update.Restarting");
            CancelUpdateButton.IsEnabled = false;

            // 让 UI 先渲染出“正在替换并重启”状态，再在后台执行文件替换/杀软重试或拉起 UAC
            await Task.Delay(50);
            var isEnglish = L.IsEnglish;
            var pid = Environment.ProcessId;
            var (ok, message) = await Task.Run(() => InPlaceUpdateService.ApplyUpdate(plan, pid, isEnglish));
            if (!ok)
            {
                handoffStarted = false;
                InPlaceUpdateService.CleanupStagingDirectory(plan.StagingDirectory);
                var err = message ?? L.Get("Update.Failed");
                ShowInlineUpdateFailure(err, release.ReleaseUrl);
                return;
            }

            await Task.Delay(150);
            if (Application.Current is App app)
            {
                app.ExitApplication();
            }
            else
            {
                Application.Current?.Shutdown(0);
            }
        }
        catch (Exception ex)
        {
            handoffStarted = false;
            ShowInlineUpdateFailure(ex.Message, release.ReleaseUrl);
        }
        finally
        {
            if (!handoffStarted)
            {
                _isUpdatingInPlace = false;
                UpdateProgressBanner.Visibility = Visibility.Collapsed;
                UpdateBadgeButton.IsEnabled = true;
            }
        }
    }

    private void ShowInlineUpdateFailure(string errorMessage, string? releaseUrl)
    {
        SetStatus(errorMessage, isError: true);
        if (!IsVisible)
        {
            return;
        }

        if (UpdateService.IsSafeWebUrl(releaseUrl))
        {
            var prompt = L.IsEnglish
                ? $"In-place update could not be completed:\n\n{errorMessage}\n\nWould you like to open the GitHub Release page in your browser to download manually?"
                : $"自动更新未能完成：\n\n{errorMessage}\n\n是否在浏览器中打开发布页手动下载？";
            var answer = MessageBox.Show(
                this,
                prompt,
                L.IsEnglish ? "Update Failed" : "更新失败",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(releaseUrl!) { UseShellExecute = true });
                }
                catch
                {
                }
            }
        }
        else
        {
            MessageBox.Show(
                this,
                errorMessage,
                L.IsEnglish ? "Update Failed" : "更新失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OpenInitialSetupDialog()
    {
        _hotKeyManager.Unregister();
        _hotKeyManager.UnregisterTextExtractor();

        var setupDialog = new ApiSetupWindow(_settings, _aiClient)
        {
            Owner = this
        };

        var result = setupDialog.ShowDialog();
        if (result == true)
        {
            _settings = setupDialog.UpdatedSettings;
            L.SetLanguage(_settings.UiLanguage);
            _settingsService.SaveSettings(_settings);

            ApplyLocalization();
            ApplySettingsToUi();
            RebuildActionButtons();

            if (setupDialog.OpenFullSettingsRequested)
            {
                OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionProxy);
                return;
            }

            SetStatus(L.Get("Main.SettingsSaved"));
        }
        else
        {
            if (!string.Equals(_settings.UiLanguage, setupDialog.UpdatedSettings.UiLanguage, StringComparison.OrdinalIgnoreCase))
            {
                _settings.UiLanguage = setupDialog.UpdatedSettings.UiLanguage;
                L.SetLanguage(_settings.UiLanguage);
                _settingsService.SaveSettings(_settings);
                ApplyLocalization();
                ApplySettingsToUi();
                RebuildActionButtons();
            }
        }

        AttachAndRegisterHotKey();
    }

    private void AttachAndRegisterHotKey()
    {
        if (!_hotKeyAttached)
        {
            _hotKeyManager.Attach(this);
            _hotKeyAttached = true;
        }

        var errors = new List<string>(2);
        var (okMain, errMain) = _hotKeyManager.Register(_settings.GlobalHotKeyEnabled, _settings.GlobalHotKey);
        if (!okMain && !string.IsNullOrWhiteSpace(errMain))
        {
            errors.Add(errMain);
        }

        var hasHotKeyConflict = _settings.GlobalHotKeyEnabled &&
                                _settings.TextExtractorHotKeyEnabled &&
                                GlobalHotKeyManager.AreSameHotKey(_settings.GlobalHotKey, _settings.TextExtractorHotKey);
        (bool Success, string? Error) ocrRegistration;
        if (hasHotKeyConflict)
        {
            _hotKeyManager.UnregisterTextExtractor();
            ocrRegistration = (false, L.Get("Settings.HotKeyConflict"));
        }
        else
        {
            ocrRegistration = _hotKeyManager.RegisterTextExtractor(
                _settings.TextExtractorHotKeyEnabled,
                _settings.TextExtractorHotKey);
        }

        if (!ocrRegistration.Success && !string.IsNullOrWhiteSpace(ocrRegistration.Error))
        {
            errors.Add(ocrRegistration.Error);
        }

        _isTextExtractorHotKeyActive = ocrRegistration.Success &&
                                       _settings.TextExtractorHotKeyEnabled &&
                                       !string.IsNullOrWhiteSpace(_settings.TextExtractorHotKey);
        TextExtractorHotKeyChanged?.Invoke(
            this,
            _isTextExtractorHotKeyActive ? _settings.TextExtractorHotKey : null);
        UpdateScreenOcrButtonLabelAndTooltip();

        if (errors.Count > 0)
        {
            SetStatus(string.Join(L.IsEnglish ? "; " : "；", errors), isError: true);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isExiting)
        {
            return;
        }

        e.Cancel = true;
        if (_settings.MinimizeToTray)
        {
            HideToTray(showTip: true);
        }
        else
        {
            ShowInTaskbar = true;
            WindowState = WindowState.Minimized;
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _settings.MinimizeToTray && !_isExiting)
        {
            HideToTray(showTip: false);
        }
    }

    private void HideToTray(bool showTip)
    {
        ShowInTaskbar = false;
        Hide();

        // 隐藏到托盘后压缩堆并裁剪工作集，大幅压低后台常驻内存
        _memoryTrimService.ScheduleTrim(350);

        if (showTip && !_shownTrayTipThisSession)
        {
            _shownTrayTipThisSession = true;
            var tip = _settings.GlobalHotKeyEnabled && !string.IsNullOrWhiteSpace(_settings.GlobalHotKey)
                ? L.Format("Main.TrayTipWithHotKey", _settings.GlobalHotKey)
                : L.Get("Main.TrayTipNoHotKey");
            TrayBalloonRequested?.Invoke(this, new TrayBalloonArgs("TrayText", tip));
        }
    }

    private void ApplyLocalization()
    {
        PinToggleButton.ToolTip = L.Get("Main.PinTip");
        SettingsButton.ToolTip = L.Get("Main.SettingsTip");
        ConfigBadgeButton.ToolTip = L.Get("Main.BadgeTip");
        HistoryToggleButton.ToolTip = L.Get("Main.HistoryTip");
        UpdateScreenOcrButtonLabelAndTooltip();
        UpdateRecordMeetingButtonState();

        InputTitleText.Text = L.Get("Main.InputTitle");
        InputCharCountText.Text = L.Format("Main.CharCount", InputTextBox.Text.Length);
        UploadFileLabel.Text = L.Get("Main.Upload");
        UploadFileButton.ToolTip = L.Get("Main.UploadTip");
        PasteInputLabel.Text = L.Get("Main.Paste");
        PasteInputButton.ToolTip = L.Get("Main.PasteTip");
        ClearInputLabel.Text = L.Get("Main.Clear");
        UpdateInputPlaceholderText();

        MicLevelLabel.Text = L.Get("Main.MicShort");
        SpeakerLevelLabel.Text = L.Get("Main.SpeakerShort");
        StopRecordingButton.Content = L.Get("Main.StopAndSave");
        RefreshRecordingUi(_audioRecorder.GetSnapshot());

        TranscribeAudioLabel.Text = L.Get("Main.TranscribeAudio");
        TranscribeAudioButton.ToolTip = L.Format("Main.TranscribeAudioTip", GetActiveSttDisplayLabel());
        RenameAudioLabel.Text = L.Get("Main.RecordingRename");
        RenameAudioButton.ToolTip = L.Get("Main.RecordingRenameTip");
        ExportAudioLabel.Text = L.Get("Main.ExportAudio");
        ExportAudioButton.ToolTip = L.Get("Main.ExportAudioTip");
        RefreshAttachedAudioUi();

        ExtractImageTextLabel.Text = L.Get("Main.ExtractImageText");
        ExtractImageTextButton.ToolTip = L.Format("Main.ExtractImageTextTip", GetActiveOcrDisplayLabel());
        RemoveImageButton.ToolTip = L.Get("Main.RemoveImageTip");
        RefreshAttachedImageUi();
        CancelButton.Content = L.Get("Main.Stop");

        UpdateOutputTitleText();
        VisionWarningTitleText.Text = L.Get("Main.VisionUnsupportedTitle");
        SwitchModelButton.Content = L.Get("Main.VisionUnsupportedSwitchModel");
        DismissVisionWarningButton.ToolTip = L.Get("Main.VisionUnsupportedDismissTip");
        DiffToggleButton.Content = L.Get("Main.DiffToggle");
        DiffToggleButton.ToolTip = L.Get("Main.DiffTip");
        MarkdownToggleButton.Content = L.Get("Main.MarkdownToggle");
        MarkdownToggleButton.ToolTip = L.Get("Main.MarkdownTip");
        SpeakToggleLabel.Text = _speechService.IsSpeaking ? L.Get("Main.StopSpeak") : L.Get("Main.Speak");
        SpeakToggleButton.ToolTip = L.Get("Main.SpeakTip");
        UseAsInputLabel.Text = L.Get("Main.UseAsInput");
        UseAsInputButton.ToolTip = L.Get("Main.UseAsInputTip");
        CopyResultLabel.Text = L.Get("Main.CopyResult");
        ReasoningExpander.Header = L.Get("Main.ReasoningHeader");
        OutputPlaceholderText.Text = L.Get("Main.OutputPlaceholder");

        HistoryDrawerTitleText.Text = L.Get("Main.HistoryDrawerTitle");
        CloseHistoryDrawerButton.Content = L.Get("Main.HistoryClose") + " ✕";
        ClearHistoryButton.Content = L.Get("Main.HistoryClearAll");
        UpdateHistoryTabVisuals();

        if (_availableUpdate is not null)
        {
            UpdateBadgeText.Text = L.Format("Main.UpdateBadge", _availableUpdate.LatestVersion);
            UpdateBadgeButton.ToolTip = L.Format("Main.UpdateBadgeTip", _availableUpdate.LatestVersion);
        }

        UpdateConfigBadge();
        RefreshHistoryList(forcePopulate: _activeHistoryTab == 0);
    }

    private void UpdateOutputTitleText()
    {
        if (_lastOutputAction is not null)
        {
            OutputTitleText.Text = L.Format("Main.OutputTitleWithAction", _lastOutputAction.GetDisplayName(L.IsEnglish));
        }
        else if (!string.IsNullOrWhiteSpace(_lastOutputActionNameOverride))
        {
            OutputTitleText.Text = L.Format("Main.OutputTitleWithAction", _lastOutputActionNameOverride);
        }
        else
        {
            OutputTitleText.Text = L.Get("Main.OutputTitle");
        }
    }

    private void ApplySettingsToUi()
    {
        Topmost = _settings.AlwaysOnTop;
        PinToggleButton.IsChecked = _settings.AlwaysOnTop;
        MarkdownToggleButton.IsChecked = _settings.RenderMarkdown;
        DiffToggleButton.IsChecked = _showDiff;
        UpdateOutputViewerMode();
    }

    private void UpdateConfigBadge()
    {
        var activeProfile = _settings.GetActiveProfile();
        var model = string.IsNullOrWhiteSpace(_settings.Model)
            ? L.Get("Main.UnconfiguredModel")
            : _settings.Model.Trim();

        var proxyLabel = _settings.ProxyMode switch
        {
            ProxyMode.Direct => L.Get("Main.ProxyDirect"),
            ProxyMode.Custom => L.Format("Main.ProxyCustom",
                _settings.ProxyProtocol.ToString().ToLowerInvariant(),
                _settings.ProxyHost,
                _settings.ProxyPort),
            _ => L.Get("Main.ProxySystem")
        };

        var profilePrefix = _settings.Profiles.Count > 1 && !string.IsNullOrWhiteSpace(activeProfile.Name)
            ? $"{activeProfile.Name} · "
            : string.Empty;
        ConfigBadgeText.Text = $"{profilePrefix}{model} · {proxyLabel} ▾";
        ConfigStatusDot.SetResourceReference(
            System.Windows.Shapes.Shape.FillProperty,
            _settings.NeedsInitialSetup() ? "ErrorFgBrush" : "StatusDotOkBrush");
        ExtractImageTextButton.ToolTip = L.Format("Main.ExtractImageTextTip", GetActiveOcrDisplayLabel());
        TranscribeAudioButton.ToolTip = L.Format("Main.TranscribeAudioTip", GetActiveSttDisplayLabel());
    }

    private void RebuildActionButtons()
    {
        ActionsWrapPanel.Children.Clear();
        var enabledActions = _actions.Where(a => a.IsEnabled && !string.IsNullOrWhiteSpace(a.Name)).ToList();

        if (enabledActions.Count == 0)
        {
            var hintBtn = new Button
            {
                Content = L.Get("Main.AddActionsHint"),
                Style = (Style)FindResource("ActionPillButtonStyle"),
                Margin = new Thickness(0, 0, 8, 6)
            };
            hintBtn.Click += (_, _) => OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionActions);
            ActionsWrapPanel.Children.Add(hintBtn);
            return;
        }

        var defaultActionId = enabledActions.Any(a => a.Id == _settings.LastActionId)
            ? _settings.LastActionId
            : enabledActions[0].Id;

        foreach (var action in enabledActions)
        {
            var isPrimary = action.Id == defaultActionId;
            var displayName = action.GetDisplayName(L.IsEnglish);
            var btn = new Button
            {
                Content = isPrimary ? $"✦ {displayName}" : displayName,
                Tag = action,
                Style = (Style)FindResource(isPrimary ? "PrimaryPillButtonStyle" : "ActionPillButtonStyle"),
                Margin = new Thickness(0, 0, 7, 6),
                IsEnabled = !_isStreaming,
                ToolTip = isPrimary ? L.Get("Main.DefaultActionTip") : L.Format("Main.RunActionTip", displayName)
            };
            btn.Click += ActionButton_Click;
            ActionsWrapPanel.Children.Add(btn);
        }
    }

    private async void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TextAction action })
        {
            await RunActionAsync(action);
        }
    }

    private async void ExtractImageTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (_attachedImage is null || _isStreaming)
        {
            return;
        }

        await RunActionAsync(TextAction.CreateImageOcrAction(L.IsEnglish));
    }

    private async void TranscribeAudioButton_Click(object sender, RoutedEventArgs e)
    {
        if (_attachedAudio is null || _isStreaming || _isStoppingRecording)
        {
            return;
        }

        await RunActionAsync(TextAction.CreateAudioTranscribeAction(L.IsEnglish));
    }

    private string GetActiveOcrDisplayLabel()
    {
        if (_settings.OcrProvider == OcrProvider.SameAsCurrent)
        {
            return string.IsNullOrWhiteSpace(_settings.Model)
                ? L.Get("Main.UnconfiguredModel")
                : _settings.Model.Trim();
        }

        var providerName = _settings.OcrProvider switch
        {
            OcrProvider.Mistral => "Mistral",
            OcrProvider.OpenRouter => "OpenRouter",
            OcrProvider.RapidOcrLocal => "RapidOCR",
            _ => "OCR"
        };
        var model = _settings.ResolveEffectiveOcrModel();
        return string.IsNullOrWhiteSpace(model) ? providerName : $"{providerName} · {model}";
    }

    private string GetActiveSttDisplayLabel()
    {
        var providerName = _settings.SttProvider switch
        {
            SttProvider.Deepgram => "Deepgram",
            SttProvider.Mistral => "Mistral",
            SttProvider.Xai => "xAI",
            SttProvider.OpenRouter => "OpenRouter",
            _ => "STT"
        };
        var model = _settings.ResolveEffectiveSttModel();
        return string.IsNullOrWhiteSpace(model) ? providerName : $"{providerName} · {model}";
    }

    private void UpdateScreenOcrButtonLabelAndTooltip()
    {
        ScreenOcrLabel.Text = L.Get("Main.ScreenOcr");
        var ocrLabel = GetActiveOcrDisplayLabel();
        ScreenOcrButton.ToolTip = _isTextExtractorHotKeyActive
            ? L.Format("Main.ScreenOcrTip", _settings.TextExtractorHotKey, ocrLabel)
            : L.Format("Main.ScreenOcrTipNoHotKey", ocrLabel);
    }

    private async void ScreenOcrButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await StartScreenTextExtractionAsync(initiatedFromMainWindow: true, delayBeforeCaptureMs: 180);
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    internal async Task StartScreenTextExtractionAsync(bool initiatedFromMainWindow, int delayBeforeCaptureMs = 0)
    {
        if (_isExiting || _isCapturingScreen)
        {
            return;
        }

        if (_isStreaming)
        {
            if (initiatedFromMainWindow || IsVisible)
            {
                SetStatus(L.Get("Main.ScreenOcrBusy"), isError: true);
            }
            else
            {
                TrayBalloonRequested?.Invoke(this, new TrayBalloonArgs("TrayText", L.Get("Main.ScreenOcrBusy")));
            }
            return;
        }

        // 先检查 OCR / 主模型配置是否就绪，避免用户框选完成后才发现未配置
        var useDedicatedOcr = _settings.OcrProvider != OcrProvider.SameAsCurrent;
        if (useDedicatedOcr && _settings.NeedsOcrSetup())
        {
            ShowAndActivate(readClipboard: false);
            SetStatus(L.Get("Main.NeedOcrConfig"), isError: true);
            OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionConnection);
            return;
        }

        if (!useDedicatedOcr)
        {
            if (_settings.NeedsInitialSetup())
            {
                ShowAndActivate(readClipboard: false);
                SetStatus(L.Get("Main.NeedConfig"), isError: true);
                OpenInitialSetupDialog();
                return;
            }

            if (string.IsNullOrWhiteSpace(_settings.BaseUrl) || string.IsNullOrWhiteSpace(_settings.Model))
            {
                ShowAndActivate(readClipboard: false);
                SetStatus(L.Get("Main.NeedConfig"), isError: true);
                OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionConnection);
                return;
            }
        }

        _isCapturingScreen = true;
        ScreenOcrButton.IsEnabled = false;
        SafeDisposeCts(ref _screenCaptureCts);
        var captureCts = new CancellationTokenSource();
        _screenCaptureCts = captureCts;

        var wasVisibleBeforeCapture = IsVisible && WindowState != WindowState.Minimized;
        var hidWindowForCapture = false;

        try
        {
            if (initiatedFromMainWindow && wasVisibleBeforeCapture)
            {
                Hide();
                hidWindowForCapture = true;
            }

            if (delayBeforeCaptureMs > 0 && ScreenCaptureProviderOverride is null)
            {
                await Task.Delay(delayBeforeCaptureMs, captureCts.Token);
            }

            var ocrLabel = GetActiveOcrDisplayLabel();
            var capture = ScreenCaptureProviderOverride is not null
                ? await ScreenCaptureProviderOverride(ocrLabel, captureCts.Token)
                : await ScreenTextCaptureService.CaptureRegionAsync(ocrLabel, captureCts.Token);

            if (_isExiting || captureCts.IsCancellationRequested || capture.Cancelled || capture.PngBytes is null || capture.PngBytes.Length == 0)
            {
                if (hidWindowForCapture && !_isExiting)
                {
                    ShowAndActivate(readClipboard: false);
                }
                return;
            }

            var displayName = L.Get("Main.ScreenOcrCaptureName");
            var loadResult = await Task.Run(
                () => ImageAttachmentService.LoadFromBytes(capture.PngBytes, displayName, ".png", L.IsEnglish),
                captureCts.Token);

            if (!loadResult.Success || loadResult.Image is null)
            {
                var err = loadResult.ErrorMessage ?? L.Get("Main.ScreenOcrBalloonFailedTitle");
                if (hidWindowForCapture || wasVisibleBeforeCapture)
                {
                    ShowAndActivate(readClipboard: false);
                    SetStatus(err, isError: true);
                }
                else
                {
                    TrayBalloonRequested?.Invoke(this, new TrayBalloonArgs(L.Get("Main.ScreenOcrBalloonFailedTitle"), err));
                }
                return;
            }

            var shouldOpenMainWindow = initiatedFromMainWindow
                || capture.ForceOpenMainWindow
                || _settings.TextExtractorOpenWindow
                || wasVisibleBeforeCapture;

            if (shouldOpenMainWindow)
            {
                ShowAndActivate(readClipboard: false);
                SetAttachedImage(loadResult.Image, loadResult.Thumbnail);
                await RunActionCoreAsync(
                    TextAction.CreateImageOcrAction(L.IsEnglish),
                    autoCopyOnComplete: _settings.TextExtractorAutoCopy,
                    inputTextOverride: string.Empty);
            }
            else
            {
                await RunBackgroundScreenOcrAsync(loadResult.Image);
            }
        }
        catch (OperationCanceledException)
        {
            if (hidWindowForCapture && !_isExiting)
            {
                ShowAndActivate(readClipboard: false);
            }
        }
        catch (Exception ex)
        {
            if (hidWindowForCapture || wasVisibleBeforeCapture)
            {
                ShowAndActivate(readClipboard: false);
                SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
            }
            else
            {
                TrayBalloonRequested?.Invoke(this, new TrayBalloonArgs(L.Get("Main.ScreenOcrBalloonFailedTitle"), ex.Message));
            }
        }
        finally
        {
            _isCapturingScreen = false;
            if (!_isExiting)
            {
                ScreenOcrButton.IsEnabled = !_isStreaming;
            }
        }
    }

    private async Task RunBackgroundScreenOcrAsync(ImageInput image)
    {
        if (_isStreaming || _isExiting)
        {
            return;
        }

        SafeDisposeCts(ref _activeCts);
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;

        var action = TextAction.CreateImageOcrAction(L.IsEnglish);
        var displayName = action.GetDisplayName(L.IsEnglish);
        var ocrLabel = GetActiveOcrDisplayLabel();
        var effectiveModel = _settings.OcrProvider == OcrProvider.SameAsCurrent
            ? _settings.Model.Trim()
            : _settings.ResolveEffectiveOcrModel();

        lock (_answerBuilder)
        {
            _answerBuilder.Clear();
            _reasoningBuilder.Clear();
        }
        _lastOutputAction = action;
        _lastOutputActionNameOverride = null;
        _lastDiffSourceText = string.Empty;
        UpdateOutputTitleText();
        SetStreamingState(true, L.Format("Main.ScreenOcrExtracting", ocrLabel));

        var sw = Stopwatch.StartNew();
        try
        {
            await _aiClient.StreamImageOcrAsync(
                _settings,
                image,
                optionalUserPrompt: string.Empty,
                chunk =>
                {
                    lock (_answerBuilder)
                    {
                        if (!string.IsNullOrEmpty(chunk.ReasoningDelta))
                        {
                            _reasoningBuilder.Append(chunk.ReasoningDelta);
                        }
                        if (!string.IsNullOrEmpty(chunk.AnswerDelta))
                        {
                            _answerBuilder.Append(chunk.AnswerDelta);
                        }
                    }
                },
                ct);

            sw.Stop();
            string finalAnswer;
            string finalReasoning;
            lock (_answerBuilder)
            {
                finalAnswer = _answerBuilder.ToString().Trim();
                finalReasoning = _reasoningBuilder.ToString();
            }

            FlushOutputToUi();

            if (string.IsNullOrWhiteSpace(finalAnswer))
            {
                SetStreamingState(false, L.Get("Main.ScreenOcrBalloonNoTextBody"), isError: true);
                TrayBalloonRequested?.Invoke(
                    this,
                    new TrayBalloonArgs(L.Get("Main.ScreenOcrBalloonNoTextTitle"), L.Get("Main.ScreenOcrBalloonNoTextBody")));
                return;
            }

            if (_settings.HistoryRetentionDays > 0)
            {
                var historyInput = BuildHistoryInputSummary(string.Empty, image, null);
                await _historyService.AddRecordAsync(
                    new HistoryEntry
                    {
                        TimestampUtc = DateTimeOffset.UtcNow,
                        ActionId = action.Id,
                        ActionName = displayName,
                        Model = effectiveModel,
                        InputText = historyInput,
                        OutputText = finalAnswer,
                        ReasoningText = finalReasoning,
                        ElapsedSeconds = sw.Elapsed.TotalSeconds
                    },
                    _settings.HistoryRetentionDays,
                    _settings.PersistHistory);
                RefreshHistoryList();
            }

            var copied = _settings.TextExtractorAutoCopy && TryCopyToClipboardWithRetry(finalAnswer);
            SetStreamingState(
                false,
                copied
                    ? L.Format("Main.ScreenOcrDoneCopied", sw.Elapsed.TotalSeconds)
                    : L.Format("Main.DoneElapsed", sw.Elapsed.TotalSeconds));

            var singleLinePreview = finalAnswer
                .Replace("\r", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal)
                .Trim();
            if (singleLinePreview.Length > 72)
            {
                singleLinePreview = singleLinePreview[..72] + "…";
            }

            var balloonTitle = copied
                ? L.Get("Main.ScreenOcrBalloonTitle")
                : L.Get("Main.ScreenOcrBalloonNotCopiedTitle");
            var balloonBody = copied
                ? L.Format("Main.ScreenOcrBalloonBody", finalAnswer.Length, singleLinePreview)
                : L.Format("Main.ScreenOcrBalloonNotCopiedBody", finalAnswer.Length, singleLinePreview);
            TrayBalloonRequested?.Invoke(this, new TrayBalloonArgs(balloonTitle, balloonBody));
        }
        catch (OperationCanceledException)
        {
            SetStreamingState(false, L.Get("Main.Stopped"));
        }
        catch (Exception ex)
        {
            SetStreamingState(false, L.Format("Main.Failed", ex.Message), isError: true);
            TrayBalloonRequested?.Invoke(
                this,
                new TrayBalloonArgs(L.Get("Main.ScreenOcrBalloonFailedTitle"), ex.Message));
        }
    }

    private static bool TryCopyToClipboardWithRetry(string text)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch
            {
                if (attempt < 3)
                {
                    Thread.Sleep(40);
                }
            }
        }

        return false;
    }

    private Task RunActionAsync(TextAction action)
        => RunActionCoreAsync(action, autoCopyOnComplete: false, inputTextOverride: null);

    private async Task RunActionCoreAsync(TextAction action, bool autoCopyOnComplete, string? inputTextOverride)
    {
        if (_isStreaming)
        {
            return;
        }

        var inputText = inputTextOverride ?? InputTextBox.Text;
        var attachedImage = _attachedImage;
        var attachedAudio = _attachedAudio;
        if (string.IsNullOrWhiteSpace(inputText) && attachedImage is null && attachedAudio is null)
        {
            SetStatus(L.Get("Main.NeedInput"), isError: true);
            InputTextBox.Focus();
            return;
        }

        var isPureOcrAction = action.Id == TextAction.BuiltInOcrActionId && attachedImage is not null;
        var isPureSttAction = action.Id == TextAction.BuiltInSttActionId && attachedAudio is not null;
        var useDedicatedOcr = attachedImage is not null && !isPureSttAction && _settings.OcrProvider != OcrProvider.SameAsCurrent;
        var cachedRecordingTranscript = !isPureSttAction && !isPureOcrAction && attachedAudio is { RecordingId.Length: > 0 }
            ? _recordingHistoryService.GetById(attachedAudio.RecordingId)?.TranscriptText?.Trim()
            : null;
        var hasReusableTranscript = !string.IsNullOrWhiteSpace(cachedRecordingTranscript);
        var useAudioStt = attachedAudio is not null && !isPureOcrAction && !hasReusableTranscript;

        if (useAudioStt && _settings.NeedsSttSetup())
        {
            SetStatus(L.Get("Main.NeedSttConfig"), isError: true);
            OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionConnection);
            return;
        }

        if (useDedicatedOcr && _settings.NeedsOcrSetup())
        {
            SetStatus(L.Get("Main.NeedOcrConfig"), isError: true);
            OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionConnection);
            return;
        }

        var needsMainAi = !isPureSttAction && (!isPureOcrAction || !useDedicatedOcr);
        if (needsMainAi)
        {
            if (_settings.NeedsInitialSetup())
            {
                SetStatus(L.Get("Main.NeedConfig"), isError: true);
                OpenInitialSetupDialog();
                return;
            }

            if (string.IsNullOrWhiteSpace(_settings.BaseUrl) || string.IsNullOrWhiteSpace(_settings.Model))
            {
                SetStatus(L.Get("Main.NeedConfig"), isError: true);
                OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionConnection);
                return;
            }
        }

        if (action.Id != TextAction.BuiltInOcrActionId &&
            action.Id != TextAction.BuiltInSttActionId &&
            _settings.LastActionId != action.Id)
        {
            _settings.LastActionId = action.Id;
            try
            {
                _settingsService.SaveSettings(_settings);
            }
            catch
            {
            }
        }

        SafeDisposeCts(ref _activeCts);
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;

        _speechService.Stop();
        HideVisionWarning();
        _answerBuilder.Clear();
        _reasoningBuilder.Clear();
        _outputDirty = false;
        _lastDiffSourceText = inputText;
        _lastOutputAction = action;
        _lastOutputActionNameOverride = null;
        var displayName = action.GetDisplayName(L.IsEnglish);
        ReasoningExpander.Visibility = Visibility.Collapsed;
        ReasoningExpander.IsExpanded = false;
        ReasoningTextBox.Clear();
        UpdateOutputTitleText();
        FlushOutputToUi();

        SetStreamingState(true, L.Format("Main.RunningAction", displayName));
        _renderTimer.Start();
        var sw = Stopwatch.StartNew();

        void HandleChunk(StreamChunk chunk)
        {
            lock (_answerBuilder)
            {
                if (!string.IsNullOrEmpty(chunk.AnswerDelta))
                {
                    _answerBuilder.Append(chunk.AnswerDelta);
                }

                if (!string.IsNullOrEmpty(chunk.ReasoningDelta))
                {
                    _reasoningBuilder.Append(chunk.ReasoningDelta);
                }

                _outputDirty = true;
            }
        }

        try
        {
            var effectiveHistoryModel = _settings.Model;
            string? sttTranscript = null;

            var shouldSplitChannels = useAudioStt
                && _settings.SttDiarize
                && _settings.SttLocalChannelSplit
                && _settings.SttProvider != SttProvider.Deepgram
                && attachedAudio is { EffectiveDualRoleStereo: true };

            if (isPureSttAction)
            {
                var sttModelName = _settings.ResolveEffectiveSttModel();
                effectiveHistoryModel = string.IsNullOrWhiteSpace(sttModelName)
                    ? GetActiveSttDisplayLabel()
                    : sttModelName;
                SetStatus(L.Format("Main.RunningSttStep", GetActiveSttDisplayLabel()), isBusy: true);
                var slices = await MeetingAudioRecorder.PrepareTranscriptionSlicesAsync(
                    attachedAudio!, _settings.SttProvider, ct,
                    splitStereoChannels: shouldSplitChannels);
                var transcript = await _sttClient.TranscribeSlicesAsync(
                    _settings,
                    slices,
                    progressMsg => Dispatcher.BeginInvoke(() => SetStatus(progressMsg, isBusy: true)),
                    ct);
                sttTranscript = transcript;
                HandleChunk(new StreamChunk(transcript, string.Empty));
            }
            else if (useAudioStt || hasReusableTranscript)
            {
                // 附带音频 + 文本操作（总结/翻译/润色等）：
                // 若该持久化录音已有转写稿且非显式重转写，直接复用已有文字稿；否则先调用 STT 转写，再交由主 AI 模型提炼
                string transcript;
                if (useAudioStt)
                {
                    SetStatus(L.Format("Main.RunningSttStep", GetActiveSttDisplayLabel()), isBusy: true);
                    var slices = await MeetingAudioRecorder.PrepareTranscriptionSlicesAsync(
                        attachedAudio!, _settings.SttProvider, ct,
                        splitStereoChannels: shouldSplitChannels);
                    transcript = await _sttClient.TranscribeSlicesAsync(
                        _settings,
                        slices,
                        progressMsg => Dispatcher.BeginInvoke(() => SetStatus(progressMsg, isBusy: true)),
                        ct);
                    sttTranscript = transcript;
                }
                else
                {
                    transcript = cachedRecordingTranscript!;
                }

                string? ocrExtracted = null;
                if (attachedImage is not null && useDedicatedOcr)
                {
                    SetStatus(L.Format("Main.RunningOcrStep", GetActiveOcrDisplayLabel()), isBusy: true);
                    var ocrText = new StringBuilder();
                    await _aiClient.StreamImageOcrAsync(
                        _settings,
                        attachedImage,
                        string.Empty,
                        chunk =>
                        {
                            if (!string.IsNullOrEmpty(chunk.AnswerDelta))
                            {
                                ocrText.Append(chunk.AnswerDelta);
                            }
                        },
                        ct);
                    var extracted = ocrText.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(extracted))
                    {
                        ocrExtracted = extracted;
                    }
                }

                var inputHasPrefilledRestoredTranscript =
                    !string.IsNullOrWhiteSpace(inputText) &&
                    attachedAudio is { RecordingId.Length: > 0 } &&
                    string.Equals(_restoredTranscriptPrefilledRecordingId, attachedAudio.RecordingId, StringComparison.Ordinal) &&
                    IsTranscriptDerivedInput(inputText, transcript);

                var combinedInput = BuildInputWithTranscript(
                    inputText,
                    ocrExtracted,
                    transcript,
                    preferInputAsTranscript: inputHasPrefilledRestoredTranscript);
                _lastDiffSourceText = inputHasPrefilledRestoredTranscript ? inputText : transcript;

                SetStatus(L.Format("Main.RunningAction", displayName), isBusy: true);
                await _aiClient.StreamActionAsync(
                    _settings,
                    action,
                    combinedInput,
                    image: useDedicatedOcr ? null : attachedImage,
                    HandleChunk,
                    ct);
            }
            else if (isPureOcrAction && useDedicatedOcr)
            {
                effectiveHistoryModel = _settings.ResolveEffectiveOcrModel();
                await _aiClient.StreamImageOcrAsync(
                    _settings,
                    attachedImage!,
                    inputText,
                    HandleChunk,
                    ct);
            }
            else if (attachedImage is not null && useDedicatedOcr)
            {
                // 独立 OCR 模式 + 文本操作（翻译/总结等）：先用 OCR 模型提取文字，再交由当前主 AI 模型处理
                SetStatus(L.Format("Main.RunningOcrStep", GetActiveOcrDisplayLabel()), isBusy: true);
                var ocrTextBuilder = new StringBuilder();
                await _aiClient.StreamImageOcrAsync(
                    _settings,
                    attachedImage,
                    optionalUserPrompt: null,
                    chunk =>
                    {
                        if (!string.IsNullOrEmpty(chunk.AnswerDelta))
                        {
                            ocrTextBuilder.Append(chunk.AnswerDelta);
                        }
                    },
                    ct);

                var extractedText = ocrTextBuilder.ToString().Trim();
                var combinedInput = string.IsNullOrWhiteSpace(inputText)
                    ? extractedText
                    : $"{inputText.Trim()}\n\n{extractedText}";
                _lastDiffSourceText = extractedText;

                SetStatus(L.Format("Main.RunningAction", displayName), isBusy: true);
                await _aiClient.StreamActionAsync(
                    _settings,
                    action,
                    combinedInput,
                    image: null,
                    HandleChunk,
                    ct);
            }
            else
            {
                await _aiClient.StreamActionAsync(
                    _settings,
                    action,
                    inputText,
                    attachedImage,
                    HandleChunk,
                    ct);
            }

            sw.Stop();
            _renderTimer.Stop();
            FlushOutputToUi();

            // 记录最近成功操作（按保留天数清理，星标记录豁免）；图片和音频不落盘仅记录轻量标记
            string finalAnswer;
            string finalReasoning;
            lock (_answerBuilder)
            {
                finalAnswer = _answerBuilder.ToString();
                finalReasoning = _reasoningBuilder.ToString();
            }

            // 若当前处理的是永久保存的会议录音，将转写文字稿 / AI 纪要同步写回会议录音历史（不受文字历史保留天数限制）
            if (!string.IsNullOrWhiteSpace(finalAnswer) &&
                attachedAudio is { RecordingId.Length: > 0 } persistentAudio)
            {
                if (isPureSttAction)
                {
                    await _recordingHistoryService.UpdateContentAsync(
                        persistentAudio.RecordingId,
                        transcriptText: finalAnswer,
                        model: effectiveHistoryModel);
                }
                else if (useAudioStt || hasReusableTranscript)
                {
                    await _recordingHistoryService.UpdateContentAsync(
                        persistentAudio.RecordingId,
                        transcriptText: useAudioStt ? sttTranscript : null,
                        summaryText: finalAnswer,
                        summaryActionName: displayName,
                        model: effectiveHistoryModel);
                }

                RefreshHistoryList();
            }

            var historyInputText = BuildHistoryInputSummary(
                inputText,
                isPureSttAction ? null : attachedImage,
                isPureOcrAction ? null : attachedAudio);

            // 持久化会议录音的文字稿已写回会议录音历史，无需在普通文字历史中重复保存
            var transcriptStoredInRecording = isPureSttAction && attachedAudio is { RecordingId.Length: > 0 };

            var historySaveResult = new HistoryOperationResult(true);
            if (!string.IsNullOrWhiteSpace(finalAnswer) &&
                _settings.HistoryRetentionDays > 0 &&
                !transcriptStoredInRecording)
            {
                historySaveResult = await _historyService.AddRecordAsync(
                    new HistoryEntry
                    {
                        TimestampUtc = DateTimeOffset.UtcNow,
                        ActionId = action.Id,
                        ActionName = displayName,
                        Model = effectiveHistoryModel,
                        InputText = historyInputText,
                        OutputText = finalAnswer,
                        ReasoningText = finalReasoning,
                        ElapsedSeconds = sw.Elapsed.TotalSeconds
                    },
                    _settings.HistoryRetentionDays,
                    _settings.PersistHistory);
                RefreshHistoryList();
            }

            var autoCopied = autoCopyOnComplete &&
                             !string.IsNullOrWhiteSpace(finalAnswer) &&
                             TryCopyToClipboardWithRetry(finalAnswer.Trim());

            if (historySaveResult.Success)
            {
                SetStreamingState(
                    false,
                    autoCopied
                        ? L.Format("Main.ScreenOcrDoneCopied", sw.Elapsed.TotalSeconds)
                        : L.Format("Main.DoneElapsed", sw.Elapsed.TotalSeconds));
            }
            else
            {
                SetStreamingState(
                    false,
                    L.Format("Main.DoneHistorySaveFailed", sw.Elapsed.TotalSeconds, historySaveResult.ErrorMessage ?? string.Empty),
                    isError: true);
            }
        }
        catch (OperationCanceledException)
        {
            _renderTimer.Stop();
            FlushOutputToUi();
            SetStreamingState(false, L.Get("Main.Stopped"));
        }
        catch (OpenAiClientException ex)
        {
            _renderTimer.Stop();
            FlushOutputToUi();
            if (ex.IsVisionUnsupported)
            {
                ShowVisionWarning(ex.Message);
                SetStreamingState(false, L.Get("Main.VisionUnsupportedStatus"), isError: true);
            }
            else
            {
                SetStreamingState(false, ex.Message, isError: true);
            }
        }
        catch (Exception ex)
        {
            _renderTimer.Stop();
            FlushOutputToUi();
            SetStreamingState(false, L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    internal static bool IsTranscriptDerivedInput(string inputText, string transcript)
    {
        var input = (inputText ?? string.Empty).Trim();
        var source = (transcript ?? string.Empty).Trim();
        if (input.Length == 0 || source.Length == 0)
        {
            return false;
        }

        if (input.Contains(source, StringComparison.Ordinal))
        {
            return true;
        }

        var prefix = CommonPrefixLength(input, source);
        var suffix = CommonSuffixLength(input, source);

        // 保留说话人/时间戳等前缀或后缀的改写视为文字稿编辑
        if (input.Length >= 12 && (prefix >= 4 || suffix >= 4))
        {
            var minimumDerivedLength = Math.Max(12, (int)Math.Ceiling(source.Length * 0.25));
            if (input.Length >= minimumDerivedLength || prefix >= 8 || suffix >= 8)
            {
                return true;
            }
        }

        // 与原文字稿长度相近的整篇改写也视为文字稿编辑；短指令或长指令则应另附完整文字稿
        return input.Length >= 16 &&
               input.Length >= (int)Math.Ceiling(source.Length * 0.85) &&
               input.Length <= source.Length * 1.5;
    }

    private static int CommonPrefixLength(string a, string b)
    {
        var max = Math.Min(a.Length, b.Length);
        var i = 0;
        while (i < max && char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[i]))
        {
            i++;
        }

        return i;
    }

    private static int CommonSuffixLength(string a, string b)
    {
        var max = Math.Min(a.Length, b.Length);
        var i = 0;
        while (i < max && char.ToLowerInvariant(a[a.Length - 1 - i]) == char.ToLowerInvariant(b[b.Length - 1 - i]))
        {
            i++;
        }

        return i;
    }

    internal static string BuildInputWithTranscript(
        string inputText,
        string? ocrText,
        string transcript,
        bool preferInputAsTranscript = false)
    {
        var extraParts = new List<string>(3);
        var trimmedInput = (inputText ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(trimmedInput))
        {
            extraParts.Add(trimmedInput);
        }

        if (!string.IsNullOrWhiteSpace(ocrText))
        {
            extraParts.Add(ocrText.Trim());
        }

        var trimmedTranscript = (transcript ?? string.Empty).Trim();
        var shouldSkipTranscript =
            (preferInputAsTranscript && !string.IsNullOrWhiteSpace(trimmedInput)) ||
            (!string.IsNullOrWhiteSpace(trimmedInput) &&
             !string.IsNullOrWhiteSpace(trimmedTranscript) &&
             trimmedInput.Contains(trimmedTranscript, StringComparison.Ordinal));

        if (!string.IsNullOrWhiteSpace(trimmedTranscript) && !shouldSkipTranscript)
        {
            extraParts.Add(trimmedTranscript);
        }

        return string.Join("\n\n", extraParts);
    }

    private static string BuildHistoryInputSummary(string inputText, ImageInput? attachedImage, AudioAttachment? attachedAudio = null)
    {
        var tags = new List<string>(2);
        if (attachedAudio is not null)
        {
            tags.Add($"[{L.Get("Main.HistoryAudioTag")}: {attachedAudio.DisplayName}]");
        }

        if (attachedImage is not null)
        {
            tags.Add($"[{L.Get("Main.HistoryImageTag")}: {attachedImage.DisplayName}]");
        }

        if (tags.Count == 0)
        {
            return inputText;
        }

        var prefix = string.Join(" ", tags);
        return string.IsNullOrWhiteSpace(inputText) ? prefix : $"{prefix}\n{inputText}";
    }

    private void ShowVisionWarning(string detailMessage)
    {
        VisionWarningTitleText.Text = L.Get("Main.VisionUnsupportedTitle");
        VisionWarningDetailText.Text = detailMessage;
        VisionWarningBanner.Visibility = Visibility.Visible;
    }

    private void HideVisionWarning()
    {
        VisionWarningBanner.Visibility = Visibility.Collapsed;
        VisionWarningDetailText.Text = string.Empty;
    }

    private void SwitchModelButton_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionConnection);
    }

    private void DismissVisionWarningButton_Click(object sender, RoutedEventArgs e)
    {
        HideVisionWarning();
    }

    private void FlushOutputToUi(bool forceDiff = false)
    {
        string answer;
        string reasoning;
        lock (_answerBuilder)
        {
            answer = _answerBuilder.ToString();
            reasoning = _reasoningBuilder.ToString();
            _outputDirty = false;
        }

        if (!string.IsNullOrEmpty(reasoning))
        {
            ReasoningExpander.Visibility = Visibility.Visible;
            ReasoningTextBox.Text = reasoning;
        }
        else
        {
            ReasoningExpander.Visibility = Visibility.Collapsed;
            ReasoningTextBox.Clear();
        }

        OutputPlaceholderText.Visibility = string.IsNullOrEmpty(answer) ? Visibility.Visible : Visibility.Collapsed;
        PlainOutputTextBox.Text = answer;

        if (_showDiff)
        {
            var now = DateTime.UtcNow;
            if (!forceDiff && _isStreaming && (now - _lastDiffRenderUtc).TotalMilliseconds < 350)
            {
                // 流式输出期间对 O(N×M) LCS Diff 降频，避免每 65ms 触发高频大数组分配
                _outputDirty = true;
                return;
            }

            _lastDiffRenderUtc = now;
            MarkdownViewer.Document = DiffFlowRenderer.Render(_lastDiffSourceText ?? InputTextBox.Text, answer);
        }
        else if (_settings.RenderMarkdown)
        {
            MarkdownViewer.Document = MarkdownFlowRenderer.Render(answer);
        }
    }

    private void SetStreamingState(bool streaming, string status, bool isError = false)
    {
        var wasStreaming = _isStreaming;
        _isStreaming = streaming;
        CancelButton.Visibility = streaming ? Visibility.Visible : Visibility.Collapsed;
        ScreenOcrButton.IsEnabled = !streaming && !_isCapturingScreen;
        UploadFileButton.IsEnabled = !streaming;
        PasteInputButton.IsEnabled = !streaming;
        ClearInputButton.IsEnabled = !streaming;
        ExtractImageTextButton.IsEnabled = !streaming && _attachedImage is not null;
        RemoveImageButton.IsEnabled = !streaming;
        TranscribeAudioButton.IsEnabled = !streaming && _attachedAudio is not null && !_isStoppingRecording;
        RenameAudioButton.IsEnabled = !streaming && _attachedAudio is { RecordingId.Length: > 0 } && !_isStoppingRecording;
        ExportAudioButton.IsEnabled = !streaming && _attachedAudio is not null && !_isStoppingRecording;
        RefreshAudioPlaybackUi();
        SetStatus(status, isError, isBusy: streaming);
        RebuildActionButtons();
        if (wasStreaming && !streaming && _showDiff)
        {
            FlushOutputToUi(forceDiff: true);
        }
    }

    private void SetStatus(string text, bool isError = false, bool isBusy = false)
    {
        StatusTextBlock.Text = text;
        StatusTextBlock.ToolTip = text;
        StatusTextBlock.SetResourceReference(
            TextBlock.ForegroundProperty,
            isError ? "ErrorFgBrush" : "TextSecondaryBrush");
        StatusDot.SetResourceReference(
            System.Windows.Shapes.Shape.FillProperty,
            isError ? "ErrorFgBrush" : isBusy ? "AccentBrush" : "StatusDotOkBrush");
    }

    // --- History Drawer Logic ---

    private void HistoryToggleButton_Click(object sender, RoutedEventArgs e)
    {
        SetHistoryDrawerOpen(HistoryToggleButton.IsChecked == true);
    }

    private void CloseHistoryDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        SetHistoryDrawerOpen(false);
    }

    private void HistoryTabTextButton_Click(object sender, RoutedEventArgs e)
    {
        SwitchHistoryTab(0);
    }

    private void HistoryTabRecordingsButton_Click(object sender, RoutedEventArgs e)
    {
        SwitchHistoryTab(1);
    }

    internal void SwitchHistoryTab(int tabIndex)
    {
        _activeHistoryTab = tabIndex == 1 ? 1 : 0;
        _reclickCandidateEntry = null;
        _reclickCandidateRecording = null;
        UpdateHistoryTabVisuals();
        RefreshHistoryList(forcePopulate: true);
    }

    private void UpdateHistoryTabVisuals()
    {
        var isRecordings = _activeHistoryTab == 1;
        HistoryTabTextButton.IsChecked = !isRecordings;
        HistoryTabRecordingsButton.IsChecked = isRecordings;

        var recCount = _recordingHistoryService.Count;
        var textCount = _historyService.Count;
        HistoryTabTextButton.Content = textCount > 0
            ? $"{L.Get("Main.HistoryTabText")} ({textCount})"
            : L.Get("Main.HistoryTabText");
        HistoryTabRecordingsButton.Content = recCount > 0
            ? $"{L.Get("Main.HistoryTabRecordings")} ({recCount})"
            : L.Get("Main.HistoryTabRecordings");

        HistoryListBox.Visibility = isRecordings ? Visibility.Collapsed : Visibility.Visible;
        RecordingsListBox.Visibility = isRecordings ? Visibility.Visible : Visibility.Collapsed;
        HistoryStarFilterButton.Visibility = isRecordings ? Visibility.Collapsed : Visibility.Visible;
        HistorySearchPlaceholder.Text = isRecordings
            ? L.Get("Main.HistoryRecordingsSearchPlaceholder")
            : L.Get("Main.HistorySearchPlaceholder");
        HistoryLimitFooterButton.ToolTip = isRecordings
            ? L.Get("Main.RecordingsFooterTip")
            : L.Get("Main.HistoryLimitTip");
    }

    private void SetHistoryDrawerOpen(bool open)
    {
        var wasOpen = _isHistoryDrawerOpen;
        _isHistoryDrawerOpen = open;
        _reclickCandidateEntry = null;
        _reclickCandidateRecording = null;
        HistoryToggleButton.IsChecked = open;

        double? overrideWidth = null;
        if (!wasOpen && open)
        {
            overrideWidth = TryAutoExpandForHistoryDrawer();
        }
        else if (wasOpen && !open)
        {
            TryRestoreWidthAfterHistoryDrawer();
        }

        HistoryDrawerBorder.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        UpdateHistoryDrawerLayout(overrideWidth);

        if (open)
        {
            RefreshHistoryList(forcePopulate: true);
            HistorySearchTextBox.Focus();
        }
    }

    private void ClearHistoryAutoExpandState()
    {
        _historyAutoExpandedBaseWidth = null;
        _historyAutoExpandedBaseLeft = null;
        _historyAutoExpandedTargetLeft = null;
        _historyAutoExpandedTargetWidth = null;
    }

    private Rect GetCurrentMonitorWorkAreaDip()
    {
        if (WorkAreaProviderOverride is { } overrideProvider)
        {
            return overrideProvider();
        }

        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var screen = System.Windows.Forms.Screen.FromHandle(hwnd);
                var wa = screen.WorkingArea;
                var source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget is { } ct)
                {
                    var topLeft = ct.TransformFromDevice.Transform(new Point(wa.Left, wa.Top));
                    var bottomRight = ct.TransformFromDevice.Transform(new Point(wa.Right, wa.Bottom));
                    var w = bottomRight.X - topLeft.X;
                    var h = bottomRight.Y - topLeft.Y;
                    if (w > 200 && h > 200)
                    {
                        return new Rect(topLeft.X, topLeft.Y, w, h);
                    }
                }
            }
        }
        catch
        {
        }

        return SystemParameters.WorkArea;
    }

    private double? TryAutoExpandForHistoryDrawer()
    {
        if (WindowState != WindowState.Normal)
        {
            ClearHistoryAutoExpandState();
            return null;
        }

        var currentWidth = ActualWidth > 0 ? ActualWidth : Width;
        if (double.IsNaN(currentWidth) || currentWidth >= HistoryDrawerDockMinWidth)
        {
            ClearHistoryAutoExpandState();
            return null;
        }

        var workArea = GetCurrentMonitorWorkAreaDip();
        var maxFitWidth = Math.Max(MinWidth, workArea.Width - 16);
        var desiredWidth = Math.Min(
            Math.Max(currentWidth + HistoryDrawerDockedWidth, HistoryDrawerDockMinWidth),
            maxFitWidth);

        // 仅当屏幕空间足以放下并排停靠（>= HistoryDrawerDockMinWidth）时自动加宽；否则保持宽度走带半透明遮罩的浮层模式
        if (desiredWidth < HistoryDrawerDockMinWidth || desiredWidth <= currentWidth + 1)
        {
            ClearHistoryAutoExpandState();
            return null;
        }

        _suppressAutoExpandClearOnResize = true;
        try
        {
            _historyAutoExpandedBaseWidth = currentWidth;
            _historyAutoExpandedBaseLeft = null;
            _historyAutoExpandedTargetLeft = null;

            Width = desiredWidth;
            _historyAutoExpandedTargetWidth = Width;

            if (!double.IsNaN(Left) && Left + Width > workArea.Right)
            {
                var origLeft = Left;
                var shiftedLeft = Math.Max(workArea.Left, workArea.Right - Width);
                if (Math.Abs(shiftedLeft - origLeft) >= 1.0)
                {
                    _historyAutoExpandedBaseLeft = origLeft;
                    Left = shiftedLeft;
                    _historyAutoExpandedTargetLeft = Left;
                }
            }

            return Width;
        }
        finally
        {
            _suppressAutoExpandClearOnResize = false;
        }
    }

    private void TryRestoreWidthAfterHistoryDrawer()
    {
        if (!_historyAutoExpandedBaseWidth.HasValue)
        {
            return;
        }

        var baseWidth = _historyAutoExpandedBaseWidth.Value;
        var baseLeft = _historyAutoExpandedBaseLeft;
        var targetLeft = _historyAutoExpandedTargetLeft;
        var targetWidth = _historyAutoExpandedTargetWidth;
        ClearHistoryAutoExpandState();

        if (WindowState != WindowState.Normal)
        {
            return;
        }

        if (targetWidth.HasValue && Math.Abs(Width - targetWidth.Value) >= 2.0)
        {
            return;
        }

        _suppressAutoExpandClearOnResize = true;
        try
        {
            Width = Math.Max(MinWidth, baseWidth);
            if (baseLeft.HasValue &&
                targetLeft.HasValue &&
                !double.IsNaN(Left) &&
                Math.Abs(Left - targetLeft.Value) < 2.0)
            {
                Left = baseLeft.Value;
            }
        }
        finally
        {
            _suppressAutoExpandClearOnResize = false;
        }
    }

    private void HistoryOverlayScrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isHistoryDrawerOpen)
        {
            SetHistoryDrawerOpen(false);
        }
    }

    internal const double HistoryDrawerDockedWidth = 298;
    internal const double HistoryDrawerDockMinWidth = 920;

    private void UpdateHistoryDrawerLayout(double? overrideWidth = null)
    {
        if (!_isHistoryDrawerOpen)
        {
            HistoryColumn.Width = new GridLength(0);
            Grid.SetColumn(HistoryDrawerBorder, 1);
            HistoryDrawerBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            HistoryDrawerBorder.Width = double.NaN;
            HistoryDrawerBorder.Effect = null;
            HistoryDrawerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushLight");
            KeyboardNavigation.SetTabNavigation(HistoryDrawerBorder, KeyboardNavigationMode.Continue);
            if (MainWorkspaceGrid is not null)
            {
                KeyboardNavigation.SetTabNavigation(MainWorkspaceGrid, KeyboardNavigationMode.Continue);
            }
            if (HistoryOverlayScrim is not null)
            {
                HistoryOverlayScrim.Visibility = Visibility.Collapsed;
            }
            return;
        }

        // 宽屏并排停靠（保证主区至少保留 ~620px 避免挤压变形），窄屏改为带半透明遮罩的右侧浮层覆盖
        var effectiveWidth = overrideWidth ?? (ActualWidth > 0 ? ActualWidth : Width);
        if (effectiveWidth >= HistoryDrawerDockMinWidth)
        {
            HistoryColumn.Width = new GridLength(HistoryDrawerDockedWidth);
            Grid.SetColumn(HistoryDrawerBorder, 1);
            HistoryDrawerBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            HistoryDrawerBorder.Width = double.NaN;
            HistoryDrawerBorder.Effect = null;
            HistoryDrawerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushLight");
            KeyboardNavigation.SetTabNavigation(HistoryDrawerBorder, KeyboardNavigationMode.Continue);
            if (MainWorkspaceGrid is not null)
            {
                KeyboardNavigation.SetTabNavigation(MainWorkspaceGrid, KeyboardNavigationMode.Continue);
            }
            if (HistoryOverlayScrim is not null)
            {
                HistoryOverlayScrim.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            HistoryColumn.Width = new GridLength(0);
            Grid.SetColumn(HistoryDrawerBorder, 0);
            HistoryDrawerBorder.HorizontalAlignment = HorizontalAlignment.Right;
            HistoryDrawerBorder.Width = Math.Clamp(effectiveWidth - 40, 240, 300);
            HistoryDrawerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderStrongBrush");
            HistoryDrawerBorder.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = System.Windows.Media.Colors.Black,
                BlurRadius = 22,
                ShadowDepth = 0,
                Opacity = ThemeService.IsDark ? 0.45 : 0.18,
                Direction = 180
            };
            KeyboardNavigation.SetTabNavigation(HistoryDrawerBorder, KeyboardNavigationMode.Cycle);
            if (MainWorkspaceGrid is not null)
            {
                KeyboardNavigation.SetTabNavigation(MainWorkspaceGrid, KeyboardNavigationMode.None);
            }
            if (HistoryOverlayScrim is not null)
            {
                HistoryOverlayScrim.Background = ThemeService.IsDark ? OverlayScrimDarkBrush : OverlayScrimLightBrush;
                HistoryOverlayScrim.Visibility = Visibility.Visible;
            }
        }
    }

    private void UpdateHistoryHeaderAndFooter()
    {
        var totalText = _historyService.Count;
        var starredText = _historyService.StarredCount;
        var totalRecordings = _recordingHistoryService.Count;
        var days = AppSettings.ClampHistoryRetentionDays(_settings.HistoryRetentionDays);
        HistoryToggleLabel.Text = totalText > 0
            ? L.Format("Main.HistoryWithCount", totalText)
            : L.Get("Main.History");

        HistoryStarFilterButton.IsChecked = _historyStarredOnly;
        HistoryStarFilterButton.Content = starredText > 0 ? $"★ {starredText}" : "★";
        HistoryStarFilterButton.ToolTip = _historyStarredOnly
            ? L.Get("Main.HistoryStarFilterActiveTip")
            : L.Get("Main.HistoryStarFilterTip");
        if (_historyStarredOnly || starredText > 0)
        {
            HistoryStarFilterButton.SetResourceReference(Control.ForegroundProperty, "StarActiveBrush");
        }
        else
        {
            HistoryStarFilterButton.ClearValue(Control.ForegroundProperty);
        }

        UpdateHistoryTabVisuals();

        if (_activeHistoryTab == 1)
        {
            HistoryLimitFooterButton.Content = L.Get("Main.RecordingsUnlimitedFooter");
            ClearHistoryButton.IsEnabled = totalRecordings > 0;
        }
        else
        {
            HistoryLimitFooterButton.Content = days > 0
                ? L.Format("Main.HistoryRetentionFooter", days)
                : L.Get("Main.HistoryRetentionDisabledFooter");
            ClearHistoryButton.IsEnabled = totalText > 0;
        }
    }

    private void HistoryStarFilterButton_Click(object sender, RoutedEventArgs e)
    {
        _historyStarredOnly = HistoryStarFilterButton.IsChecked == true;
        RefreshHistoryList(forcePopulate: true);
    }

    private void RefreshHistoryList(bool forcePopulate = false)
    {
        UpdateHistoryHeaderAndFooter();

        var query = HistorySearchTextBox.Text;
        HistorySearchPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;

        if (!_isHistoryDrawerOpen && !forcePopulate)
        {
            return;
        }

        if (_activeHistoryTab == 1)
        {
            RefreshRecordingsList(query);
            return;
        }

        var days = AppSettings.ClampHistoryRetentionDays(_settings.HistoryRetentionDays);
        var total = _historyService.Count;
        var matched = _historyService.Search(query, starredOnly: _historyStarredOnly);
        HistoryCountBadgeText.Text = _historyStarredOnly
            ? $"★ {matched.Count}"
            : (!string.IsNullOrWhiteSpace(query) && matched.Count != total ? $"{matched.Count} / {total}" : total.ToString());

        var copyLabel = L.Get("Main.HistoryCopy");
        var deleteLabel = L.Get("Main.HistoryDelete");
        var addStarTip = L.Get("Main.HistoryStarTip");
        var removeStarTip = L.Get("Main.HistoryUnstarTip");
        var items = matched
            .Select(e => new HistoryDisplayItem(
                e,
                FormatRelativeTime(e.TimestampUtc),
                copyLabel,
                deleteLabel,
                e.IsStarred ? removeStarTip : addStarTip))
            .ToList();

        var scrollViewer = FindDescendant<ScrollViewer>(HistoryListBox);
        var savedOffset = scrollViewer?.VerticalOffset ?? 0;
        var selectedId = (HistoryListBox.SelectedItem as HistoryDisplayItem)?.Entry.Id;

        _suppressHistorySelection = true;
        try
        {
            HistoryListBox.ItemsSource = items;
            if (!string.IsNullOrEmpty(selectedId))
            {
                var idx = items.FindIndex(i => string.Equals(i.Entry.Id, selectedId, StringComparison.Ordinal));
                HistoryListBox.SelectedIndex = idx;
            }
            else
            {
                HistoryListBox.SelectedIndex = -1;
            }
        }
        finally
        {
            _suppressHistorySelection = false;
        }

        if (scrollViewer is not null && savedOffset > 0 && items.Count > 0)
        {
            scrollViewer.ScrollToVerticalOffset(savedOffset);
        }

        if (items.Count == 0)
        {
            HistoryEmptyText.Visibility = Visibility.Visible;
            if (_historyStarredOnly && !string.IsNullOrWhiteSpace(query))
            {
                HistoryEmptyText.Text = L.Format("Main.HistoryStarredNoMatch", query.Trim());
            }
            else if (_historyStarredOnly)
            {
                HistoryEmptyText.Text = L.Get("Main.HistoryStarredEmpty");
            }
            else if (!string.IsNullOrWhiteSpace(query))
            {
                HistoryEmptyText.Text = L.Format("Main.HistoryNoMatch", query.Trim());
            }
            else if (days <= 0)
            {
                HistoryEmptyText.Text = L.Get("Main.HistoryDisabled");
            }
            else
            {
                HistoryEmptyText.Text = L.Get("Main.HistoryEmpty");
            }
        }
        else
        {
            HistoryEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshRecordingsList(string query)
    {
        var matched = _recordingHistoryService.Search(query);
        HistoryCountBadgeText.Text = matched.Count.ToString();

        var renameLabel = L.Get("Main.RecordingRename");
        var exportLabel = L.Get("Main.ExportAudio");
        var deleteLabel = L.Get("Main.HistoryDelete");
        var missingLabel = L.Get("Main.RecordingAudioMissing");
        var notTranscribedLabel = L.Get("Main.RecordingNotTranscribed");

        HashSet<string>? existingFiles = null;
        if (matched.Count > 0)
        {
            try
            {
                existingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (Directory.Exists(_recordingHistoryService.RecordingsDirectory))
                {
                    foreach (var filePath in Directory.EnumerateFiles(_recordingHistoryService.RecordingsDirectory))
                    {
                        var fileName = Path.GetFileName(filePath);
                        if (!string.IsNullOrEmpty(fileName))
                        {
                            existingFiles.Add(fileName);
                        }
                    }
                }
            }
            catch
            {
                existingFiles = null;
            }
        }

        var items = matched
            .Select(e =>
            {
                var hasFile = RecordingHistoryService.IsSafeAudioFileName(e.AudioFileName) &&
                              (existingFiles is not null
                                  ? existingFiles.Contains(e.AudioFileName)
                                  : _recordingHistoryService.AudioFileExists(e));
                var audioMeta = hasFile
                    ? FormatRecordingAudioMeta(e)
                    : missingLabel;
                var previewSource = !string.IsNullOrWhiteSpace(e.SummaryText)
                    ? e.SummaryText
                    : !string.IsNullOrWhiteSpace(e.TranscriptText)
                        ? e.TranscriptText
                        : notTranscribedLabel;
                var preview = ToSingleLineSnippet(previewSource, 130);
                return new RecordingDisplayItem(
                    e,
                    FormatRelativeTime(e.CreatedAtUtc),
                    audioMeta,
                    hasFile,
                    preview,
                    renameLabel,
                    exportLabel,
                    deleteLabel);
            })
            .ToList();

        _suppressRecordingSelection = true;
        try
        {
            RecordingsListBox.ItemsSource = items;
            RecordingsListBox.SelectedIndex = -1;
        }
        finally
        {
            _suppressRecordingSelection = false;
        }

        if (items.Count == 0)
        {
            HistoryEmptyText.Visibility = Visibility.Visible;
            HistoryEmptyText.Text = !string.IsNullOrWhiteSpace(query)
                ? L.Format("Main.RecordingsNoMatch", query.Trim())
                : L.Get("Main.RecordingsEmpty");
        }
        else
        {
            HistoryEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    private static string FormatRecordingAudioMeta(RecordingEntry entry)
    {
        var duration = entry.DurationSeconds > 0
            ? FormatDuration(TimeSpan.FromSeconds(entry.DurationSeconds)) + " · "
            : string.Empty;
        var channelTag = entry.IsDualRoleStereo && entry.Channels == 2
            ? L.Get("Main.AudioStereoTag")
            : entry.Channels >= 2
                ? L.Get("Main.AudioExternalStereoTag")
                : L.Get("Main.AudioMonoTag");
        var ext = Path.GetExtension(entry.AudioFileName).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(ext)) ext = "M4A";
        var size = ImageAttachmentService.FormatFileSize(entry.ByteLength);
        return $"{duration}{channelTag} · {ext} · {size}";
    }

    private static string ToSingleLineSnippet(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var compact = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return compact.Length <= maxLen ? compact : compact[..maxLen] + "...";
    }

    private void HistorySearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshHistoryList();
    }

    private void HistoryListBoxItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _reclickCandidateEntry = !IsInsideButton(e.OriginalSource) &&
                                 sender is ListBoxItem { IsSelected: true, DataContext: HistoryDisplayItem item }
            ? item.Entry
            : null;
    }

    private void HistoryListBoxItem_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var candidate = _reclickCandidateEntry;
        _reclickCandidateEntry = null;

        if (!IsInsideButton(e.OriginalSource) && !_isStreaming && candidate is not null)
        {
            RestoreHistoryEntry(candidate);
        }
    }

    private void HistoryListBoxItem_KeyDown(object sender, KeyEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource))
        {
            return;
        }

        if ((e.Key == Key.Enter || e.Key == Key.Space) &&
            !_isStreaming &&
            sender is ListBoxItem { DataContext: HistoryDisplayItem item })
        {
            e.Handled = true;
            RestoreHistoryEntry(item.Entry);
        }
    }

    private void RecordingsListBoxItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _reclickCandidateRecording = !IsInsideButton(e.OriginalSource) &&
                                     sender is ListBoxItem { IsSelected: true, DataContext: RecordingDisplayItem item }
            ? item.Entry
            : null;
    }

    private void RecordingsListBoxItem_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var candidate = _reclickCandidateRecording;
        _reclickCandidateRecording = null;

        if (!IsInsideButton(e.OriginalSource) && !_isStreaming && candidate is not null)
        {
            RestoreRecordingEntry(candidate);
        }
    }

    private void RecordingsListBoxItem_KeyDown(object sender, KeyEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource))
        {
            return;
        }

        if ((e.Key == Key.Enter || e.Key == Key.Space) &&
            !_isStreaming &&
            sender is ListBoxItem { DataContext: RecordingDisplayItem item })
        {
            e.Handled = true;
            RestoreRecordingEntry(item.Entry);
        }
    }

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }

        return null;
    }

    private static bool IsInsideButton(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            if (current is ListBoxItem)
            {
                return false;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void HistoryListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _reclickCandidateEntry = null;
        if (_suppressHistorySelection || _isStreaming)
        {
            return;
        }

        if (HistoryListBox.SelectedItem is HistoryDisplayItem item)
        {
            RestoreHistoryEntry(item.Entry);
        }
    }

    private void RecordingsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _reclickCandidateRecording = null;
        if (_suppressRecordingSelection || _isStreaming)
        {
            return;
        }

        if (RecordingsListBox.SelectedItem is RecordingDisplayItem item)
        {
            RestoreRecordingEntry(item.Entry);
        }
    }

    private void RestoreHistoryEntry(HistoryEntry entry)
    {
        _speechService.Stop();
        ClearAttachedImage();
        ClearAttachedAudio();
        HideVisionWarning();
        _restoredTranscriptPrefilledRecordingId = null;
        InputTextBox.Text = entry.InputText;
        InputTextBox.CaretIndex = InputTextBox.Text.Length;
        _lastDiffSourceText = entry.InputText;

        lock (_answerBuilder)
        {
            _answerBuilder.Clear();
            _answerBuilder.Append(entry.OutputText);
            _reasoningBuilder.Clear();
            _reasoningBuilder.Append(entry.ReasoningText);
            _outputDirty = false;
        }

        _lastOutputAction = _actions.FirstOrDefault(a => a.Id == entry.ActionId);
        _lastOutputActionNameOverride = _lastOutputAction is null ? entry.ActionName : null;
        ReasoningExpander.IsExpanded = false;
        UpdateOutputTitleText();
        FlushOutputToUi();
        SetStatus(L.Format("Main.HistoryRestored", FormatRelativeTime(entry.TimestampUtc)));
    }

    internal void RestoreRecordingEntry(RecordingEntry entry)
    {
        if (_audioRecorder.IsActive || _isStoppingRecording)
        {
            SetStatus(L.Get("Main.RecordingLoadBlockedActive"), isError: true);
            return;
        }

        var latest = _recordingHistoryService.GetById(entry.Id) ?? entry;
        _speechService.Stop();
        ClearAttachedImage();
        HideVisionWarning();

        var audioPath = _recordingHistoryService.ResolveAudioPath(latest);
        var hasAudio = !string.IsNullOrWhiteSpace(audioPath) && File.Exists(audioPath);
        if (hasAudio)
        {
            var length = latest.ByteLength;
            try
            {
                length = new FileInfo(audioPath).Length;
            }
            catch
            {
            }

            SetAttachedAudio(new AudioAttachment(
                audioPath,
                latest.Title,
                TimeSpan.FromSeconds(latest.DurationSeconds),
                length,
                latest.Channels,
                IsTemporaryRecording: false,
                RecordingId: latest.Id,
                IsDualRoleStereo: latest.IsDualRoleStereo));
        }
        else
        {
            ClearAttachedAudio();
        }

        if (!string.IsNullOrWhiteSpace(latest.SummaryText))
        {
            InputTextBox.Text = latest.TranscriptText ?? string.Empty;
            InputTextBox.CaretIndex = InputTextBox.Text.Length;
            _restoredTranscriptPrefilledRecordingId = !string.IsNullOrWhiteSpace(latest.TranscriptText)
                ? latest.Id
                : null;
            _lastDiffSourceText = latest.TranscriptText;
            lock (_answerBuilder)
            {
                _answerBuilder.Clear();
                _answerBuilder.Append(latest.SummaryText);
                _reasoningBuilder.Clear();
                _outputDirty = false;
            }

            _lastOutputAction = null;
            _lastOutputActionNameOverride = string.IsNullOrWhiteSpace(latest.SummaryActionName)
                ? latest.Title
                : $"{latest.Title} · {latest.SummaryActionName}";
        }
        else if (!string.IsNullOrWhiteSpace(latest.TranscriptText))
        {
            InputTextBox.Clear();
            _restoredTranscriptPrefilledRecordingId = null;
            _lastDiffSourceText = string.Empty;
            lock (_answerBuilder)
            {
                _answerBuilder.Clear();
                _answerBuilder.Append(latest.TranscriptText);
                _reasoningBuilder.Clear();
                _outputDirty = false;
            }

            _lastOutputAction = null;
            _lastOutputActionNameOverride = latest.Title;
        }
        else
        {
            InputTextBox.Clear();
            _restoredTranscriptPrefilledRecordingId = null;
            _lastDiffSourceText = string.Empty;
            lock (_answerBuilder)
            {
                _answerBuilder.Clear();
                _reasoningBuilder.Clear();
                _outputDirty = false;
            }

            _lastOutputAction = null;
            _lastOutputActionNameOverride = latest.Title;
        }

        ReasoningExpander.IsExpanded = false;
        UpdateOutputTitleText();
        FlushOutputToUi();

        if (hasAudio)
        {
            SetStatus(L.Format("Main.RecordingLoaded", latest.Title));
        }
        else
        {
            SetStatus(L.Get("Main.RecordingAudioMissing"), isError: true);
        }
    }

    private async void HistoryItemStarButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button btn || !btn.IsEnabled)
        {
            return;
        }

        HistoryDisplayItem? displayItem = btn.Tag as HistoryDisplayItem;
        HistoryEntry? entry = displayItem?.Entry ?? btn.Tag as HistoryEntry;
        if (entry is null)
        {
            return;
        }

        btn.IsEnabled = false;
        try
        {
            var nextStarred = !entry.IsStarred;
            var res = await _historyService.ToggleStarAsync(entry.Id, _settings.PersistHistory);
            if (_isExiting)
            {
                return;
            }

            if (res.Success)
            {
                if (!_historyStarredOnly && displayItem is not null)
                {
                    displayItem.SetStarredState(
                        nextStarred,
                        nextStarred ? L.Get("Main.HistoryUnstarTip") : L.Get("Main.HistoryStarTip"));
                    UpdateHistoryHeaderAndFooter();
                }
                else
                {
                    RefreshHistoryList();
                }
            }
            else if (!string.IsNullOrWhiteSpace(res.ErrorMessage))
            {
                SetStatus(L.Format("Main.HistorySyncFailed", res.ErrorMessage), isError: true);
            }
        }
        catch (Exception ex)
        {
            if (!_isExiting)
            {
                SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
            }
        }
        finally
        {
            if (!_isExiting)
            {
                btn.IsEnabled = true;
            }
        }
    }

    private void HistoryItemCopyButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: HistoryEntry entry } && !string.IsNullOrEmpty(entry.OutputText))
        {
            try
            {
                Clipboard.SetText(entry.OutputText);
                SetStatus(L.Get("Main.Copied"));
            }
            catch
            {
                SetStatus(L.Get("Main.CopyFailed"), isError: true);
            }
        }
    }

    private async void HistoryItemDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (sender is Button { Tag: HistoryEntry entry })
            {
                var res = await _historyService.RemoveAsync(entry.Id, _settings.PersistHistory);
                RefreshHistoryList();
                if (!res.Success && !string.IsNullOrWhiteSpace(res.ErrorMessage))
                {
                    SetStatus(L.Format("Main.HistoryDeleteFailed", res.ErrorMessage), isError: true);
                }
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    private async void RecordingItemRenameButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (_isStreaming || _isStoppingRecording) return;
            if (sender is Button { Tag: RecordingEntry entry })
            {
                await RenameRecordingWithDialogAsync(entry.Id, entry.Title);
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    private async void RecordingItemExportButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (_isStreaming || _isStoppingRecording || _isExportingAudio) return;
            if (sender is Button { Tag: RecordingEntry entry })
            {
                var latest = _recordingHistoryService.GetById(entry.Id) ?? entry;
                var path = _recordingHistoryService.ResolveAudioPath(latest);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    SetStatus(L.Get("Main.RecordingAudioMissing"), isError: true);
                    RefreshHistoryList();
                    return;
                }

                await ExportAudioFileWithDialogAsync(path, latest.Title);
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.AudioExportFailed", ex.Message), isError: true);
        }
    }

    private async void RecordingItemDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (_isStreaming || _isStoppingRecording) return;
            if (sender is Button { Tag: RecordingEntry entry })
            {
                var latest = _recordingHistoryService.GetById(entry.Id) ?? entry;
                var confirm = MessageBox.Show(
                    this,
                    L.Format("Main.RecordingDeleteConfirmBody", latest.Title),
                    L.Get("Main.RecordingDeleteConfirmTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes || _isStreaming || _isStoppingRecording)
                {
                    return;
                }

                if (_attachedAudio is not null &&
                    string.Equals(_attachedAudio.RecordingId, latest.Id, StringComparison.Ordinal))
                {
                    _audioPlayback.Stop();
                }

                var res = await _recordingHistoryService.RemoveAsync(latest.Id, deleteAudioFile: true);
                if (res.Success && _attachedAudio is not null &&
                    string.Equals(_attachedAudio.RecordingId, latest.Id, StringComparison.Ordinal))
                {
                    ClearAttachedAudio();
                }

                RefreshHistoryList();
                if (res.Success)
                {
                    SetStatus(L.Format("Main.RecordingDeleted", latest.Title));
                }
                else if (!string.IsNullOrWhiteSpace(res.ErrorMessage))
                {
                    SetStatus(L.Format("Main.HistoryDeleteFailed", res.ErrorMessage), isError: true);
                }
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    private async Task RenameRecordingWithDialogAsync(string recordingId, string currentTitle)
    {
        var updatedTitle = ShowRenameRecordingDialog(currentTitle);
        if (string.IsNullOrWhiteSpace(updatedTitle) ||
            string.Equals(updatedTitle.Trim(), currentTitle.Trim(), StringComparison.Ordinal))
        {
            return;
        }

        var trimmed = updatedTitle.Trim();
        var res = await _recordingHistoryService.RenameAsync(recordingId, trimmed);
        if (!res.Success)
        {
            SetStatus(L.Format("Main.Failed", res.ErrorMessage ?? string.Empty), isError: true);
            return;
        }

        if (_attachedAudio is not null && string.Equals(_attachedAudio.RecordingId, recordingId, StringComparison.Ordinal))
        {
            _attachedAudio = _attachedAudio with { DisplayName = trimmed };
            RefreshAttachedAudioUi();
        }

        RefreshHistoryList();
        SetStatus(L.Format("Main.RecordingRenamed", trimmed));
    }

    private string? ShowRenameRecordingDialog(string currentTitle)
    {
        var dlg = new Window
        {
            Title = L.Get("Main.RecordingRenameTitle"),
            Width = 400,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ShowInTaskbar = false
        };
        dlg.SetResourceReference(BackgroundProperty, "CanvasBgBrush");
        dlg.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        ThemeService.ApplyWindowChrome(dlg);

        var root = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        var prompt = new TextBlock
        {
            Text = L.Get("Main.RecordingRenamePrompt"),
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 8)
        };
        prompt.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var textBox = new TextBox
        {
            Text = currentTitle,
            FontSize = 13,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 14)
        };
        if (TryFindResource("ModernTextBoxStyle") is Style tbStyle)
        {
            textBox.Style = tbStyle;
        }

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var cancelBtn = new Button
        {
            Content = L.Get("Main.RecordingRenameCancel"),
            IsCancel = true,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        if (TryFindResource("GhostButtonStyle") is Style ghostStyle)
        {
            cancelBtn.Style = ghostStyle;
        }

        var okBtn = new Button
        {
            Content = L.Get("Main.RecordingRenameSave"),
            IsDefault = true,
            Padding = new Thickness(14, 5, 14, 5)
        };
        if (TryFindResource("PrimaryButtonStyle") is Style primaryStyle)
        {
            okBtn.Style = primaryStyle;
        }

        okBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(textBox.Text))
            {
                textBox.Focus();
                return;
            }

            dlg.DialogResult = true;
        };

        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(okBtn);
        root.Children.Add(prompt);
        root.Children.Add(textBox);
        root.Children.Add(btnRow);
        dlg.Content = root;

        dlg.Loaded += (_, _) =>
        {
            textBox.Focus();
            textBox.SelectAll();
        };

        return dlg.ShowDialog() == true ? textBox.Text.Trim() : null;
    }

    private async void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_activeHistoryTab == 1)
            {
                if (_isStreaming || _isStoppingRecording) return;
                var recCount = _recordingHistoryService.Count;
                if (recCount == 0) return;

                var confirmRec = MessageBox.Show(
                    this,
                    L.Format("Main.RecordingsClearConfirmBody", recCount),
                    L.Get("Main.RecordingsClearConfirmTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirmRec != MessageBoxResult.Yes || _isStreaming || _isStoppingRecording)
                {
                    return;
                }

                if (_attachedAudio is { RecordingId.Length: > 0 })
                {
                    _audioPlayback.Stop();
                }

                ClearHistoryButton.IsEnabled = false;
                var recRes = await _recordingHistoryService.ClearAsync(deleteAudioFiles: true);
                if (recRes.Success && _attachedAudio is { RecordingId.Length: > 0 })
                {
                    ClearAttachedAudio();
                }

                RefreshHistoryList();
                if (recRes.Success)
                {
                    SetStatus(L.Get("Main.RecordingsCleared"));
                }
                else
                {
                    var msg = L.Format("Main.HistoryClearFailed", recRes.ErrorMessage ?? string.Empty);
                    SetStatus(msg, isError: true);
                    MessageBox.Show(this, msg, L.Get("Main.RecordingsClearConfirmTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                return;
            }

            var count = _historyService.Count;
            if (count == 0) return;

            var starred = _historyService.StarredCount;
            var confirmBody = starred > 0
                ? L.Format("Main.HistoryClearConfirmBodyWithStarred", count, starred)
                : L.Format("Main.HistoryClearConfirmBody", count);

            var confirm = MessageBox.Show(
                this,
                confirmBody,
                L.Get("Main.HistoryClearConfirmTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            ClearHistoryButton.IsEnabled = false;
            var res = await _historyService.ClearAsync(deleteDiskFile: true);
            if (res.Success)
            {
                _historyStarredOnly = false;
            }

            RefreshHistoryList();
            if (res.Success)
            {
                SetStatus(L.Get("Settings.HistoryCleared"));
            }
            else
            {
                var msg = L.Format("Main.HistoryClearFailed", res.ErrorMessage ?? string.Empty);
                SetStatus(msg, isError: true);
                MessageBox.Show(this, msg, L.Get("Main.HistoryClearConfirmTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
            RefreshHistoryList();
        }
    }

    private void HistoryLimitFooterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeHistoryTab == 1)
        {
            try
            {
                Directory.CreateDirectory(_recordingHistoryService.RecordingsDirectory);
                var explorerPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "explorer.exe");
                Process.Start(new ProcessStartInfo
                {
                    FileName = File.Exists(explorerPath) ? explorerPath : "explorer.exe",
                    Arguments = $"\"{_recordingHistoryService.RecordingsDirectory}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
            }

            return;
        }

        OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionGeneral);
    }

    private static string FormatRelativeTime(DateTimeOffset utcTime)
    {
        var local = utcTime.ToLocalTime();
        var now = DateTimeOffset.Now;
        var diff = now - local;

        if (diff.TotalSeconds < 60)
        {
            return L.Get("Main.TimeJustNow");
        }

        if (diff.TotalMinutes < 60)
        {
            return L.Format("Main.TimeMinutesAgo", (int)diff.TotalMinutes);
        }

        if (local.Date == now.Date)
        {
            return L.Format("Main.TimeHoursAgo", Math.Max(1, (int)diff.TotalHours));
        }

        if (local.Date == now.Date.AddDays(-1))
        {
            return L.Format("Main.TimeYesterday", local.ToString("HH:mm"));
        }

        return local.ToString("MM-dd HH:mm");
    }

    // --- Header & Workspace Actions ---

    private void ConfigBadgeButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.EnsureProfilesInitialized();

        var menu = new ContextMenu
        {
            PlacementTarget = ConfigBadgeButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        // 1. Multi-Profile quick switcher
        if (_settings.Profiles.Count > 0)
        {
            var profileHeader = new MenuItem
            {
                Header = L.Get("Main.QuickProfiles"),
                IsEnabled = false,
                FontWeight = FontWeights.SemiBold
            };
            menu.Items.Add(profileHeader);

            foreach (var profile in _settings.Profiles)
            {
                var pId = profile.Id;
                var label = string.IsNullOrWhiteSpace(profile.Model)
                    ? profile.Name
                    : $"{profile.Name} ({profile.Model})";
                var item = new MenuItem
                {
                    Header = label,
                    IsCheckable = true,
                    IsChecked = string.Equals(pId, _settings.ActiveProfileId, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) => SwitchActiveProfileFromQuickMenu(pId);
                menu.Items.Add(item);
            }
        }

        // 2. Cached models of current profile
        var cachedModels = AppSettings.NormalizeCachedModels(_settings.CachedModels);
        if (cachedModels.Count > 0)
        {
            menu.Items.Add(new Separator());
            var modelHeader = new MenuItem
            {
                Header = L.Get("Main.QuickModels"),
                IsEnabled = false,
                FontWeight = FontWeights.SemiBold
            };
            menu.Items.Add(modelHeader);

            foreach (var modelName in cachedModels.Take(25))
            {
                var targetModel = modelName;
                var item = new MenuItem
                {
                    Header = targetModel,
                    IsCheckable = true,
                    IsChecked = string.Equals(targetModel, _settings.Model, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) => SwitchModelFromQuickMenu(targetModel);
                menu.Items.Add(item);
            }
        }

        // 3. Disable Thinking quick toggle
        menu.Items.Add(new Separator());
        var disableThinkingItem = new MenuItem
        {
            Header = L.Get("Main.QuickDisableThinking"),
            IsCheckable = true,
            IsChecked = _settings.DisableThinking
        };
        disableThinkingItem.Click += (_, _) =>
        {
            _settings.DisableThinking = !_settings.DisableThinking;
            _settings.SyncTopLevelToActiveProfile();
            TrySaveSettingsQuietly();
            SetStatus(_settings.DisableThinking
                ? L.Get("Main.DisableThinkingEnabled")
                : L.Get("Main.DisableThinkingDisabled"));
        };
        menu.Items.Add(disableThinkingItem);

        // 4. Open full connection settings
        menu.Items.Add(new Separator());
        var openSettingsItem = new MenuItem
        {
            Header = L.Get("Main.QuickOpenSettings")
        };
        openSettingsItem.Click += (_, _) => OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionConnection);
        menu.Items.Add(openSettingsItem);

        menu.IsOpen = true;
    }

    private void SwitchActiveProfileFromQuickMenu(string profileId)
    {
        if (!_settings.SwitchActiveProfile(profileId))
        {
            return;
        }

        TrySaveSettingsQuietly();
        UpdateConfigBadge();
        HideVisionWarning();
        var active = _settings.GetActiveProfile();
        SetStatus(L.Format("Main.ProfileSwitched", active.Name, string.IsNullOrWhiteSpace(_settings.Model) ? "-" : _settings.Model));
    }

    private void SwitchModelFromQuickMenu(string modelName)
    {
        _settings.Model = modelName;
        _settings.SyncTopLevelToActiveProfile();
        TrySaveSettingsQuietly();
        UpdateConfigBadge();
        HideVisionWarning();
        SetStatus(L.Format("Main.ModelSwitched", modelName));
    }

    private void TrySaveSettingsQuietly()
    {
        try
        {
            _settingsService.SaveSettings(_settings);
        }
        catch
        {
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _activeCts?.Cancel();
    }

    private void InputTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var len = InputTextBox.Text.Length;
        if (string.IsNullOrWhiteSpace(InputTextBox.Text))
        {
            _restoredTranscriptPrefilledRecordingId = null;
        }
        InputCharCountText.Text = L.Format("Main.CharCount", len);
        InputPlaceholderText.Visibility = len == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateInputPlaceholderText()
    {
        if (_attachedAudio is not null)
        {
            InputPlaceholderText.Text = L.Get("Main.InputPlaceholderWithAudio");
        }
        else if (_attachedImage is not null)
        {
            InputPlaceholderText.Text = L.Get("Main.InputPlaceholderWithImage");
        }
        else
        {
            InputPlaceholderText.Text = L.Get("Main.InputPlaceholder");
        }

        InputPlaceholderText.Visibility = InputTextBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // --- Meeting Audio Recording & Attachment Logic ---

    private async void RecordMeetingButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStoppingRecording)
        {
            return;
        }

        if (_audioRecorder.IsActive)
        {
            await StopMeetingRecordingAsync();
        }
        else
        {
            StartMeetingRecording();
        }
    }

    private void StartMeetingRecording()
    {
        if (_isStoppingRecording || _audioRecorder.IsActive)
        {
            return;
        }

        _audioPlayback.Stop();

        if (!_audioRecorder.TryStart(out var error))
        {
            SetStatus(L.Format("Main.RecordingStartFailed", error ?? string.Empty), isError: true);
            return;
        }

        RefreshRecordingUi(_audioRecorder.GetSnapshot());
        SetStatus(L.Get("Main.RecordingLive"));
    }

    private void UpdateRecordMeetingButtonState()
    {
        if (RecordMeetingButton is null)
        {
            return;
        }

        RecordMeetingButton.IsEnabled = !_isStoppingRecording;
        RecordMeetingButton.ToolTip = L.Get("Main.RecordTip");
    }

    private void MuteMicToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_audioRecorder.IsActive)
        {
            return;
        }

        _audioRecorder.MicMuted = MuteMicToggleButton.IsChecked == true;
        RefreshRecordingUi(_audioRecorder.GetSnapshot());
    }

    private void PauseResumeRecordingButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_audioRecorder.IsActive || _isStoppingRecording)
        {
            return;
        }

        _audioRecorder.TogglePause();
        RefreshRecordingUi(_audioRecorder.GetSnapshot());
    }

    private async void StopRecordingButton_Click(object sender, RoutedEventArgs e)
    {
        await StopMeetingRecordingAsync();
    }

    private async Task StopMeetingRecordingAsync()
    {
        if (_isStoppingRecording || !_audioRecorder.IsActive)
        {
            return;
        }

        _isStoppingRecording = true;
        RecordMeetingButton.IsEnabled = false;
        PauseResumeRecordingButton.IsEnabled = false;
        StopRecordingButton.IsEnabled = false;
        MuteMicToggleButton.IsEnabled = false;
        SetStatus(L.Get("Main.EncodingAudio"), isBusy: true);

        try
        {
            var attachment = await _audioRecorder.StopAsync();
            if (_isExiting)
            {
                CleanupTemporaryAudioFile(attachment);
                return;
            }

            if (attachment is null)
            {
                SetStatus(L.Get("Main.RecordingTooShort"), isError: true);
                return;
            }

            var defaultTitle = L.Format("Main.DefaultRecordingTitle", DateTime.Now.ToString("MM-dd HH:mm"));
            var (saveRes, savedEntry) = await _recordingHistoryService.SaveRecordedFileAsync(
                attachment.FilePath,
                defaultTitle,
                attachment.Duration,
                attachment.Channels,
                attachment.Channels == 2);

            if (saveRes.Success && savedEntry is not null)
            {
                var persistedPath = _recordingHistoryService.ResolveAudioPath(savedEntry);
                var persistedAttachment = new AudioAttachment(
                    persistedPath,
                    savedEntry.Title,
                    attachment.Duration,
                    savedEntry.ByteLength,
                    savedEntry.Channels,
                    IsTemporaryRecording: false,
                    RecordingId: savedEntry.Id,
                    IsDualRoleStereo: savedEntry.IsDualRoleStereo);
                SetAttachedAudio(persistedAttachment);
                RefreshHistoryList();
                SetStatus(L.Format(
                    "Main.RecordingSavedPermanent",
                    FormatDuration(attachment.Duration),
                    ImageAttachmentService.FormatFileSize(savedEntry.ByteLength)));
            }
            else
            {
                SetAttachedAudio(attachment);
                SetStatus(L.Format(
                    "Main.RecordingSaved",
                    FormatDuration(attachment.Duration),
                    ImageAttachmentService.FormatFileSize(attachment.ByteLength)));
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
        finally
        {
            _isStoppingRecording = false;
            PauseResumeRecordingButton.IsEnabled = true;
            StopRecordingButton.IsEnabled = true;
            MuteMicToggleButton.IsEnabled = true;
            RefreshRecordingUi(_audioRecorder.GetSnapshot());
            RefreshAttachedAudioUi();
            UpdateRecordMeetingButtonState();
        }
    }

    private void OnRecordingStatusUpdated(object? sender, RecordingStatusSnapshot snapshot)
    {
        if (_isExiting)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (!_isExiting)
            {
                RefreshRecordingUi(snapshot);
            }
        });
    }

    private void OnRecordingWarningOccurred(object? sender, string message)
    {
        if (_isExiting || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (!_isExiting && !_isStreaming)
            {
                SetStatus(message);
            }
        });
    }

    private static readonly SolidColorBrush RecordingLiveDotBrush = CreateFrozenBrush(0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush RecordingPausedDotBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void RefreshRecordingUi(RecordingStatusSnapshot snapshot)
    {
        var isActive = snapshot.State is RecordingState.Recording or RecordingState.Paused;
        var isPaused = snapshot.State == RecordingState.Paused;
        var dotBrush = isPaused ? RecordingPausedDotBrush : RecordingLiveDotBrush;

        RecordToolbarDot.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        RecordToolbarDot.Fill = dotBrush;
        RecordToolbarIcon.Visibility = isActive ? Visibility.Collapsed : Visibility.Visible;
        RecordMeetingLabel.Text = isActive
            ? $"{L.Get("Main.RecordStop")} {FormatDuration(snapshot.Elapsed)}"
            : L.Get("Main.Record");
        UpdateRecordMeetingButtonState();

        RecordingBannerBorder.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        if (isActive)
        {
            RecordingStateDot.Fill = dotBrush;
            RecordingStatusLabel.Text = isPaused
                ? L.Get("Main.RecordingPaused")
                : L.Get("Main.RecordingLive");
            RecordingTimerText.Text = FormatDuration(snapshot.Elapsed);
            MicLevelBar.Value = Math.Clamp(snapshot.MicLevel * 100.0, 0, 100);
            SpeakerLevelBar.Value = Math.Clamp(snapshot.SpeakerLevel * 100.0, 0, 100);

            MuteMicToggleButton.IsChecked = snapshot.MicMuted;
            MuteMicToggleButton.Content = snapshot.MicMuted
                ? L.Get("Main.MicMuted")
                : L.Get("Main.MicMute");
            PauseResumeRecordingButton.Content = isPaused
                ? L.Get("Main.Resume")
                : L.Get("Main.Pause");
        }

        if (_lastReportedRecordingState != snapshot.State)
        {
            _lastReportedRecordingState = snapshot.State;
            RefreshAudioPlaybackUi();
            RecordingStateChanged?.Invoke(this, snapshot.State);
        }
    }

    internal void SetAttachedAudio(AudioAttachment audio)
    {
        var previousAudio = _attachedAudio;
        var samePath = previousAudio is not null &&
                       string.Equals(previousAudio.FilePath, audio.FilePath, StringComparison.OrdinalIgnoreCase);
        if (!samePath)
        {
            ResetPlaybackSliderDragState();
            // 先停止并释放上一个音频文件句柄，再清理临时录音文件
            _audioPlayback.SetSource(audio.FilePath);
            if (previousAudio is not null)
            {
                CleanupTemporaryAudioFile(previousAudio);
            }
        }
        else if (!string.Equals(_audioPlayback.SourcePath, audio.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            _audioPlayback.SetSource(audio.FilePath);
        }

        if (!string.Equals(_restoredTranscriptPrefilledRecordingId, audio.RecordingId, StringComparison.Ordinal))
        {
            _restoredTranscriptPrefilledRecordingId = null;
        }

        _attachedAudio = audio;
        RefreshAttachedAudioUi();
        UpdateInputPlaceholderText();
    }

    internal void ClearAttachedAudio()
    {
        _restoredTranscriptPrefilledRecordingId = null;
        ResetPlaybackSliderDragState();
        var previousAudio = _attachedAudio;
        _attachedAudio = null;
        // 关闭播放器以释放文件句柄，确保临时录音文件可删除
        _audioPlayback.SetSource(null);
        if (previousAudio is not null)
        {
            CleanupTemporaryAudioFile(previousAudio);
        }
        RefreshAttachedAudioUi();
        UpdateInputPlaceholderText();
    }

    private static void CleanupTemporaryAudioFile(AudioAttachment? audio)
    {
        if (audio is null || !audio.IsTemporaryRecording || string.IsNullOrWhiteSpace(audio.FilePath))
        {
            return;
        }

        try
        {
            if (File.Exists(audio.FilePath))
            {
                File.Delete(audio.FilePath);
            }
        }
        catch
        {
        }
    }

    private void RefreshAttachedAudioUi()
    {
        if (_attachedAudio is null)
        {
            AudioAttachmentBorder.Visibility = Visibility.Collapsed;
            AttachedAudioNameText.Text = string.Empty;
            AttachedAudioMetaText.Text = string.Empty;
            TranscribeAudioButton.IsEnabled = false;
            RenameAudioButton.Visibility = Visibility.Collapsed;
            RenameAudioButton.IsEnabled = false;
            ExportAudioButton.IsEnabled = false;
            RefreshAudioPlaybackUi();
            UpdateRecordMeetingButtonState();
            return;
        }

        AttachedAudioNameText.Text = _attachedAudio.DisplayName;
        var channelTag = _attachedAudio.EffectiveDualRoleStereo
            ? L.Get("Main.AudioStereoTag")
            : _attachedAudio.Channels >= 2
                ? L.Get("Main.AudioExternalStereoTag")
                : L.Get("Main.AudioMonoTag");
        var durationText = _attachedAudio.Duration > TimeSpan.Zero
            ? FormatDuration(_attachedAudio.Duration) + " · "
            : string.Empty;
        AttachedAudioMetaText.Text = $"{durationText}{channelTag} · {_attachedAudio.Format.ToUpperInvariant()} · {ImageAttachmentService.FormatFileSize(_attachedAudio.ByteLength)}";

        var canInteract = !_isStreaming && !_isStoppingRecording;
        var isPersistedRecording = !string.IsNullOrWhiteSpace(_attachedAudio.RecordingId);
        TranscribeAudioButton.IsEnabled = canInteract;
        RenameAudioButton.Visibility = isPersistedRecording ? Visibility.Visible : Visibility.Collapsed;
        RenameAudioButton.IsEnabled = canInteract && isPersistedRecording;
        ExportAudioButton.IsEnabled = canInteract && !_isExportingAudio;
        AudioAttachmentBorder.Visibility = Visibility.Visible;
        RefreshAudioPlaybackUi();
        UpdateRecordMeetingButtonState();
    }

    private void RefreshAudioPlaybackUi()
    {
        if (PlayPauseAudioButton is null || StopAudioPlaybackButton is null)
        {
            return;
        }

        StopAudioPlaybackLabel.Text = L.Get("Main.AudioStop");
        StopAudioPlaybackButton.ToolTip = L.Get("Main.AudioStopTip");

        if (_attachedAudio is null)
        {
            PlayPauseAudioLabel.Text = L.Get("Main.AudioPlay");
            PlayPauseAudioButton.ToolTip = L.Get("Main.AudioPlayTip");
            PlayPauseAudioIcon.Data = (Geometry)FindResource("IconPlay");
            PlayPauseAudioButton.IsEnabled = false;
            StopAudioPlaybackButton.IsEnabled = false;
            AudioPlaybackSlider.IsEnabled = false;
            SetPlaybackSliderValue(0);
            AudioPlaybackTimeText.Text = $"00:00 / 00:00";
            return;
        }

        var state = _audioPlayback.State;
        var isPlaying = state == AudioPlaybackState.Playing;
        var isPaused = state == AudioPlaybackState.Paused;
        var canControl = CanControlAudioPlayback(_isStoppingRecording, _audioRecorder.IsActive);

        PlayPauseAudioLabel.Text = isPlaying ? L.Get("Main.AudioPause") : L.Get("Main.AudioPlay");
        PlayPauseAudioButton.ToolTip = isPlaying
            ? L.Get("Main.AudioPauseTip")
            : isPaused
                ? L.Get("Main.AudioResumeTip")
                : L.Get("Main.AudioPlayTip");
        PlayPauseAudioIcon.Data = (Geometry)FindResource(isPlaying ? "IconPause" : "IconPlay");
        PlayPauseAudioButton.IsEnabled = canControl && _audioPlayback.HasSource;
        StopAudioPlaybackButton.IsEnabled = canControl && state != AudioPlaybackState.Stopped;

        var total = GetAudioPlaybackTotalDuration();
        var position = _isDraggingPlaybackSlider && _pendingPlaybackDragTarget.HasValue
            ? _pendingPlaybackDragTarget.Value
            : _audioPlayback.Position;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (total > TimeSpan.Zero && position > total) position = total;

        AudioPlaybackTimeText.Text = $"{FormatDuration(position)} / {FormatDuration(total)}";
        AudioPlaybackSlider.IsEnabled = canControl && _audioPlayback.HasSource && total > TimeSpan.Zero;
        if (!_isDraggingPlaybackSlider)
        {
            var ratio = total > TimeSpan.Zero
                ? Math.Clamp(position.TotalMilliseconds / total.TotalMilliseconds, 0, 1)
                : 0;
            SetPlaybackSliderValue(ratio * AudioPlaybackSlider.Maximum);
        }
    }

    private TimeSpan GetAudioPlaybackTotalDuration()
    {
        if (_attachedAudio is null) return TimeSpan.Zero;
        var total = _audioPlayback.State == AudioPlaybackState.Stopped
            ? TimeSpan.Zero
            : _audioPlayback.Duration;
        if (total <= TimeSpan.Zero)
        {
            total = _attachedAudio.Duration;
        }
        if (total <= TimeSpan.Zero)
        {
            total = _audioPlayback.Duration;
        }
        return total;
    }

    private void SetPlaybackSliderValue(double value)
    {
        _isUpdatingPlaybackSlider = true;
        try
        {
            AudioPlaybackSlider.Value = Math.Clamp(value, AudioPlaybackSlider.Minimum, AudioPlaybackSlider.Maximum);
        }
        finally
        {
            _isUpdatingPlaybackSlider = false;
        }
    }

    internal static bool CanControlAudioPlayback(bool isStoppingRecording, bool isRecordingActive)
        => !isStoppingRecording && !isRecordingActive;

    private void AudioPlaybackSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingPlaybackSlider ||
            _attachedAudio is null ||
            !CanControlAudioPlayback(_isStoppingRecording, _audioRecorder.IsActive))
        {
            return;
        }

        var total = GetAudioPlaybackTotalDuration();
        if (total <= TimeSpan.Zero || AudioPlaybackSlider.Maximum <= 0)
        {
            return;
        }

        var ratio = Math.Clamp(e.NewValue / AudioPlaybackSlider.Maximum, 0, 1);
        var target = TimeSpan.FromMilliseconds(total.TotalMilliseconds * ratio);
        if (_isDraggingPlaybackSlider)
        {
            // 拖拽期间仅做时间预览，松手时统一 Seek，避免高频写 MediaPlayer.Position 造成卡顿
            _pendingPlaybackDragTarget = target;
            AudioPlaybackTimeText.Text = $"{FormatDuration(target)} / {FormatDuration(total)}";
            return;
        }

        _pendingPlaybackDragTarget = null;
        _audioPlayback.Seek(target);
    }

    private void ResetPlaybackSliderDragState()
    {
        _isDraggingPlaybackSlider = false;
        _pendingPlaybackDragTarget = null;
    }

    private void CommitAudioPlaybackSliderDrag()
    {
        if (!_isDraggingPlaybackSlider)
        {
            return;
        }

        _isDraggingPlaybackSlider = false;
        var target = _pendingPlaybackDragTarget;
        _pendingPlaybackDragTarget = null;
        if (target.HasValue &&
            _attachedAudio is not null &&
            CanControlAudioPlayback(_isStoppingRecording, _audioRecorder.IsActive))
        {
            _audioPlayback.Seek(target.Value);
            return;
        }

        RefreshAudioPlaybackUi();
    }

    private void AudioPlaybackSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_attachedAudio is null || !AudioPlaybackSlider.IsEnabled)
        {
            return;
        }

        _isDraggingPlaybackSlider = true;
        _pendingPlaybackDragTarget = null;
    }

    private void AudioPlaybackSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CommitAudioPlaybackSliderDrag();
    }

    private void AudioPlaybackSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        CommitAudioPlaybackSliderDrag();
    }

    private void OnAudioPlaybackStateChanged(object? sender, EventArgs e)
    {
        if (_isExiting) return;
        if (_audioPlayback.State == AudioPlaybackState.Playing)
        {
            if (!_audioPlaybackTimer.IsEnabled)
            {
                _audioPlaybackTimer.Start();
            }
        }
        else
        {
            _audioPlaybackTimer.Stop();
        }

        RefreshAudioPlaybackUi();
    }

    private void OnAudioPlaybackFailed(object? sender, string message)
    {
        if (_isExiting) return;
        _audioPlaybackTimer.Stop();
        SetStatus(L.Format("Main.AudioPlaybackFailed", message), isError: true);
        RefreshAudioPlaybackUi();
    }

    private void PlayPauseAudioButton_Click(object sender, RoutedEventArgs e)
    {
        if (_attachedAudio is null ||
            !CanControlAudioPlayback(_isStoppingRecording, _audioRecorder.IsActive))
        {
            return;
        }

        if (_audioPlayback.State == AudioPlaybackState.Playing)
        {
            _audioPlayback.Pause();
        }
        else
        {
            _speechService.Stop();
            _audioPlayback.Play();
        }
    }

    private void StopAudioPlaybackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_attachedAudio is null ||
            !CanControlAudioPlayback(_isStoppingRecording, _audioRecorder.IsActive))
        {
            return;
        }

        _audioPlayback.Stop();
    }

    private async void RenameAudioButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_attachedAudio is not { RecordingId.Length: > 0 } audio || _isStreaming || _isStoppingRecording)
            {
                return;
            }

            await RenameRecordingWithDialogAsync(audio.RecordingId, audio.DisplayName);
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    private async void ExportAudioButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_attachedAudio is null || _isStreaming || _isStoppingRecording || _isExportingAudio)
            {
                return;
            }

            var audio = _attachedAudio;
            await ExportAudioFileWithDialogAsync(audio.FilePath, audio.DisplayName);
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.AudioExportFailed", ex.Message), isError: true);
        }
    }

    private async Task ExportAudioFileWithDialogAsync(string sourcePath, string? suggestedTitle)
    {
        if (_isExportingAudio)
        {
            return;
        }

        _isExportingAudio = true;
        try
        {
            var baseName = SanitizeExportFileName(suggestedTitle);
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = $"TrayText-Meeting-{DateTime.Now:yyyyMMdd-HHmm}";
            }

            var dlg = new SaveFileDialog
            {
                Title = L.Get("Main.AudioExportTitle"),
                Filter = L.Get("Main.AudioExportFilter"),
                FileName = $"{baseName}.m4a",
                AddExtension = true,
                OverwritePrompt = true
            };

            if (dlg.ShowDialog(this) != true)
            {
                return;
            }

            var mode = dlg.FilterIndex switch
            {
                2 => AudioExportMode.SplitStereoM4a,
                3 => AudioExportMode.LosslessWav,
                _ => AudioExportMode.BalancedMonoM4a
            };

            ExportAudioButton.IsEnabled = false;
            SetStatus(L.Get("Main.EncodingAudio"), isBusy: true);
            try
            {
                await MeetingAudioRecorder.ExportAudioAsync(sourcePath, dlg.FileName, mode);
                SetStatus(L.Format("Main.AudioExported", Path.GetFileName(dlg.FileName)));
            }
            catch (Exception ex)
            {
                SetStatus(L.Format("Main.AudioExportFailed", ex.Message), isError: true);
            }
        }
        finally
        {
            _isExportingAudio = false;
            RefreshAttachedAudioUi();
        }
    }

    private static string SanitizeExportFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        }

        var cleaned = sb.ToString().Trim(' ', '.');
        return cleaned.Length > 80 ? cleaned[..80].TrimEnd(' ', '.') : cleaned;
    }

    private async Task LoadAndAttachAudioFileAsync(string filePath)
    {
        if (_audioRecorder.IsActive || _isStoppingRecording)
        {
            return;
        }

        SetStatus(L.Get("Main.EncodingAudio"), isBusy: true);
        var loaded = await MeetingAudioRecorder.LoadExternalAudioFileAsync(filePath);
        if (_isExiting || _isStreaming || _audioRecorder.IsActive || _isStoppingRecording)
        {
            return;
        }

        if (loaded is null)
        {
            SetStatus(L.Get("Main.AudioLoadFailed"), isError: true);
            return;
        }

        SetAttachedAudio(loaded);
        SetStatus(L.Format(
            "Main.AudioAttachedStatus",
            loaded.DisplayName,
            ImageAttachmentService.FormatFileSize(loaded.ByteLength)));
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours:D2}:{duration.Minutes:D2}:{duration.Seconds:D2}"
            : $"{duration.Minutes:D2}:{duration.Seconds:D2}";
    }

    internal void SetAttachedImage(ImageInput image, BitmapSource? thumbnail)
    {
        _imageLoadGeneration++;
        _attachedImage = image;
        _attachedImageThumb = thumbnail;
        HideVisionWarning();
        RefreshAttachedImageUi();
        UpdateInputPlaceholderText();
    }

    internal void ClearAttachedImage()
    {
        _imageLoadGeneration++;
        if (_attachedImage is null && _attachedImageThumb is null)
        {
            return;
        }

        _attachedImage = null;
        _attachedImageThumb = null;
        AttachedImageThumb.Source = null;
        HideVisionWarning();
        RefreshAttachedImageUi();
        UpdateInputPlaceholderText();
    }

    private void RefreshAttachedImageUi()
    {
        if (_attachedImage is null)
        {
            ImageAttachmentBorder.Visibility = Visibility.Collapsed;
            AttachedImageThumb.Source = null;
            AttachedImageNameText.Text = string.Empty;
            AttachedImageMetaText.Text = string.Empty;
            ExtractImageTextButton.IsEnabled = false;
            return;
        }

        AttachedImageThumb.Source = _attachedImageThumb;
        AttachedImageNameText.Text = _attachedImage.DisplayName;
        AttachedImageMetaText.Text = L.Format(
            "Main.ImageMetaFormat",
            _attachedImage.Width,
            _attachedImage.Height,
            ImageAttachmentService.FormatFileSize(_attachedImage.ByteLength));
        ExtractImageTextButton.IsEnabled = !_isStreaming;
        RemoveImageButton.IsEnabled = !_isStreaming;
        ImageAttachmentBorder.Visibility = Visibility.Visible;
    }

    private async void UploadFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming)
        {
            return;
        }

        try
        {
            var dlg = new OpenFileDialog
            {
                Title = L.Get("Main.MediaFileDialogTitle"),
                Filter = L.Get("Main.MediaFileDialogFilter"),
                CheckFileExists = true,
                Multiselect = false
            };

            if (dlg.ShowDialog(this) != true)
            {
                return;
            }

            if (MeetingAudioRecorder.IsSupportedAudioFile(dlg.FileName))
            {
                if (_audioRecorder.IsActive || _isStoppingRecording)
                {
                    SetStatus(L.Get("Main.AudioBlockedWhileRecording"), isError: true);
                    return;
                }

                await LoadAndAttachAudioFileAsync(dlg.FileName);
            }
            else if (ImageAttachmentService.IsSupportedImageFile(dlg.FileName))
            {
                await LoadAndAttachImageFileAsync(dlg.FileName);
            }
            else
            {
                SetStatus(L.Get("Main.UnsupportedMediaFile"), isError: true);
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    private async Task LoadAndAttachImageFileAsync(string filePath)
    {
        var gen = ++_imageLoadGeneration;
        SetStatus(L.Get("Main.ProcessingImage"), isBusy: true);
        var result = await ImageAttachmentService.LoadFromFileAsync(filePath, L.IsEnglish);
        ApplyImageLoadResult(result, gen, reportError: true);
    }

    private void ApplyImageLoadResult(ImageLoadResult result, int generation, bool reportError)
    {
        if (_isExiting || _isStreaming || generation != _imageLoadGeneration)
        {
            return;
        }

        if (!result.Success || result.Image is null)
        {
            if (reportError)
            {
                SetStatus(
                    result.ErrorMessage ?? L.Format("Main.Failed", L.IsEnglish ? "Unknown error" : "未知错误"),
                    isError: true);
            }

            return;
        }

        SetAttachedImage(result.Image, result.Thumbnail);
        SetStatus(L.Format(
            "Main.ImageAttachedStatus",
            result.Image.DisplayName,
            result.Image.Width,
            result.Image.Height,
            ImageAttachmentService.FormatFileSize(result.Image.ByteLength)));
    }

    private void RemoveImageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming)
        {
            return;
        }

        ClearAttachedImage();
        SetStatus(L.Get("Main.Ready"));
        InputTextBox.Focus();
    }

    private void InputCard_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!_isStreaming &&
            (TryGetDroppedImageFile(e.Data, out _) ||
             (!_audioRecorder.IsActive && !_isStoppingRecording && TryGetDroppedAudioFile(e.Data, out _))))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void InputCard_PreviewDrop(object sender, DragEventArgs e)
    {
        if (_isStreaming)
        {
            return;
        }

        try
        {
            if (TryGetDroppedAudioFile(e.Data, out var audioPath) && audioPath is not null)
            {
                e.Handled = true;
                await LoadAndAttachAudioFileAsync(audioPath);
                return;
            }

            if (TryGetDroppedImageFile(e.Data, out var filePath) && filePath is not null)
            {
                e.Handled = true;
                await LoadAndAttachImageFileAsync(filePath);
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    private static bool TryGetDroppedImageFile(IDataObject data, out string? filePath)
    {
        filePath = null;
        if (!data.GetDataPresent(DataFormats.FileDrop))
        {
            return false;
        }

        if (data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var f in files)
            {
                if (ImageAttachmentService.IsSupportedImageFile(f) && File.Exists(f))
                {
                    filePath = f;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryGetDroppedAudioFile(IDataObject data, out string? filePath)
    {
        filePath = null;
        if (!data.GetDataPresent(DataFormats.FileDrop))
        {
            return false;
        }

        if (data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var f in files)
            {
                if (MeetingAudioRecorder.IsSupportedAudioFile(f) && File.Exists(f))
                {
                    filePath = f;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryGetClipboardAudioFile(out string? filePath)
    {
        filePath = null;
        try
        {
            if (!Clipboard.ContainsFileDropList())
            {
                return false;
            }

            var files = Clipboard.GetFileDropList();
            if (files is null)
            {
                return false;
            }

            foreach (string? f in files)
            {
                if (MeetingAudioRecorder.IsSupportedAudioFile(f) && File.Exists(f))
                {
                    filePath = f;
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private async void PasteInputButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming)
        {
            return;
        }

        await TryPasteFromClipboardAsync();
        InputTextBox.Focus();
    }

    private async Task TryPasteFromClipboardAsync()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                var clip = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(clip))
                {
                    InputTextBox.Text = clip;
                    _restoredTranscriptPrefilledRecordingId = null;
                    InputTextBox.CaretIndex = clip.Length;
                    return;
                }
            }

            if (TryGetClipboardAudioFile(out var audioPath) && audioPath is not null)
            {
                if (_audioRecorder.IsActive || _isStoppingRecording)
                {
                    SetStatus(L.Get("Main.AudioBlockedWhileRecording"), isError: true);
                    return;
                }

                await LoadAndAttachAudioFileAsync(audioPath);
                return;
            }

            if (ImageAttachmentService.HasClipboardImage())
            {
                await TryAttachImageFromClipboardAsync(reportError: true, includeFileDrop: true);
                return;
            }

            if (Clipboard.ContainsFileDropList())
            {
                SetStatus(L.Get("Main.UnsupportedMediaFile"), isError: true);
                return;
            }

            SetStatus(L.Get("Main.ClipboardNothingToPaste"));
        }
        catch (Exception ex)
        {
            SetStatus(L.Format("Main.Failed", ex.Message), isError: true);
        }
    }

    private void ClearInputButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming)
        {
            return;
        }

        InputTextBox.Clear();
        ClearAttachedImage();
        if (!_isStoppingRecording)
        {
            ClearAttachedAudio();
        }
        InputTextBox.Focus();
    }

    private async Task TryAttachImageFromClipboardAsync(bool reportError, bool includeFileDrop)
    {
        var gen = ++_imageLoadGeneration;
        SetStatus(L.Get("Main.ProcessingImage"), isBusy: true);
        var result = await ImageAttachmentService.TryLoadFromClipboardAsync(L.IsEnglish, includeFileDrop);
        ApplyImageLoadResult(result, gen, reportError);
    }

    private static bool HasNonWhitespaceClipboardText()
    {
        try
        {
            return Clipboard.ContainsText() && !string.IsNullOrWhiteSpace(Clipboard.GetText());
        }
        catch
        {
            return false;
        }
    }

    private void TryPopulateFromClipboard(bool isAutoHotKey = false)
    {
        if (_isStreaming)
        {
            return;
        }

        try
        {
            if (Clipboard.ContainsText())
            {
                var clip = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(clip))
                {
                    InputTextBox.Text = clip;
                    _restoredTranscriptPrefilledRecordingId = null;
                    InputTextBox.CaretIndex = clip.Length;
                    return;
                }
            }

            if (isAutoHotKey)
            {
                // 全局热键自动读取时，仅在当前无图片且剪贴板为直接截图位图时附带图片，不覆写已有图片，也不误抓资源管理器复制的文件
                if (_attachedImage is null && ImageAttachmentService.HasDirectClipboardImage())
                {
                    _ = TryAttachImageFromClipboardAsync(reportError: false, includeFileDrop: false);
                }
            }
            else if (ImageAttachmentService.HasClipboardImage())
            {
                _ = TryAttachImageFromClipboardAsync(reportError: true, includeFileDrop: true);
            }
        }
        catch
        {
        }
    }

    private async void CopyResultButton_Click(object sender, RoutedEventArgs e)
    {
        string text;
        lock (_answerBuilder)
        {
            text = _answerBuilder.ToString();
        }

        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
            CopyResultLabel.Text = L.Get("Main.Copied");
            CopyResultButton.SetResourceReference(ForegroundProperty, "SuccessFgBrush");
            await Task.Delay(1400);
            CopyResultLabel.Text = L.Get("Main.CopyResult");
            CopyResultButton.ClearValue(ForegroundProperty);
        }
        catch
        {
            SetStatus(L.Get("Main.CopyFailed"), isError: true);
        }
    }

    private void UseAsInputButton_Click(object sender, RoutedEventArgs e)
    {
        string text;
        lock (_answerBuilder)
        {
            text = _answerBuilder.ToString();
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        ClearAttachedImage();
        HideVisionWarning();
        _restoredTranscriptPrefilledRecordingId = _lastOutputAction?.Id == TextAction.BuiltInSttActionId
            ? _attachedAudio?.RecordingId
            : null;
        InputTextBox.Text = text;
        InputTextBox.CaretIndex = text.Length;
        InputTextBox.Focus();
    }

    private void PinToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.AlwaysOnTop = PinToggleButton.IsChecked == true;
        Topmost = _settings.AlwaysOnTop;
        try
        {
            _settingsService.SaveSettings(_settings);
        }
        catch
        {
        }
    }

    private void DiffToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _showDiff = DiffToggleButton.IsChecked == true;
        UpdateOutputViewerMode();
        FlushOutputToUi();
    }

    private void SpeakToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_speechService.IsSpeaking)
        {
            _speechService.Stop();
            return;
        }

        string text;
        lock (_answerBuilder)
        {
            text = _answerBuilder.ToString();
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            SpeakToggleButton.IsChecked = false;
            return;
        }

        _audioPlayback.Stop();

        if (!_speechService.TrySpeak(text, out var err))
        {
            SpeakToggleButton.IsChecked = false;
            SetStatus(err ?? L.Get("Main.SpeakFailed"), isError: true);
        }
    }

    private void OnSpeechStateChanged(object? sender, bool isSpeaking)
    {
        if (_isExiting) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            SpeakToggleButton.IsChecked = isSpeaking;
            SpeakToggleLabel.Text = isSpeaking ? L.Get("Main.StopSpeak") : L.Get("Main.Speak");
        });
    }

    private void MarkdownToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.RenderMarkdown = MarkdownToggleButton.IsChecked == true;
        UpdateOutputViewerMode();
        FlushOutputToUi();
        try
        {
            _settingsService.SaveSettings(_settings);
        }
        catch
        {
        }
    }

    private void UpdateOutputViewerMode()
    {
        var showFlowDoc = _showDiff || _settings.RenderMarkdown;
        MarkdownViewer.Visibility = showFlowDoc ? Visibility.Visible : Visibility.Collapsed;
        PlainOutputTextBox.Visibility = showFlowDoc ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsDialog(initialSectionIndex: SettingsWindow.SectionConnection);
    }

    private void OpenSettingsDialog(int initialSectionIndex = 0)
    {
        _hotKeyManager.Unregister();
        _hotKeyManager.UnregisterTextExtractor();

        var dialog = new SettingsWindow(
            _settings,
            _actions,
            _aiClient,
            _updateService,
            _historyService,
            GetCurrentAppVersion(),
            initialSectionIndex)
        {
            Owner = this
        };

        var saved = dialog.ShowDialog() == true;
        if (dialog.DiscoveredUpdate is { Success: true, HasUpdate: true } foundUpdate)
        {
            ApplyAvailableUpdate(foundUpdate);
        }

        if (saved)
        {
            _settings = dialog.UpdatedSettings;
            _actions = dialog.UpdatedActions;
            L.SetLanguage(_settings.UiLanguage);
            ThemeService.ApplyTheme(_settings.ThemeMode);
            ThemeService.ApplyColorTheme(_settings.ColorTheme);
            ThemeService.ApplyFontSize(_settings.FontSizePreset);
            _settingsService.SaveSettings(_settings);
            _settingsService.SaveActions(_actions);
            AutoStartService.SetEnabled(_settings.StartWithWindows);

            ApplyLocalization();
            ApplySettingsToUi();
            RebuildActionButtons();
            HideVisionWarning();
            SetStatus(L.Get("Main.SettingsSaved"));

            _ = ApplyHistoryRetentionAfterSettingsSaveAsync(_settings.HistoryRetentionDays, _settings.PersistHistory);
        }
        else
        {
            // 用户如果在设置中点击了立即清空历史但最终点了取消，仍刷新列表计数
            RefreshHistoryList();
        }

        AttachAndRegisterHotKey();
    }

    private async Task ApplyHistoryRetentionAfterSettingsSaveAsync(int retentionDays, bool persistHistory)
    {
        var retentionResult = await _historyService.ApplyRetentionAsync(retentionDays, persistHistory);
        if (_isExiting)
        {
            return;
        }

        RefreshHistoryList();
        if (!retentionResult.Success && !_isStreaming)
        {
            SetStatus(L.Format("Main.HistorySyncFailed", retentionResult.ErrorMessage ?? string.Empty), isError: true);
        }
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (!_isStreaming &&
                !ReferenceEquals(Keyboard.FocusedElement, HistorySearchTextBox) &&
                !HasNonWhitespaceClipboardText())
            {
                if (TryGetClipboardAudioFile(out var audioPath) && audioPath is not null)
                {
                    e.Handled = true;
                    if (_audioRecorder.IsActive || _isStoppingRecording)
                    {
                        SetStatus(L.Get("Main.AudioBlockedWhileRecording"), isError: true);
                    }
                    else
                    {
                        await LoadAndAttachAudioFileAsync(audioPath);
                    }
                }
                else if (ImageAttachmentService.HasClipboardImage())
                {
                    e.Handled = true;
                    await TryAttachImageFromClipboardAsync(reportError: true, includeFileDrop: true);
                }
            }
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            var enabled = _actions.Where(a => a.IsEnabled && !string.IsNullOrWhiteSpace(a.Name)).ToList();
            if (enabled.Count > 0)
            {
                var target = enabled.FirstOrDefault(a => a.Id == _settings.LastActionId) ?? enabled[0];
                await RunActionAsync(target);
            }
        }
        else if (e.Key == Key.H && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            SetHistoryDrawerOpen(!_isHistoryDrawerOpen);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_isStreaming)
            {
                _activeCts?.Cancel();
            }
            else if (_isHistoryDrawerOpen)
            {
                SetHistoryDrawerOpen(false);
            }
            else if (_settings.MinimizeToTray)
            {
                HideToTray(showTip: false);
            }
            else
            {
                WindowState = WindowState.Minimized;
            }
        }
    }
}
