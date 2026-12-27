using System.Windows;
using TrayText.Core.Models;
using TrayText.Core.Services;
using TrayText.Services;

namespace TrayText;

public partial class ApiSetupWindow : Window
{
    private readonly OpenAiCompatibleClient _aiClient;
    private CancellationTokenSource? _cts;
    private List<string> _cachedModels = [];

    public AppSettings UpdatedSettings { get; private set; }
    public bool OpenFullSettingsRequested { get; private set; }

    public ApiSetupWindow(AppSettings currentSettings, OpenAiCompatibleClient aiClient)
    {
        InitializeComponent();
        _aiClient = aiClient;
        UpdatedSettings = currentSettings.Clone();
        _cachedModels = AppSettings.NormalizeCachedModels(UpdatedSettings.CachedModels);

        BaseUrlTextBox.Text = string.IsNullOrWhiteSpace(UpdatedSettings.BaseUrl)
            ? AppSettings.DefaultOpenAiBaseUrl
            : UpdatedSettings.BaseUrl;
        SetApiKeyInput(UpdatedSettings.ApiKey);
        if (_cachedModels.Count > 0)
        {
            ModelComboBox.ItemsSource = _cachedModels;
        }
        ModelComboBox.Text = UpdatedSettings.Model;

        ThemeService.ApplyWindowChrome(this);
        AppLogoImage.Source = ThemeService.GetThemedAppIconImageSource();
        ThemeService.ThemeChanged += OnThemeChanged;
        ApplyLocalization();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        AppLogoImage.Source = ThemeService.GetThemedAppIconImageSource();
    }

    private void ApplyLocalization()
    {
        Title = L.Get("Setup.Title");
        HeadingText.Text = L.Get("Setup.Heading");
        SubheadingText.Text = L.Get("Setup.Subheading");
        QuickLangButton.Content = L.IsEnglish ? "简体中文" : "English";
        ProviderGuideText.Text = L.Get("Setup.ProviderGuide");

        BaseUrlLabel.Text = L.Get("Setup.BaseUrl");
        ApiKeyLabel.Text = L.Get("Setup.ApiKey");
        ShowKeyToggle.Content = ShowKeyToggle.IsChecked == true ? L.Get("Settings.Hide") : L.Get("Settings.Show");
        ModelLabel.Text = L.Get("Setup.Model");
        TestFetchButton.Content = L.Get("Setup.TestAndFetch");
        ModelHintText.Text = L.Get("Setup.ModelHint");

        OpenProxySettingsButton.Content = L.Get("Setup.OpenProxySettings");
        SkipButton.Content = L.Get("Setup.Skip");
        SaveAndStartButton.Content = L.Get("Setup.SaveAndStart");
    }

    private void QuickLangButton_Click(object sender, RoutedEventArgs e)
    {
        var next = L.IsEnglish ? L.ZhCn : L.EnUs;
        UpdatedSettings.UiLanguage = next;
        L.SetLanguage(next);
        ApplyLocalization();
    }

    private void SetApiKeyInput(string key)
    {
        ApiKeyPasswordBox.Password = key;
        ApiKeyVisibleTextBox.Text = key;
    }

