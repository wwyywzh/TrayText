using System.Net;
using System.Reflection;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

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
}
