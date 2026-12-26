using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

/// <summary>
/// 会议语音转写（STT）客户端，原生支持：
/// - Deepgram (/v1/listen，支持 multichannel=true + diarize=true 双轨精准区分 [我] 与 [对方])
/// - Mistral (/v1/audio/transcriptions，支持 Voxtral 与 diarize=true)
/// - xAI (/v1/stt 与 /v1/audio/transcriptions，支持 Grok Voice Transcribe 与 diarize=true，file 字段严格置尾)
/// - OpenRouter (/api/v1/audio/transcriptions JSON Base64 input_audio + 专用 STT 模型发现)
/// - 自定义 OpenAI 兼容 /audio/transcriptions 接口
/// </summary>
public sealed class AudioTranscriptionClient
{
    public const long DefaultMaxMultipartChunkBytes = 18L * 1024 * 1024;
    public const long OpenRouterMaxChunkBytes = 10L * 1024 * 1024;

    public static long GetRecommendedMaxSliceBytes(SttProvider provider) => provider switch
    {
        SttProvider.Deepgram => 80L * 1024 * 1024,
        SttProvider.OpenRouter => OpenRouterMaxChunkBytes,
        _ => DefaultMaxMultipartChunkBytes
    };

    public static string ResolveTranscriptionUrl(SttProvider provider, string? baseUrl, bool isEnglish = false)
    {
        var raw = (baseUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = AppSettings.GetDefaultSttBaseUrl(provider);
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new OpenAiClientException(isEnglish
                ? "Please enter an STT API Base URL in Settings."
                : "请先在设置中填写语音转写（STT）API Base URL。");
        }

        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            raw = "https://" + raw;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            throw new OpenAiClientException(isEnglish
                ? $"Invalid STT API Base URL: {raw}"
                : $"语音转写（STT）API Base URL 格式无效：{raw}");
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        var builder = new UriBuilder(uri);

        switch (provider)
        {
            case SttProvider.Deepgram:
                if (path.EndsWith("/listen", StringComparison.OrdinalIgnoreCase))
                {
                    return uri.ToString();
                }

                builder.Path = string.IsNullOrEmpty(path) ? "/v1/listen" : path + "/listen";
                return builder.Uri.ToString();

            case SttProvider.Xai:
                if (path.EndsWith("/stt", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
                {
                    return uri.ToString();
                }

                builder.Path = string.IsNullOrEmpty(path) ? "/v1/stt" : path + "/stt";
                return builder.Uri.ToString();

            default:
                if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
                {
                    return uri.ToString();
                }

                if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                {
                    builder.Path = path[..^"/chat/completions".Length] + "/audio/transcriptions";
                }
                else
                {
                    builder.Path = string.IsNullOrEmpty(path)
                        ? "/v1/audio/transcriptions"
                        : path + "/audio/transcriptions";
                }

                return builder.Uri.ToString();
        }
    }

    public static string ResolveModelsUrl(SttProvider provider, string? baseUrl, bool isEnglish = false)
    {
        var endpoint = ResolveTranscriptionUrl(provider, baseUrl, isEnglish);
        var uri = new Uri(endpoint);
        var builder = new UriBuilder(uri);
        var path = uri.AbsolutePath.TrimEnd('/');

        if (provider == SttProvider.Deepgram)
        {
            if (path.EndsWith("/listen", StringComparison.OrdinalIgnoreCase))
            {
                builder.Path = path[..^"/listen".Length] + "/projects";
            }
            else
            {
                builder.Path = path + "/projects";
            }

            return builder.Uri.ToString();
        }

        if (provider == SttProvider.OpenRouter)
        {
            if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
            {
                builder.Path = path + "/models";
            }
            else
            {
                builder.Path = path + "/audio/transcriptions/models";
            }

            return builder.Uri.ToString();
        }

        if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
        {
            builder.Path = path[..^"/audio/transcriptions".Length] + "/models";
        }
        else if (path.EndsWith("/stt", StringComparison.OrdinalIgnoreCase))
        {
            builder.Path = path[..^"/stt".Length] + "/models";
        }
        else
        {
            builder.Path = path + "/models";
        }

        return builder.Uri.ToString();
    }

    public async Task<ConnectionTestResult> TestConnectionAndListModelsAsync(
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        var en = settings.IsEnglishUi;
        var provider = settings.SttProvider;

        string probeUrl;
        try
        {
            probeUrl = ResolveModelsUrl(provider, settings.ResolveEffectiveSttBaseUrl(), en);
        }
        catch (OpenAiClientException ex)
        {
            return new ConnectionTestResult(false, ex.Message, []);
        }

        HttpClient client;
        try
        {
            client = ProxyHttpClientFactory.Create(settings);
        }
        catch (Exception ex)
        {
            return new ConnectionTestResult(false, ex.Message, []);
        }

        using (client)
        using (var request = new HttpRequestMessage(HttpMethod.Get, probeUrl))
        {
            ApplyAuthHeaders(request, provider, settings.SttApiKey);

            try
            {
                using var response = await client.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.NotFound && provider == SttProvider.Custom)
                    {
                        var rec = AppSettings.GetRecommendedSttModels(provider).ToList();
                        return new ConnectionTestResult(
                            true,
                            en
                                ? "Endpoint reachable, but /models is not exposed (404). Please enter a model name manually."
                                : "网络已连通，但该服务未提供 /models 接口（404），请手动填写模型名称。",
                            rec);
                    }

                    return new ConnectionTestResult(false, FormatHttpError(response.StatusCode, body, en), []);
                }

                if (provider == SttProvider.Deepgram)
                {
                    var models = AppSettings.GetRecommendedSttModels(SttProvider.Deepgram).ToList();
                    var msg = en
                        ? $"Deepgram connected. Ready with {models[0]} (multichannel + diarization)."
                        : $"Deepgram 连接成功，已就绪（推荐 {models[0]}，支持双声道与说话人分离）。";
                    return new ConnectionTestResult(true, msg, models);
                }

                var parsed = ParseModelListWithRecommendations(body, provider);
                var message = parsed.Count > 0
                    ? (en ? $"Connected. Found {parsed.Count} STT model(s)." : $"连接成功，已获取到 {parsed.Count} 个可用转写模型。")
                    : (en ? "Connected, but no models were returned." : "连接成功，但接口未返回模型列表。");
                return new ConnectionTestResult(true, message, parsed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new ConnectionTestResult(false, en ? "Connection test cancelled." : "测试已取消。", []);
            }
            catch (Exception ex)
            {
                return new ConnectionTestResult(false, en ? $"Connection failed: {ex.Message}" : $"连接失败：{ex.Message}", []);
            }
        }
    }

    public async Task<string> TranscribeSlicesAsync(
        AppSettings settings,
        IReadOnlyList<AudioChunkSlice> slices,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        if (slices.Count == 0)
        {
            throw new OpenAiClientException(settings.IsEnglishUi ? "Audio file is empty." : "音频内容为空。");
        }

        var parts = new List<string>(slices.Count);
        for (var i = 0; i < slices.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (slices.Count > 1)
            {
                onProgress?.Invoke(settings.IsEnglishUi
                    ? $"Transcribing segment {i + 1}/{slices.Count}..."
                    : $"正在转写第 {i + 1}/{slices.Count} 段...");
            }

            var text = await TranscribeSingleSliceAsync(settings, slices[i], cancellationToken);
            if (!string.IsNullOrWhiteSpace(text))
            {
                parts.Add(text.Trim());
            }
        }

        return string.Join("\n\n", parts);
    }

    public async Task<string> TranscribeSingleSliceAsync(
        AppSettings settings,
        AudioChunkSlice slice,
        CancellationToken cancellationToken)
    {
        var en = settings.IsEnglishUi;
        var provider = settings.SttProvider;
        var model = settings.ResolveEffectiveSttModel();
        var baseUrl = settings.ResolveEffectiveSttBaseUrl();

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new OpenAiClientException(en
                ? "Please select or enter an STT model in Settings."
                : "请先在设置中选择或填写语音转写模型。");
        }

        var endpoint = ResolveTranscriptionUrl(provider, baseUrl, en);
        using var client = ProxyHttpClientFactory.Create(settings);
        // 音频批量转写耗时高于普通文本首包，给予更充裕超时（最少 180 秒）
        client.Timeout = TimeSpan.FromSeconds(Math.Max(180, Math.Clamp(settings.TimeoutSeconds, 10, 600)));

        return provider switch
        {
            SttProvider.Deepgram => await TranscribeDeepgramAsync(client, settings, endpoint, model, slice, cancellationToken),
            SttProvider.OpenRouter => await TranscribeOpenRouterAsync(client, settings, endpoint, model, slice, cancellationToken),
            SttProvider.Xai => await TranscribeXaiAsync(client, settings, endpoint, model, slice, cancellationToken),
            SttProvider.Mistral => await TranscribeMistralAsync(client, settings, endpoint, model, slice, cancellationToken),
            _ => await TranscribeOpenAiCompatibleAsync(client, settings, endpoint, model, slice, cancellationToken)
        };
    }