    private void ShowKeyToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ShowKeyToggle.IsChecked == true)
        {
            ApiKeyVisibleTextBox.Text = ApiKeyPasswordBox.Password;
            ApiKeyPasswordBox.Visibility = Visibility.Collapsed;
            ApiKeyVisibleTextBox.Visibility = Visibility.Visible;
            ShowKeyToggle.Content = L.Get("Settings.Hide");
        }
        else
        {
            ApiKeyPasswordBox.Password = ApiKeyVisibleTextBox.Text;
            ApiKeyVisibleTextBox.Visibility = Visibility.Collapsed;
            ApiKeyPasswordBox.Visibility = Visibility.Visible;
            ShowKeyToggle.Content = L.Get("Settings.Show");
        }
    }

    private AppSettings CaptureCandidateSettings()
    {
        var s = UpdatedSettings.Clone();
        s.BaseUrl = BaseUrlTextBox.Text.Trim();
        s.ApiKey = ShowKeyToggle.IsChecked == true
            ? ApiKeyVisibleTextBox.Text.Trim()
            : ApiKeyPasswordBox.Password.Trim();
        s.Model = ModelComboBox.Text.Trim();
        s.CachedModels = AppSettings.NormalizeCachedModels(_cachedModels);
        s.UiLanguage = L.CurrentLanguage;
        s.SyncTopLevelToActiveProfile();
        return s;
    }

    private async void TestFetchButton_Click(object sender, RoutedEventArgs e)
    {
        await FetchModelsAsync();
    }

    private async Task<bool> FetchModelsAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        var candidate = CaptureCandidateSettings();
        TestFetchButton.IsEnabled = false;
        SaveAndStartButton.IsEnabled = false;
        ShowStatus(L.Get("Settings.Testing"), isError: false, isSuccess: false);

        try
        {
            var res = await _aiClient.TestConnectionAndListModelsAsync(candidate, _cts.Token);
            ShowStatus(res.Message, isError: !res.Success, isSuccess: res.Success);

            if (res.Models.Count > 0)
            {
                var current = ModelComboBox.Text.Trim();
                _cachedModels = AppSettings.NormalizeCachedModels(res.Models);
                ModelComboBox.ItemsSource = _cachedModels;
                if (string.IsNullOrWhiteSpace(current))
                {
                    ModelComboBox.Text = _cachedModels[0];
                    ShowStatus($"{res.Message} {L.Format("Setup.AutoSelectingModel", _cachedModels[0])}", isError: false, isSuccess: true);
                }
                else
                {
                    ModelComboBox.Text = current;
                }
            }

            return res.Success;
        }
        finally
        {
            TestFetchButton.IsEnabled = true;
            SaveAndStartButton.IsEnabled = true;
        }
    }

    private async void SaveAndStartButton_Click(object sender, RoutedEventArgs e)
    {
        var candidate = CaptureCandidateSettings();

        try
        {
            _ = OpenAiCompatibleClient.NormalizeChatCompletionsUrl(candidate.BaseUrl, L.IsEnglish);
        }
        catch (OpenAiClientException ex)
        {
            ShowStatus(ex.Message, isError: true, isSuccess: false);
            return;
        }

        // 如果还没选模型，先尝试自动拉取一次 /models 帮用户填上
        if (string.IsNullOrWhiteSpace(candidate.Model))
        {
            await FetchModelsAsync();
            candidate = CaptureCandidateSettings();
            if (string.IsNullOrWhiteSpace(candidate.Model))
            {
                ShowStatus(L.Get("Setup.NeedModel"), isError: true, isSuccess: false);
                ModelComboBox.Focus();
                return;
            }
        }

        candidate.HasCompletedInitialSetup = true;
        UpdatedSettings = candidate;
        DialogResult = true;
    }

    private void OpenProxySettingsButton_Click(object sender, RoutedEventArgs e)
    {
        UpdatedSettings = CaptureCandidateSettings();
        OpenFullSettingsRequested = true;
        DialogResult = true;
    }

    private void SkipButton_Click(object sender, RoutedEventArgs e)
    {
        UpdatedSettings = CaptureCandidateSettings();
        DialogResult = false;
    }

    private void ShowStatus(string message, bool isError, bool isSuccess)
    {
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
        StatusText.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            isError ? "ErrorFgBrush" : isSuccess ? "SuccessFgBrush" : "TextSecondaryBrush");
    }

    protected override void OnClosed(EventArgs e)
    {
        ThemeService.ThemeChanged -= OnThemeChanged;
        _cts?.Cancel();
        _cts?.Dispose();
        base.OnClosed(e);
    }
}
