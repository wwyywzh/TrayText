using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

public sealed record HexCliCommandResult(int ExitCode, string StandardOutput, string StandardError);

public delegate Task<HexCliCommandResult> HexCliProcessRunner(
    string executablePath,
    IReadOnlyList<string> arguments,
    TimeSpan timeout,
    CancellationToken cancellationToken);

/// <summary>
/// 调用本机已安装的 Hex CLI（hex.com / hex.exe）进行完全离线本地语音转写。
/// 使用官方文档化的 CLI 命令：
/// - `hex model list --json`：枚举本机已下载模型及当前选中模型
/// - `hex transcribe --json [--model &lt;id&gt;] &lt;audio_file&gt;`：转写单个音频切片（不写入 Hex 历史/剪贴板）
/// </summary>
public sealed class HexCliTranscriptionService
{
    private readonly HexCliProcessRunner _runner;

    public HexCliTranscriptionService(HexCliProcessRunner? runner = null)
    {
        _runner = runner ?? RunProcessAsync;
    }

    /// <summary>
    /// 尝试定位本机 Hex CLI 可执行文件（优先使用 console 封装 `hex.com` 以避免弹出窗口并正确捕获 stdout）。
    /// 当 configuredPath 非空但不存在时返回 null（调用方或 ResolveOrThrow 负责给出明确提示）。
    /// </summary>
    public static string? TryFindHexExecutable(string? configuredPath = null)
    {
        var raw = (configuredPath ?? string.Empty).Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var expanded = Environment.ExpandEnvironmentVariables(raw);
            if (File.Exists(expanded))
            {
                return Path.GetFullPath(expanded);
            }

            if (Directory.Exists(expanded))
            {
                var candidatesInDir = new[]
                {
                    Path.Combine(expanded, "hex.com"),
                    Path.Combine(expanded, "hex.exe"),
                    Path.Combine(expanded, "bin", "hex.com"),
                    Path.Combine(expanded, "bin", "hex.exe")
                };
                foreach (var c in candidatesInDir)
                {
                    if (File.Exists(c))
                    {
                        return Path.GetFullPath(c);
                    }
                }
            }

            return null;
        }

