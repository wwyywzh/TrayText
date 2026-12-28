using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

public sealed record ProxyTestResult(bool Success, string Message);

public static class ProxyHttpClientFactory
{
    public static string AppUserAgent { get; } = BuildAppUserAgent();

    private static string BuildAppUserAgent()
    {
        try
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plusIdx = info.IndexOf('+');
                var clean = (plusIdx >= 0 ? info[..plusIdx] : info).Trim().TrimStart('v', 'V');
                if (!string.IsNullOrWhiteSpace(clean))
                {
                    return $"TrayText/{clean}";
                }
            }

            var ver = asm.GetName().Version;
            if (ver is not null)
            {
                return $"TrayText/{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
            }
        }
        catch
        {
        }

        return "TrayText/1.0";
    }

    public static Uri BuildProxyUri(AppSettings settings)
    {
        var en = settings.IsEnglishUi;
        var rawHost = (settings.ProxyHost ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            throw new InvalidOperationException(en
                ? "Custom proxy is selected, but the proxy host is empty."
                : "已选择自定义代理，但代理服务器地址为空。");
        }

        // 如果用户直接输入了带协议前缀的完整地址（如 http://127.0.0.1:7890 或 socks5://127.0.0.1:1080）
        if (rawHost.Contains("://", StringComparison.Ordinal))
        {
            var normalized = rawHost.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase)
                ? "socks5://" + rawHost["socks5h://".Length..]
                : rawHost;

            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var directUri) ||
                string.IsNullOrWhiteSpace(directUri.Host))
            {
                throw new InvalidOperationException(en
                    ? $"Invalid proxy address: {rawHost}"
                    : $"无效的代理地址：{rawHost}");
            }

            if (directUri.Port is < 1 or > 65535)
            {
                throw new InvalidOperationException(en
                    ? $"Proxy address is missing a valid port: {rawHost} (include an explicit port, e.g. socks5://host:1080)."
                    : $"代理地址缺少有效端口：{rawHost}（请显式填写端口，例如 socks5://host:1080）。");
            }

            return directUri;
        }

        var scheme = settings.ProxyProtocol switch
        {
            ProxyProtocol.Http => "http",
            ProxyProtocol.Https => "https",
            ProxyProtocol.Socks5 => "socks5",
            _ => "http"
        };

        if (settings.ProxyPort is < 1 or > 65535)
        {
            throw new InvalidOperationException(en
                ? $"Invalid proxy port: {settings.ProxyPort} (must be 1-65535)."
                : $"代理端口无效：{settings.ProxyPort}（范围应为 1-65535）。");
        }

        var host = rawHost.Contains(':') && !rawHost.StartsWith('[') ? $"[{rawHost}]" : rawHost;
        var uriString = $"{scheme}://{host}:{settings.ProxyPort}";

        if (!Uri.TryCreate(uriString, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException(en
                ? $"Unable to parse proxy address: {uriString}"
                : $"无法解析代理地址：{uriString}");
        }

        return uri;
    }

    public static HttpClient Create(AppSettings settings)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };

        switch (settings.ProxyMode)
        {
            case ProxyMode.Direct:
                handler.UseProxy = false;
                handler.Proxy = null;
                break;

            case ProxyMode.System:
                handler.UseProxy = true;
                handler.Proxy = HttpClient.DefaultProxy;
                break;

            case ProxyMode.Custom:
                var proxyUri = BuildProxyUri(settings);
                var webProxy = new WebProxy(proxyUri)
                {
                    BypassProxyOnLocal = settings.BypassProxyOnLocal
                };

                if (!string.IsNullOrWhiteSpace(settings.ProxyUsername))
                {
                    webProxy.Credentials = new NetworkCredential(
                        settings.ProxyUsername.Trim(),
                        settings.ProxyPassword ?? string.Empty);
                }

                handler.UseProxy = true;
                handler.Proxy = webProxy;
                break;
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 10, 600))
        };
    }

    public static async Task<ProxyTestResult> TestProxyAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default,
        Uri? probeUriOverride = null)
    {
        var en = settings.IsEnglishUi;
        var probeUri = ResolveProbeUri(settings, probeUriOverride);
        var tcpTimeoutSec = Math.Clamp(settings.TimeoutSeconds, 5, 10);
        var httpTimeoutSec = Math.Clamp(settings.TimeoutSeconds, 5, 20);

        switch (settings.ProxyMode)
        {
            case ProxyMode.Custom:
            {
                Uri proxyUri;
                try
                {
                    proxyUri = BuildProxyUri(settings);
                }
                catch (Exception ex)
                {
                    return new ProxyTestResult(false, ex.Message);
                }

                var tcpResult = await ProbeTcpAsync(proxyUri.Host, proxyUri.Port, tcpTimeoutSec, cancellationToken);
                if (!tcpResult.Success)
                {
                    return new ProxyTestResult(false, en
                        ? $"Cannot reach proxy server {proxyUri.Host}:{proxyUri.Port}: {tcpResult.Error}"
                        : $"无法连接到代理服务器 {proxyUri.Host}:{proxyUri.Port}：{tcpResult.Error}");
                }

                return await ProbeHttpThroughSettingsAsync(
                    settings,
                    probeUri,
                    httpTimeoutSec,
                    proxyLabel: $"{proxyUri.Scheme.ToUpperInvariant()} {proxyUri.Host}:{proxyUri.Port}",
                    tcpMs: tcpResult.ElapsedMs,
                    isCustomOrExplicitProxy: true,
                    protocolLabel: proxyUri.Scheme.ToUpperInvariant(),
                    cancellationToken);
            }

            case ProxyMode.System:
            {
                Uri? sysProxy = null;
                try
                {
                    sysProxy = HttpClient.DefaultProxy.GetProxy(probeUri);
                }
                catch
                {
                }

                var hasSystemProxy = sysProxy is not null &&
                    !string.Equals(sysProxy.AbsoluteUri, probeUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);

                long? tcpMs = null;
                string? proxyLabel = null;
                if (hasSystemProxy && sysProxy is not null && sysProxy.Port > 0)
                {
                    var tcpResult = await ProbeTcpAsync(sysProxy.Host, sysProxy.Port, tcpTimeoutSec, cancellationToken);
                    if (!tcpResult.Success)
                    {
                        return new ProxyTestResult(false, en
                            ? $"Cannot reach system proxy {sysProxy.Host}:{sysProxy.Port}: {tcpResult.Error}"
                            : $"无法连接到系统代理 {sysProxy.Host}:{sysProxy.Port}：{tcpResult.Error}");
                    }

                    tcpMs = tcpResult.ElapsedMs;
                    proxyLabel = $"{sysProxy.Scheme.ToUpperInvariant()} {sysProxy.Host}:{sysProxy.Port}";
                }

                return await ProbeHttpThroughSettingsAsync(
                    settings,
                    probeUri,
                    httpTimeoutSec,
                    proxyLabel: proxyLabel,
                    tcpMs: tcpMs,
                    isCustomOrExplicitProxy: hasSystemProxy,
                    protocolLabel: sysProxy?.Scheme.ToUpperInvariant(),
                    cancellationToken);
            }

            case ProxyMode.Direct:
            default:
                return await ProbeHttpThroughSettingsAsync(
                    settings,
                    probeUri,
                    httpTimeoutSec,
                    proxyLabel: null,
                    tcpMs: null,
                    isCustomOrExplicitProxy: false,
                    protocolLabel: null,
                    cancellationToken);
        }
    }

    internal static Uri ResolveProbeUri(AppSettings settings, Uri? probeUriOverride = null)
    {
        if (probeUriOverride is not null)
        {
            return probeUriOverride;
        }

        if (Uri.TryCreate((settings.BaseUrl ?? string.Empty).Trim(), UriKind.Absolute, out var parsed) &&
            (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            var bypassedByLocalSetting = settings.ProxyMode == ProxyMode.Custom &&
                settings.BypassProxyOnLocal &&
                parsed.IsLoopback;
            if (!bypassedByLocalSetting)
            {
                return parsed;
            }
        }

        return new Uri("https://cp.cloudflare.com/generate_204");
    }

    private static async Task<(bool Success, long ElapsedMs, string? Error)> ProbeTcpAsync(
        string host,
        int port,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        using var tcp = new TcpClient();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await tcp.ConnectAsync(host, port, timeoutCts.Token);
            sw.Stop();
            return (true, Math.Max(1, sw.ElapsedMilliseconds), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, sw.ElapsedMilliseconds, "Timed out");
        }
        catch (Exception ex)
        {
            return (false, sw.ElapsedMilliseconds, ex.Message);
        }
    }

    private static async Task<ProxyTestResult> ProbeHttpThroughSettingsAsync(
        AppSettings settings,
        Uri probeUri,
        int timeoutSeconds,
        string? proxyLabel,
        long? tcpMs,
        bool isCustomOrExplicitProxy,
        string? protocolLabel,
        CancellationToken cancellationToken)
    {
        var en = settings.IsEnglishUi;
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = Create(settings);
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            using var req = new HttpRequestMessage(HttpMethod.Get, probeUri);
            req.Headers.UserAgent.ParseAdd(AppUserAgent);

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            sw.Stop();
            var totalMs = Math.Max(1, sw.ElapsedMilliseconds);
            var code = (int)resp.StatusCode;

            if (resp.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
            {
                return new ProxyTestResult(false, en
                    ? $"Proxy {proxyLabel ?? "server"} is reachable ({tcpMs ?? totalMs} ms), but authentication failed (HTTP 407). Check username/password."
                    : $"代理 {proxyLabel ?? "服务器"} 可连通（{tcpMs ?? totalMs} ms），但认证失败（HTTP 407），请检查用户名与密码。");
            }

            if (isCustomOrExplicitProxy &&
                resp.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            {
                return new ProxyTestResult(false, en
                    ? $"Proxy {proxyLabel ?? "server"} is reachable but returned HTTP {code} (gateway/upstream forwarding error). Check the proxy and upstream network."
                    : $"代理 {proxyLabel ?? "服务器"} 端口可连通，但返回 HTTP {code}（网关/上游转发失败），请检查代理与上游网络。");
            }

            if (isCustomOrExplicitProxy && !string.IsNullOrWhiteSpace(proxyLabel))
            {
                return new ProxyTestResult(true, en
                    ? $"Proxy connected: {proxyLabel} ({totalMs} ms, HTTP {code})"
                    : $"代理连通正常：{proxyLabel}（耗时 {totalMs} ms，HTTP {code}）");
            }

            if (settings.ProxyMode == ProxyMode.System)
            {
                return new ProxyTestResult(true, en
                    ? $"No system proxy detected; direct connection succeeded ({totalMs} ms, HTTP {code})"
                    : $"未检测到系统代理，直连连通正常（耗时 {totalMs} ms，HTTP {code}）");
            }

            return new ProxyTestResult(true, en
                ? $"Direct connection succeeded ({totalMs} ms, HTTP {code})"
                : $"直连连通正常（耗时 {totalMs} ms，HTTP {code}）");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ProxyTestResult(false, isCustomOrExplicitProxy && !string.IsNullOrWhiteSpace(proxyLabel)
                ? (en
                    ? $"Proxy {proxyLabel} is reachable ({tcpMs ?? 0} ms), but forwarding to {probeUri.Host} timed out."
                    : $"代理 {proxyLabel} 端口可连通（{tcpMs ?? 0} ms），但通过代理访问 {probeUri.Host} 超时。")
                : (en
                    ? $"Connection to {probeUri.Host} timed out."
                    : $"连接 {probeUri.Host} 超时。"));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
        {
            return new ProxyTestResult(false, en
                ? $"Proxy {proxyLabel ?? "server"} is reachable ({tcpMs ?? 0} ms), but authentication failed (HTTP 407). Check username/password."
                : $"代理 {proxyLabel ?? "服务器"} 可连通（{tcpMs ?? 0} ms），但认证失败（HTTP 407），请检查用户名与密码。");
        }
        catch (Exception ex)
        {
            if (isCustomOrExplicitProxy && !string.IsNullOrWhiteSpace(proxyLabel))
            {
                return new ProxyTestResult(false, en
                    ? $"Proxy port {proxyLabel} is reachable ({tcpMs ?? 0} ms), but handshake/forwarding failed (verify protocol {protocolLabel} or network): {ex.Message}"
                    : $"代理端口 {proxyLabel} 可连通（{tcpMs ?? 0} ms），但协议握手或转发失败（请核对协议 {protocolLabel} 或网络）：{ex.Message}");
            }

            return new ProxyTestResult(false, en
                ? $"Connection failed: {ex.Message}"
                : $"连接失败：{ex.Message}");
        }
    }
}
