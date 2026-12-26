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
        LastLoadWarning = null;
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                var defaults = new AppSettings();
                defaults.EnsureProfilesInitialized();
                return defaults;
            }

            string json = ReadAllTextWithRetry(SettingsFilePath);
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
            settings.OcrProviderConfigs = AppSettings.NormalizeProviderConfigMap(settings.OcrProviderConfigs);
            foreach (var cfg in settings.OcrProviderConfigs.Values)
            {
                cfg.ApiKey = CredentialProtector.Unprotect(cfg.EncryptedApiKey);
                cfg.CachedModels = AppSettings.NormalizeCachedModels(cfg.CachedModels);
            }
            settings.SttProviderConfigs = AppSettings.NormalizeProviderConfigMap(settings.SttProviderConfigs);
            foreach (var cfg in settings.SttProviderConfigs.Values)
            {
                cfg.ApiKey = CredentialProtector.Unprotect(cfg.EncryptedApiKey);
                cfg.CachedModels = AppSettings.NormalizeCachedModels(cfg.CachedModels);
            }
            settings.EnsureProfilesInitialized();
            settings.EnsureProviderConfigsInitialized();
            return settings;
        }
        catch (Exception ex)
        {
            var backupPath = TryBackupCorruptSettingsFile();
            LastLoadWarning = string.IsNullOrWhiteSpace(backupPath)
                ? ex.Message
                : $"{ex.Message} (backup: {Path.GetFileName(backupPath)})";
            var fallback = new AppSettings();
            fallback.EnsureProfilesInitialized();
            fallback.EnsureProviderConfigsInitialized();
            return fallback;
        }
    }

    public string? LastLoadWarning { get; private set; }

    private static string ReadAllTextWithRetry(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(60 * (attempt + 1));
            }
        }

        return File.ReadAllText(path);
    }

    private string? TryBackupCorruptSettingsFile()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                return null;
            }

            var info = new FileInfo(SettingsFilePath);
            if (info.Length == 0)
            {
                return null;
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backupPath = Path.Combine(ConfigDirectory, $"settings.json.corrupt.{stamp}");
            File.Copy(SettingsFilePath, backupPath, overwrite: true);
            return backupPath;
        }
        catch
        {
            return null;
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
        toSave.EnsureProviderConfigsInitialized();
        toSave.SyncActiveOcrToProviderMap();
        toSave.SyncActiveSttToProviderMap();
        toSave.EncryptedApiKey = CredentialProtector.Protect(toSave.ApiKey);
        toSave.EncryptedOcrApiKey = CredentialProtector.Protect(toSave.OcrApiKey);
        toSave.EncryptedSttApiKey = CredentialProtector.Protect(toSave.SttApiKey);
        toSave.EncryptedProxyPassword = CredentialProtector.Protect(toSave.ProxyPassword);
        foreach (var p in toSave.Profiles)
        {
            p.CachedModels = AppSettings.NormalizeCachedModels(p.CachedModels);
            p.EncryptedApiKey = CredentialProtector.Protect(p.ApiKey);
        }
        foreach (var cfg in toSave.OcrProviderConfigs.Values)
        {
            cfg.CachedModels = AppSettings.NormalizeCachedModels(cfg.CachedModels);
            cfg.EncryptedApiKey = CredentialProtector.Protect(cfg.ApiKey);
        }
        foreach (var cfg in toSave.SttProviderConfigs.Values)
        {
            cfg.CachedModels = AppSettings.NormalizeCachedModels(cfg.CachedModels);
            cfg.EncryptedApiKey = CredentialProtector.Protect(cfg.ApiKey);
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
