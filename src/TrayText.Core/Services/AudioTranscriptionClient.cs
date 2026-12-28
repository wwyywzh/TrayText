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
/// - Magpie (/audio/transcriptions multipart，兼容 Voxtral diarize + segment 时间戳，/models?kind=transcription 模型发现)
/// - HexLocal（调用本机 Hex CLI `hex transcribe --json`，完全离线免费）
/// - 自定义 OpenAI 兼容 /audio/transcriptions 接口
/// </summary>
public sealed class AudioTranscriptionClient
{
    public const long DefaultMaxMultipartChunkBytes = 18L * 1024 * 1024;
    public const long OpenRouterMaxChunkBytes = 10L * 1024 * 1024;

    private readonly HexCliTranscriptionService _hexCliService;

    public AudioTranscriptionClient(HexCliTranscriptionService? hexCliService = null)
    {
        _hexCliService = hexCliService ?? new HexCliTranscriptionService();
    }

    public static long GetRecommendedMaxSliceBytes(SttProvider provider) => provider switch
    {
        SttProvider.Deepgram => 80L * 1024 * 1024,
        SttProvider.OpenRouter => OpenRouterMaxChunkBytes,
        _ => DefaultMaxMultipartChunkBytes
    };

    /// <summary>
    /// Magpie 的 WorkBuddy 上游只接受 WAV（M4A/MP3 会返回 502 ASR recognition failed），
    /// 且其表单解析器要求 multipart 参数带引号。命中时转写前需强制转为 WAV 切片。
    /// </summary>
    public static bool RequiresWavUpload(SttProvider provider, string? model)
    {
        return provider == SttProvider.Magpie &&
               !string.IsNullOrWhiteSpace(model) &&
               model.Contains("workbuddy", StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveTranscriptionUrl(SttProvider provider, string? baseUrl, bool isEnglish = false)
    {
        if (provider == SttProvider.HexLocal)
        {
            return HexCliTranscriptionService.ResolveHexExecutableOrThrow(baseUrl, isEnglish);
        }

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
        if (provider == SttProvider.HexLocal)
        {
            return HexCliTranscriptionService.ResolveHexExecutableOrThrow(baseUrl, isEnglish);
        }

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

        if (provider == SttProvider.Magpie)
        {
            if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
            {
                builder.Path = path[..^"/audio/transcriptions".Length] + "/models";
            }
            else
            {
                builder.Path = path + "/models";
            }

            // 保留 Base URL 中已有的查询参数，仅追加 kind=transcription
            var existingQuery = builder.Query.TrimStart('?');
            if (!existingQuery.Contains("kind=", StringComparison.OrdinalIgnoreCase))
            {
                builder.Query = string.IsNullOrEmpty(existingQuery)
                    ? "kind=transcription"
                    : existingQuery + "&kind=transcription";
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

        if (provider == SttProvider.HexLocal)
        {
            return await _hexCliService.TestAndListInstalledModelsAsync(
                settings.SttBaseUrl,
                en,
                cancellationToken);
        }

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

                if (LooksLikeHtmlResponse(response, body))
                {
                    return new ConnectionTestResult(
                        false,
                        en
                            ? "The STT endpoint returned an HTML page instead of JSON (check your Base URL, proxy, or SSO login)."
                            : "语音转写接口返回了 HTML 页面而非 JSON（请检查 Base URL、代理配置或网关登录拦截）。",
                        []);
                }

                JsonNode? root;
                try
                {
                    root = JsonNode.Parse(body);
                }
                catch
                {
                    return new ConnectionTestResult(
                        false,
                        en
                            ? "The STT endpoint returned invalid JSON. Please verify the Base URL."
                            : "语音转写接口返回的内容不是有效 JSON，请检查 Base URL 是否正确。",
                        []);
                }

                var embeddedError = TryExtractEmbeddedError(root);
                if (!string.IsNullOrWhiteSpace(embeddedError))
                {
                    return new ConnectionTestResult(false, embeddedError, []);
                }

                if (provider == SttProvider.Deepgram)
                {
                    if (root is not JsonObject || root["projects"] is null)
                    {
                        return new ConnectionTestResult(
                            false,
                            en
                                ? "Unexpected response from Deepgram /v1/projects. Please verify the Base URL and API Key."
                                : "Deepgram /v1/projects 返回格式异常，请核对 Base URL 与 API Key。",
                            []);
                    }

                    var models = AppSettings.GetRecommendedSttModels(SttProvider.Deepgram).ToList();
                    var msg = en
                        ? $"Deepgram connected. Ready with {models[0]} (multichannel + diarization)."
                        : $"Deepgram 连接成功，已就绪（推荐 {models[0]}，支持双声道与说话人分离）。";
                    return new ConnectionTestResult(true, msg, models);
                }

                if (!TryParseModelListWithRecommendations(root, provider, out var parsed))
                {
                    return new ConnectionTestResult(
                        false,
                        en
                            ? "Unexpected JSON response from STT /models endpoint (missing 'data' or 'models' array). Please verify the Base URL."
                            : "语音转写 /models 接口返回的 JSON 格式不兼容（缺少 data 或 models 数组），请核对 Base URL。",
                        []);
                }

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

    public sealed record TranscriptUtterance(
        TimeSpan Start,
        TimeSpan End,
        AudioChannelRole ChannelRole,
        string SpeakerLabel,
        string Text,
        bool HasTimestamp = true);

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

        // 仅 HTTP 服务商需要创建 HttpClient（共享 TLS/HTTP2 连接池），本地 Hex CLI 不走网络与代理
        using var client = settings.SttProvider == SttProvider.HexLocal
            ? null
            : CreateTranscriptionHttpClient(settings);

        var allUtterances = new List<TranscriptUtterance>();
        var hasSplitRoles = slices.Any(s => s.ChannelRole != AudioChannelRole.Mixed);
        for (var i = 0; i < slices.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = slices[i];
            if (slices.Count > 1 || hasSplitRoles)
            {
                var progressMsg = slice.ChannelRole switch
                {
                    AudioChannelRole.LocalMic => settings.IsEnglishUi
                        ? $"Transcribing [Me] track ({i + 1}/{slices.Count})..."
                        : $"正在转写「我」音轨（第 {i + 1}/{slices.Count} 段）...",
                    AudioChannelRole.RemoteSpeaker => settings.IsEnglishUi
                        ? $"Transcribing [Remote] track ({i + 1}/{slices.Count})..."
                        : $"正在转写「对方」音轨（第 {i + 1}/{slices.Count} 段）...",
                    _ => settings.IsEnglishUi
                        ? $"Transcribing segment {i + 1}/{slices.Count}..."
                        : $"正在转写第 {i + 1}/{slices.Count} 段..."
                };
                onProgress?.Invoke(progressMsg);
            }

            var sliceUtterances = await TranscribeSingleSliceUtterancesWithClientAsync(client, settings, slice, cancellationToken);
            if (sliceUtterances.Count > 0)
            {
                allUtterances.AddRange(sliceUtterances);
            }
        }

        if (allUtterances.Count == 0)
        {
            return string.Empty;
        }

        var hasDualChannelRoles = allUtterances.Any(u => u.ChannelRole != AudioChannelRole.Mixed);
        if (hasDualChannelRoles)
        {
            allUtterances = allUtterances
                .OrderBy(u => u.Start)
                .ThenBy(u => u.ChannelRole == AudioChannelRole.LocalMic ? 0 : 1)
                .ToList();

            if (settings.SttSuppressBleed)
            {
                allUtterances = SuppressCrossChannelBleed(allUtterances);
            }
        }

        return FormatUtterances(allUtterances);
    }

    public async Task<string> TranscribeSingleSliceAsync(
        AppSettings settings,
        AudioChunkSlice slice,
        CancellationToken cancellationToken)
    {
        using var client = settings.SttProvider == SttProvider.HexLocal
            ? null
            : CreateTranscriptionHttpClient(settings);
        var utterances = await TranscribeSingleSliceUtterancesWithClientAsync(client, settings, slice, cancellationToken);
        if (settings.SttSuppressBleed && utterances.Any(u => u.ChannelRole != AudioChannelRole.Mixed))
        {
            utterances = SuppressCrossChannelBleed(utterances);
        }

        return FormatUtterances(utterances);
    }

    private static HttpClient CreateTranscriptionHttpClient(AppSettings settings)
    {
        var client = ProxyHttpClientFactory.Create(settings);
        // 音频批量转写耗时高于普通文本首包，给予更充裕超时（最少 180 秒）
        client.Timeout = TimeSpan.FromSeconds(Math.Max(180, Math.Clamp(settings.TimeoutSeconds, 10, 600)));
        return client;
    }

    private async Task<List<TranscriptUtterance>> TranscribeSingleSliceUtterancesWithClientAsync(
        HttpClient? client,
        AppSettings settings,
        AudioChunkSlice slice,
        CancellationToken cancellationToken)
    {
        var en = settings.IsEnglishUi;
        var provider = settings.SttProvider;
        var model = settings.ResolveEffectiveSttModel();

        if (provider == SttProvider.HexLocal)
        {
            var timeout = TimeSpan.FromSeconds(Math.Max(180, Math.Clamp(settings.TimeoutSeconds, 10, 600)));
            var text = await _hexCliService.TranscribeSliceAsync(
                settings.SttBaseUrl,
                model,
                slice,
                timeout,
                en,
                cancellationToken);
            if (string.IsNullOrWhiteSpace(text))
            {
                return [];
            }

            var hasTimestamp = slice.Duration.HasValue;
            var end = slice.Duration.HasValue
                ? slice.Offset + slice.Duration.Value
                : slice.Offset + TimeSpan.FromSeconds(1.5);
            return
            [
                new TranscriptUtterance(
                    Start: slice.Offset,
                    End: end,
                    ChannelRole: slice.ChannelRole,
                    SpeakerLabel: GetDefaultRoleLabel(slice.ChannelRole, en),
                    Text: text,
                    HasTimestamp: hasTimestamp)
            ];
        }

        var baseUrl = settings.ResolveEffectiveSttBaseUrl();

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new OpenAiClientException(en
                ? "Please select or enter an STT model in Settings."
                : "请先在设置中选择或填写语音转写模型。");
        }

        var endpoint = ResolveTranscriptionUrl(provider, baseUrl, en);

        return provider switch
        {
            SttProvider.Deepgram => await TranscribeDeepgramAsync(client!, settings, endpoint, model, slice, cancellationToken),
            SttProvider.OpenRouter => await TranscribeOpenRouterAsync(client!, settings, endpoint, model, slice, cancellationToken),
            SttProvider.Xai => await TranscribeXaiAsync(client!, settings, endpoint, model, slice, cancellationToken),
            SttProvider.Mistral or SttProvider.Magpie => await TranscribeMistralAsync(client!, settings, endpoint, model, slice, cancellationToken),
            _ => await TranscribeOpenAiCompatibleAsync(client!, settings, endpoint, model, slice, cancellationToken)
        };
    }

    private static async Task<List<TranscriptUtterance>> TranscribeDeepgramAsync(
        HttpClient client,
        AppSettings settings,
        string endpoint,
        string model,
        AudioChunkSlice slice,
        CancellationToken ct)
    {
        var en = settings.IsEnglishUi;
        var multiChannel = slice.UseMultiChannel ?? (slice.Channels == 2);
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

        if (LooksLikeHtmlResponse(resp, body))
        {
            throw new OpenAiClientException(en
                ? "Deepgram endpoint returned an HTML page instead of JSON."
                : "Deepgram 接口返回了 HTML 页面而非 JSON，请检查网络或代理设置。");
        }

        return ParseDeepgramUtterances(body, slice.Offset, multiChannel, en);
    }

    private static async Task<List<TranscriptUtterance>> TranscribeOpenRouterAsync(
        HttpClient client,
        AppSettings settings,
        string endpoint,
        string model,
        AudioChunkSlice slice,
        CancellationToken ct)
    {
        var en = settings.IsEnglishUi;

        // 使用 Utf8JsonWriter 直接将 Base64 写入单块内存流，避免大字符串与二次 UTF-8 拷贝造成 LOH 内存峰值
        var estimatedBytes = (slice.Bytes.Length * 4 / 3) + 256;
        using var payloadStream = new MemoryStream(estimatedBytes);
        using (var writer = new Utf8JsonWriter(payloadStream))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model);
            writer.WritePropertyName("input_audio");
            writer.WriteStartObject();
            writer.WriteBase64String("data", slice.Bytes);
            writer.WriteString("format", slice.Format);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        payloadStream.Position = 0;
        using var streamContent = new StreamContent(payloadStream);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = streamContent
        };
        ApplyAuthHeaders(req, SttProvider.OpenRouter, settings.SttApiKey);

        using var resp = await SendWithDiagnosticsAsync(client, req, settings, en, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new OpenAiClientException(FormatHttpError(resp.StatusCode, body, en));
        }

        if (LooksLikeHtmlResponse(resp, body))
        {
            throw new OpenAiClientException(en
                ? "OpenRouter endpoint returned an HTML page instead of JSON."
                : "OpenRouter 接口返回了 HTML 页面而非 JSON，请检查网络或代理设置。");
        }

        return ParseGenericUtterances(body, slice.Offset, en, slice.ChannelRole);
    }

    private static void AddMultipartField(MultipartFormDataContent form, string name, string value)
    {
        var content = new StringContent(value);
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = QuoteContentDispositionValue(name)
        };
        form.Add(content);
    }