    private static async Task<string> TranscribeDeepgramAsync(
        HttpClient client,
        AppSettings settings,
        string endpoint,
        string model,
        AudioChunkSlice slice,
        CancellationToken ct)
    {
        var en = settings.IsEnglishUi;
        var multiChannel = slice.Channels >= 2;
        var query = new List<string>
        {
            $"model={Uri.EscapeDataString(model)}",
            "smart_format=true",
            "utterances=true",
            "detect_language=true"
        };
        if (settings.SttDiarize)
        {
            query.Add("diarize=true");
        }

        if (multiChannel)
        {
            query.Add("multichannel=true");
        }

        var sep = endpoint.Contains('?') ? "&" : "?";
        var url = endpoint + sep + string.Join("&", query);

        using var content = new ByteArrayContent(slice.Bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(slice.MimeType);
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        ApplyAuthHeaders(req, SttProvider.Deepgram, settings.SttApiKey);

        using var resp = await SendWithDiagnosticsAsync(client, req, settings, en, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new OpenAiClientException(FormatHttpError(resp.StatusCode, body, en));
        }

        return ParseDeepgramTranscript(body, slice.Offset, multiChannel, en);
    }

    private static async Task<string> TranscribeOpenRouterAsync(
        HttpClient client,
        AppSettings settings,
        string endpoint,
        string model,
        AudioChunkSlice slice,
        CancellationToken ct)
    {
        var en = settings.IsEnglishUi;
        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["input_audio"] = new Dictionary<string, string>
            {
                ["data"] = Convert.ToBase64String(slice.Bytes),
                ["format"] = slice.Format
            }
        };

        var json = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        ApplyAuthHeaders(req, SttProvider.OpenRouter, settings.SttApiKey);

        using var resp = await SendWithDiagnosticsAsync(client, req, settings, en, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new OpenAiClientException(FormatHttpError(resp.StatusCode, body, en));
        }

        return ParseGenericTranscriptJson(body, slice.Offset, en);
    }

