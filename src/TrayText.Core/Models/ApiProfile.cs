using System.Text.Json.Serialization;

namespace TrayText.Core.Models;

/// <summary>
/// 一组独立的 AI 服务商配置档（Profile），支持保存多套 BaseUrl / ApiKey / Model / 缓存模型列表 / 禁止思考开关并一键切换。
/// </summary>
public sealed class ApiProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string Name { get; set; } = "Default";

    public string BaseUrl { get; set; } = AppSettings.DefaultOpenAiBaseUrl;

    [JsonIgnore]
    public string ApiKey { get; set; } = string.Empty;

    public string EncryptedApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public bool DisableThinking { get; set; } = false;

    public List<string> CachedModels { get; set; } = [];

    public ApiProfile Clone()
    {
        return new ApiProfile
        {
            Id = Id,
            Name = Name,
            BaseUrl = BaseUrl,
            ApiKey = ApiKey,
            EncryptedApiKey = EncryptedApiKey,
            Model = Model,
            DisableThinking = DisableThinking,
            CachedModels = AppSettings.NormalizeCachedModels(CachedModels)
        };
    }

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? "Default" : Name;
}
