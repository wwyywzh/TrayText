using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TrayText.Core.Models;
using TrayText.Core.Services;
using TrayText.Services;

namespace TrayText;

public partial class SettingsWindow : Window
{
    private readonly OpenAiCompatibleClient _aiClient;
    private readonly AudioTranscriptionClient _sttClient = new();
    private readonly UpdateService _updateService;
    private readonly HistoryService _historyService;
    private readonly string _currentVersion;
    private readonly ObservableCollection<TextAction> _editableActions;
    private readonly string _originalLanguage;
    private readonly AppThemeMode _originalThemeMode;
    private readonly AppColorTheme _originalColorTheme;
    private readonly AppFontSizePreset _originalFontSizePreset;
    private CancellationTokenSource? _testCts;
    private CancellationTokenSource? _ocrTestCts;
    private CancellationTokenSource? _ocrDownloadCts;
    private CancellationTokenSource? _sttTestCts;
    private bool _isTestingOcr;
    private bool _isDownloadingOcrEngine;
    private string _ocrDownloadStatusMessage = string.Empty;
    private CancellationTokenSource? _proxyTestCts;
    private CancellationTokenSource? _updateCts;
    private bool _suppressActionEditorEvents;
    private bool _suppressLanguageEvent;
    private bool _suppressThemeEvent;
    private bool _suppressColorThemeEvent;
    private bool _suppressFontSizeEvent;
    private bool _suppressHistoryCountEvent;
    private bool _suppressProfileEvent;
    private bool _suppressOcrProviderEvent;
    private bool _suppressSttProviderEvent;
    private List<ApiProfile> _editableProfiles = [];
    private string _activeProfileId = string.Empty;
    private List<string> _cachedModels = [];
    private Dictionary<OcrProvider, ProviderEndpointConfig> _editableOcrConfigs = new();
    private OcrProvider _currentOcrProvider = OcrProvider.SameAsCurrent;
    private List<string> _ocrCachedModels = [];
    private Dictionary<SttProvider, ProviderEndpointConfig> _editableSttConfigs = new();
    private SttProvider _currentSttProvider = SttProvider.Deepgram;
    private List<string> _sttCachedModels = [];

    public const int SectionGeneral = 0;
    public const int SectionActions = 1;
    public const int SectionConnection = 2;
    public const int SectionProxy = 3;
    public const int SectionUpdates = 4;

    public AppSettings UpdatedSettings { get; private set; }
    public List<TextAction> UpdatedActions { get; private set; }
    public UpdateCheckResult? DiscoveredUpdate { get; private set; }

    public SettingsWindow(
        AppSettings currentSettings,
        List<TextAction> currentActions,
        OpenAiCompatibleClient aiClient,
        UpdateService updateService,
        HistoryService historyService,
        string currentVersion,
        int initialSectionIndex = 0)
    {
        InitializeComponent();

        _aiClient = aiClient;
        _updateService = updateService;
        _historyService = historyService;
        _currentVersion = currentVersion;
        _originalLanguage = currentSettings.UiLanguage;
        _originalThemeMode = currentSettings.ThemeMode;
        _originalColorTheme = currentSettings.ColorTheme;
        _originalFontSizePreset = currentSettings.FontSizePreset;
        UpdatedSettings = currentSettings.Clone();
        UpdatedActions = currentActions.Select(a => a.Clone()).ToList();
        _editableActions = new ObservableCollection<TextAction>(UpdatedActions);

        ThemeService.ApplyWindowChrome(this);

        LoadSettingsIntoControls(UpdatedSettings);
        ApplyLocalization();
        SelectSection(Math.Clamp(initialSectionIndex, 0, 4));

        ActionsListBox.ItemsSource = _editableActions;
        if (_editableActions.Count > 0)
        {
            ActionsListBox.SelectedIndex = 0;
        }
        else
        {
            UpdateActionEditorState();
        }
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        ThemeService.ApplyWindowChrome(this);
    }

    private void SelectSection(int index)
    {
        NavGeneralRadio.IsChecked = index == SectionGeneral;
        NavActionsRadio.IsChecked = index == SectionActions;
        NavConnectionRadio.IsChecked = index == SectionConnection;
        NavProxyRadio.IsChecked = index == SectionProxy;
        NavUpdatesRadio.IsChecked = index == SectionUpdates;

        UpdateVisiblePanel(index);
    }

