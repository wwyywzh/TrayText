using System.Text.Json.Serialization;

namespace TrayText.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProxyMode
{
    Direct,
    System,
    Custom
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProxyProtocol
{
    Http,
    Https,
    Socks5
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppThemeMode
{
    System,
    Light,
    Dark
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppColorTheme
{
    Amber,
    Azure,
    Emerald,
    Violet,
    Rose,
    Slate
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppFontSizePreset
{
    Small,
    Normal,
    Large,
    ExtraLarge
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OcrProvider
{
    SameAsCurrent,
    Mistral,
    OpenRouter,
    Custom
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SttProvider
{
    Deepgram,
    Mistral,
    Xai,
    OpenRouter,
    Custom
}

public sealed class AppSettings
{
    public const string DefaultOpenAiBaseUrl = "https://api.openai.com/v1";
    public const string MistralBaseUrl = "https://api.mistral.ai/v1";
    public const string OpenRouterBaseUrl = "https://openrouter.ai/api/v1";
    public const string DeepgramBaseUrl = "https://api.deepgram.com/v1";
    public const string XaiBaseUrl = "https://api.x.ai/v1";
    public const string DefaultMistralOcrModel = "mistral-ocr-latest";
    public const string DefaultOpenRouterOcrModel = "google/gemini-2.5-flash";
    public const string DefaultDeepgramSttModel = "nova-3";
    public const string DefaultMistralSttModel = "voxtral-mini-transcribe-3";
    public const string DefaultXaiSttModel = "grok-voice-transcribe-2.0";
    public const string DefaultOpenRouterSttModel = "openai/gpt-transcribe";
    public const int MinHistoryMaxCount = 0;
    public const int MaxHistoryMaxCount = 20;
    public const int DefaultHistoryMaxCount = 20;

    public string BaseUrl { get; set; } = DefaultOpenAiBaseUrl;

    [JsonIgnore]
    public string ApiKey { get; set; } = string.Empty;

    public string EncryptedApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// 禁止思考模式：向支持关闭思考/推理的模型发送关闭参数以加快响应速度。
    /// </summary>
    public bool DisableThinking { get; set; } = false;

    /// <summary>
    /// 缓存最近一次从上游 /models 接口拉取的完整模型列表，避免每次打开设置都重新拉取。
    /// </summary>
    public List<string> CachedModels { get; set; } = [];

    /// <summary>
    /// 多组 API 服务商配置档（Profile），支持一键切换。
    /// </summary>
    public List<ApiProfile> Profiles { get; set; } = [];

    public string ActiveProfileId { get; set; } = string.Empty;

    /// <summary>
    /// 独立的图片 OCR 服务商：可跟随当前 AI 模型，或使用内置 Mistral / OpenRouter / 自定义 OpenAI 兼容接口。
    /// </summary>
    public OcrProvider OcrProvider { get; set; } = OcrProvider.SameAsCurrent;

    public string OcrBaseUrl { get; set; } = string.Empty;

    [JsonIgnore]
    public string OcrApiKey { get; set; } = string.Empty;

    public string EncryptedOcrApiKey { get; set; } = string.Empty;

    public string OcrModel { get; set; } = string.Empty;

    public List<string> OcrCachedModels { get; set; } = [];

    /// <summary>
    /// 独立的会议语音转写（STT）服务商：内置 Deepgram / Mistral / xAI / OpenRouter / 自定义 OpenAI 兼容接口。
    /// </summary>
    public SttProvider SttProvider { get; set; } = SttProvider.Deepgram;

    public string SttBaseUrl { get; set; } = DeepgramBaseUrl;

    [JsonIgnore]
    public string SttApiKey { get; set; } = string.Empty;

    public string EncryptedSttApiKey { get; set; } = string.Empty;

    public string SttModel { get; set; } = DefaultDeepgramSttModel;

    public List<string> SttCachedModels { get; set; } = [];

    public bool SttDiarize { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 90;

    public ProxyMode ProxyMode { get; set; } = ProxyMode.System;

    public ProxyProtocol ProxyProtocol { get; set; } = ProxyProtocol.Http;

    public string ProxyHost { get; set; } = "127.0.0.1";

    public int ProxyPort { get; set; } = 7890;

    public string ProxyUsername { get; set; } = string.Empty;

    [JsonIgnore]
    public string ProxyPassword { get; set; } = string.Empty;

    public string EncryptedProxyPassword { get; set; } = string.Empty;

    public bool BypassProxyOnLocal { get; set; } = true;

    /// <summary>
    /// True: 关闭或最小化时隐藏到右下角系统托盘；False: 常驻任务栏。
    /// </summary>
    public bool MinimizeToTray { get; set; } = true;

    public bool GlobalHotKeyEnabled { get; set; } = true;

    public string GlobalHotKey { get; set; } = "Ctrl+Alt+T";

    public bool AutoReadClipboardOnHotKey { get; set; } = true;

    public bool StartWithWindows { get; set; } = false;

    public bool AlwaysOnTop { get; set; } = false;

    public bool RenderMarkdown { get; set; } = true;

    public string LastActionId { get; set; } = string.Empty;

    /// <summary>
    /// 界面语言："zh-CN" 或 "en-US"
    /// </summary>
    public string UiLanguage { get; set; } = "zh-CN";

    /// <summary>
    /// 是否已完成首次 AI 配置引导
    /// </summary>
    public bool HasCompletedInitialSetup { get; set; } = false;

    /// <summary>
    /// 是否自动后台检查新版本（每 24 小时最多一次）
    /// </summary>
    public bool AutoCheckUpdates { get; set; } = true;

    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    /// <summary>
    /// 界面主题：跟随系统 / 浅色 / 深色
    /// </summary>
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.System;

    /// <summary>
    /// 配色强调主题：琥珀金 / 湛蓝 / 翡翠绿 / 丁香紫 / 玫瑰红 / 石墨灰
    /// </summary>
    public AppColorTheme ColorTheme { get; set; } = AppColorTheme.Amber;

    /// <summary>
    /// 字体大小预设：小 / 正常 / 大 / 特大
    /// </summary>
    public AppFontSizePreset FontSizePreset { get; set; } = AppFontSizePreset.Normal;

    /// <summary>
    /// 保留最近 N 次操作历史（范围 0~20，0 表示关闭）
    /// </summary>
    public int HistoryMaxCount { get; set; } = DefaultHistoryMaxCount;

    /// <summary>
    /// True: 使用 Windows DPAPI 本地加密保存历史（跨重启保留）；False: 仅本次会话内存保存
    /// </summary>
    public bool PersistHistory { get; set; } = true;

    public static int ClampHistoryMaxCount(int value)
    {
        return Math.Clamp(value, MinHistoryMaxCount, MaxHistoryMaxCount);
    }

    public static List<string> NormalizeCachedModels(IEnumerable<string>? models)
    {
        if (models is null)
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in models)
        {
            var trimmed = (m ?? string.Empty).Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed))
            {
                continue;
            }

            result.Add(trimmed);
        }

        return result;
    }

    public bool IsEnglishUi => string.Equals(UiLanguage, "en-US", StringComparison.OrdinalIgnoreCase);

    public ApiProfile EnsureProfilesInitialized()
    {
        Profiles ??= [];
        if (Profiles.Count == 0)
        {
            var def = new ApiProfile
            {
                Id = "default",
                Name = IsEnglishUi ? "Default" : "默认配置",
                BaseUrl = BaseUrl,
                ApiKey = ApiKey,
                EncryptedApiKey = EncryptedApiKey,
                Model = Model,
                DisableThinking = DisableThinking,
                CachedModels = NormalizeCachedModels(CachedModels)
            };
            Profiles.Add(def);
            ActiveProfileId = def.Id;
            return def;
        }

        foreach (var p in Profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Id))
            {
                p.Id = Guid.NewGuid().ToString("N")[..8];
            }

            if (string.IsNullOrWhiteSpace(p.Name))
            {
                p.Name = "Profile";
            }

            p.CachedModels = NormalizeCachedModels(p.CachedModels);
        }

        var active = Profiles.FirstOrDefault(p => string.Equals(p.Id, ActiveProfileId, StringComparison.OrdinalIgnoreCase));
        if (active is null)
        {
            active = Profiles[0];
            ActiveProfileId = active.Id;
            ApplyProfileToTopLevel(active);
        }

        return active;
    }

    public ApiProfile GetActiveProfile() => EnsureProfilesInitialized();

    public bool SwitchActiveProfile(string profileId)
    {
        EnsureProfilesInitialized();
        var target = Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return false;
        }

        ActiveProfileId = target.Id;
        ApplyProfileToTopLevel(target);
        return true;
    }

    public void ApplyProfileToTopLevel(ApiProfile profile)
    {
        BaseUrl = profile.BaseUrl;
        ApiKey = profile.ApiKey;
        EncryptedApiKey = profile.EncryptedApiKey;
        Model = profile.Model;
        DisableThinking = profile.DisableThinking;
        CachedModels = NormalizeCachedModels(profile.CachedModels);
    }

    public void SyncTopLevelToActiveProfile()
    {
        var active = EnsureProfilesInitialized();
        active.BaseUrl = BaseUrl;
        active.ApiKey = ApiKey;
        active.EncryptedApiKey = EncryptedApiKey;
        active.Model = Model;
        active.DisableThinking = DisableThinking;
        active.CachedModels = NormalizeCachedModels(CachedModels);
    }

    public bool NeedsInitialSetup()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            return true;
        }

