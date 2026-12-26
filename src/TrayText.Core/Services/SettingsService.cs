using System.Text.Encodings.Web;
using System.Text.Json;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string ConfigDirectory { get; }
    public string SettingsFilePath => Path.Combine(ConfigDirectory, "settings.json");
    public string ActionsFilePath => Path.Combine(ConfigDirectory, "actions.json");

    public SettingsService(string? configDirectory = null)
    {
        ConfigDirectory = string.IsNullOrWhiteSpace(configDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrayText")
            : configDirectory;
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                var defaults = new AppSettings();
                defaults.EnsureProfilesInitialized();
                return defaults;
            }

            var json = File.ReadAllText(SettingsFilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.ApiKey = CredentialProtector.Unprotect(settings.EncryptedApiKey);
            settings.OcrApiKey = CredentialProtector.Unprotect(settings.EncryptedOcrApiKey);
            settings.SttApiKey = CredentialProtector.Unprotect(settings.EncryptedSttApiKey);
            settings.ProxyPassword = CredentialProtector.Unprotect(settings.EncryptedProxyPassword);
            settings.TimeoutSeconds = Math.Clamp(settings.TimeoutSeconds, 10, 600);
            settings.ProxyPort = Math.Clamp(settings.ProxyPort, 1, 65535);
            settings.HistoryMaxCount = AppSettings.ClampHistoryMaxCount(settings.HistoryMaxCount);
            settings.CachedModels = AppSettings.NormalizeCachedModels(settings.CachedModels);
            settings.OcrCachedModels = AppSettings.NormalizeCachedModels(settings.OcrCachedModels);
            settings.SttCachedModels = AppSettings.NormalizeCachedModels(settings.SttCachedModels);
            if (settings.Profiles is not null)
            {
                foreach (var p in settings.Profiles)
                {
                    p.ApiKey = CredentialProtector.Unprotect(p.EncryptedApiKey);
                    p.CachedModels = AppSettings.NormalizeCachedModels(p.CachedModels);
                }
            }
            settings.EnsureProfilesInitialized();
            return settings;
        }
        catch
        {
            var fallback = new AppSettings();
            fallback.EnsureProfilesInitialized();
            return fallback;
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        Directory.CreateDirectory(ConfigDirectory);
        var toSave = settings.Clone();
        toSave.HistoryMaxCount = AppSettings.ClampHistoryMaxCount(toSave.HistoryMaxCount);
        toSave.CachedModels = AppSettings.NormalizeCachedModels(toSave.CachedModels);
        toSave.OcrCachedModels = AppSettings.NormalizeCachedModels(toSave.OcrCachedModels);
        toSave.SttCachedModels = AppSettings.NormalizeCachedModels(toSave.SttCachedModels);
        toSave.EnsureProfilesInitialized();
        toSave.SyncTopLevelToActiveProfile();
        toSave.EncryptedApiKey = CredentialProtector.Protect(toSave.ApiKey);
        toSave.EncryptedOcrApiKey = CredentialProtector.Protect(toSave.OcrApiKey);
        toSave.EncryptedSttApiKey = CredentialProtector.Protect(toSave.SttApiKey);
        toSave.EncryptedProxyPassword = CredentialProtector.Protect(toSave.ProxyPassword);
        foreach (var p in toSave.Profiles)
        {
            p.CachedModels = AppSettings.NormalizeCachedModels(p.CachedModels);
            p.EncryptedApiKey = CredentialProtector.Protect(p.ApiKey);
        }

        var json = JsonSerializer.Serialize(toSave, JsonOptions);
        WriteAtomic(SettingsFilePath, json);
    }

    public List<TextAction> LoadActions()
    {
        try
        {
            if (!File.Exists(ActionsFilePath))
            {
                var defaults = TextAction.CreateDefaults();
                SaveActions(defaults);
                return defaults;
            }

            var json = File.ReadAllText(ActionsFilePath);
            var actions = JsonSerializer.Deserialize<List<TextAction>>(json, JsonOptions);
            if (actions is null || actions.Count == 0)
            {
                return TextAction.CreateDefaults();
            }

            foreach (var action in actions)
            {
                if (string.IsNullOrWhiteSpace(action.Id))
                {
                    action.Id = Guid.NewGuid().ToString("N")[..8];
                }
            }

            return actions;
        }
        catch
        {
            return TextAction.CreateDefaults();
        }
    }

    public void SaveActions(List<TextAction> actions)
    {
        Directory.CreateDirectory(ConfigDirectory);
        var json = JsonSerializer.Serialize(actions, JsonOptions);
        WriteAtomic(ActionsFilePath, json);
    }

    private static void WriteAtomic(string filePath, string content)
    {
        var tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, content);
        File.Move(tempPath, filePath, overwrite: true);
    }
}
