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
            ? AppDataDirectory.Current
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
            using var rawDoc = TryParseJsonObject(json);
            var rawRoot = rawDoc?.RootElement;
            settings.ApiKey = CredentialProtector.Unprotect(settings.EncryptedApiKey);
            settings.OcrApiKey = CredentialProtector.Unprotect(settings.EncryptedOcrApiKey);
            settings.SttApiKey = CredentialProtector.Unprotect(settings.EncryptedSttApiKey);
            settings.ProxyPassword = CredentialProtector.Unprotect(settings.EncryptedProxyPassword);
            settings.TimeoutSeconds = Math.Clamp(settings.TimeoutSeconds, 10, 600);
            settings.ProxyPort = Math.Clamp(settings.ProxyPort, 1, 65535);
            if (rawRoot is { } rootObj &&
                !HasJsonProperty(rootObj, nameof(AppSettings.HistoryRetentionDays)) &&
                TryReadLegacyHistoryMaxCount(rootObj, out var legacyMaxCount) &&
                legacyMaxCount <= 0)
            {
                // 兼容老版配置：用户曾将条数上限设为 0（关闭历史）时，迁移为 0 天
                settings.HistoryRetentionDays = 0;
            }
            settings.HistoryRetentionDays = AppSettings.ClampHistoryRetentionDays(settings.HistoryRetentionDays);
            settings.CachedModels = AppSettings.NormalizeCachedModels(settings.CachedModels);
            settings.OcrCachedModels = AppSettings.NormalizeCachedModels(settings.OcrCachedModels);
            settings.SttCachedModels = AppSettings.NormalizeCachedModels(settings.SttCachedModels);
            settings.SeededBuiltInActionIds = AppSettings.NormalizeCachedModels(settings.SeededBuiltInActionIds);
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

            // 若旧配置中的 SttProvider / OcrProvider 是已移除或无效的枚举值，已由转换器回退到默认服务商；
            // 此时需用目标服务商的配置（或默认值）重新水合顶层字段，避免旧服务商的 URL/Key 污染并覆盖默认服务商配置。
            if (rawRoot is { } sttRoot && WasEnumPropertyFallback<SttProvider>(sttRoot, nameof(AppSettings.SttProvider)))
            {
                var hydratedStt = settings.GetSttProviderConfig(settings.SttProvider);
                settings.SttBaseUrl = hydratedStt.BaseUrl;
                settings.SttApiKey = hydratedStt.ApiKey;
                settings.EncryptedSttApiKey = hydratedStt.EncryptedApiKey;
                settings.SttModel = hydratedStt.Model;
                settings.SttCachedModels = AppSettings.NormalizeCachedModels(hydratedStt.CachedModels);
            }

            if (rawRoot is { } ocrRoot && WasEnumPropertyFallback<OcrProvider>(ocrRoot, nameof(AppSettings.OcrProvider)))
            {
                var hydratedOcr = settings.GetOcrProviderConfig(settings.OcrProvider);
                settings.OcrBaseUrl = hydratedOcr.BaseUrl;
                settings.OcrApiKey = hydratedOcr.ApiKey;
                settings.EncryptedOcrApiKey = hydratedOcr.EncryptedApiKey;
                settings.OcrModel = hydratedOcr.Model;
                settings.OcrCachedModels = AppSettings.NormalizeCachedModels(hydratedOcr.CachedModels);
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

    private static JsonDocument? TryParseJsonObject(string json)
    {
        try
        {
            var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc;
            }

            doc.Dispose();
        }
        catch
        {
        }

        return null;
    }

    private static bool HasJsonProperty(JsonElement root, string propertyName)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryReadLegacyHistoryMaxCount(JsonElement root, out double value)
    {
        value = 0;
        foreach (var prop in root.EnumerateObject())
        {
            if (!string.Equals(prop.Name, "HistoryMaxCount", StringComparison.OrdinalIgnoreCase) ||
                prop.Value.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            if (prop.Value.TryGetInt32(out var intVal))
            {
                value = intVal;
                return true;
            }

            if (prop.Value.TryGetDouble(out var dblVal) && !double.IsNaN(dblVal))
            {
                value = dblVal;
                return true;
            }
        }

        return false;
    }

    private static bool WasEnumPropertyFallback<TEnum>(JsonElement root, string propertyName)
        where TEnum : struct, Enum
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (!string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var raw = prop.Value.GetString();
                return string.IsNullOrWhiteSpace(raw) ||
                       !Enum.TryParse<TEnum>(raw, ignoreCase: true, out var parsed) ||
                       !Enum.IsDefined(parsed);
            }

            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var num))
            {
                var val = (TEnum)Enum.ToObject(typeof(TEnum), num);
                return !Enum.IsDefined(typeof(TEnum), val);
            }

            return true;
        }

        return false;
    }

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
        toSave.HistoryRetentionDays = AppSettings.ClampHistoryRetentionDays(toSave.HistoryRetentionDays);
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

    public List<TextAction> LoadActions() => LoadActions(settings: null);

    public List<TextAction> LoadActions(AppSettings? settings)
    {
        try
        {
            if (!File.Exists(ActionsFilePath))
            {
                var defaults = TextAction.CreateDefaults(settings?.UiLanguage);
                SaveActions(defaults);
                if (settings is not null && MarkUpgradeSeedActionsAsSeen(settings) && File.Exists(SettingsFilePath))
                {
                    SaveSettings(settings);
                }

                return defaults;
            }

            var json = File.ReadAllText(ActionsFilePath);
            var actions = JsonSerializer.Deserialize<List<TextAction>>(json, JsonOptions);
            if (actions is null || actions.Count == 0)
            {
                var fallback = TextAction.CreateDefaults(settings?.UiLanguage);
                if (settings is not null && MarkUpgradeSeedActionsAsSeen(settings) && File.Exists(SettingsFilePath))
                {
                    SaveSettings(settings);
                }

                return fallback;
            }

            foreach (var action in actions)
            {
                if (string.IsNullOrWhiteSpace(action.Id))
                {
                    action.Id = Guid.NewGuid().ToString("N")[..8];
                }
            }

            if (settings is not null)
            {
                var (actionsChanged, settingsChanged) = SeedNewBuiltInActions(actions, settings);
                if (actionsChanged)
                {
                    SaveActions(actions);
                }

                if (settingsChanged)
                {
                    SaveSettings(settings);
                }
            }

            return actions;
        }
        catch
        {
            return TextAction.CreateDefaults(settings?.UiLanguage);
        }
    }

    private static bool MarkUpgradeSeedActionsAsSeen(AppSettings settings)
    {
        settings.SeededBuiltInActionIds = AppSettings.NormalizeCachedModels(settings.SeededBuiltInActionIds);
        var seen = new HashSet<string>(settings.SeededBuiltInActionIds, StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var id in TextAction.UpgradeSeedActionIds)
        {
            if (seen.Add(id))
            {
                settings.SeededBuiltInActionIds.Add(id);
                changed = true;
            }
        }

        return changed;
    }

    private static (bool ActionsChanged, bool SettingsChanged) SeedNewBuiltInActions(
        List<TextAction> actions,
        AppSettings settings)
    {
        settings.SeededBuiltInActionIds = AppSettings.NormalizeCachedModels(settings.SeededBuiltInActionIds);
        var seededSet = new HashSet<string>(settings.SeededBuiltInActionIds, StringComparer.OrdinalIgnoreCase);
        var existingIds = new HashSet<string>(
            actions.Select(a => a.Id).Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        var defaultsById = TextAction.CreateDefaults(settings.UiLanguage)
            .ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

        var actionsChanged = false;
        var settingsChanged = false;
        foreach (var seedId in TextAction.UpgradeSeedActionIds)
        {
            if (seededSet.Contains(seedId))
            {
                continue;
            }

            seededSet.Add(seedId);
            settings.SeededBuiltInActionIds.Add(seedId);
            settingsChanged = true;

            if (!existingIds.Contains(seedId) && defaultsById.TryGetValue(seedId, out var template))
            {
                actions.Add(template.Clone());
                existingIds.Add(seedId);
                actionsChanged = true;
            }
        }

        return (actionsChanged, settingsChanged);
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