    private void NavRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && int.TryParse(tag, out var idx))
        {
            UpdateVisiblePanel(idx);
        }
    }

    private void UpdateVisiblePanel(int index)
    {
        if (PanelConnection is null) return;
        PanelGeneral.Visibility = index == SectionGeneral ? Visibility.Visible : Visibility.Collapsed;
        PanelActions.Visibility = index == SectionActions ? Visibility.Visible : Visibility.Collapsed;
        PanelConnection.Visibility = index == SectionConnection ? Visibility.Visible : Visibility.Collapsed;
        PanelProxy.Visibility = index == SectionProxy ? Visibility.Visible : Visibility.Collapsed;
        PanelUpdates.Visibility = index == SectionUpdates ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyLocalization()
    {
        Title = L.Get("Settings.Title");
        SidebarHeaderText.Text = L.Get("Settings.SidebarHeader");
        SidebarVersionText.Text = $"v{_currentVersion}";

        NavConnectionRadio.Content = L.Get("Settings.NavConnection");
        NavProxyRadio.Content = L.Get("Settings.NavProxy");
        NavActionsRadio.Content = L.Get("Settings.NavActions");
        NavGeneralRadio.Content = L.Get("Settings.NavGeneral");
        NavUpdatesRadio.Content = L.Get("Settings.NavUpdates");

        HeadingConnectionText.Text = L.Get("Settings.NavConnection");
        HeadingProxyText.Text = L.Get("Settings.NavProxy");
        HeadingActionsText.Text = L.Get("Settings.NavActions");
        HeadingGeneralText.Text = L.Get("Settings.NavGeneral");
        HeadingUpdatesText.Text = L.Get("Settings.NavUpdates");

        SectionAiTitle.Text = L.Get("Settings.SectionAi");
        ProfileLabel.Text = L.Get("Settings.Profile");
        RenameProfileButton.Content = L.Get("Settings.Rename");
        AddProfileButton.Content = L.Get("Settings.Add");
        DeleteProfileButton.Content = L.Get("Settings.Delete");
        BaseUrlLabel.Text = L.Get("Settings.BaseUrl");
        ApiKeyLabel.Text = L.Get("Settings.ApiKey");
        ShowApiKeyToggle.Content = ShowApiKeyToggle.IsChecked == true ? L.Get("Settings.Hide") : L.Get("Settings.Show");
        ModelLabel.Text = L.Get("Settings.Model");
        DisableThinkingCheckBox.Content = L.Get("Settings.DisableThinking");
        TestConnectionButton.Content = L.Get("Settings.TestAndFetch");
        TimeoutLabel.Text = L.Get("Settings.Timeout");
        ApiKeyHintText.Text = L.Get("Settings.ApiKeyHint");

        SectionOcrTitle.Text = L.Get("Settings.SectionOcr");
        OcrProviderLabel.Text = L.Get("Settings.OcrProvider");
        OcrBaseUrlLabel.Text = L.Get("Settings.BaseUrl");
        OcrApiKeyLabel.Text = L.Get("Settings.ApiKey");
        ShowOcrApiKeyToggle.Content = ShowOcrApiKeyToggle.IsChecked == true ? L.Get("Settings.Hide") : L.Get("Settings.Show");
        OcrModelLabel.Text = L.Get("Settings.OcrModel");
        DownloadOcrEngineButton.Content = L.Get("Settings.OcrRapidDownload");
        TestOcrConnectionButton.Content = L.Get("Settings.TestAndFetch");
        PopulateOcrProviderComboBox(GetSelectedOcrProvider());
        UpdateOcrProviderUi();

        SectionSttTitle.Text = L.Get("Settings.SectionStt");
        SttProviderLabel.Text = L.Get("Settings.SttProvider");
        SttBaseUrlLabel.Text = L.Get("Settings.BaseUrl");
        SttApiKeyLabel.Text = L.Get("Settings.ApiKey");
        ShowSttApiKeyToggle.Content = ShowSttApiKeyToggle.IsChecked == true ? L.Get("Settings.Hide") : L.Get("Settings.Show");
        SttModelLabel.Text = L.Get("Settings.SttModel");
        TestSttConnectionButton.Content = L.Get("Settings.TestAndFetch");
        SttDiarizeCheckBox.Content = L.Get("Settings.SttDiarize");
        SttLocalChannelSplitCheckBox.Content = L.Get("Settings.SttLocalChannelSplit");
        SttSuppressBleedCheckBox.Content = L.Get("Settings.SttSuppressBleed");
        PopulateSttProviderComboBox(GetSelectedSttProvider());
        UpdateSttProviderUi();

        SectionProxyTitle.Text = L.Get("Settings.SectionProxy");
        ProxyDirectRadio.Content = L.Get("Settings.ProxyDirect");
        ProxySystemRadio.Content = L.Get("Settings.ProxySystem");
        ProxyCustomRadio.Content = L.Get("Settings.ProxyCustom");
        ProxyServerLabel.Text = L.Get("Settings.ProxyServer");
        ProxyAuthLabel.Text = L.Get("Settings.ProxyAuth");
        ProxyUserTextBox.ToolTip = L.Get("Settings.ProxyUserTip");
        ProxyPasswordBox.ToolTip = L.Get("Settings.ProxyPassTip");
        BypassLocalCheckBox.Content = L.Get("Settings.BypassLocal");
        TestProxyButton.Content = L.Get("Settings.TestProxy");

        ThemeLabel.Text = L.Get("Settings.ThemeLabel");
        ThemeDescText.Text = L.Get("Settings.ThemeDesc");
        ThemeLightRadio.Content = L.Get("Settings.ThemeLight");
        ThemeSystemRadio.Content = L.Get("Settings.ThemeSystem");
        ThemeDarkRadio.Content = L.Get("Settings.ThemeDark");
        ColorThemeLabel.Text = L.Get("Settings.ColorTheme");
        ColorMonochromeLabel.Text = L.Get("Settings.ColorMonochrome");
        ColorAmberLabel.Text = L.Get("Settings.ColorAmber");
        ColorAzureLabel.Text = L.Get("Settings.ColorAzure");
        ColorEmeraldLabel.Text = L.Get("Settings.ColorEmerald");
        ColorVioletLabel.Text = L.Get("Settings.ColorViolet");
        ColorRoseLabel.Text = L.Get("Settings.ColorRose");
        ColorSlateLabel.Text = L.Get("Settings.ColorSlate");
        FontSizeLabel.Text = L.Get("Settings.FontSizeLabel");
        FontSizeDescText.Text = L.Get("Settings.FontSizeDesc");
        FontSmallRadio.Content = L.Get("Settings.FontSizeSmall");
        FontNormalRadio.Content = L.Get("Settings.FontSizeNormal");
        FontLargeRadio.Content = L.Get("Settings.FontSizeLarge");
        FontExtraLargeRadio.Content = L.Get("Settings.FontSizeExtraLarge");
        LanguageLabel.Text = L.Get("Settings.Language");

        SectionHistoryTitle.Text = L.Get("Settings.SectionHistory");
        HistoryRetentionDaysLabel.Text = L.Get("Settings.HistoryRetentionDays");
        HistoryRetentionDaysHint.Text = L.Get("Settings.HistoryRetentionDaysHint");
        PersistHistoryCheckBox.Content = L.Get("Settings.HistoryPersist");
        ClearHistorySettingsButton.Content = L.Get("Settings.HistoryClearNow");
        UpdateHistoryCountText();

        SectionGeneralTitle.Text = L.Get("Settings.SectionGeneral");
        MinimizeToTrayCheckBox.Content = L.Get("Settings.MinimizeToTray");
        GlobalHotKeyCheckBox.Content = L.Get("Settings.EnableHotKey");
        HotKeyHintText.Text = L.Get("Settings.HotKeyHint");
        AutoClipboardCheckBox.Content = L.Get("Settings.AutoClipboard");
        TextExtractorHotKeyCheckBox.Content = L.Get("Settings.EnableTextExtractorHotKey");
        TextExtractorHotKeyHintText.Text = L.Get("Settings.TextExtractorHotKeyHint");
        TextExtractorAutoCopyCheckBox.Content = L.Get("Settings.TextExtractorAutoCopy");
        TextExtractorOpenWindowCheckBox.Content = L.Get("Settings.TextExtractorOpenWindow");
        AutoStartCheckBox.Content = L.Get("Settings.AutoStart");

        AutoCheckUpdatesCheckBox.Content = L.Get("Settings.AutoCheckUpdates");
        CurrentVersionText.Text = L.Format("Settings.CurrentVersion", _currentVersion);
        CheckUpdatesButton.Content = L.Get("Settings.CheckUpdatesNow");
        if (DiscoveredUpdate is { Success: true, HasUpdate: true })
        {
            ViewUpdateButton.Content = L.Format("Settings.ViewUpdate", DiscoveredUpdate.LatestVersion);
        }

        ActionsListTitleText.Text = L.Get("Settings.ActionsListTitle");
        AddActionButton.Content = L.Get("Settings.Add");
        DeleteActionButton.Content = L.Get("Settings.Delete");
        MoveUpActionButton.Content = L.Get("Settings.MoveUp");
        MoveDownActionButton.Content = L.Get("Settings.MoveDown");
        ResetActionsButton.Content = L.Get("Settings.ResetDefaults");
        ActionNameLabel.Text = L.Get("Settings.ActionName");
        ActionEnabledCheckBox.Content = L.Get("Settings.ActionEnabled");
        ActionPromptLabel.Text = L.Get("Settings.ActionPrompt");
        ActionHintText.Text = L.Get("Settings.ActionHint");

        FooterPrivacyText.Text = L.Get("Settings.FooterPrivacy");
        CancelDialogButton.Content = L.Get("Settings.Cancel");
        SaveDialogButton.Content = L.Get("Settings.Save");

        UpdateResolvedUrlPreview();
        UpdateOcrResolvedUrlPreview();
        UpdateSttResolvedUrlPreview();
    }

    private void LoadSettingsIntoControls(AppSettings s)
    {
        s.EnsureProfilesInitialized();
        s.EnsureProviderConfigsInitialized();
        _editableProfiles = s.Profiles.Select(p => p.Clone()).ToList();
        _activeProfileId = s.ActiveProfileId;
        var active = _editableProfiles.FirstOrDefault(p => string.Equals(p.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase))
            ?? _editableProfiles[0];
        _activeProfileId = active.Id;

        RefreshProfileComboBox(active.Id);
        LoadProfileIntoFields(active);
        TimeoutTextBox.Text = s.TimeoutSeconds.ToString();

        _editableOcrConfigs = new Dictionary<OcrProvider, ProviderEndpointConfig>();
        foreach (var provider in Enum.GetValues<OcrProvider>())
        {
            if (provider == OcrProvider.SameAsCurrent) continue;
            if (s.OcrProviderConfigs.TryGetValue(provider.ToString(), out var savedOcr) && savedOcr is not null)
            {
                _editableOcrConfigs[provider] = savedOcr.Clone();
            }
        }
        if (s.OcrProvider != OcrProvider.SameAsCurrent && !_editableOcrConfigs.ContainsKey(s.OcrProvider))
        {
            _editableOcrConfigs[s.OcrProvider] = s.GetOcrProviderConfig(s.OcrProvider);
        }
        _currentOcrProvider = s.OcrProvider;
        PopulateOcrProviderComboBox(s.OcrProvider);
        LoadOcrProviderIntoFields(s.OcrProvider);

        _editableSttConfigs = new Dictionary<SttProvider, ProviderEndpointConfig>();
        foreach (var provider in Enum.GetValues<SttProvider>())
        {
            if (s.SttProviderConfigs.TryGetValue(provider.ToString(), out var savedStt) && savedStt is not null)
            {
                _editableSttConfigs[provider] = savedStt.Clone();
            }
        }
        if (!_editableSttConfigs.ContainsKey(s.SttProvider))
        {
            _editableSttConfigs[s.SttProvider] = s.GetSttProviderConfig(s.SttProvider);
        }
        _currentSttProvider = s.SttProvider;
        PopulateSttProviderComboBox(s.SttProvider);
        LoadSttProviderIntoFields(s.SttProvider);
        SttDiarizeCheckBox.IsChecked = s.SttDiarize;
        SttLocalChannelSplitCheckBox.IsChecked = s.SttLocalChannelSplit;
        SttSuppressBleedCheckBox.IsChecked = s.SttSuppressBleed;

        ProxyDirectRadio.IsChecked = s.ProxyMode == ProxyMode.Direct;
        ProxySystemRadio.IsChecked = s.ProxyMode == ProxyMode.System;
        ProxyCustomRadio.IsChecked = s.ProxyMode == ProxyMode.Custom;

        ProxyProtocolComboBox.SelectedIndex = s.ProxyProtocol switch
        {
            ProxyProtocol.Https => 1,
            ProxyProtocol.Socks5 => 2,
            _ => 0
        };
        ProxyHostTextBox.Text = s.ProxyHost;
        ProxyPortTextBox.Text = s.ProxyPort.ToString();
        ProxyUserTextBox.Text = s.ProxyUsername;
        ProxyPasswordBox.Password = s.ProxyPassword;
        BypassLocalCheckBox.IsChecked = s.BypassProxyOnLocal;

        _suppressThemeEvent = true;
        ThemeLightRadio.IsChecked = s.ThemeMode == AppThemeMode.Light;
        ThemeSystemRadio.IsChecked = s.ThemeMode == AppThemeMode.System;
        ThemeDarkRadio.IsChecked = s.ThemeMode == AppThemeMode.Dark;
        _suppressThemeEvent = false;

        _suppressColorThemeEvent = true;
        ColorMonochromeRadio.IsChecked = s.ColorTheme == AppColorTheme.Monochrome;
        ColorAmberRadio.IsChecked = s.ColorTheme == AppColorTheme.Amber;
        ColorAzureRadio.IsChecked = s.ColorTheme == AppColorTheme.Azure;
        ColorEmeraldRadio.IsChecked = s.ColorTheme == AppColorTheme.Emerald;
        ColorVioletRadio.IsChecked = s.ColorTheme == AppColorTheme.Violet;
        ColorRoseRadio.IsChecked = s.ColorTheme == AppColorTheme.Rose;
        ColorSlateRadio.IsChecked = s.ColorTheme == AppColorTheme.Slate;
        _suppressColorThemeEvent = false;

        _suppressFontSizeEvent = true;
        FontSmallRadio.IsChecked = s.FontSizePreset == AppFontSizePreset.Small;
        FontNormalRadio.IsChecked = s.FontSizePreset == AppFontSizePreset.Normal;
        FontLargeRadio.IsChecked = s.FontSizePreset == AppFontSizePreset.Large;
        FontExtraLargeRadio.IsChecked = s.FontSizePreset == AppFontSizePreset.ExtraLarge;
        _suppressFontSizeEvent = false;

        _suppressLanguageEvent = true;
        LanguageComboBox.SelectedIndex = string.Equals(s.UiLanguage, L.EnUs, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _suppressLanguageEvent = false;

        SetHistoryRetentionDaysValue(AppSettings.ClampHistoryRetentionDays(s.HistoryRetentionDays));
        PersistHistoryCheckBox.IsChecked = s.PersistHistory;

        MinimizeToTrayCheckBox.IsChecked = s.MinimizeToTray;
        GlobalHotKeyCheckBox.IsChecked = s.GlobalHotKeyEnabled;
        HotKeyRecorderTextBox.Text = s.GlobalHotKey;
        AutoClipboardCheckBox.IsChecked = s.AutoReadClipboardOnHotKey;
        TextExtractorHotKeyCheckBox.IsChecked = s.TextExtractorHotKeyEnabled;
        TextExtractorHotKeyRecorderTextBox.Text = s.TextExtractorHotKey;
        TextExtractorAutoCopyCheckBox.IsChecked = s.TextExtractorAutoCopy;
        TextExtractorOpenWindowCheckBox.IsChecked = s.TextExtractorOpenWindow;
        AutoStartCheckBox.IsChecked = s.StartWithWindows;
        AutoCheckUpdatesCheckBox.IsChecked = s.AutoCheckUpdates;

        UpdateResolvedUrlPreview();
        UpdateOcrResolvedUrlPreview();
        UpdateSttResolvedUrlPreview();
        UpdateCustomProxyPanelState();
    }

    private void RefreshProfileComboBox(string selectedId)
    {
        _suppressProfileEvent = true;
        try
        {
            ProfileComboBox.ItemsSource = null;
            ProfileComboBox.ItemsSource = _editableProfiles;
            var target = _editableProfiles.FirstOrDefault(p => string.Equals(p.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                ?? _editableProfiles.FirstOrDefault();
            ProfileComboBox.SelectedItem = target;
            DeleteProfileButton.IsEnabled = _editableProfiles.Count > 1;
        }
        finally
        {
            _suppressProfileEvent = false;
        }
    }

    private void LoadProfileIntoFields(ApiProfile profile)
    {
        _suppressProfileEvent = true;
        try
        {
            ProfileNameTextBox.Text = profile.Name;
            BaseUrlTextBox.Text = profile.BaseUrl;
            ApiKeyPasswordBox.Password = profile.ApiKey;
            ApiKeyVisibleTextBox.Text = profile.ApiKey;
            _cachedModels = AppSettings.NormalizeCachedModels(profile.CachedModels);
            ModelComboBox.ItemsSource = _cachedModels.Count > 0 ? _cachedModels : null;
            ModelComboBox.Text = profile.Model;
            DisableThinkingCheckBox.IsChecked = profile.DisableThinking;
        }
        finally
        {
            _suppressProfileEvent = false;
        }

        UpdateResolvedUrlPreview();
    }

    private void SaveFieldsIntoActiveProfile()
    {
        var active = _editableProfiles.FirstOrDefault(p => string.Equals(p.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase));
        if (active is null) return;

        if (ProfileNameTextBox.Visibility == Visibility.Visible)
        {
            var name = ProfileNameTextBox.Text.Trim();
            if (!string.IsNullOrEmpty(name))
            {
                active.Name = name;
            }
        }

        active.BaseUrl = BaseUrlTextBox.Text.Trim();
        active.ApiKey = ShowApiKeyToggle.IsChecked == true
            ? ApiKeyVisibleTextBox.Text.Trim()
            : ApiKeyPasswordBox.Password.Trim();
        active.Model = ModelComboBox.Text.Trim();
        active.DisableThinking = DisableThinkingCheckBox.IsChecked == true;
        active.CachedModels = AppSettings.NormalizeCachedModels(_cachedModels);
    }

    private void ProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressProfileEvent) return;
        if (ProfileComboBox.SelectedItem is not ApiProfile next) return;
        if (string.Equals(next.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase)) return;

        SaveFieldsIntoActiveProfile();
        _activeProfileId = next.Id;
        LoadProfileIntoFields(next);
        TestResultText.Visibility = Visibility.Collapsed;
    }

    private void BeginInlineProfileRename()
    {
        var active = _editableProfiles.FirstOrDefault(p => string.Equals(p.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase));
        if (active is null) return;

        ProfileNameTextBox.Text = active.Name;
        ProfileComboBox.Visibility = Visibility.Collapsed;
        ProfileNameTextBox.Visibility = Visibility.Visible;
        ProfileNameTextBox.Focus();
        ProfileNameTextBox.SelectAll();
    }

    private void CommitInlineProfileRename(bool cancel = false)
    {
        if (ProfileNameTextBox.Visibility != Visibility.Visible) return;

        var active = _editableProfiles.FirstOrDefault(p => string.Equals(p.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase));
        if (!cancel && active is not null)
        {
            var name = ProfileNameTextBox.Text.Trim();
            if (!string.IsNullOrEmpty(name))
            {
                active.Name = name;
            }
        }

        ProfileNameTextBox.Visibility = Visibility.Collapsed;
        ProfileComboBox.Visibility = Visibility.Visible;
        RefreshProfileComboBox(_activeProfileId);
    }

    private void RenameProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileNameTextBox.Visibility == Visibility.Visible)
        {
            CommitInlineProfileRename();
        }
        else
        {
            BeginInlineProfileRename();
        }
    }

    private void ProfileNameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitInlineProfileRename();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CommitInlineProfileRename(cancel: true);
        }
    }

    private void ProfileNameTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitInlineProfileRename();
    }

    private void AddProfileButton_Click(object sender, RoutedEventArgs e)
    {
        CommitInlineProfileRename();
        SaveFieldsIntoActiveProfile();
        var nextIndex = _editableProfiles.Count + 1;
        var created = new ApiProfile
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = L.Format("Settings.NewProfileName", nextIndex),
            BaseUrl = AppSettings.DefaultOpenAiBaseUrl,
            ApiKey = string.Empty,
            Model = string.Empty,
            DisableThinking = false,
            CachedModels = []
        };
        _editableProfiles.Add(created);
        _activeProfileId = created.Id;
        RefreshProfileComboBox(created.Id);
        LoadProfileIntoFields(created);
        TestResultText.Visibility = Visibility.Collapsed;
        BeginInlineProfileRename();
    }

    private void DeleteProfileButton_Click(object sender, RoutedEventArgs e)
    {
        CommitInlineProfileRename(cancel: true);
        if (_editableProfiles.Count <= 1) return;
        var idx = _editableProfiles.FindIndex(p => string.Equals(p.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        _editableProfiles.RemoveAt(idx);
        var next = _editableProfiles[Math.Clamp(idx - 1, 0, _editableProfiles.Count - 1)];
        _activeProfileId = next.Id;
        RefreshProfileComboBox(next.Id);
        LoadProfileIntoFields(next);
        TestResultText.Visibility = Visibility.Collapsed;
    }

    private AppColorTheme GetSelectedColorTheme()
    {
        if (ColorMonochromeRadio.IsChecked == true) return AppColorTheme.Monochrome;
        if (ColorAmberRadio.IsChecked == true) return AppColorTheme.Amber;
        if (ColorAzureRadio.IsChecked == true) return AppColorTheme.Azure;
        if (ColorEmeraldRadio.IsChecked == true) return AppColorTheme.Emerald;
        if (ColorVioletRadio.IsChecked == true) return AppColorTheme.Violet;
        if (ColorRoseRadio.IsChecked == true) return AppColorTheme.Rose;
        if (ColorSlateRadio.IsChecked == true) return AppColorTheme.Slate;
        return AppColorTheme.Monochrome;
    }

    private void ColorThemeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressColorThemeEvent) return;
        ThemeService.ApplyColorTheme(GetSelectedColorTheme());
    }

    private AppSettings BuildSettingsFromControls()
    {
        CommitInlineProfileRename();
        SaveFieldsIntoActiveProfile();
        var s = UpdatedSettings.Clone();
        s.Profiles = _editableProfiles.Select(p => p.Clone()).ToList();
        s.ActiveProfileId = _activeProfileId;
        var active = s.EnsureProfilesInitialized();
        s.ApplyProfileToTopLevel(active);
        s.ColorTheme = GetSelectedColorTheme();

        SaveFieldsIntoCurrentOcrProvider();
        s.OcrProvider = _currentOcrProvider;
        s.OcrProviderConfigs = new Dictionary<string, ProviderEndpointConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (provider, cfg) in _editableOcrConfigs)
        {
            if (provider == OcrProvider.SameAsCurrent) continue;
            if (HasMeaningfulOcrConfig(provider, cfg))
            {
                var copy = cfg.Clone();
                copy.EncryptedApiKey = string.Empty;
                s.OcrProviderConfigs[provider.ToString()] = copy;
            }
        }
        s.EncryptedOcrApiKey = string.Empty;
        if (_currentOcrProvider == OcrProvider.SameAsCurrent)
        {
            s.OcrBaseUrl = string.Empty;
            s.OcrApiKey = string.Empty;
            s.OcrModel = string.Empty;
            s.OcrCachedModels = [];
        }
        else
        {
            var activeOcr = _editableOcrConfigs.TryGetValue(_currentOcrProvider, out var ocrCfg)
                ? ocrCfg.Clone()
                : new ProviderEndpointConfig();
            s.OcrBaseUrl = activeOcr.BaseUrl;
            s.OcrApiKey = activeOcr.ApiKey;
            s.OcrModel = activeOcr.Model;
            s.OcrCachedModels = AppSettings.NormalizeCachedModels(activeOcr.CachedModels);
        }

        SaveFieldsIntoCurrentSttProvider();
        s.SttProvider = _currentSttProvider;
        s.SttProviderConfigs = new Dictionary<string, ProviderEndpointConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (provider, cfg) in _editableSttConfigs)
        {
            if (HasMeaningfulSttConfig(provider, cfg))
            {
                var copy = cfg.Clone();
                copy.EncryptedApiKey = string.Empty;
                s.SttProviderConfigs[provider.ToString()] = copy;
            }
        }
        var activeStt = _editableSttConfigs.TryGetValue(_currentSttProvider, out var sttCfg)
            ? sttCfg.Clone()
            : new ProviderEndpointConfig();
        s.SttBaseUrl = activeStt.BaseUrl;
        s.SttApiKey = activeStt.ApiKey;
        s.EncryptedSttApiKey = string.Empty;
        s.SttModel = activeStt.Model;
        s.SttDiarize = SttDiarizeCheckBox.IsChecked == true;
        s.SttLocalChannelSplit = SttLocalChannelSplitCheckBox.IsChecked == true;
        s.SttSuppressBleed = SttSuppressBleedCheckBox.IsChecked == true;
        s.SttCachedModels = AppSettings.NormalizeCachedModels(activeStt.CachedModels);

        if (!int.TryParse(TimeoutTextBox.Text.Trim(), out var timeout))
        {
            timeout = 90;
        }
        s.TimeoutSeconds = Math.Clamp(timeout, 10, 600);

        s.ProxyMode = ProxyDirectRadio.IsChecked == true
            ? ProxyMode.Direct
            : ProxyCustomRadio.IsChecked == true
                ? ProxyMode.Custom
                : ProxyMode.System;

        s.ProxyProtocol = ProxyProtocolComboBox.SelectedIndex switch
        {
            1 => ProxyProtocol.Https,
            2 => ProxyProtocol.Socks5,
            _ => ProxyProtocol.Http
        };
        s.ProxyHost = ProxyHostTextBox.Text.Trim();
        if (!int.TryParse(ProxyPortTextBox.Text.Trim(), out var port))
        {
            port = 7890;
        }
        s.ProxyPort = Math.Clamp(port, 1, 65535);
        s.ProxyUsername = ProxyUserTextBox.Text.Trim();
        s.ProxyPassword = ProxyPasswordBox.Password;
        s.BypassProxyOnLocal = BypassLocalCheckBox.IsChecked == true;

        s.ThemeMode = ThemeLightRadio.IsChecked == true
            ? AppThemeMode.Light
            : ThemeDarkRadio.IsChecked == true
                ? AppThemeMode.Dark
                : AppThemeMode.System;

        s.FontSizePreset = GetSelectedFontSizePreset();

        s.UiLanguage = LanguageComboBox.SelectedIndex == 1 ? L.EnUs : L.ZhCn;
        s.HistoryRetentionDays = GetCurrentHistoryRetentionDaysValue();
        s.PersistHistory = PersistHistoryCheckBox.IsChecked == true;

        s.MinimizeToTray = MinimizeToTrayCheckBox.IsChecked == true;
        s.GlobalHotKeyEnabled = GlobalHotKeyCheckBox.IsChecked == true;
        s.GlobalHotKey = HotKeyRecorderTextBox.Text.Trim();
        s.AutoReadClipboardOnHotKey = AutoClipboardCheckBox.IsChecked == true;
        s.TextExtractorHotKeyEnabled = TextExtractorHotKeyCheckBox.IsChecked == true;
        s.TextExtractorHotKey = TextExtractorHotKeyRecorderTextBox.Text.Trim();
        s.TextExtractorAutoCopy = TextExtractorAutoCopyCheckBox.IsChecked == true;
        s.TextExtractorOpenWindow = TextExtractorOpenWindowCheckBox.IsChecked == true;
        s.StartWithWindows = AutoStartCheckBox.IsChecked == true;
        s.AutoCheckUpdates = AutoCheckUpdatesCheckBox.IsChecked == true;

        return s;
    }

    private void ThemeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressThemeEvent) return;
        var mode = ThemeLightRadio.IsChecked == true
            ? AppThemeMode.Light
            : ThemeDarkRadio.IsChecked == true
                ? AppThemeMode.Dark
                : AppThemeMode.System;
        ThemeService.ApplyTheme(mode);
    }

    private AppFontSizePreset GetSelectedFontSizePreset()
    {
        if (FontSmallRadio.IsChecked == true) return AppFontSizePreset.Small;
        if (FontLargeRadio.IsChecked == true) return AppFontSizePreset.Large;
        if (FontExtraLargeRadio.IsChecked == true) return AppFontSizePreset.ExtraLarge;
        return AppFontSizePreset.Normal;
    }

    private void FontSizeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressFontSizeEvent) return;
        ThemeService.ApplyFontSize(GetSelectedFontSizePreset());
    }

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLanguageEvent) return;
        var selectedLang = LanguageComboBox.SelectedIndex == 1 ? L.EnUs : L.ZhCn;
        L.SetLanguage(selectedLang);
        ApplyLocalization();
    }

    private int _lastValidHistoryRetentionDays = AppSettings.DefaultHistoryRetentionDays;

    private int GetCurrentHistoryRetentionDaysValue()
    {
        var raw = HistoryRetentionDaysTextBox.Text.Trim();
        if (TryParseRetentionDays(raw, out var parsed))
        {
            return parsed;
        }

        return AppSettings.ClampHistoryRetentionDays(_lastValidHistoryRetentionDays);
    }

    private static bool TryParseRetentionDays(string raw, out int clamped)
    {
        clamped = AppSettings.DefaultHistoryRetentionDays;
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        // 仅接受纯 ASCII 数字；超大纯数字串（溢出 Int32/Int64）按上限 365 钳制，而非重置回默认值
        foreach (var ch in raw)
        {
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        if (long.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var longVal))
        {
            clamped = longVal >= AppSettings.MaxHistoryRetentionDays
                ? AppSettings.MaxHistoryRetentionDays
                : AppSettings.ClampHistoryRetentionDays((int)longVal);
            return true;
        }

        // 全为数字但超出 Int64，必然大于 365
        clamped = AppSettings.MaxHistoryRetentionDays;
        return true;
    }

    private void SetHistoryRetentionDaysValue(int value)
    {
        var clamped = AppSettings.ClampHistoryRetentionDays(value);
        _lastValidHistoryRetentionDays = clamped;
        _suppressHistoryCountEvent = true;
        try
        {
            HistoryRetentionDaysTextBox.Text = clamped.ToString();
            HistoryRetentionDaysTextBox.CaretIndex = HistoryRetentionDaysTextBox.Text.Length;
            HistoryDecButton.IsEnabled = clamped > AppSettings.MinHistoryRetentionDays;
            HistoryIncButton.IsEnabled = clamped < AppSettings.MaxHistoryRetentionDays;
        }
        finally
        {
            _suppressHistoryCountEvent = false;
        }
    }

    private void HistoryDecButton_Click(object sender, RoutedEventArgs e)
    {
        SetHistoryRetentionDaysValue(GetCurrentHistoryRetentionDaysValue() - 1);
    }

    private void HistoryIncButton_Click(object sender, RoutedEventArgs e)
    {
        SetHistoryRetentionDaysValue(GetCurrentHistoryRetentionDaysValue() + 1);
    }

    private void HistoryRetentionDaysTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        foreach (var ch in e.Text)
        {
            if (ch < '0' || ch > '9')
            {
                e.Handled = true;
                return;
            }
        }
    }

    private void HistoryRetentionDaysTextBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText))
        {
            e.CancelCommand();
            return;
        }

        var text = (e.DataObject.GetData(DataFormats.UnicodeText) as string)?.Trim() ?? string.Empty;
        if (!TryParseRetentionDays(text, out var clamped))
        {
            e.CancelCommand();
            return;
        }

        e.CancelCommand();
        SetHistoryRetentionDaysValue(clamped);
    }

    private void HistoryRetentionDaysTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        SetHistoryRetentionDaysValue(GetCurrentHistoryRetentionDaysValue());
    }

    private void HistoryRetentionDaysTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressHistoryCountEvent) return;
        var raw = HistoryRetentionDaysTextBox.Text.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            HistoryDecButton.IsEnabled = _lastValidHistoryRetentionDays > AppSettings.MinHistoryRetentionDays;
            HistoryIncButton.IsEnabled = _lastValidHistoryRetentionDays < AppSettings.MaxHistoryRetentionDays;
            return;
        }

        if (TryParseRetentionDays(raw, out var clamped))
        {
            _lastValidHistoryRetentionDays = clamped;
            var normalized = clamped.ToString();
            if (!string.Equals(raw, normalized, StringComparison.Ordinal))
            {
                SetHistoryRetentionDaysValue(clamped);
            }
            else
            {
                HistoryDecButton.IsEnabled = clamped > AppSettings.MinHistoryRetentionDays;
                HistoryIncButton.IsEnabled = clamped < AppSettings.MaxHistoryRetentionDays;
            }
        }
        else
        {
            SetHistoryRetentionDaysValue(_lastValidHistoryRetentionDays);
        }
    }

    private void UpdateHistoryCountText()
    {
        var count = _historyService.Count;
        var starred = _historyService.StarredCount;
        HistoryCountNowText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        HistoryCountNowText.Text = starred > 0
            ? L.Format("Settings.HistoryCountNowWithStarred", count, starred)
            : L.Format("Settings.HistoryCountNow", count);
        ClearHistorySettingsButton.IsEnabled = count > 0;
    }

    private async void ClearHistorySettingsButton_Click(object sender, RoutedEventArgs e)
    {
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

        ClearHistorySettingsButton.IsEnabled = false;
        var res = await _historyService.ClearAsync(deleteDiskFile: true);
        UpdateHistoryCountText();
        if (res.Success)
        {
            HistoryCountNowText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessFgBrush");
            HistoryCountNowText.Text = L.Get("Settings.HistoryCleared");
        }
        else
        {
            var msg = L.Format("Main.HistoryClearFailed", res.ErrorMessage ?? string.Empty);
            HistoryCountNowText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
            HistoryCountNowText.Text = msg;
            MessageBox.Show(this, msg, L.Get("Main.HistoryClearConfirmTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BaseUrlTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateResolvedUrlPreview();
    }

    private void UpdateResolvedUrlPreview()
    {
        if (ResolvedUrlPreviewText is null) return;
        try
        {
            var resolved = OpenAiCompatibleClient.NormalizeChatCompletionsUrl(BaseUrlTextBox.Text, L.IsEnglish);
            ResolvedUrlPreviewText.Text = L.Format("Settings.ResolvedUrl", resolved);
            ResolvedUrlPreviewText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        }
        catch (OpenAiClientException ex)
        {
            ResolvedUrlPreviewText.Text = ex.Message;
            ResolvedUrlPreviewText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
        }
    }

    private void ShowApiKeyToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ShowApiKeyToggle.IsChecked == true)
        {
            ApiKeyVisibleTextBox.Text = ApiKeyPasswordBox.Password;
            ApiKeyPasswordBox.Visibility = Visibility.Collapsed;
            ApiKeyVisibleTextBox.Visibility = Visibility.Visible;
            ShowApiKeyToggle.Content = L.Get("Settings.Hide");
        }
        else
        {
            ApiKeyPasswordBox.Password = ApiKeyVisibleTextBox.Text;
            ApiKeyVisibleTextBox.Visibility = Visibility.Collapsed;
            ApiKeyPasswordBox.Visibility = Visibility.Visible;
            ShowApiKeyToggle.Content = L.Get("Settings.Show");
        }
    }

    private void ProxyModeRadio_Changed(object sender, RoutedEventArgs e)
    {
        UpdateCustomProxyPanelState();
    }

    private void UpdateCustomProxyPanelState()
    {
        if (CustomProxyPanel is null) return;
        var isCustom = ProxyCustomRadio.IsChecked == true;
        CustomProxyPanel.IsEnabled = isCustom;
        CustomProxyPanel.Opacity = isCustom ? 1.0 : 0.45;
    }

    private async void TestProxyButton_Click(object sender, RoutedEventArgs e)
    {
        _proxyTestCts?.Cancel();
        _proxyTestCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _proxyTestCts = currentCts;

        if (ProxyCustomRadio.IsChecked == true)
        {
            var rawHost = ProxyHostTextBox.Text.Trim();
            if (!rawHost.Contains("://", StringComparison.Ordinal))
            {
                var rawPort = ProxyPortTextBox.Text.Trim();
                if (!int.TryParse(rawPort, out var parsedPort) || parsedPort is < 1 or > 65535)
                {
                    ProxyTestResultText.Visibility = Visibility.Visible;
                    ProxyTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                    ProxyTestResultText.Text = L.Get("Settings.ProxyPortInvalid");
                    return;
                }
            }
        }

        var candidate = BuildSettingsFromControls();
        TestProxyButton.IsEnabled = false;
        ProxyTestResultText.Visibility = Visibility.Visible;
        ProxyTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        ProxyTestResultText.Text = L.Get("Settings.TestingProxy");

        try
        {
            var result = await ProxyHttpClientFactory.TestProxyAsync(candidate, currentCts.Token);
            if (!ReferenceEquals(_proxyTestCts, currentCts))
            {
                return;
            }

            ProxyTestResultText.Text = result.Message;
            ProxyTestResultText.SetResourceReference(
                TextBlock.ForegroundProperty,
                result.Success ? "SuccessFgBrush" : "ErrorFgBrush");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_proxyTestCts, currentCts))
            {
                ProxyTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                ProxyTestResultText.Text = ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_proxyTestCts, currentCts))
            {
                TestProxyButton.IsEnabled = true;
            }
        }
    }

    private async void TestConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        _testCts?.Cancel();
        _testCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _testCts = currentCts;

        var candidate = BuildSettingsFromControls();
        var testedProfileId = candidate.ActiveProfileId;
        TestConnectionButton.IsEnabled = false;
        TestResultText.Visibility = Visibility.Visible;
        TestResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        TestResultText.Text = L.Get("Settings.Testing");

        try
        {
            var result = await _aiClient.TestConnectionAndListModelsAsync(candidate, currentCts.Token);
            if (!ReferenceEquals(_testCts, currentCts))
            {
                return;
            }

            var sameProfile = string.Equals(_activeProfileId, testedProfileId, StringComparison.OrdinalIgnoreCase);
            if (sameProfile)
            {
                TestResultText.Text = result.Message;
                TestResultText.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    result.Success ? "SuccessFgBrush" : "ErrorFgBrush");
            }

            if (result.Models.Count > 0)
            {
                var normalized = AppSettings.NormalizeCachedModels(result.Models);
                if (sameProfile)
                {
                    var currentText = ModelComboBox.Text;
                    _cachedModels = normalized;
                    ModelComboBox.ItemsSource = _cachedModels;
                    ModelComboBox.Text = string.IsNullOrWhiteSpace(currentText) ? _cachedModels[0] : currentText;
                }
                else
                {
                    var targetProfile = _editableProfiles.FirstOrDefault(p =>
                        string.Equals(p.Id, testedProfileId, StringComparison.OrdinalIgnoreCase));
                    if (targetProfile is not null)
                    {
                        targetProfile.CachedModels = normalized;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_testCts, currentCts) &&
                string.Equals(_activeProfileId, testedProfileId, StringComparison.OrdinalIgnoreCase))
            {
                TestResultText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                TestResultText.Text = ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_testCts, currentCts))
            {
                TestConnectionButton.IsEnabled = true;
            }
        }
    }

    // --- Dedicated Image OCR Settings ---

    private void PopulateOcrProviderComboBox(OcrProvider selected)
    {
        if (OcrProviderComboBox is null) return;
        _suppressOcrProviderEvent = true;
        try
        {
            OcrProviderComboBox.ItemsSource = new[]
            {
                L.Get("Settings.OcrProviderSame"),
                L.Get("Settings.OcrProviderMistral"),
                L.Get("Settings.OcrProviderOpenRouter"),
                L.Get("Settings.OcrProviderRapidOcr"),
                L.Get("Settings.OcrProviderCustom")
            };
            OcrProviderComboBox.SelectedIndex = selected switch
            {
                OcrProvider.Mistral => 1,
                OcrProvider.OpenRouter => 2,
                OcrProvider.RapidOcrLocal => 3,
                OcrProvider.Custom => 4,
                _ => 0
            };
        }
        finally
        {
            _suppressOcrProviderEvent = false;
        }
    }

    private OcrProvider GetSelectedOcrProvider()
    {
        if (OcrProviderComboBox is null) return OcrProvider.SameAsCurrent;
        return OcrProviderComboBox.SelectedIndex switch
        {
            1 => OcrProvider.Mistral,
            2 => OcrProvider.OpenRouter,
            3 => OcrProvider.RapidOcrLocal,
            4 => OcrProvider.Custom,
            _ => OcrProvider.SameAsCurrent
        };
    }

    private static bool HasMeaningfulOcrConfig(OcrProvider provider, ProviderEndpointConfig cfg)
    {
        if (provider == OcrProvider.SameAsCurrent) return false;
        if (!string.IsNullOrWhiteSpace(cfg.ApiKey)) return true;
        if (cfg.CachedModels.Count > 0) return true;
        var url = (cfg.BaseUrl ?? string.Empty).Trim();
        if (url.Length > 0 && !string.Equals(url, AppSettings.GetDefaultOcrBaseUrl(provider), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var model = (cfg.Model ?? string.Empty).Trim();
        return model.Length > 0 && !string.Equals(model, AppSettings.GetDefaultOcrModel(provider), StringComparison.OrdinalIgnoreCase);
    }

    private void SaveFieldsIntoCurrentOcrProvider()
    {
        if (_currentOcrProvider == OcrProvider.SameAsCurrent || OcrBaseUrlTextBox is null)
        {
            return;
        }

        var apiKey = ShowOcrApiKeyToggle.IsChecked == true
            ? OcrApiKeyVisibleTextBox.Text.Trim()
            : OcrApiKeyPasswordBox.Password.Trim();
        var cfg = new ProviderEndpointConfig
        {
            BaseUrl = OcrBaseUrlTextBox.Text.Trim(),
            ApiKey = apiKey,
            Model = OcrModelComboBox.Text.Trim(),
            CachedModels = AppSettings.NormalizeCachedModels(_ocrCachedModels)
        };

        if (HasMeaningfulOcrConfig(_currentOcrProvider, cfg))
        {
            _editableOcrConfigs[_currentOcrProvider] = cfg;
        }
        else
        {
            _editableOcrConfigs.Remove(_currentOcrProvider);
        }
    }

    private void LoadOcrProviderIntoFields(OcrProvider provider)
    {
        if (OcrBaseUrlTextBox is null) return;
        if (provider == OcrProvider.SameAsCurrent)
        {
            _ocrCachedModels = [];
            OcrBaseUrlTextBox.Text = string.Empty;
            OcrApiKeyPasswordBox.Password = string.Empty;
            OcrApiKeyVisibleTextBox.Text = string.Empty;
            OcrModelComboBox.Text = string.Empty;
            RefreshOcrModelComboBoxItems(provider);
            UpdateOcrProviderUi();
            UpdateOcrResolvedUrlPreview();
            return;
        }

        _editableOcrConfigs.TryGetValue(provider, out var saved);
        var baseUrl = !string.IsNullOrWhiteSpace(saved?.BaseUrl)
            ? saved.BaseUrl
            : AppSettings.GetDefaultOcrBaseUrl(provider);
        var apiKey = saved?.ApiKey ?? string.Empty;
        var model = !string.IsNullOrWhiteSpace(saved?.Model)
            ? saved.Model
            : AppSettings.GetDefaultOcrModel(provider);
        _ocrCachedModels = AppSettings.NormalizeCachedModels(saved?.CachedModels);

        OcrBaseUrlTextBox.Text = baseUrl;
        OcrApiKeyPasswordBox.Password = apiKey;
        OcrApiKeyVisibleTextBox.Text = apiKey;
        OcrModelComboBox.Text = model;
        RefreshOcrModelComboBoxItems(provider);
        UpdateOcrProviderUi();
        UpdateOcrResolvedUrlPreview();
    }

    private void OcrProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressOcrProviderEvent) return;
        var nextProvider = GetSelectedOcrProvider();
        if (nextProvider == _currentOcrProvider) return;

        SaveFieldsIntoCurrentOcrProvider();
        _currentOcrProvider = nextProvider;
        LoadOcrProviderIntoFields(nextProvider);
        if (nextProvider == OcrProvider.RapidOcrLocal && _isDownloadingOcrEngine && !string.IsNullOrEmpty(_ocrDownloadStatusMessage))
        {
            OcrTestResultText.Visibility = Visibility.Visible;
            OcrTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            OcrTestResultText.Text = _ocrDownloadStatusMessage;
        }
        else
        {
            OcrTestResultText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateOcrActionButtonsState()
    {
        var isRapidLocal = GetSelectedOcrProvider() == OcrProvider.RapidOcrLocal;
        if (TestOcrConnectionButton is not null)
        {
            TestOcrConnectionButton.IsEnabled = !_isTestingOcr && !(isRapidLocal && _isDownloadingOcrEngine);
        }

        if (DownloadOcrEngineButton is not null)
        {
            DownloadOcrEngineButton.IsEnabled = !_isDownloadingOcrEngine && !_isTestingOcr;
        }
    }

    private void UpdateOcrProviderUi()
    {
        if (OcrDetailGrid is null || OcrProviderHintText is null) return;
        var provider = GetSelectedOcrProvider();
        var isRapidLocal = provider == OcrProvider.RapidOcrLocal;
        OcrDetailGrid.Visibility = provider == OcrProvider.SameAsCurrent
            ? Visibility.Collapsed
            : Visibility.Visible;

        OcrProviderHintText.Text = provider switch
        {
            OcrProvider.Mistral => L.Get("Settings.OcrHintMistral"),
            OcrProvider.OpenRouter => L.Get("Settings.OcrHintOpenRouter"),
            OcrProvider.RapidOcrLocal => L.Get("Settings.OcrHintRapidOcr"),
            OcrProvider.Custom => L.Get("Settings.OcrHintCustom"),
            _ => L.Get("Settings.OcrHintSame")
        };

        if (OcrBaseUrlLabel is not null)
        {
            OcrBaseUrlLabel.Text = isRapidLocal
                ? L.Get("Settings.OcrRapidEnginePath")
                : L.Get("Settings.BaseUrl");
        }

        var apiKeyVis = isRapidLocal ? Visibility.Collapsed : Visibility.Visible;
        if (OcrApiKeyLabel is not null) OcrApiKeyLabel.Visibility = apiKeyVis;
        if (OcrApiKeyPanel is not null) OcrApiKeyPanel.Visibility = apiKeyVis;
        if (DownloadOcrEngineButton is not null)
        {
            DownloadOcrEngineButton.Visibility = isRapidLocal ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateOcrActionButtonsState();
    }

    private void RefreshOcrModelComboBoxItems(OcrProvider provider)
    {
        if (OcrModelComboBox is null) return;
        var currentText = OcrModelComboBox.Text;
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // RapidOcrLocal 已从磁盘探测出可用模型预设时，仅展示本机实际安装的预设，避免列出未安装项
        if (provider == OcrProvider.RapidOcrLocal && _ocrCachedModels.Count > 0)
        {
            foreach (var cached in _ocrCachedModels)
            {
                if (seen.Add(cached))
                {
                    items.Add(cached);
                }
            }
        }
        else
        {
            foreach (var rec in AppSettings.GetRecommendedOcrModels(provider))
            {
                if (seen.Add(rec))
                {
                    items.Add(rec);
                }
            }

            foreach (var cached in _ocrCachedModels)
            {
                if (seen.Add(cached))
                {
                    items.Add(cached);
                }
            }
        }

        OcrModelComboBox.ItemsSource = items.Count > 0 ? items : null;
        OcrModelComboBox.Text = currentText;
    }

    private void OcrEndpointInput_Changed(object sender, TextChangedEventArgs e)
    {
        UpdateOcrResolvedUrlPreview();
    }

    private void OcrModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OcrModelComboBox.SelectedItem is string selected)
        {
            OcrModelComboBox.Text = selected;
        }

        UpdateOcrResolvedUrlPreview();
    }

    private void UpdateOcrResolvedUrlPreview()
    {
        if (OcrResolvedUrlPreviewText is null) return;
        var provider = GetSelectedOcrProvider();
        if (provider == OcrProvider.SameAsCurrent)
        {
            OcrResolvedUrlPreviewText.Text = string.Empty;
            return;
        }

        if (provider == OcrProvider.RapidOcrLocal)
        {
            var detected = RapidOcrLocalService.TryFindExecutable(OcrBaseUrlTextBox.Text);
            if (!string.IsNullOrWhiteSpace(detected))
            {
                OcrResolvedUrlPreviewText.Text = L.Format("Settings.OcrRapidDetected", detected);
                OcrResolvedUrlPreviewText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            }
            else
            {
                OcrResolvedUrlPreviewText.Text = L.Get("Settings.OcrRapidNotFound");
                OcrResolvedUrlPreviewText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
            }

            return;
        }

        try
        {
            var rawBase = string.IsNullOrWhiteSpace(OcrBaseUrlTextBox.Text)
                ? AppSettings.GetDefaultOcrBaseUrl(provider)
                : OcrBaseUrlTextBox.Text;
            var model = string.IsNullOrWhiteSpace(OcrModelComboBox.Text)
                ? AppSettings.GetDefaultOcrModel(provider)
                : OcrModelComboBox.Text;
            var resolved = OpenAiCompatibleClient.ResolveOcrRequestUrl(provider, rawBase, model, L.IsEnglish);
            OcrResolvedUrlPreviewText.Text = L.Format("Settings.ResolvedUrl", resolved);
            OcrResolvedUrlPreviewText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        }
        catch (OpenAiClientException ex)
        {
            OcrResolvedUrlPreviewText.Text = ex.Message;
            OcrResolvedUrlPreviewText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
        }
    }

    private void ShowOcrApiKeyToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ShowOcrApiKeyToggle.IsChecked == true)
        {
            OcrApiKeyVisibleTextBox.Text = OcrApiKeyPasswordBox.Password;
            OcrApiKeyPasswordBox.Visibility = Visibility.Collapsed;
            OcrApiKeyVisibleTextBox.Visibility = Visibility.Visible;
            ShowOcrApiKeyToggle.Content = L.Get("Settings.Hide");
        }
        else
        {
            OcrApiKeyPasswordBox.Password = OcrApiKeyVisibleTextBox.Text;
            OcrApiKeyVisibleTextBox.Visibility = Visibility.Collapsed;
            OcrApiKeyPasswordBox.Visibility = Visibility.Visible;
            ShowOcrApiKeyToggle.Content = L.Get("Settings.Show");
        }
    }

    private async void TestOcrConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        var candidate = BuildSettingsFromControls();
        var testedProvider = candidate.OcrProvider;
        if (testedProvider == OcrProvider.RapidOcrLocal && _isDownloadingOcrEngine)
        {
            return;
        }

        _ocrTestCts?.Cancel();
        _ocrTestCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _ocrTestCts = currentCts;

        _isTestingOcr = true;
        UpdateOcrActionButtonsState();
        OcrTestResultText.Visibility = Visibility.Visible;
        OcrTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        OcrTestResultText.Text = L.Get("Settings.Testing");

        try
        {
            var result = await _aiClient.TestOcrConnectionAndListModelsAsync(candidate, currentCts.Token);
            if (!ReferenceEquals(_ocrTestCts, currentCts))
            {
                return;
            }

            if (_currentOcrProvider == testedProvider)
            {
                OcrTestResultText.Visibility = Visibility.Visible;
                OcrTestResultText.Text = result.Message;
                OcrTestResultText.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    result.Success ? "SuccessFgBrush" : "ErrorFgBrush");
            }

            if (result.Models.Count > 0)
            {
                var normalized = AppSettings.NormalizeCachedModels(result.Models);
                if (_currentOcrProvider == testedProvider)
                {
                    var currentText = OcrModelComboBox.Text.Trim();
                    _ocrCachedModels = normalized;
                    OcrModelComboBox.ItemsSource = _ocrCachedModels;
                    OcrModelComboBox.Text = string.IsNullOrWhiteSpace(currentText) ? _ocrCachedModels[0] : currentText;
                    SaveFieldsIntoCurrentOcrProvider();
                    UpdateOcrResolvedUrlPreview();
                }
                else if (testedProvider != OcrProvider.SameAsCurrent)
                {
                    if (!_editableOcrConfigs.TryGetValue(testedProvider, out var targetCfg))
                    {
                        targetCfg = new ProviderEndpointConfig
                        {
                            BaseUrl = candidate.OcrBaseUrl,
                            ApiKey = candidate.OcrApiKey,
                            Model = candidate.OcrModel
                        };
                        _editableOcrConfigs[testedProvider] = targetCfg;
                    }
                    targetCfg.CachedModels = normalized;
                }
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_ocrTestCts, currentCts) && _currentOcrProvider == testedProvider)
            {
                OcrTestResultText.Visibility = Visibility.Visible;
                OcrTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                OcrTestResultText.Text = ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_ocrTestCts, currentCts))
            {
                _isTestingOcr = false;
                UpdateOcrActionButtonsState();
            }
        }
    }

    private async void DownloadOcrEngineButton_Click(object sender, RoutedEventArgs e)
    {
        // 下载前先取消正在进行的 OCR 测试，防止并发启动进程占用待覆盖文件
        _ocrTestCts?.Cancel();
        _ocrTestCts?.Dispose();
        _ocrTestCts = null;
        _isTestingOcr = false;

        _ocrDownloadCts?.Cancel();
        _ocrDownloadCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _ocrDownloadCts = currentCts;

        var candidate = BuildSettingsFromControls();
        _isDownloadingOcrEngine = true;
        _ocrDownloadStatusMessage = L.Get("Settings.OcrRapidDownloading");
        UpdateOcrActionButtonsState();
        OcrTestResultText.Visibility = Visibility.Visible;
        OcrTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        OcrTestResultText.Text = _ocrDownloadStatusMessage;

        try
        {
            var installedExe = await _aiClient.RapidOcrService.DownloadAndInstallEngineAsync(
                candidate,
                msg => Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(_ocrDownloadCts, currentCts)) return;
                    _ocrDownloadStatusMessage = msg;
                    if (_currentOcrProvider == OcrProvider.RapidOcrLocal)
                    {
                        OcrTestResultText.Visibility = Visibility.Visible;
                        OcrTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                        OcrTestResultText.Text = msg;
                    }
                }),
                currentCts.Token);

            if (!ReferenceEquals(_ocrDownloadCts, currentCts))
            {
                return;
            }

            var presets = AppSettings.NormalizeCachedModels(RapidOcrLocalService.DiscoverAvailableModelPresets(installedExe));
            if (_currentOcrProvider == OcrProvider.RapidOcrLocal)
            {
                // 若此前手动输入了不存在的自定义路径，安装完成后自动清空以启用默认 Data\ocr 路径
                if (!string.IsNullOrWhiteSpace(OcrBaseUrlTextBox.Text) &&
                    RapidOcrLocalService.TryFindExecutable(OcrBaseUrlTextBox.Text) is null)
                {
                    OcrBaseUrlTextBox.Text = string.Empty;
                }

                var currentText = OcrModelComboBox.Text.Trim();
                _ocrCachedModels = presets;
                OcrModelComboBox.ItemsSource = _ocrCachedModels;
                OcrModelComboBox.Text = string.IsNullOrWhiteSpace(currentText) && _ocrCachedModels.Count > 0
                    ? _ocrCachedModels[0]
                    : currentText;

                SaveFieldsIntoCurrentOcrProvider();
                UpdateOcrResolvedUrlPreview();
                OcrTestResultText.Visibility = Visibility.Visible;
                OcrTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessFgBrush");
                OcrTestResultText.Text = L.Format("Settings.OcrRapidInstalled", installedExe);
            }
            else
            {
                if (!_editableOcrConfigs.TryGetValue(OcrProvider.RapidOcrLocal, out var targetCfg))
                {
                    targetCfg = new ProviderEndpointConfig
                    {
                        BaseUrl = string.Empty,
                        Model = presets.Count > 0 ? presets[0] : AppSettings.DefaultRapidOcrModel
                    };
                    _editableOcrConfigs[OcrProvider.RapidOcrLocal] = targetCfg;
                }

                if (!string.IsNullOrWhiteSpace(targetCfg.BaseUrl) &&
                    RapidOcrLocalService.TryFindExecutable(targetCfg.BaseUrl) is null)
                {
                    targetCfg.BaseUrl = string.Empty;
                }

                targetCfg.CachedModels = presets;
                if (string.IsNullOrWhiteSpace(targetCfg.Model) && presets.Count > 0)
                {
                    targetCfg.Model = presets[0];
                }
            }
        }
        catch (OperationCanceledException) when (currentCts.IsCancellationRequested)
        {
            // 关闭窗口或重入取消
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_ocrDownloadCts, currentCts) && _currentOcrProvider == OcrProvider.RapidOcrLocal)
            {
                OcrTestResultText.Visibility = Visibility.Visible;
                OcrTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                OcrTestResultText.Text = ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_ocrDownloadCts, currentCts))
            {
                _isDownloadingOcrEngine = false;
                _ocrDownloadStatusMessage = string.Empty;
                UpdateOcrActionButtonsState();
            }
        }
    }

    // --- Dedicated Meeting Audio STT Settings ---

    private void PopulateSttProviderComboBox(SttProvider selected)
    {
        if (SttProviderComboBox is null) return;
        _suppressSttProviderEvent = true;
        try
        {
            SttProviderComboBox.ItemsSource = new[]
            {
                L.Get("Settings.SttProviderDeepgram"),
                L.Get("Settings.SttProviderMistral"),
                L.Get("Settings.SttProviderXai"),
                L.Get("Settings.SttProviderOpenRouter"),
                L.Get("Settings.SttProviderCustom")
            };
            SttProviderComboBox.SelectedIndex = selected switch
            {
                SttProvider.Mistral => 1,
                SttProvider.Xai => 2,
                SttProvider.OpenRouter => 3,
                SttProvider.Custom => 4,
                _ => 0
            };
        }
        finally
        {
            _suppressSttProviderEvent = false;
        }
    }

    private SttProvider GetSelectedSttProvider()
    {
        if (SttProviderComboBox is null) return SttProvider.Deepgram;
        return SttProviderComboBox.SelectedIndex switch
        {
            1 => SttProvider.Mistral,
            2 => SttProvider.Xai,
            3 => SttProvider.OpenRouter,
            4 => SttProvider.Custom,
            _ => SttProvider.Deepgram
        };
    }

    private static bool HasMeaningfulSttConfig(SttProvider provider, ProviderEndpointConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.ApiKey)) return true;
        if (cfg.CachedModels.Count > 0) return true;
        var url = (cfg.BaseUrl ?? string.Empty).Trim();
        if (url.Length > 0 && !string.Equals(url, AppSettings.GetDefaultSttBaseUrl(provider), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var model = (cfg.Model ?? string.Empty).Trim();
        return model.Length > 0 && !string.Equals(model, AppSettings.GetDefaultSttModel(provider), StringComparison.OrdinalIgnoreCase);
    }

    private void SaveFieldsIntoCurrentSttProvider()
    {
        if (SttBaseUrlTextBox is null) return;
        var apiKey = ShowSttApiKeyToggle.IsChecked == true
            ? SttApiKeyVisibleTextBox.Text.Trim()
            : SttApiKeyPasswordBox.Password.Trim();
        var cfg = new ProviderEndpointConfig
        {
            BaseUrl = SttBaseUrlTextBox.Text.Trim(),
            ApiKey = apiKey,
            Model = SttModelComboBox.Text.Trim(),
            CachedModels = AppSettings.NormalizeCachedModels(_sttCachedModels)
        };

        if (HasMeaningfulSttConfig(_currentSttProvider, cfg))
        {
            _editableSttConfigs[_currentSttProvider] = cfg;
        }
        else
        {
            _editableSttConfigs.Remove(_currentSttProvider);
        }
    }

    private void LoadSttProviderIntoFields(SttProvider provider)
    {
        if (SttBaseUrlTextBox is null) return;
        _editableSttConfigs.TryGetValue(provider, out var saved);
        var baseUrl = !string.IsNullOrWhiteSpace(saved?.BaseUrl)
            ? saved.BaseUrl
            : AppSettings.GetDefaultSttBaseUrl(provider);
        var apiKey = saved?.ApiKey ?? string.Empty;
        var model = !string.IsNullOrWhiteSpace(saved?.Model)
            ? saved.Model
            : AppSettings.GetDefaultSttModel(provider);
        _sttCachedModels = AppSettings.NormalizeCachedModels(saved?.CachedModels);

        SttBaseUrlTextBox.Text = baseUrl;
        SttApiKeyPasswordBox.Password = apiKey;
        SttApiKeyVisibleTextBox.Text = apiKey;
        SttModelComboBox.Text = model;
        RefreshSttModelComboBoxItems(provider);
        UpdateSttProviderUi();
        UpdateSttResolvedUrlPreview();
    }

    private void SttProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSttProviderEvent) return;
        var nextProvider = GetSelectedSttProvider();
        if (nextProvider == _currentSttProvider) return;

        SaveFieldsIntoCurrentSttProvider();
        _currentSttProvider = nextProvider;
        LoadSttProviderIntoFields(nextProvider);
        SttTestResultText.Visibility = Visibility.Collapsed;
    }

    private void UpdateSttProviderUi()
    {
        if (SttProviderHintText is null) return;
        var provider = GetSelectedSttProvider();
        SttProviderHintText.Text = provider switch
        {
            SttProvider.Mistral => L.Get("Settings.SttHintMistral"),
            SttProvider.Xai => L.Get("Settings.SttHintXai"),
            SttProvider.OpenRouter => L.Get("Settings.SttHintOpenRouter"),
            SttProvider.Custom => L.Get("Settings.SttHintCustom"),
            _ => L.Get("Settings.SttHintDeepgram")
        };

        if (SttLocalChannelSplitCheckBox is not null)
        {
            SttLocalChannelSplitCheckBox.Visibility = provider == SttProvider.Deepgram
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
    }

    private void RefreshSttModelComboBoxItems(SttProvider provider)
    {
        if (SttModelComboBox is null) return;
        var currentText = SttModelComboBox.Text;
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in AppSettings.GetRecommendedSttModels(provider))
        {
            if (seen.Add(rec))
            {
                items.Add(rec);
            }
        }

        foreach (var cached in _sttCachedModels)
        {
            if (seen.Add(cached))
            {
                items.Add(cached);
            }
        }

        SttModelComboBox.ItemsSource = items.Count > 0 ? items : null;
        SttModelComboBox.Text = currentText;
    }

    private void SttEndpointInput_Changed(object sender, TextChangedEventArgs e)
    {
        UpdateSttResolvedUrlPreview();
    }

    private void SttModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SttModelComboBox.SelectedItem is string selected)
        {
            SttModelComboBox.Text = selected;
        }

        UpdateSttResolvedUrlPreview();
    }

    private void UpdateSttResolvedUrlPreview()
    {
        if (SttResolvedUrlPreviewText is null) return;
        var provider = GetSelectedSttProvider();

        try
        {
            var rawBase = string.IsNullOrWhiteSpace(SttBaseUrlTextBox.Text)
                ? AppSettings.GetDefaultSttBaseUrl(provider)
                : SttBaseUrlTextBox.Text;
            var resolved = AudioTranscriptionClient.ResolveTranscriptionUrl(provider, rawBase, L.IsEnglish);
            SttResolvedUrlPreviewText.Text = L.Format("Settings.ResolvedUrl", resolved);
            SttResolvedUrlPreviewText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        }
        catch (OpenAiClientException ex)
        {
            SttResolvedUrlPreviewText.Text = ex.Message;
            SttResolvedUrlPreviewText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
        }
    }

    private void ShowSttApiKeyToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ShowSttApiKeyToggle.IsChecked == true)
        {
            SttApiKeyVisibleTextBox.Text = SttApiKeyPasswordBox.Password;
            SttApiKeyPasswordBox.Visibility = Visibility.Collapsed;
            SttApiKeyVisibleTextBox.Visibility = Visibility.Visible;
            ShowSttApiKeyToggle.Content = L.Get("Settings.Hide");
        }
        else
        {
            SttApiKeyPasswordBox.Password = SttApiKeyVisibleTextBox.Text;
            SttApiKeyVisibleTextBox.Visibility = Visibility.Collapsed;
            SttApiKeyPasswordBox.Visibility = Visibility.Visible;
            ShowSttApiKeyToggle.Content = L.Get("Settings.Show");
        }
    }

    private async void TestSttConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        _sttTestCts?.Cancel();
        _sttTestCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _sttTestCts = currentCts;

        var candidate = BuildSettingsFromControls();
        var testedProvider = candidate.SttProvider;
        TestSttConnectionButton.IsEnabled = false;
        SttTestResultText.Visibility = Visibility.Visible;
        SttTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        SttTestResultText.Text = L.Get("Settings.Testing");

        try
        {
            var result = await _sttClient.TestConnectionAndListModelsAsync(candidate, currentCts.Token);
            if (!ReferenceEquals(_sttTestCts, currentCts))
            {
                return;
            }

            if (_currentSttProvider == testedProvider)
            {
                SttTestResultText.Text = result.Message;
                SttTestResultText.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    result.Success ? "SuccessFgBrush" : "ErrorFgBrush");
            }

            if (result.Models.Count > 0)
            {
                var normalized = AppSettings.NormalizeCachedModels(result.Models);
                if (_currentSttProvider == testedProvider)
                {
                    var currentText = SttModelComboBox.Text.Trim();
                    _sttCachedModels = normalized;
                    SttModelComboBox.ItemsSource = _sttCachedModels;
                    SttModelComboBox.Text = string.IsNullOrWhiteSpace(currentText) ? _sttCachedModels[0] : currentText;
                    SaveFieldsIntoCurrentSttProvider();
                    UpdateSttResolvedUrlPreview();
                }
                else
                {
                    if (!_editableSttConfigs.TryGetValue(testedProvider, out var targetCfg))
                    {
                        targetCfg = new ProviderEndpointConfig
                        {
                            BaseUrl = candidate.SttBaseUrl,
                            ApiKey = candidate.SttApiKey,
                            Model = candidate.SttModel
                        };
                        _editableSttConfigs[testedProvider] = targetCfg;
                    }
                    targetCfg.CachedModels = normalized;
                }
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_sttTestCts, currentCts) && _currentSttProvider == testedProvider)
            {
                SttTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                SttTestResultText.Text = ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_sttTestCts, currentCts))
            {
                TestSttConnectionButton.IsEnabled = true;
            }
        }
    }

    private void HotKeyRecorderTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        RecordHotKeyIntoTextBox(HotKeyRecorderTextBox, e);
    }

    private void TextExtractorHotKeyRecorderTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        RecordHotKeyIntoTextBox(TextExtractorHotKeyRecorderTextBox, e);
    }

    private static void RecordHotKeyIntoTextBox(TextBox target, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Back || key == Key.Delete)
        {
            target.Text = string.Empty;
            return;
        }

        var formatted = GlobalHotKeyManager.FormatHotKey(Keyboard.Modifiers, key);
        if (!string.IsNullOrEmpty(formatted))
        {
            target.Text = formatted;
        }
    }

    // --- Actions Management ---

    private void ActionsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateActionEditorState();
    }

    private void UpdateActionEditorState()
    {
        _suppressActionEditorEvents = true;
        try
        {
            if (ActionsListBox.SelectedItem is TextAction selected)
            {
                ActionEditorGrid.IsEnabled = true;
                ActionNameTextBox.Text = selected.Name;
                ActionEnabledCheckBox.IsChecked = selected.IsEnabled;
                ActionPromptTextBox.Text = selected.Prompt;
            }
            else
            {
                ActionEditorGrid.IsEnabled = false;
                ActionNameTextBox.Text = string.Empty;
                ActionEnabledCheckBox.IsChecked = false;
                ActionPromptTextBox.Text = string.Empty;
            }
        }
        finally
        {
            _suppressActionEditorEvents = false;
        }
    }

    private void ActionEditor_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressActionEditorEvents || ActionsListBox.SelectedItem is not TextAction selected)
        {
            return;
        }

        selected.Name = ActionNameTextBox.Text;
        selected.IsEnabled = ActionEnabledCheckBox.IsChecked == true;
        selected.Prompt = ActionPromptTextBox.Text;
        ActionsListBox.Items.Refresh();
    }

    private void AddActionButton_Click(object sender, RoutedEventArgs e)
    {
        var newAction = new TextAction
        {
            Name = L.Get("Settings.NewActionName"),
            IsEnabled = true,
            Prompt = L.Get("Settings.NewActionPrompt")
        };
        _editableActions.Add(newAction);
        ActionsListBox.SelectedItem = newAction;
        ActionNameTextBox.Focus();
        ActionNameTextBox.SelectAll();
    }

    private void DeleteActionButton_Click(object sender, RoutedEventArgs e)
    {
        var idx = ActionsListBox.SelectedIndex;
        if (idx < 0) return;

        _editableActions.RemoveAt(idx);
        if (_editableActions.Count > 0)
        {
            ActionsListBox.SelectedIndex = Math.Min(idx, _editableActions.Count - 1);
        }
        else
        {
            UpdateActionEditorState();
        }
    }

    private void MoveUpActionButton_Click(object sender, RoutedEventArgs e)
    {
        var idx = ActionsListBox.SelectedIndex;
        if (idx <= 0) return;

        _editableActions.Move(idx, idx - 1);
        ActionsListBox.SelectedIndex = idx - 1;
    }

    private void MoveDownActionButton_Click(object sender, RoutedEventArgs e)
    {
        var idx = ActionsListBox.SelectedIndex;
        if (idx < 0 || idx >= _editableActions.Count - 1) return;

        _editableActions.Move(idx, idx + 1);
        ActionsListBox.SelectedIndex = idx + 1;
    }

    private void ResetActionsButton_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            L.Get("Settings.ResetConfirmBody"),
            L.Get("Settings.ResetConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _editableActions.Clear();
        foreach (var item in TextAction.CreateDefaults(L.CurrentLanguage))
        {
            _editableActions.Add(item);
        }

        ActionsListBox.SelectedIndex = 0;
    }

    // --- Save & Cancel ---

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var candidate = BuildSettingsFromControls();

        try
        {
            _ = OpenAiCompatibleClient.NormalizeChatCompletionsUrl(candidate.BaseUrl, L.IsEnglish);
        }
        catch (OpenAiClientException ex)
        {
            SelectSection(SectionConnection);
            MessageBox.Show(this, ex.Message, L.Get("Settings.ValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        foreach (var profile in candidate.Profiles)
        {
            if (string.Equals(profile.Id, candidate.ActiveProfileId, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(profile.BaseUrl))
            {
                continue;
            }

            try
            {
                _ = OpenAiCompatibleClient.NormalizeChatCompletionsUrl(profile.BaseUrl, L.IsEnglish);
            }
            catch (OpenAiClientException ex)
            {
                SelectSection(SectionConnection);
                _activeProfileId = profile.Id;
                RefreshProfileComboBox(_activeProfileId);
                var editable = _editableProfiles.FirstOrDefault(p => string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
                if (editable is not null)
                {
                    LoadProfileIntoFields(editable);
                }

                MessageBox.Show(this, $"[{profile.Name}] {ex.Message}", L.Get("Settings.ValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        if (candidate.OcrProvider == OcrProvider.RapidOcrLocal)
        {
            if (!string.IsNullOrWhiteSpace(candidate.OcrBaseUrl))
            {
                try
                {
                    _ = RapidOcrLocalService.ResolveExecutableOrThrow(candidate.OcrBaseUrl, L.IsEnglish);
                }
                catch (OpenAiClientException ex)
                {
                    SelectSection(SectionConnection);
                    MessageBox.Show(this, ex.Message, L.Get("Settings.ValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(candidate.OcrModel))
            {
                candidate.OcrModel = AppSettings.GetDefaultOcrModel(OcrProvider.RapidOcrLocal);
            }

            candidate.SyncActiveOcrToProviderMap();
        }
        else if (candidate.OcrProvider != OcrProvider.SameAsCurrent)
        {
            var effectiveOcrUrl = candidate.ResolveEffectiveOcrBaseUrl();
            var effectiveOcrModel = candidate.ResolveEffectiveOcrModel();
            try
            {
                _ = OpenAiCompatibleClient.ResolveOcrRequestUrl(candidate.OcrProvider, effectiveOcrUrl, effectiveOcrModel, L.IsEnglish);
            }
            catch (OpenAiClientException ex)
            {
                SelectSection(SectionConnection);
                MessageBox.Show(this, ex.Message, L.Get("Settings.ValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(effectiveOcrModel))
            {
                SelectSection(SectionConnection);
                MessageBox.Show(this, L.Get("Settings.OcrModelEmptyError"), L.Get("Settings.ValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            candidate.OcrBaseUrl = effectiveOcrUrl;
            candidate.OcrModel = effectiveOcrModel;
            candidate.SyncActiveOcrToProviderMap();
        }

        if (!string.IsNullOrWhiteSpace(candidate.SttBaseUrl) || !string.IsNullOrWhiteSpace(candidate.SttApiKey))
        {
            var effectiveSttUrl = candidate.ResolveEffectiveSttBaseUrl();
            try
            {
                _ = AudioTranscriptionClient.ResolveTranscriptionUrl(candidate.SttProvider, effectiveSttUrl, L.IsEnglish);
            }
            catch (OpenAiClientException ex)
            {
                SelectSection(SectionConnection);
                MessageBox.Show(this, ex.Message, L.Get("Settings.ValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            candidate.SttBaseUrl = effectiveSttUrl;
            if (string.IsNullOrWhiteSpace(candidate.SttModel))
            {
                candidate.SttModel = AppSettings.GetDefaultSttModel(candidate.SttProvider);
            }
            candidate.SyncActiveSttToProviderMap();
        }

        if (candidate.ProxyMode == ProxyMode.Custom)
        {
            try
            {
                _ = ProxyHttpClientFactory.BuildProxyUri(candidate);
            }
            catch (Exception ex)
            {
                SelectSection(SectionProxy);
                MessageBox.Show(this, ex.Message, L.Get("Settings.ProxyValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        if (candidate.GlobalHotKeyEnabled &&
            !GlobalHotKeyManager.TryParseHotKey(candidate.GlobalHotKey, out _, out _))
        {
            SelectSection(SectionGeneral);
            MessageBox.Show(this, L.Get("Settings.HotKeyInvalid"), L.Get("Settings.HotKeyValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (candidate.TextExtractorHotKeyEnabled &&
            !GlobalHotKeyManager.TryParseHotKey(candidate.TextExtractorHotKey, out _, out _))
        {
            SelectSection(SectionGeneral);
            MessageBox.Show(this, L.Get("Settings.TextExtractorHotKeyInvalid"), L.Get("Settings.HotKeyValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (candidate.GlobalHotKeyEnabled &&
            candidate.TextExtractorHotKeyEnabled &&
            GlobalHotKeyManager.AreSameHotKey(candidate.GlobalHotKey, candidate.TextExtractorHotKey))
        {
            SelectSection(SectionGeneral);
            MessageBox.Show(this, L.Get("Settings.HotKeyConflict"), L.Get("Settings.HotKeyValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var cleanedActions = _editableActions
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .Select(a =>
            {
                var c = a.Clone();
                c.Name = c.Name.Trim();
                return c;
            })
            .ToList();

        if (cleanedActions.Count == 0)
        {
            SelectSection(SectionActions);
            MessageBox.Show(this, L.Get("Settings.ActionEmptyError"), L.Get("Settings.ActionValidationTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!string.IsNullOrWhiteSpace(candidate.BaseUrl))
        {
            candidate.HasCompletedInitialSetup = true;
        }

        UpdatedSettings = candidate;
        UpdatedActions = cleanedActions;
        DialogResult = true;
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();

        var candidate = BuildSettingsFromControls();
        CheckUpdatesButton.IsEnabled = false;
        ViewUpdateButton.Visibility = Visibility.Collapsed;
        UpdateStatusText.Visibility = Visibility.Visible;
        UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        UpdateStatusText.Text = L.Get("Main.CheckingUpdates");

        try
        {
            var result = await _updateService.CheckForUpdatesAsync(candidate, _currentVersion, _updateCts.Token);
            UpdateStatusText.Text = result.Message;
            UpdateStatusText.SetResourceReference(
                TextBlock.ForegroundProperty,
                result.Success ? "SuccessFgBrush" : "ErrorFgBrush");

            if (result.Success)
            {
                UpdatedSettings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
            }

            if (result.Success && result.HasUpdate)
            {
                DiscoveredUpdate = result;
                ViewUpdateButton.Content = L.Format("Settings.ViewUpdate", result.LatestVersion);
                ViewUpdateButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
            UpdateStatusText.Text = ex.Message;
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private bool _isUpdatingInPlace;

    private async void ViewUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingInPlace)
        {
            _updateCts?.Cancel();
            return;
        }

        if (DiscoveredUpdate is null) return;

        if (Owner is MainWindow mainWin && mainWin.IsRecordingActive)
        {
            UpdateStatusText.Visibility = Visibility.Visible;
            UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
            UpdateStatusText.Text = L.Get("Main.UpdateBlockedRecording");
            return;
        }

        var preferStandalone = UpdateService.DetectIsStandaloneBuild();
        var asset = UpdateService.SelectPreferredAsset(DiscoveredUpdate.Assets, preferStandalone);
        if (asset is null)
        {
            UpdateStatusText.Visibility = Visibility.Visible;
            UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
            UpdateStatusText.Text = L.Get("Update.Failed");
            return;
        }

        _isUpdatingInPlace = true;
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;

        var candidate = BuildSettingsFromControls();
        var currentExePath = Environment.ProcessPath ?? string.Empty;
        var stagingDir = InPlaceUpdateService.GetStagingDirectory(currentExePath);

        CheckUpdatesButton.IsEnabled = false;
        SaveDialogButton.IsEnabled = false;
        ViewUpdateButton.Content = L.Get("Update.CancelDownload");
        UpdateProgressBar.Visibility = Visibility.Visible;
        UpdateProgressBar.IsIndeterminate = asset.Size <= 0;
        UpdateProgressBar.Value = 0;
        UpdateStatusText.Visibility = Visibility.Visible;
        UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        UpdateStatusText.Text = L.Get("Update.Downloading");

        var progress = new Progress<double>(pct =>
        {
            if (!_isUpdatingInPlace || ct.IsCancellationRequested) return;
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = pct;
            UpdateStatusText.Text = L.Format("Update.DownloadingProgress", pct);
        });

        var handoffStarted = false;
        try
        {
            var plan = await InPlaceUpdateService.StageAsync(
                candidate, _updateService, DiscoveredUpdate, asset,
                currentExePath, stagingDir, progress, ct,
                stageMsg => Dispatcher.BeginInvoke(() =>
                {
                    if (!_isUpdatingInPlace || ct.IsCancellationRequested) return;
                    UpdateProgressBar.IsIndeterminate = true;
                    UpdateStatusText.Text = stageMsg;
                }));

            if (ct.IsCancellationRequested)
            {
                UpdateStatusText.Text = L.Get("Update.Cancelled");
                return;
            }

            if (!plan.Success || plan.StagedExePath is null)
            {
                UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                UpdateStatusText.Text = plan.Message ?? L.Get("Update.Failed");
                return;
            }

            handoffStarted = true;
            UpdateProgressBar.IsIndeterminate = true;
            UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessFgBrush");
            UpdateStatusText.Text = plan.RequiresElevation
                ? (L.IsEnglish ? "Requesting administrator permission to replace & restart..." : "下载完成，正在请求管理员权限以替换并重启...")
                : L.Get("Update.Restarting");
            ViewUpdateButton.IsEnabled = false;
            CancelDialogButton.IsEnabled = false;

            await Task.Delay(50);
            var isEnglish = L.IsEnglish;
            var pid = Environment.ProcessId;
            var (ok, message) = await Task.Run(() => InPlaceUpdateService.ApplyUpdate(plan, pid, isEnglish));
            if (!ok)
            {
                handoffStarted = false;
                InPlaceUpdateService.CleanupStagingDirectory(plan.StagingDirectory);
                UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                UpdateStatusText.Text = message ?? L.Get("Update.Failed");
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
            UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
            UpdateStatusText.Text = ex.Message;
        }
        finally
        {
            if (!handoffStarted)
            {
                _isUpdatingInPlace = false;
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                CheckUpdatesButton.IsEnabled = true;
                SaveDialogButton.IsEnabled = true;
                ViewUpdateButton.IsEnabled = true;
                CancelDialogButton.IsEnabled = true;
                if (DiscoveredUpdate is not null)
                {
                    ViewUpdateButton.Content = L.Format("Settings.ViewUpdate", DiscoveredUpdate.LatestVersion);
                }
            }
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _testCts?.Cancel();
        _ocrTestCts?.Cancel();
        _ocrDownloadCts?.Cancel();
        _sttTestCts?.Cancel();
        _proxyTestCts?.Cancel();
        _updateCts?.Cancel();
        DialogResult = false;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DialogResult != true)
        {
            L.SetLanguage(_originalLanguage);
            ThemeService.ApplyTheme(_originalThemeMode);
            ThemeService.ApplyColorTheme(_originalColorTheme);
            ThemeService.ApplyFontSize(_originalFontSizePreset);
        }

        _testCts?.Cancel();
        _testCts?.Dispose();
        _testCts = null;
        _ocrTestCts?.Cancel();
        _ocrTestCts?.Dispose();
        _ocrTestCts = null;
        _ocrDownloadCts?.Cancel();
        _ocrDownloadCts?.Dispose();
        _ocrDownloadCts = null;
        _sttTestCts?.Cancel();
        _sttTestCts?.Dispose();
        _sttTestCts = null;
        _proxyTestCts?.Cancel();
        _proxyTestCts?.Dispose();
        _proxyTestCts = null;
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = null;
        base.OnClosed(e);
    }
}