    private static void AddMultipartFile(
        MultipartFormDataContent form,
        string name,
        byte[] bytes,
        string fileName,
        string mimeType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = QuoteContentDispositionValue(name),
            FileName = QuoteContentDispositionValue(SanitizeAsciiFileName(fileName))
        };
        form.Add(content);
    }

    private static string SanitizeAsciiFileName(string? fileName)
    {
        var leaf = Path.GetFileName((fileName ?? string.Empty).Trim());
        if (string.IsNullOrEmpty(leaf))
        {
            return "audio.wav";
        }

        var chars = leaf.Select(ch => ch is >= ' ' and <= '~' && ch != '"' && ch != '\\' ? ch : '_').ToArray();
        var sanitized = new string(chars).Trim();
        return sanitized.Length == 0 || sanitized.Trim('_', '.').Length == 0 ? "audio.wav" : sanitized;
    }

    private static string QuoteContentDispositionValue(string? value)
    {
        var sanitized = (value ?? string.Empty)
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty)
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"");
        return $"\"{sanitized}\"";
    }

    private static async Task<List<TranscriptUtterance>> TranscribeMistralAsync(
        HttpClient client,
        AppSettings settings,
        string endpoint,
        string model,
        AudioChunkSlice slice,
        CancellationToken ct)
    {
        var en = settings.IsEnglishUi;
        // 本地分轨模式下，左声道（我）只需 segment 时间戳用于合并，不需要再做声纹拆分；右声道（对方）开启 diarize 区分多名远端发言人
        var tryDiarize = settings.SttDiarize && slice.ChannelRole != AudioChannelRole.LocalMic;
        var tryTimestamps = settings.SttDiarize || slice.ChannelRole != AudioChannelRole.Mixed;

        while (true)
        {
            using var form = new MultipartFormDataContent();
            AddMultipartField(form, "model", model);
            if (tryDiarize)
            {
                AddMultipartField(form, "diarize", "true");
            }
            if (tryTimestamps)
            {
                AddMultipartField(form, "timestamp_granularities", "segment");
            }

            AddMultipartFile(form, "file", slice.Bytes, slice.FileName, slice.MimeType);

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
            ApplyAuthHeaders(req, SttProvider.Mistral, settings.SttApiKey);

            using var resp = await SendWithDiagnosticsAsync(client, req, settings, en, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    if (tryDiarize && IsUnsupportedSttParamError(body, "diarize"))
                    {
                        tryDiarize = false;
                        continue;
                    }

                    if (tryTimestamps && IsUnsupportedSttParamError(body, "timestamp_granularities", "timestamp"))
                    {
                        tryTimestamps = false;
                        continue;
                    }
                }

                throw new OpenAiClientException(FormatHttpError(resp.StatusCode, body, en));
            }

            return ParseGenericUtterances(body, slice.Offset, en, slice.ChannelRole);
        }
    }

    private static async Task<List<TranscriptUtterance>> TranscribeXaiAsync(
        HttpClient client,
        AppSettings settings,
        string endpoint,
        string model,
        AudioChunkSlice slice,
        CancellationToken ct)
    {
        var en = settings.IsEnglishUi;
        var currentEndpoint = endpoint;
        var tryDiarize = settings.SttDiarize && slice.ChannelRole != AudioChannelRole.LocalMic;
        var triedFallbackUrl = false;

        while (true)
        {
            // xAI /v1/stt 要求所有表单参数位于 file 字段之前（file 必须放在最后）
            using var form = new MultipartFormDataContent();
            AddMultipartField(form, "model", model);
            if (tryDiarize)
            {
                AddMultipartField(form, "diarize", "true");
            }

            AddMultipartFile(form, "file", slice.Bytes, slice.FileName, slice.MimeType);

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

                if (tryDiarize &&
                    resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity &&
                    IsUnsupportedSttParamError(body, "diarize"))
                {
                    tryDiarize = false;
                    continue;
                }

                throw new OpenAiClientException(FormatHttpError(resp.StatusCode, body, en));
            }

            return ParseGenericUtterances(body, slice.Offset, en, slice.ChannelRole);
        }
    }

    private static async Task<List<TranscriptUtterance>> TranscribeOpenAiCompatibleAsync(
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
            AddMultipartField(form, "model", model);
            if (tryVerbose)
            {
                AddMultipartField(form, "response_format", "verbose_json");
            }

            AddMultipartFile(form, "file", slice.Bytes, slice.FileName, slice.MimeType);

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
            ApplyAuthHeaders(req, SttProvider.Custom, settings.SttApiKey);

            using var resp = await SendWithDiagnosticsAsync(client, req, settings, en, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (tryVerbose &&
                    resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity &&
                    IsUnsupportedSttParamError(body, "response_format", "verbose_json"))
                {
                    tryVerbose = false;
                    continue;
                }

                throw new OpenAiClientException(FormatHttpError(resp.StatusCode, body, en));
            }

            return ParseGenericUtterances(body, slice.Offset, en, slice.ChannelRole);
        }
    }

    private static bool IsUnsupportedSttParamError(string responseBody, params string[] paramNames)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        var mentionsParam = false;
        foreach (var p in paramNames)
        {
            if (responseBody.Contains(p, StringComparison.OrdinalIgnoreCase))
            {
                mentionsParam = true;
                break;
            }
        }

        if (!mentionsParam)
        {
            return false;
        }

        return responseBody.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("does not support", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("doesn't support", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("unrecognized", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("extra", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("not permitted", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("not allowed", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("cannot be used", StringComparison.OrdinalIgnoreCase) ||
               responseBody.Contains("unexpected", StringComparison.OrdinalIgnoreCase);
    }

    public static string ParseDeepgramTranscript(string json, TimeSpan offset, bool multiChannel, bool isEnglish)
    {
        var utterances = ParseDeepgramUtterances(json, offset, multiChannel, isEnglish);
        return FormatUtterances(utterances);
    }

    public static List<TranscriptUtterance> ParseDeepgramUtterances(string json, TimeSpan offset, bool multiChannel, bool isEnglish)
    {
        var root = ParseJsonOrThrow(json, isEnglish);
        var embeddedError = TryExtractEmbeddedError(root);
        if (!string.IsNullOrWhiteSpace(embeddedError))
        {
            throw new OpenAiClientException(embeddedError);
        }

        var results = root?["results"];
        if (results is null)
        {
            return ParseGenericUtterances(json, offset, isEnglish, AudioChannelRole.Mixed);
        }

        var list = new List<TranscriptUtterance>();
        if (results["utterances"] is JsonArray utterances && utterances.Count > 0)
        {
            foreach (var u in utterances)
            {
                var transcript = u?["transcript"]?.GetValue<string>()?.Trim();
                if (string.IsNullOrWhiteSpace(transcript))
                {
                    continue;
                }

                var startSec = TryReadDouble(u?["start"]) ?? 0;
                var endSec = TryReadDouble(u?["end"]) ?? (startSec + 1.5);
                if (endSec < startSec) endSec = startSec + 0.5;
                var channel = TryReadInt(u?["channel"]);
                var speaker = TryReadInt(u?["speaker"]);

                var role = AudioChannelRole.Mixed;
                string label;
                if (multiChannel && channel == 0)
                {
                    role = AudioChannelRole.LocalMic;
                    label = isEnglish ? "Me" : "我";
                }
                else if (multiChannel && channel is >= 1)
                {
                    role = AudioChannelRole.RemoteSpeaker;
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

                list.Add(new TranscriptUtterance(
                    Start: offset + TimeSpan.FromSeconds(startSec),
                    End: offset + TimeSpan.FromSeconds(endSec),
                    ChannelRole: role,
                    SpeakerLabel: label,
                    Text: transcript,
                    HasTimestamp: true));
            }

            if (list.Count > 0)
            {
                return list;
            }
        }

        if (results["channels"] is JsonArray channels && channels.Count > 0)
        {
            for (var c = 0; c < channels.Count; c++)
            {
                var alt = channels[c]?["alternatives"]?[0];
                var t = alt?["transcript"]?.GetValue<string>()?.Trim();
                if (!string.IsNullOrWhiteSpace(t))
                {
                    if (multiChannel && channels.Count >= 2)
                    {
                        var role = c == 0 ? AudioChannelRole.LocalMic : AudioChannelRole.RemoteSpeaker;
                        var label = c == 0
                            ? (isEnglish ? "Me" : "我")
                            : (isEnglish ? "Remote" : "对方");
                        list.Add(new TranscriptUtterance(
                            Start: offset,
                            End: offset + TimeSpan.FromSeconds(1),
                            ChannelRole: role,
                            SpeakerLabel: label,
                            Text: t,
                            HasTimestamp: false));
                    }
                    else
                    {
                        list.Add(new TranscriptUtterance(
                            Start: offset,
                            End: offset + TimeSpan.FromSeconds(1),
                            ChannelRole: AudioChannelRole.Mixed,
                            SpeakerLabel: string.Empty,
                            Text: t,
                            HasTimestamp: false));
                    }
                }
            }
        }

        return list;
    }

    public static string ParseGenericTranscriptJson(
        string json,
        TimeSpan offset,
        bool isEnglish,
        AudioChannelRole channelRole = AudioChannelRole.Mixed)
    {
        var utterances = ParseGenericUtterances(json, offset, isEnglish, channelRole);
        return FormatUtterances(utterances);
    }

    public static List<TranscriptUtterance> ParseGenericUtterances(
        string json,
        TimeSpan offset,
        bool isEnglish,
        AudioChannelRole channelRole = AudioChannelRole.Mixed)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        var trimmed = json.Trim();
        if (LooksLikeHtmlBody(trimmed))
        {
            throw new OpenAiClientException(isEnglish
                ? "STT endpoint returned an HTML page instead of a transcript (check your Base URL, proxy, or SSO login)."
                : "语音转写接口返回了 HTML 页面而非转写结果（请检查 Base URL、代理配置或网关登录拦截）。");
        }

        var defaultRoleLabel = GetDefaultRoleLabel(channelRole, isEnglish);

        // 部分兼容服务在非 JSON 模式下直接返回纯文本
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return
            [
                new TranscriptUtterance(
                    Start: offset,
                    End: offset + TimeSpan.FromSeconds(1),
                    ChannelRole: channelRole,
                    SpeakerLabel: defaultRoleLabel,
                    Text: trimmed,
                    HasTimestamp: false)
            ];
        }

        var root = ParseJsonOrThrow(trimmed, isEnglish);
        var embeddedError = TryExtractEmbeddedError(root);
        if (!string.IsNullOrWhiteSpace(embeddedError))
        {
            throw new OpenAiClientException(embeddedError);
        }

        // 1. 优先解析 segments / utterances（支持时间戳与 speaker_id / speaker）
        var segments = root?["segments"] as JsonArray ?? root?["utterances"] as JsonArray;
        if (segments is { Count: > 0 })
        {
            var list = new List<TranscriptUtterance>(segments.Count);
            var remoteSpeakerOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var seg in segments)
            {
                var text = (seg?["text"]?.GetValue<string>() ?? seg?["transcript"]?.GetValue<string>())?.Trim();
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                var startSec = TryReadDouble(seg?["start"]);
                var endSec = TryReadDouble(seg?["end"]);
                var rawSpeakerNode = seg?["speaker_id"] ?? seg?["speaker"];
                var label = ResolveChannelAwareSpeakerLabel(rawSpeakerNode, channelRole, isEnglish, remoteSpeakerOrder);

                var startTs = startSec.HasValue ? offset + TimeSpan.FromSeconds(startSec.Value) : offset;
                var endTs = endSec.HasValue && (!startSec.HasValue || endSec.Value >= startSec.Value)
                    ? offset + TimeSpan.FromSeconds(endSec.Value)
                    : startTs + TimeSpan.FromSeconds(1.5);

                list.Add(new TranscriptUtterance(
                    Start: startTs,
                    End: endTs,
                    ChannelRole: channelRole,
                    SpeakerLabel: label,
                    Text: text,
                    HasTimestamp: startSec.HasValue));
            }

            if (list.Count > 0)
            {
                return list;
            }
        }

        // 2. 标准 text / transcript 字段
        var directText = (root?["text"]?.GetValue<string>()
                          ?? root?["transcript"]?.GetValue<string>()
                          ?? root?["choices"]?[0]?["message"]?["content"]?.GetValue<string>())?.Trim();
        if (string.IsNullOrWhiteSpace(directText))
        {
            return [];
        }

        return
        [
            new TranscriptUtterance(
                Start: offset,
                End: offset + TimeSpan.FromSeconds(1),
                ChannelRole: channelRole,
                SpeakerLabel: defaultRoleLabel,
                Text: directText,
                HasTimestamp: false)
        ];
    }

    private static string GetDefaultRoleLabel(AudioChannelRole role, bool isEnglish) => role switch
    {
        AudioChannelRole.LocalMic => isEnglish ? "Me" : "我",
        AudioChannelRole.RemoteSpeaker => isEnglish ? "Remote" : "对方",
        _ => string.Empty
    };

    private static string ResolveChannelAwareSpeakerLabel(
        JsonNode? speakerNode,
        AudioChannelRole role,
        bool isEnglish,
        Dictionary<string, int> remoteSpeakerOrder)
    {
        if (role == AudioChannelRole.LocalMic)
        {
            return isEnglish ? "Me" : "我";
        }

        if (role == AudioChannelRole.RemoteSpeaker)
        {
            var rawKey = ExtractRawSpeakerKey(speakerNode);
            if (string.IsNullOrEmpty(rawKey))
            {
                return isEnglish ? "Remote" : "对方";
            }

            if (!remoteSpeakerOrder.TryGetValue(rawKey, out var ordinal))
            {
                ordinal = remoteSpeakerOrder.Count + 1;
                remoteSpeakerOrder[rawKey] = ordinal;
            }

            return isEnglish ? $"Remote {ordinal}" : $"对方 {ordinal}";
        }

        return ReadSpeakerLabel(speakerNode, isEnglish);
    }

    private static string ExtractRawSpeakerKey(JsonNode? node)
    {
        if (node is not JsonValue v) return string.Empty;
        if (v.TryGetValue<int>(out var idx)) return idx.ToString(CultureInfo.InvariantCulture);
        if (v.TryGetValue<string>(out var raw) && !string.IsNullOrWhiteSpace(raw)) return raw.Trim();
        return string.Empty;
    }

    public static string FormatUtterances(IReadOnlyList<TranscriptUtterance> utterances)
    {
        if (utterances.Count == 0)
        {
            return string.Empty;
        }

        var allUntimestamped = utterances.All(u => !u.HasTimestamp);
        var separator = allUntimestamped ? "\n\n" : Environment.NewLine;
        var sb = new StringBuilder();
        foreach (var u in utterances)
        {
            if (string.IsNullOrWhiteSpace(u.Text)) continue;
            if (sb.Length > 0) sb.Append(separator);
            if (u.HasTimestamp)
            {
                var ts = FormatTimestamp(u.Start);
                sb.Append(string.IsNullOrEmpty(u.SpeakerLabel)
                    ? $"[{ts}] {u.Text}"
                    : $"[{ts}] {u.SpeakerLabel}: {u.Text}");
            }
            else
            {
                sb.Append(string.IsNullOrEmpty(u.SpeakerLabel)
                    ? u.Text
                    : $"{u.SpeakerLabel}: {u.Text}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 跨声道串音去重：当本地麦克风（我）与远端扬声器（对方）在相近时间窗口出现高度重合文本时，
    /// 自动剔除麦克风中录到的扬声器回声串音，保留短句应答（如「好的」「嗯」）与真实发言。
    /// 仅对带分句时间戳的发言生效，避免无时间戳长段落（如 OpenRouter 整段输出）被整块误删。
    /// </summary>
    public static List<TranscriptUtterance> SuppressCrossChannelBleed(IReadOnlyList<TranscriptUtterance> utterances)
    {
        if (utterances.Count < 2)
        {
            return utterances.ToList();
        }

        var remoteEntries = new List<(TranscriptUtterance Utterance, List<BleedToken> Tokens)>();
        var hasTimestampedMic = false;
        foreach (var u in utterances)
        {
            if (u.ChannelRole == AudioChannelRole.LocalMic && u.HasTimestamp)
            {
                hasTimestampedMic = true;
            }
            else if (u.ChannelRole == AudioChannelRole.RemoteSpeaker && u.HasTimestamp)
            {
                var tokens = TokenizeForBleed(u.Text);
                if (tokens.Count > 0)
                {
                    remoteEntries.Add((u, tokens));
                }
            }
        }

        if (!hasTimestampedMic || remoteEntries.Count == 0)
        {
            return utterances.ToList();
        }

        // 内部按时间轴排序，避免外部调用未预排序时影响有序重合度计算
        remoteEntries.Sort((a, b) => a.Utterance.Start.CompareTo(b.Utterance.Start));

        var result = new List<TranscriptUtterance>(utterances.Count);
        var overlapWindow = TimeSpan.FromSeconds(1.0);
        var preSpeechTolerance = TimeSpan.FromSeconds(0.75);

        foreach (var u in utterances)
        {
            if (u.ChannelRole != AudioChannelRole.LocalMic || !u.HasTimestamp)
            {
                result.Add(u);
                continue;
            }

            var micTokens = TokenizeForBleed(u.Text);
            var micWeight = ComputeTokenWeight(micTokens);
            // 短句应答（如「好的」「嗯」「ok」）不参与串音剔除，避免误伤真实互动
            if (micWeight < 3.0)
            {
                result.Add(u);
                continue;
            }

            var overlappingRemoteTokens = new List<BleedToken>();
            foreach (var (r, rTokens) in remoteEntries)
            {
                var overlaps = u.Start <= r.End + overlapWindow &&
                               r.Start <= u.End + overlapWindow &&
                               u.Start >= r.Start - preSpeechTolerance;
                if (overlaps)
                {
                    overlappingRemoteTokens.AddRange(rTokens);
                }
            }

            if (overlappingRemoteTokens.Count == 0)
            {
                result.Add(u);
                continue;
            }

            var matchedWeight = ComputeOrderedOverlapWeight(micTokens, overlappingRemoteTokens);
            var overlapRatio = matchedWeight / micWeight;
            if (matchedWeight >= 3.0 && overlapRatio >= 0.65)
            {
                // 判定为麦克风拾取的远端扬声器串音，剔除该条
                continue;
            }

            result.Add(u);
        }

        return result;
    }

    private readonly record struct BleedToken(string Value, bool IsCjk);

    private static List<BleedToken> TokenizeForBleed(string text)
    {
        var tokens = new List<BleedToken>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return tokens;
        }

        var word = new StringBuilder();
        void FlushWord()
        {
            if (word.Length > 0)
            {
                tokens.Add(new BleedToken(word.ToString(), IsCjk: false));
                word.Clear();
            }
        }

        foreach (var ch in text)
        {
            if (IsCjkChar(ch))
            {
                FlushWord();
                tokens.Add(new BleedToken(ch.ToString(), IsCjk: true));
            }
            else if (char.IsLetterOrDigit(ch))
            {
                word.Append(char.ToLowerInvariant(ch));
            }
            else if (ch == '\'' && word.Length > 0)
            {
                // 跳过英语缩写撇号（如 let's -> lets），减少标点差异导致的漏匹配
            }
            else
            {
                FlushWord();
            }
        }

        FlushWord();
        return tokens;
    }

    private static bool IsCjkChar(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') ||
        (ch >= '\u3400' && ch <= '\u4DBF') ||
        (ch >= '\u3040' && ch <= '\u30FF') ||
        (ch >= '\uAC00' && ch <= '\uD7AF');

    private static double ComputeTokenWeight(IReadOnlyList<BleedToken> tokens)
    {
        double sum = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            sum += tokens[i].IsCjk ? 0.75 : 1.0;
        }

        return sum;
    }

    private static double ComputeOrderedOverlapWeight(
        IReadOnlyList<BleedToken> micTokens,
        IReadOnlyList<BleedToken> remoteTokens)
    {
        var n = micTokens.Count;
        var m = remoteTokens.Count;
        if (n == 0 || m == 0)
        {
            return 0;
        }

        // 极大无时间戳段落时回退到词袋交集，防止 O(N*M) 过大
        if ((long)n * m > 120_000)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var t in remoteTokens)
            {
                counts[t.Value] = counts.TryGetValue(t.Value, out var c) ? c + 1 : 1;
            }

            double bagWeight = 0;
            foreach (var t in micTokens)
            {
                if (counts.TryGetValue(t.Value, out var c) && c > 0)
                {
                    counts[t.Value] = c - 1;
                    bagWeight += t.IsCjk ? 0.75 : 1.0;
                }
            }

            return bagWeight;
        }

        // 加权最长公共子序列（两行滚动数组，O(M) 空间）
        var prev = new double[m + 1];
        var curr = new double[m + 1];
        for (var i = 1; i <= n; i++)
        {
            var mt = micTokens[i - 1];
            var w = mt.IsCjk ? 0.75 : 1.0;
            curr[0] = 0;
            for (var j = 1; j <= m; j++)
            {
                if (string.Equals(mt.Value, remoteTokens[j - 1].Value, StringComparison.Ordinal))
                {
                    curr[j] = prev[j - 1] + w;
                }
                else
                {
                    curr[j] = prev[j] >= curr[j - 1] ? prev[j] : curr[j - 1];
                }
            }

            (prev, curr) = (curr, prev);
        }

        return prev[m];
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

    private static bool LooksLikeHtmlResponse(HttpResponseMessage response, string body)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrWhiteSpace(mediaType) &&
            (mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return LooksLikeHtmlBody(body);
    }

    private static bool LooksLikeHtmlBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        var span = body.AsSpan().TrimStart();
        return span.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
               span.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
               span.StartsWith("<head", StringComparison.OrdinalIgnoreCase) ||
               span.StartsWith("<body", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryExtractEmbeddedError(JsonNode? root)
    {
        if (root is not JsonObject obj) return null;

        if (obj["error"] is { } errNode)
        {
            if (errNode is JsonValue ev && ev.TryGetValue<string>(out var errStr) && !string.IsNullOrWhiteSpace(errStr))
            {
                return errStr.Trim();
            }

            if (errNode is JsonObject errObj)
            {
                var msg = errObj["message"]?.GetValue<string>()
                          ?? errObj["detail"]?.GetValue<string>()
                          ?? errObj["type"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    return msg.Trim();
                }
            }
        }

        var dgErr = obj["err_msg"]?.GetValue<string>() ?? obj["err_code"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(dgErr))
        {
            return dgErr.Trim();
        }

        return null;
    }

    private static bool TryParseModelListWithRecommendations(JsonNode? root, SttProvider provider, out List<string> models)
    {
        models = [];
        var arr = root?["data"] as JsonArray ?? root?["models"] as JsonArray ?? root as JsonArray;
        if (arr is null)
        {
            return false;
        }

        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in AppSettings.GetRecommendedSttModels(provider))
        {
            if (seen.Add(rec)) merged.Add(rec);
        }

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

        models = merged;
        return true;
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
        request.Headers.UserAgent.ParseAdd(ProxyHttpClientFactory.AppUserAgent);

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