    private static async Task<string> TranscribeMistralAsync(
        HttpClient client,
        AppSettings settings,
        string endpoint,
        string model,
        AudioChunkSlice slice,
        CancellationToken ct)
    {
        var en = settings.IsEnglishUi;
        var tryDiarize = settings.SttDiarize;

        while (true)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(model), "model");
            if (tryDiarize)
            {
                form.Add(new StringContent("true"), "diarize");
                form.Add(new StringContent("segment"), "timestamp_granularities");
            }

            var fileContent = new ByteArrayContent(slice.Bytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(slice.MimeType);
            form.Add(fileContent, "file", slice.FileName);

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
            ApplyAuthHeaders(req, SttProvider.Mistral, settings.SttApiKey);

            using var resp = await SendWithDiagnosticsAsync(client, req, settings, en, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (tryDiarize && resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    tryDiarize = false;
                    continue;
                }

                throw new OpenAiClientException(FormatHttpError(resp.StatusCode, body, en));
            }

            return ParseGenericTranscriptJson(body, slice.Offset, en);
        }
    }

    private static async Task<string> TranscribeXaiAsync(
        HttpClient client,
        AppSettings settings,
        string endpoint,
        string model,
        AudioChunkSlice slice,
        CancellationToken ct)
    {
        var en = settings.IsEnglishUi;
        var currentEndpoint = endpoint;
        var tryDiarize = settings.SttDiarize;
        var triedFallbackUrl = false;

        while (true)
        {
            // xAI /v1/stt 要求所有表单参数位于 file 字段之前（file 必须放在最后）
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(model), "model");
            if (tryDiarize)
            {
                form.Add(new StringContent("true"), "diarize");
            }

            var fileContent = new ByteArrayContent(slice.Bytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(slice.MimeType);
            form.Add(fileContent, "file", slice.FileName);

            using var req = new HttpRequestMessage(HttpMethod.Post, currentEndpoint) { Content = form };
            ApplyAuthHeaders(req, SttProvider.Xai, settings.SttApiKey);

            using var resp = await SendWithDiagnosticsAsync(client, req, settings, en, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (!triedFallbackUrl &&
                    resp.StatusCode == HttpStatusCode.NotFound &&
                    currentEndpoint.EndsWith("/stt", StringComparison.OrdinalIgnoreCase))
                {
                    triedFallbackUrl = true;
                    currentEndpoint = currentEndpoint[..^"/stt".Length] + "/audio/transcriptions";
                    continue;
                }

                if (tryDiarize && resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    tryDiarize = false;
                    continue;
                }

                throw new OpenAiClientException(FormatHttpError(resp.StatusCode, body, en));
            }

            return ParseGenericTranscriptJson(body, slice.Offset, en);
        }
    }

    private static async Task<string> TranscribeOpenAiCompatibleAsync(
        HttpClient client,
        AppSettings settings,
        string endpoint,
        string model,
        AudioChunkSlice slice,
        CancellationToken ct)
    {
        var en = settings.IsEnglishUi;
        var tryVerbose = true;

        while (true)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(model), "model");
            if (tryVerbose)
            {
                form.Add(new StringContent("verbose_json"), "response_format");
            }

            var fileContent = new ByteArrayContent(slice.Bytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(slice.MimeType);
            form.Add(fileContent, "file", slice.FileName);

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
            ApplyAuthHeaders(req, SttProvider.Custom, settings.SttApiKey);

            using var resp = await SendWithDiagnosticsAsync(client, req, settings, en, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (tryVerbose && resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    tryVerbose = false;
                    continue;
                }

                throw new OpenAiClientException(FormatHttpError(resp.StatusCode, body, en));
            }

            return ParseGenericTranscriptJson(body, slice.Offset, en);
        }
    }

    public static string ParseDeepgramTranscript(string json, TimeSpan offset, bool multiChannel, bool isEnglish)
    {
        var root = ParseJsonOrThrow(json, isEnglish);
        var results = root?["results"];
        if (results is null)
        {
            return ParseGenericTranscriptJson(json, offset, isEnglish);
        }

        if (results["utterances"] is JsonArray utterances && utterances.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var u in utterances)
            {
                var transcript = u?["transcript"]?.GetValue<string>()?.Trim();
                if (string.IsNullOrWhiteSpace(transcript))
                {
                    continue;
                }

                var startSec = TryReadDouble(u?["start"]) ?? 0;
                var ts = FormatTimestamp(offset + TimeSpan.FromSeconds(startSec));
                var channel = TryReadInt(u?["channel"]);
                var speaker = TryReadInt(u?["speaker"]);

                string label;
                if (multiChannel && channel == 0)
                {
                    label = isEnglish ? "Me" : "我";
                }
                else if (multiChannel && channel is >= 1)
                {
                    label = speaker.HasValue
                        ? (isEnglish ? $"Remote {speaker.Value + 1}" : $"对方 {speaker.Value + 1}")
                        : (isEnglish ? "Remote" : "对方");
                }
                else if (speaker.HasValue)
                {
                    label = isEnglish ? $"Speaker {speaker.Value + 1}" : $"说话人 {speaker.Value + 1}";
                }
                else
                {
                    label = string.Empty;
                }

                if (sb.Length > 0) sb.AppendLine();
                sb.Append(string.IsNullOrEmpty(label)
                    ? $"[{ts}] {transcript}"
                    : $"[{ts}] {label}: {transcript}");
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        if (results["channels"] is JsonArray channels && channels.Count > 0)
        {
            var channelTexts = new List<string>();
            for (var c = 0; c < channels.Count; c++)
            {
                var alt = channels[c]?["alternatives"]?[0];
                var t = alt?["transcript"]?.GetValue<string>()?.Trim();
                if (!string.IsNullOrWhiteSpace(t))
                {
                    if (multiChannel && channels.Count >= 2)
                    {
                        var prefix = c == 0
                            ? (isEnglish ? "[Me] " : "[我] ")
                            : (isEnglish ? "[Remote] " : "[对方] ");
                        channelTexts.Add(prefix + t);
                    }
                    else
                    {
                        channelTexts.Add(t);
                    }
                }
            }

            if (channelTexts.Count > 0)
            {
                return string.Join("\n\n", channelTexts);
            }
        }

        return string.Empty;
    }

    public static string ParseGenericTranscriptJson(string json, TimeSpan offset, bool isEnglish)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        // 部分兼容服务在非 JSON 模式下直接返回纯文本
        var trimmed = json.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return trimmed;
        }

        var root = ParseJsonOrThrow(trimmed, isEnglish);

        // 1. 优先解析 segments / utterances（支持时间戳与 speaker_id / speaker）
        var segments = root?["segments"] as JsonArray ?? root?["utterances"] as JsonArray;
        if (segments is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var seg in segments)
            {
                var text = (seg?["text"]?.GetValue<string>() ?? seg?["transcript"]?.GetValue<string>())?.Trim();
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                var startSec = TryReadDouble(seg?["start"]);
                var speaker = ReadSpeakerLabel(seg?["speaker_id"] ?? seg?["speaker"], isEnglish);

                if (sb.Length > 0) sb.AppendLine();
                if (startSec.HasValue)
                {
                    var ts = FormatTimestamp(offset + TimeSpan.FromSeconds(startSec.Value));
                    sb.Append(string.IsNullOrEmpty(speaker)
                        ? $"[{ts}] {text}"
                        : $"[{ts}] {speaker}: {text}");
                }
                else
                {
                    sb.Append(string.IsNullOrEmpty(speaker) ? text : $"{speaker}: {text}");
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        // 2. 标准 text / transcript 字段
        var directText = root?["text"]?.GetValue<string>()
                         ?? root?["transcript"]?.GetValue<string>()
                         ?? root?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
        return directText?.Trim() ?? string.Empty;
    }

    private static string ReadSpeakerLabel(JsonNode? node, bool isEnglish)
    {
        if (node is null) return string.Empty;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var idx))
            {
                return isEnglish ? $"Speaker {idx + 1}" : $"说话人 {idx + 1}";
            }

            if (v.TryGetValue<string>(out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                var s = raw.Trim();
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdx))
                {
                    return isEnglish ? $"Speaker {parsedIdx + 1}" : $"说话人 {parsedIdx + 1}";
                }

                return s;
            }
        }

        return string.Empty;
    }

    private static string FormatTimestamp(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private static double? TryReadDouble(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var s) &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static int? TryReadInt(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var s) &&
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static JsonNode? ParseJsonOrThrow(string json, bool isEnglish)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (Exception ex)
        {
            throw new OpenAiClientException(
                isEnglish ? $"Invalid JSON returned by STT service: {ex.Message}" : $"语音转写服务返回的 JSON 格式无效：{ex.Message}",
                ex);
        }
    }

    private static List<string> ParseModelListWithRecommendations(string json, SttProvider provider)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in AppSettings.GetRecommendedSttModels(provider))
        {
            if (seen.Add(rec)) merged.Add(rec);
        }

        try
        {
            var root = JsonNode.Parse(json);
            var arr = root?["data"] as JsonArray ?? root?["models"] as JsonArray ?? root as JsonArray;
            if (arr is not null)
            {
                var audioFirst = new List<string>();
                var others = new List<string>();
                foreach (var item in arr)
                {
                    var id = item?["id"]?.GetValue<string>() ?? item?["name"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var trimmed = id.Trim();
                    if (IsLikelyAudioSttModel(trimmed))
                    {
                        audioFirst.Add(trimmed);
                    }
                    else
                    {
                        others.Add(trimmed);
                    }
                }

                audioFirst.Sort(StringComparer.OrdinalIgnoreCase);
                others.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (var m in audioFirst)
                {
                    if (seen.Add(m)) merged.Add(m);
                }

                // OpenRouter /models 包含大量纯文本模型，但 /audio/transcriptions/models 已是纯 STT 模型
                foreach (var m in others)
                {
                    if (seen.Add(m)) merged.Add(m);
                }
            }
        }
        catch
        {
        }

        return merged;
    }

    private static bool IsLikelyAudioSttModel(string id)
    {
        return id.Contains("transcribe", StringComparison.OrdinalIgnoreCase) ||
               id.Contains("whisper", StringComparison.OrdinalIgnoreCase) ||
               id.Contains("voxtral", StringComparison.OrdinalIgnoreCase) ||
               id.Contains("stt", StringComparison.OrdinalIgnoreCase) ||
               id.Contains("nova", StringComparison.OrdinalIgnoreCase) ||
               id.Contains("chirp", StringComparison.OrdinalIgnoreCase) ||
               id.Contains("audio", StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyAuthHeaders(HttpRequestMessage request, SttProvider provider, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            var scheme = provider == SttProvider.Deepgram ? "Token" : "Bearer";
            request.Headers.Authorization = new AuthenticationHeaderValue(scheme, apiKey.Trim());
        }

        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("TrayText/1.0");

        var host = request.RequestUri?.Host ?? string.Empty;
        if (provider == SttProvider.OpenRouter || host.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://github.com/wwyywzh/TrayText");
            request.Headers.TryAddWithoutValidation("X-Title", "TrayText");
        }
    }

    private static async Task<HttpResponseMessage> SendWithDiagnosticsAsync(
        HttpClient client,
        HttpRequestMessage request,
        AppSettings settings,
        bool isEnglish,
        CancellationToken ct)
    {
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new OpenAiClientException(
                isEnglish ? "STT request timed out. Please check your network or try a shorter segment." : "语音转写请求超时，请检查网络或代理设置。",
                ex);
        }
        catch (HttpRequestException ex)
        {
            throw new OpenAiClientException(
                isEnglish ? $"STT network error: {ex.Message}" : $"语音转写网络连接失败：{ex.Message}",
                ex);
        }
    }

    private static string FormatHttpError(HttpStatusCode statusCode, string body, bool isEnglish)
    {
        string? detail = null;
        try
        {
            var root = JsonNode.Parse(body);
            var err = root?["error"] ?? root?["err_msg"] ?? root?["message"] ?? root?["detail"];
            if (err is JsonValue val && val.TryGetValue<string>(out var s))
            {
                detail = s;
            }
            else if (err is not null)
            {
                detail = err["message"]?.GetValue<string>() ?? err.ToJsonString();
            }
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                detail = body.Length > 240 ? body[..240] + "..." : body;
            }
        }

        var prefix = isEnglish
            ? statusCode switch
            {
                HttpStatusCode.Unauthorized => "STT authentication failed (401). Please check your STT API Key.",
                HttpStatusCode.Forbidden => "STT access denied (403).",
                HttpStatusCode.NotFound => "STT endpoint or model not found (404). Please check Base URL and model.",
                HttpStatusCode.RequestEntityTooLarge => "Audio file is too large for the STT server (413).",
                HttpStatusCode.TooManyRequests => "STT rate limit or quota exceeded (429).",
                _ => $"STT server returned HTTP {(int)statusCode} ({statusCode})."
            }
            : statusCode switch
            {
                HttpStatusCode.Unauthorized => "语音转写鉴权失败（401），请检查 STT API Key 是否正确。",
                HttpStatusCode.Forbidden => "语音转写拒绝访问（403）。",
                HttpStatusCode.NotFound => "语音转写接口或模型不存在（404），请检查 Base URL 与模型名称。",
                HttpStatusCode.RequestEntityTooLarge => "音频体积超出转写服务单次上限（413）。",
                HttpStatusCode.TooManyRequests => "语音转写请求频率超限或额度不足（429）。",
                _ => $"语音转写服务返回 HTTP {(int)statusCode} ({statusCode})。"
            };

        return string.IsNullOrWhiteSpace(detail)
            ? prefix
            : (isEnglish ? $"{prefix}\nDetails: {detail}" : $"{prefix}\n详情：{detail}");
    }
}