        return false;
    }

    public static string GetDefaultOcrBaseUrl(OcrProvider provider) => provider switch
    {
        OcrProvider.Mistral => MistralBaseUrl,
        OcrProvider.OpenRouter => OpenRouterBaseUrl,
        _ => string.Empty
    };

    public static string GetDefaultOcrModel(OcrProvider provider) => provider switch
    {
        OcrProvider.Mistral => DefaultMistralOcrModel,
        OcrProvider.OpenRouter => DefaultOpenRouterOcrModel,
        _ => string.Empty
    };

    public static IReadOnlyList<string> GetRecommendedOcrModels(OcrProvider provider) => provider switch
    {
        OcrProvider.Mistral => [DefaultMistralOcrModel, "pixtral-large-latest", "mistral-small-latest"],
        OcrProvider.OpenRouter =>
        [
            DefaultOpenRouterOcrModel,
            "openai/gpt-4o-mini",
            "mistralai/mistral-small-3.2-24b-instruct",
            "qwen/qwen2.5-vl-72b-instruct"
        ],
        _ => []
    };

    public string ResolveEffectiveOcrBaseUrl()
    {
        if (OcrProvider == OcrProvider.SameAsCurrent)
        {
            return BaseUrl;
        }

        return string.IsNullOrWhiteSpace(OcrBaseUrl)
            ? GetDefaultOcrBaseUrl(OcrProvider)
            : OcrBaseUrl.Trim();
    }

    public string ResolveEffectiveOcrModel()
    {
        if (OcrProvider == OcrProvider.SameAsCurrent)
        {
            return Model;
        }

        return string.IsNullOrWhiteSpace(OcrModel)
            ? GetDefaultOcrModel(OcrProvider)
            : OcrModel.Trim();
    }

    public bool NeedsOcrSetup()
    {
        if (OcrProvider == OcrProvider.SameAsCurrent)
        {
            return NeedsInitialSetup();
        }

        return string.IsNullOrWhiteSpace(ResolveEffectiveOcrBaseUrl()) ||
               string.IsNullOrWhiteSpace(ResolveEffectiveOcrModel());
    }

    public AppSettings BuildEffectiveOcrSettings()
    {
        var effective = Clone();
        if (OcrProvider == OcrProvider.SameAsCurrent)
        {
            return effective;
        }

        effective.BaseUrl = ResolveEffectiveOcrBaseUrl();
        effective.ApiKey = OcrApiKey;
        effective.EncryptedApiKey = EncryptedOcrApiKey;
        effective.Model = ResolveEffectiveOcrModel();
        effective.DisableThinking = false;
        effective.CachedModels = NormalizeCachedModels(OcrCachedModels);
        return effective;
    }

    public static string GetDefaultSttBaseUrl(SttProvider provider) => provider switch
    {
        SttProvider.Deepgram => DeepgramBaseUrl,
        SttProvider.Mistral => MistralBaseUrl,
        SttProvider.Xai => XaiBaseUrl,
        SttProvider.OpenRouter => OpenRouterBaseUrl,
        _ => DefaultOpenAiBaseUrl
    };

    public static string GetDefaultSttModel(SttProvider provider) => provider switch
    {
        SttProvider.Deepgram => DefaultDeepgramSttModel,
        SttProvider.Mistral => DefaultMistralSttModel,
        SttProvider.Xai => DefaultXaiSttModel,
        SttProvider.OpenRouter => DefaultOpenRouterSttModel,
        _ => "whisper-1"
    };

    public static IReadOnlyList<string> GetRecommendedSttModels(SttProvider provider) => provider switch
    {
        SttProvider.Deepgram => [DefaultDeepgramSttModel, "nova-2", "whisper-large"],
        SttProvider.Mistral => [DefaultMistralSttModel, "voxtral-mini-latest"],
        SttProvider.Xai => [DefaultXaiSttModel, "grok-stt"],
        SttProvider.OpenRouter => [DefaultOpenRouterSttModel, "openai/whisper-1", "cohere/transcribe-2", "google/chirp-3"],
        _ => ["whisper-1", "gpt-4o-mini-transcribe", "gpt-4o-transcribe"]
    };

    public string ResolveEffectiveSttBaseUrl()
    {
        return string.IsNullOrWhiteSpace(SttBaseUrl)
            ? GetDefaultSttBaseUrl(SttProvider)
            : SttBaseUrl.Trim();
    }

    public string ResolveEffectiveSttModel()
    {
        return string.IsNullOrWhiteSpace(SttModel)
            ? GetDefaultSttModel(SttProvider)
            : SttModel.Trim();
    }

    public bool NeedsSttSetup()
    {
        if (string.IsNullOrWhiteSpace(ResolveEffectiveSttBaseUrl()) ||
            string.IsNullOrWhiteSpace(ResolveEffectiveSttModel()))
        {
            return true;
        }

        // 内置云端服务商需要填写 API Key；Custom 可用于本地 Whisper 服务允许留空
        return SttProvider != SttProvider.Custom && string.IsNullOrWhiteSpace(SttApiKey);
    }

    public AppSettings Clone()
    {
        return new AppSettings
        {
            BaseUrl = BaseUrl,
            ApiKey = ApiKey,
            EncryptedApiKey = EncryptedApiKey,
            Model = Model,
            DisableThinking = DisableThinking,
            CachedModels = NormalizeCachedModels(CachedModels),
            Profiles = (Profiles ?? []).Select(p => p.Clone()).ToList(),
            ActiveProfileId = ActiveProfileId,
            OcrProvider = OcrProvider,
            OcrBaseUrl = OcrBaseUrl,
            OcrApiKey = OcrApiKey,
            EncryptedOcrApiKey = EncryptedOcrApiKey,
            OcrModel = OcrModel,
            OcrCachedModels = NormalizeCachedModels(OcrCachedModels),
            SttProvider = SttProvider,
            SttBaseUrl = SttBaseUrl,
            SttApiKey = SttApiKey,
            EncryptedSttApiKey = EncryptedSttApiKey,
            SttModel = SttModel,
            SttCachedModels = NormalizeCachedModels(SttCachedModels),
            SttDiarize = SttDiarize,
            TimeoutSeconds = TimeoutSeconds,
            ProxyMode = ProxyMode,
            ProxyProtocol = ProxyProtocol,
            ProxyHost = ProxyHost,
            ProxyPort = ProxyPort,
            ProxyUsername = ProxyUsername,
            ProxyPassword = ProxyPassword,
            EncryptedProxyPassword = EncryptedProxyPassword,
            BypassProxyOnLocal = BypassProxyOnLocal,
            MinimizeToTray = MinimizeToTray,
            GlobalHotKeyEnabled = GlobalHotKeyEnabled,
            GlobalHotKey = GlobalHotKey,
            AutoReadClipboardOnHotKey = AutoReadClipboardOnHotKey,
            StartWithWindows = StartWithWindows,
            AlwaysOnTop = AlwaysOnTop,
            RenderMarkdown = RenderMarkdown,
            LastActionId = LastActionId,
            UiLanguage = UiLanguage,
            HasCompletedInitialSetup = HasCompletedInitialSetup,
            AutoCheckUpdates = AutoCheckUpdates,
            LastUpdateCheckUtc = LastUpdateCheckUtc,
            ThemeMode = ThemeMode,
            ColorTheme = ColorTheme,
            FontSizePreset = FontSizePreset,
            HistoryMaxCount = ClampHistoryMaxCount(HistoryMaxCount),
            PersistHistory = PersistHistory
        };
    }

    public string GetNetworkFingerprint()
    {
        return string.Join("|",
            ProxyMode,
            ProxyProtocol,
            ProxyHost?.Trim(),
            ProxyPort,
            ProxyUsername?.Trim(),
            ProxyPassword,
            BypassProxyOnLocal,
            TimeoutSeconds);
    }
}