        // 1. 常见安装路径（Windows 版 Hex 默认安装在 %APPDATA%\hex\bin\hex.com）
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var knownCandidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(appData))
        {
            knownCandidates.Add(Path.Combine(appData, "hex", "bin", "hex.com"));
            knownCandidates.Add(Path.Combine(appData, "hex", "bin", "hex.exe"));
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            knownCandidates.Add(Path.Combine(localAppData, "hex", "bin", "hex.com"));
            knownCandidates.Add(Path.Combine(localAppData, "hex", "bin", "hex.exe"));
        }

        foreach (var candidate in knownCandidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        // 2. 检索系统 PATH（优先 hex.com）
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var fileName in new[] { "hex.com", "hex.exe" })
        {
            foreach (var dir in dirs)
            {
                try
                {
                    var full = Path.Combine(dir.Trim('"'), fileName);
                    if (File.Exists(full))
                    {
                        return Path.GetFullPath(full);
                    }
                }
                catch
                {
                    // 忽略 PATH 中的非法路径项
                }
            }
        }

        return null;
    }

    public static string ResolveHexExecutableOrThrow(string? configuredPath, bool isEnglish)
    {
        var resolved = TryFindHexExecutable(configuredPath);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return resolved;
        }

        var raw = (configuredPath ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            throw new OpenAiClientException(isEnglish
                ? $"Hex CLI executable not found at: {raw}"
                : $"未在指定路径找到 Hex CLI：{raw}");
        }

        throw new OpenAiClientException(isEnglish
            ? "Hex CLI (hex.com) was not found. Please install Hex or enter the path to hex.com in Settings."
            : "未在本机检测到 Hex CLI（hex.com）。请确认已安装 Hex，或在设置中手动指定 hex.com 路径。");
    }

    public async Task<ConnectionTestResult> TestAndListInstalledModelsAsync(
        string? configuredPath,
        bool isEnglish,
        CancellationToken cancellationToken)
    {
        string hexPath;
        try
        {
            hexPath = ResolveHexExecutableOrThrow(configuredPath, isEnglish);
        }
        catch (OpenAiClientException ex)
        {
            return new ConnectionTestResult(false, ex.Message, []);
        }

        try
        {
            var result = await _runner(
                hexPath,
                ["model", "list", "--json"],
                TimeSpan.FromSeconds(20),
                cancellationToken);

            var installed = ParseInstalledModelsJson(result.StandardOutput, out var errorMessage);
            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                return new ConnectionTestResult(false, errorMessage, []);
            }

            if (result.ExitCode != 0 && installed.Count == 0)
            {
                var detail = FirstNonEmpty(result.StandardError, result.StandardOutput);
                var msg = isEnglish
                    ? $"Hex CLI returned exit code {result.ExitCode}." + (string.IsNullOrWhiteSpace(detail) ? string.Empty : $" {detail}")
                    : $"Hex CLI 返回退出码 {result.ExitCode}。" + (string.IsNullOrWhiteSpace(detail) ? string.Empty : $" {detail}");
                return new ConnectionTestResult(false, msg, []);
            }

            if (installed.Count == 0)
            {
                return new ConnectionTestResult(
                    false,
                    isEnglish
                        ? $"Hex CLI detected ({hexPath}), but no local transcription models are installed yet. Download a model in Hex first."
                        : $"已检测到 Hex CLI（{hexPath}），但本机尚未安装任何转写模型。请先在 Hex 中下载本地模型。",
                    []);
            }

            var message = isEnglish
                ? $"Hex CLI ready. Found {installed.Count} installed local model(s)."
                : $"Hex 本地 CLI 已就绪，检测到 {installed.Count} 个已安装本地模型。";
            return new ConnectionTestResult(true, message, installed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, isEnglish ? "Connection test cancelled." : "测试已取消。", []);
        }
        catch (Exception ex)
        {
            return new ConnectionTestResult(
                false,
                isEnglish ? $"Failed to run Hex CLI: {ex.Message}" : $"调用 Hex CLI 失败：{ex.Message}",
                []);
        }
    }

    public static List<string> ParseInstalledModelsJson(string stdout, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return [];
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(stdout);
        }
        catch
        {
            return [];
        }

        var status = root?["status"]?.GetValue<string>();
        if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = root?["message"]?.GetValue<string>()?.Trim();
            return [];
        }

        var modelsArray = root?["models"] as JsonArray;
        if (modelsArray is null)
        {
            return [];
        }

        var selectedFirst = new List<string>();
        var others = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in modelsArray)
        {
            if (item is not JsonObject obj) continue;
            var installed = obj["installed"]?.GetValue<bool>() == true;
            if (!installed) continue;

            var id = obj["id"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;

            var selected = obj["selected"]?.GetValue<bool>() == true;
            if (selected)
            {
                selectedFirst.Add(id);
            }
            else
            {
                others.Add(id);
            }
        }

        selectedFirst.AddRange(others);
        return selectedFirst;
    }

    public async Task<string> TranscribeSliceAsync(
        string? configuredPath,
        string? model,
        AudioChunkSlice slice,
        TimeSpan timeout,
        bool isEnglish,
        CancellationToken cancellationToken)
    {
        var hexPath = ResolveHexExecutableOrThrow(configuredPath, isEnglish);
        var ext = NormalizeAudioExtension(slice.Format);
        var tempDir = Path.Combine(Path.GetTempPath(), "TrayText-hex-stt");
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, $"hex-slice-{Guid.NewGuid():N}.{ext}");

        try
        {
            await File.WriteAllBytesAsync(tempFile, slice.Bytes, cancellationToken);

            var args = new List<string> { "transcribe", "--json" };
            var trimmedModel = (model ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(trimmedModel))
            {
                args.Add("--model");
                args.Add(trimmedModel);
            }

            args.Add(tempFile);

            var result = await _runner(hexPath, args, timeout, cancellationToken);
            return ParseTranscribeOutput(result, isEnglish);
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch
            {
                // 忽略临时文件清理失败
            }
        }
    }

    public static string ParseTranscribeOutput(HexCliCommandResult result, bool isEnglish)
    {
        var stdout = (result.StandardOutput ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            JsonNode? root = null;
            try
            {
                root = JsonNode.Parse(stdout);
            }
            catch
            {
                // 若非 JSON 且退出码为 0，则按纯文本兼容返回
                if (result.ExitCode == 0)
                {
                    return stdout;
                }
            }

            if (root is JsonObject obj)
            {
                var status = obj["status"]?.GetValue<string>();
                if (string.Equals(status, "transcript", StringComparison.OrdinalIgnoreCase))
                {
                    return obj["text"]?.GetValue<string>()?.Trim() ?? string.Empty;
                }

                if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase))
                {
                    var code = obj["code"]?.GetValue<string>();
                    if (string.Equals(code, "no-speech", StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Empty;
                    }

                    var message = obj["message"]?.GetValue<string>()?.Trim();
                    throw new OpenAiClientException(
                        string.IsNullOrWhiteSpace(message)
                            ? (isEnglish ? $"Hex transcription failed ({code ?? "error"})." : $"Hex 本地转写失败（{code ?? "error"}）。")
                            : (isEnglish ? $"Hex transcription failed: {message}" : $"Hex 本地转写失败：{message}"));
                }

                var directText = obj["text"]?.GetValue<string>()?.Trim();
                if (!string.IsNullOrWhiteSpace(directText))
                {
                    return directText;
                }
            }
        }

        if (result.ExitCode == 0)
        {
            return string.Empty;
        }

        var errDetail = FirstNonEmpty(result.StandardError, stdout);
        throw new OpenAiClientException(isEnglish
            ? $"Hex CLI exited with code {result.ExitCode}." + (string.IsNullOrWhiteSpace(errDetail) ? string.Empty : $" {errDetail}")
            : $"Hex CLI 执行失败（退出码 {result.ExitCode}）。" + (string.IsNullOrWhiteSpace(errDetail) ? string.Empty : $" {errDetail}"));
    }

    private static string NormalizeAudioExtension(string? format)
    {
        var f = (format ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        return f switch
        {
            "wav" or "m4a" or "mp3" or "flac" or "ogg" or "webm" or "aac" or "mp4" => f,
            _ => "wav"
        };
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
            {
                var trimmed = c.Trim();
                return trimmed.Length > 300 ? trimmed[..300] + "..." : trimmed;
            }
        }

        return string.Empty;
    }

    private static async Task<HexCliCommandResult> RunProcessAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Unable to start Hex CLI process: {executablePath}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return new HexCliCommandResult(process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException($"Hex CLI timed out after {(int)timeout.TotalSeconds}s.");
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 忽略进程已退出的竞态异常
        }
    }
}
