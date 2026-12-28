using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

public delegate Task<string> RapidOcrRequestHandler(
    string executablePath,
    IReadOnlyList<string> startupArguments,
    string requestJsonLine,
    TimeSpan timeout,
    CancellationToken cancellationToken);

public sealed record RapidOcrModelPreset(
    string Id,
    string[] DetCandidates,
    string[] ClsCandidates,
    string[] RecCandidates,
    string[] KeysCandidates);

/// <summary>
/// 基于外部 RapidOCR-json（PP-OCR ONNX C++ 引擎）的本地离线图片文字识别服务：
/// - 引擎与模型按需存放在便携目录 `Data\ocr\`，不增加 TrayText 主程序体积；
/// - 通过 stdin/stdout JSON 管道传入 Base64 图片（不落盘、保护隐私）；
/// - 维护常驻子进程以实现 ~150ms 级连续识图，并在空闲 60 秒后自动退出子进程释放内存。
/// </summary>
public sealed class RapidOcrLocalService : IDisposable
{
    public const string DefaultReleaseVersion = "v0.2.0";
    public const string DefaultArchiveFileName = "RapidOCR-json_v0.2.0.7z";
    public const string DefaultDownloadUrl =
        "https://github.com/hiroi-sora/RapidOCR-json/releases/download/v0.2.0/RapidOCR-json_v0.2.0.7z";
    public const string DefaultArchiveSha256 =
        "7ad9b283d03436c6cd0296723188699299cb4e5cf9140b410c59543aa5793c40";

    private const string InitCompletedMarker = "OCR init completed.";
    private static readonly string[] DefaultClsCandidates = ["ch_ppocr_mobile_v2.0_cls_infer.onnx"];

    // 兼容官方 RapidOCR-json v0.2.0（rec_* / dict_*）及常见自定义模型包命名
    private static readonly RapidOcrModelPreset[] KnownPresets =
    [
        new("ppocr-v4-zh",
            ["ch_PP-OCRv4_det_infer.onnx"],
            DefaultClsCandidates,
            ["rec_ch_PP-OCRv4_infer.onnx", "ch_PP-OCRv4_rec_infer.onnx"],
            ["dict_chinese.txt", "ppocr_keys_v1.txt"]),
        new("ppocr-v3-zh",
            ["ch_PP-OCRv3_det_infer.onnx"],
            DefaultClsCandidates,
            ["ch_PP-OCRv3_rec_infer.onnx", "rec_ch_PP-OCRv3_infer.onnx"],
            ["dict_chinese.txt", "ppocr_keys_v1.txt"]),
        new("ppocr-v3-en",
            ["ch_PP-OCRv3_det_infer.onnx", "ch_PP-OCRv4_det_infer.onnx"],
            DefaultClsCandidates,
            ["rec_en_PP-OCRv3_infer.onnx", "en_PP-OCRv3_rec_infer.onnx"],
            ["dict_en.txt", "en_dict.txt"]),
        new("ppocr-v3-ja",
            ["ch_PP-OCRv3_det_infer.onnx", "ch_PP-OCRv4_det_infer.onnx"],
            DefaultClsCandidates,
            ["rec_japan_PP-OCRv3_infer.onnx", "japan_PP-OCRv3_rec_infer.onnx"],
            ["dict_japan.txt", "japan_dict.txt"]),
        new("ppocr-v3-ko",
            ["ch_PP-OCRv3_det_infer.onnx", "ch_PP-OCRv4_det_infer.onnx"],
            DefaultClsCandidates,
            ["rec_korean_PP-OCRv3_infer.onnx", "korean_PP-OCRv3_rec_infer.onnx"],
            ["dict_korean.txt", "korean_dict.txt"]),
        new("ppocr-v3-zh-tw",
            ["ch_PP-OCRv3_det_infer.onnx", "ch_PP-OCRv4_det_infer.onnx"],
            DefaultClsCandidates,
            ["rec_chinese_cht_PP-OCRv3_infer.onnx", "chinese_cht_PP-OCRv3_rec_infer.onnx"],
            ["dict_chinese_cht.txt", "chinese_cht_dict.txt"]),
        new("ppocr-v3-ru",
            ["ch_PP-OCRv3_det_infer.onnx", "ch_PP-OCRv4_det_infer.onnx"],
            DefaultClsCandidates,
            ["rec_cyrillic_PP-OCRv3_infer.onnx", "cyrillic_PP-OCRv3_rec_infer.onnx"],
            ["dict_cyrillic.txt", "cyrillic_dict.txt"])
    ];

    private readonly RapidOcrRequestHandler? _customHandler;
    private readonly TimeSpan _idleTimeout;
    private readonly SemaphoreSlim _daemonGate = new(1, 1);
    private readonly object _timerLock = new();
    private Timer? _idleTimer;
    private Process? _daemonProcess;
    private string? _daemonSignature;
    private long _activityGeneration;
    private long _scheduledIdleGeneration;
    private bool _disposed;

    public RapidOcrLocalService(RapidOcrRequestHandler? customHandler = null, TimeSpan? idleTimeout = null)
    {
        _customHandler = customHandler;
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(60);
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    public static string GetDefaultEngineDirectory(string? appDataDir = null)
    {
        var root = string.IsNullOrWhiteSpace(appDataDir) ? AppDataDirectory.Current : appDataDir;
        return Path.Combine(root, "ocr");
    }

    /// <summary>
    /// 定位本机 RapidOCR-json 可执行文件。
    /// 若 configuredPath 为空，自动检索便携目录 `Data\ocr\`（含 1 级子目录）与系统 PATH。
    /// </summary>
    public static string? TryFindExecutable(string? configuredPath = null, string? appDataDir = null)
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
                return FindExecutableInDirectory(expanded);
            }

            return null;
        }

        // 1. 检索默认便携目录 Data\ocr\
        var defaultDir = GetDefaultEngineDirectory(appDataDir);
        if (Directory.Exists(defaultDir))
        {
            var found = FindExecutableInDirectory(defaultDir);
            if (!string.IsNullOrWhiteSpace(found))
            {
                return found;
            }
        }

        // 2. 检索系统 PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var fileName in new[] { "RapidOCR-json.exe", "RapidOCR_json.exe" })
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
                    // 忽略 PATH 中的无效目录项
                }
            }
        }

        return null;
    }

    private static string? FindExecutableInDirectory(string directory)
    {
        foreach (var name in new[] { "RapidOCR-json.exe", "RapidOCR_json.exe" })
        {
            var direct = Path.Combine(directory, name);
            if (File.Exists(direct))
            {
                return Path.GetFullPath(direct);
            }
        }

        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(directory))
            {
                var leaf = Path.GetFileName(subDir);
                if (leaf.StartsWith(".staging-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var name in new[] { "RapidOCR-json.exe", "RapidOCR_json.exe" })
                {
                    var nested = Path.Combine(subDir, name);
                    if (File.Exists(nested))
                    {
                        return Path.GetFullPath(nested);
                    }
                }
            }
        }
        catch
        {
            // 忽略目录枚举权限错误
        }

        return null;
    }

    public static string ResolveExecutableOrThrow(string? configuredPath, bool isEnglish, string? appDataDir = null)
    {
        var resolved = TryFindExecutable(configuredPath, appDataDir);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return resolved;
        }

        var raw = (configuredPath ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            throw new OpenAiClientException(isEnglish
                ? $"RapidOCR-json executable not found at: {raw}"
                : $"未在指定路径找到 RapidOCR-json 引擎：{raw}");
        }

        throw new OpenAiClientException(isEnglish
            ? "RapidOCR local engine is not installed yet. Open Settings → OCR and click 'Download Engine' (or specify an existing RapidOCR-json.exe path)."
            : "尚未安装 RapidOCR 本地引擎。请在「设置 → 图片文字识别（OCR）」中点击「下载引擎」，或手动指定 RapidOCR-json.exe 路径。");
    }

    /// <summary>
    /// 扫描引擎同级 `models` 目录，返回本机实际可用的 PP-OCR 语言/版本预设列表。
    /// </summary>
    public static List<string> DiscoverAvailableModelPresets(string executablePath)
    {
        var modelsDir = ResolveModelsDirectory(executablePath);
        if (string.IsNullOrWhiteSpace(modelsDir) || !Directory.Exists(modelsDir))
        {
            return [AppSettings.DefaultRapidOcrModel];
        }

        var available = new List<string>();
        foreach (var preset in KnownPresets)
        {
            if (TryResolvePresetFiles(modelsDir, preset, out _, out _, out _, out _))
            {
                available.Add(preset.Id);
            }
        }

        return available.Count > 0 ? available : [AppSettings.DefaultRapidOcrModel];
    }

    public static List<string> BuildStartupArguments(string executablePath, string? modelPreset)
    {
        var args = new List<string> { "--ensureAscii=1" };
        var modelsDir = ResolveModelsDirectory(executablePath);
        if (string.IsNullOrWhiteSpace(modelsDir) || !Directory.Exists(modelsDir))
        {
            return args;
        }

        args.Add($"--models={modelsDir}");

        var requested = (modelPreset ?? string.Empty).Trim();
        RapidOcrModelPreset? chosen = null;

        if (!string.IsNullOrWhiteSpace(requested))
        {
            var exact = KnownPresets.FirstOrDefault(p =>
                string.Equals(p.Id, requested, StringComparison.OrdinalIgnoreCase));
            if (exact is not null && TryResolvePresetFiles(modelsDir, exact, out _, out _, out _, out _))
            {
                chosen = exact;
            }
        }

        // 若未指定或指定预设不匹配，优先选用 PP-OCRv4 中英文，其次按已知预设顺位回退
        chosen ??= KnownPresets.FirstOrDefault(p => TryResolvePresetFiles(modelsDir, p, out _, out _, out _, out _));
        if (chosen is not null && TryResolvePresetFiles(modelsDir, chosen, out var det, out var cls, out var rec, out var keys))
        {
            args.Add($"--det={det}");
            args.Add($"--cls={cls}");
            args.Add($"--rec={rec}");
            args.Add($"--keys={keys}");
        }

        return args;
    }

    private static string? ResolveModelsDirectory(string executablePath)
    {
        var exeDir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(exeDir))
        {
            return null;
        }

        var modelsDir = Path.Combine(exeDir, "models");
        return Directory.Exists(modelsDir) ? modelsDir : null;
    }

    private static bool TryResolvePresetFiles(
        string modelsDir,
        RapidOcrModelPreset preset,
        out string det,
        out string cls,
        out string rec,
        out string keys)
    {
        det = FirstExistingFile(modelsDir, preset.DetCandidates) ?? string.Empty;
        cls = FirstExistingFile(modelsDir, preset.ClsCandidates) ?? string.Empty;
        rec = FirstExistingFile(modelsDir, preset.RecCandidates) ?? string.Empty;
        keys = FirstExistingFile(modelsDir, preset.KeysCandidates) ?? string.Empty;
        return det.Length > 0 && cls.Length > 0 && rec.Length > 0 && keys.Length > 0;
    }

    private static string? FirstExistingFile(string directory, IReadOnlyList<string> candidates)
    {
        foreach (var fileName in candidates)
        {
            if (File.Exists(Path.Combine(directory, fileName)))
            {
                return fileName;
            }
        }

        return null;
    }

    public async Task<ConnectionTestResult> TestAndListModelsAsync(
        string? configuredPath,
        string? modelPreset,
        bool isEnglish,
        CancellationToken cancellationToken,
        string? appDataDir = null)
    {
        string exePath;
        try
        {
            exePath = ResolveExecutableOrThrow(configuredPath, isEnglish, appDataDir);
        }
        catch (OpenAiClientException ex)
        {
            return new ConnectionTestResult(false, ex.Message, []);
        }

        var models = DiscoverAvailableModelPresets(exePath);
        var effectivePreset = string.IsNullOrWhiteSpace(modelPreset) ? models[0] : modelPreset.Trim();
        var args = BuildStartupArguments(exePath, effectivePreset);

        try
        {
            if (_customHandler is not null)
            {
                // 测试环境走注入回调验证连通性
                _ = await _customHandler(exePath, args, "{\"image_base64\":\"\"}", TimeSpan.FromSeconds(15), cancellationToken);
            }
            else
            {
                await _daemonGate.WaitAsync(cancellationToken);
                try
                {
                    Interlocked.Increment(ref _activityGeneration);
                    StopIdleTimer();
                    await EnsureDaemonStartedLockedAsync(exePath, args, TimeSpan.FromSeconds(20), isEnglish, cancellationToken);
                    ResetIdleTimer();
                }
                finally
                {
                    _daemonGate.Release();
                }
            }

            var message = isEnglish
                ? $"RapidOCR local engine ready ({Path.GetFileName(exePath)}). Found {models.Count} model preset(s)."
                : $"RapidOCR 本地引擎已就绪（{Path.GetFileName(exePath)}），检测到 {models.Count} 个可用模型预设。";
            return new ConnectionTestResult(true, message, models);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, isEnglish ? "Connection test cancelled." : "测试已取消。", []);
        }
        catch (Exception ex)
        {
            return new ConnectionTestResult(
                false,
                isEnglish ? $"RapidOCR engine check failed: {ex.Message}" : $"RapidOCR 引擎启动失败：{ex.Message}",
                models);
        }
    }

    public async Task<string> RecognizeImageAsync(
        string? configuredPath,
        string? modelPreset,
        ImageInput image,
        TimeSpan timeout,
        bool isEnglish,
        CancellationToken cancellationToken,
        string? appDataDir = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        var exePath = ResolveExecutableOrThrow(configuredPath, isEnglish, appDataDir);
        var args = BuildStartupArguments(exePath, modelPreset);
        var requestLine = JsonSerializer.Serialize(new
        {
            image_base64 = Convert.ToBase64String(image.Bytes)
        });

        string responseLine;
        if (_customHandler is not null)
        {
            responseLine = await _customHandler(exePath, args, requestLine, timeout, cancellationToken);
        }
        else
        {
            responseLine = await SendToDaemonWithRetryAsync(exePath, args, requestLine, timeout, isEnglish, cancellationToken);
        }

        return ParseAndFormatOcrResponse(responseLine, isEnglish);
    }

    private async Task<string> SendToDaemonWithRetryAsync(
        string exePath,
        IReadOnlyList<string> args,
        string requestLine,
        TimeSpan timeout,
        bool isEnglish,
        CancellationToken cancellationToken)
    {
        await _daemonGate.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref _activityGeneration);
            StopIdleTimer();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await EnsureDaemonStartedLockedAsync(exePath, args, timeout, isEnglish, cancellationToken);
                var proc = Volatile.Read(ref _daemonProcess)
                    ?? throw new OpenAiClientException(isEnglish
                        ? "RapidOCR local engine is not running."
                        : "RapidOCR 本地引擎未运行。");
                try
                {
                    using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    reqCts.CancelAfter(timeout);

                    await proc.StandardInput.WriteLineAsync(requestLine.AsMemory(), reqCts.Token);
                    await proc.StandardInput.FlushAsync(reqCts.Token);

                    while (true)
                    {
                        var line = await proc.StandardOutput.ReadLineAsync(reqCts.Token);
                        if (line is null)
                        {
                            throw new IOException("RapidOCR-json exited unexpectedly before returning a result.");
                        }

                        var trimmed = line.Trim();
                        if (trimmed.StartsWith('{'))
                        {
                            ResetIdleTimer();
                            return trimmed;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    KillDaemonLocked();
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    KillDaemonLocked();
                    throw new OpenAiClientException(
                        isEnglish ? "RapidOCR local recognition timed out." : "RapidOCR 本地图片识别超时。",
                        ex);
                }
                catch (Exception) when (attempt == 0)
                {
                    // 常驻进程意外退出时自动重启并重试一次
                    KillDaemonLocked();
                }
                catch (OpenAiClientException)
                {
                    KillDaemonLocked();
                    throw;
                }
                catch (Exception ex)
                {
                    KillDaemonLocked();
                    throw new OpenAiClientException(
                        isEnglish ? $"RapidOCR local engine error: {ex.Message}" : $"RapidOCR 本地引擎通信失败：{ex.Message}",
                        ex);
                }
            }

            throw new OpenAiClientException(isEnglish
                ? "RapidOCR local engine failed to respond."
                : "RapidOCR 本地引擎未能返回识别结果。");
        }
        finally
        {
            _daemonGate.Release();
        }
    }

    private async Task EnsureDaemonStartedLockedAsync(
        string exePath,
        IReadOnlyList<string> args,
        TimeSpan timeout,
        bool isEnglish,
        CancellationToken cancellationToken)
    {
        var signature = exePath + "|" + string.Join("\u001f", args);
        var existing = Volatile.Read(ref _daemonProcess);
        if (existing is { HasExited: false } &&
            string.Equals(_daemonSignature, signature, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        KillDaemonLocked();

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        var proc = new Process { StartInfo = psi };
        var stderrBuffer = new StringBuilder();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                lock (stderrBuffer)
                {
                    if (stderrBuffer.Length < 1024)
                    {
                        stderrBuffer.AppendLine(e.Data);
                    }
                }
            }
        };

        if (!proc.Start())
        {
            proc.Dispose();
            throw new OpenAiClientException(isEnglish
                ? $"Unable to start RapidOCR process: {exePath}"
                : $"无法启动 RapidOCR 进程：{exePath}");
        }

        proc.BeginErrorReadLine();

        try
        {
            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            initCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeout.TotalSeconds, 15, 45)));

            while (true)
            {
                var line = await proc.StandardOutput.ReadLineAsync(initCts.Token);
                if (line is null)
                {
                    string errText;
                    lock (stderrBuffer) { errText = stderrBuffer.ToString().Trim(); }
                    throw new OpenAiClientException(isEnglish
                        ? "RapidOCR process exited during initialization." + (string.IsNullOrEmpty(errText) ? string.Empty : $" {errText}")
                        : "RapidOCR 引擎初始化期间意外退出。" + (string.IsNullOrEmpty(errText) ? string.Empty : $" {errText}"));
                }

                if (line.Contains(InitCompletedMarker, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }

            if (Volatile.Read(ref _disposed))
            {
                TryKillAndDispose(proc);
                throw new ObjectDisposedException(nameof(RapidOcrLocalService));
            }

            Volatile.Write(ref _daemonProcess, proc);
            _daemonSignature = signature;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillAndDispose(proc);
            throw new OpenAiClientException(
                isEnglish ? "RapidOCR engine initialization timed out." : "RapidOCR 引擎初始化超时。",
                ex);
        }
        catch
        {
            TryKillAndDispose(proc);
            throw;
        }
    }

    public async Task ShutdownDaemonAsync(CancellationToken cancellationToken = default)
    {
        StopIdleTimer();
        await _daemonGate.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref _activityGeneration);
            KillDaemonLocked();
        }
        finally
        {
            _daemonGate.Release();
        }
    }

    public void ShutdownDaemon()
    {
        StopIdleTimer();
        if (_daemonGate.Wait(TimeSpan.FromSeconds(2)))
        {
            try
            {
                Interlocked.Increment(ref _activityGeneration);
                KillDaemonLocked();
            }
            finally
            {
                _daemonGate.Release();
            }
        }
        else
        {
            // 若持锁请求卡死，直接原子接管并强杀子进程，防止孤儿进程残留
            ForceKillDaemonProcess();
        }
    }

    private void ShutdownIfIdle()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        // 非阻塞抢锁：若有识别请求正在执行则直接放弃本次空闲回收，避免排队后误杀刚复用的进程
        if (!_daemonGate.Wait(0))
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            if (Interlocked.Read(ref _activityGeneration) != Volatile.Read(ref _scheduledIdleGeneration))
            {
                return;
            }

            KillDaemonLocked();
        }
        finally
        {
            _daemonGate.Release();
        }
    }

    private void KillDaemonLocked()
    {
        _daemonSignature = null;
        ForceKillDaemonProcess();
    }

    private void ForceKillDaemonProcess()
    {
        var proc = Interlocked.Exchange(ref _daemonProcess, null);
        if (proc is not null)
        {
            TryKillAndDispose(proc);
        }
    }

    private static void TryKillAndDispose(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 忽略进程已退出的竞态
        }

        try { proc.Dispose(); } catch { }
    }

    private void ResetIdleTimer()
    {
        if (_idleTimeout <= TimeSpan.Zero)
        {
            return;
        }

        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _scheduledIdleGeneration, Interlocked.Read(ref _activityGeneration));
            _idleTimer ??= new Timer(_ => ShutdownIfIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
        }
    }

    private void StopIdleTimer()
    {
        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            _idleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            ForceKillDaemonProcess();
        }
        catch
        {
            // 进程退出阶段忽略清理异常
        }
    }

    /// <summary>
    /// 解析 RapidOCR-json 返回的 JSON 行，并按文本框空间坐标还原阅读顺序（逐行从左到右、从上到下）。
    /// </summary>
    public static string ParseAndFormatOcrResponse(string jsonLine, bool isEnglish)
    {
        if (string.IsNullOrWhiteSpace(jsonLine))
        {
            throw new OpenAiClientException(isEnglish
                ? "RapidOCR returned an empty response."
                : "RapidOCR 未返回任何结果。");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(jsonLine.Trim());
        }
        catch (Exception ex)
        {
            throw new OpenAiClientException(isEnglish
                ? $"RapidOCR returned invalid JSON: {ex.Message}"
                : $"RapidOCR 返回了无效的 JSON：{ex.Message}", ex);
        }

        if (root is not JsonObject obj)
        {
            throw new OpenAiClientException(isEnglish
                ? "Unexpected RapidOCR response format."
                : "RapidOCR 返回格式异常。");
        }

        if (obj["code"] is not JsonValue codeVal || !codeVal.TryGetValue<int>(out var code))
        {
            throw new OpenAiClientException(isEnglish
                ? "Unexpected RapidOCR response format (missing numeric 'code')."
                : "RapidOCR 返回格式异常（缺少数值型 code 字段）。");
        }

        if (code == 101)
        {
            // 101: No text found in image
            return string.Empty;
        }

        if (code != 100)
        {
            var errMsg = obj["data"]?.ToString()?.Trim();
            throw new OpenAiClientException(string.IsNullOrWhiteSpace(errMsg)
                ? (isEnglish ? $"RapidOCR failed with code {code}." : $"RapidOCR 识别失败（错误码 {code}）。")
                : (isEnglish ? $"RapidOCR failed ({code}): {errMsg}" : $"RapidOCR 识别失败（{code}）：{errMsg}"));
        }

        if (obj["data"] is not JsonArray dataArray || dataArray.Count == 0)
        {
            return string.Empty;
        }

        var boxes = new List<OcrTextBox>(dataArray.Count);
        foreach (var item in dataArray)
        {
            if (item is not JsonObject entry) continue;
            if (entry["text"] is not JsonValue textVal || !textVal.TryGetValue<string>(out var rawText)) continue;
            var text = rawText?.Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (TryReadBoxBounds(entry["box"] as JsonArray, out var left, out var right, out var top, out var bottom))
            {
                boxes.Add(new OcrTextBox(text, left, right, top, bottom));
            }
            else
            {
                boxes.Add(new OcrTextBox(text, 0, 0, boxes.Count * 20, boxes.Count * 20 + 16));
            }
        }

        if (boxes.Count == 0)
        {
            return string.Empty;
        }

        return FormatBoxesInReadingOrder(boxes);
    }

    private readonly record struct OcrTextBox(string Text, double Left, double Right, double Top, double Bottom)
    {
        public double CenterY => (Top + Bottom) * 0.5;
        public double Height => Math.Max(1.0, Bottom - Top);
    }

    private static bool TryReadBoxBounds(JsonArray? boxArray, out double left, out double right, out double top, out double bottom)
    {
        left = double.MaxValue;
        right = double.MinValue;
        top = double.MaxValue;
        bottom = double.MinValue;
        if (boxArray is null || boxArray.Count == 0)
        {
            return false;
        }

        var count = 0;
        foreach (var ptNode in boxArray)
        {
            if (ptNode is not JsonArray pt || pt.Count < 2) continue;
            if (!TryReadDouble(pt[0], out var x) || !TryReadDouble(pt[1], out var y)) continue;
            if (x < left) left = x;
            if (x > right) right = x;
            if (y < top) top = y;
            if (y > bottom) bottom = y;
            count++;
        }

        return count > 0;
    }

    private static bool TryReadDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<double>(out value)) return true;
        if (v.TryGetValue<int>(out var i))
        {
            value = i;
            return true;
        }

        return false;
    }

    private static string FormatBoxesInReadingOrder(List<OcrTextBox> boxes)
    {
        boxes.Sort((a, b) =>
        {
            var cmp = a.CenterY.CompareTo(b.CenterY);
            return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
        });

        var lines = new List<List<OcrTextBox>>();
        foreach (var box in boxes)
        {
            List<OcrTextBox>? bestLine = null;
            var bestDist = double.MaxValue;
            foreach (var line in lines)
            {
                var avgCenterY = line.Average(b => b.CenterY);
                var minHeight = Math.Min(line.Average(b => b.Height), box.Height);
                var dist = Math.Abs(box.CenterY - avgCenterY);
                if (dist <= minHeight * 0.55 && dist < bestDist)
                {
                    bestDist = dist;
                    bestLine = line;
                }
            }

            if (bestLine is null)
            {
                lines.Add([box]);
            }
            else
            {
                bestLine.Add(box);
            }
        }

        lines.Sort((a, b) => a.Average(x => x.CenterY).CompareTo(b.Average(x => x.CenterY)));

        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            line.Sort((a, b) => a.Left.CompareTo(b.Left));
            if (sb.Length > 0)
            {
                sb.AppendLine();
            }

            for (var i = 0; i < line.Count; i++)
            {
                if (i > 0)
                {
                    var prev = line[i - 1];
                    var curr = line[i];
                    var gap = curr.Left - prev.Right;
                    var avgHeight = (prev.Height + curr.Height) * 0.5;
                    var prevEndsCjk = IsCjkOrPunctuation(prev.Text[^1]);
                    var currStartsCjk = IsCjkOrPunctuation(curr.Text[0]);

                    if (!(prevEndsCjk && currStartsCjk && gap < avgHeight * 0.75))
                    {
                        sb.Append(' ');
                    }
                }

                sb.Append(line[i].Text);
            }
        }

        return sb.ToString().Trim();
    }

    private static bool IsCjkOrPunctuation(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') ||
        (ch >= '\u3400' && ch <= '\u4DBF') ||
        (ch >= '\u3000' && ch <= '\u30FF') ||
        (ch >= '\uAC00' && ch <= '\uD7AF') ||
        (ch >= '\uFF00' && ch <= '\uFFEF');

    /// <summary>
    /// 按需下载官方 RapidOCR-json 引擎包到便携目录 `Data\ocr\`，校验 SHA256 并自动解压。
    /// 遵循 TrayText 独立代理设置。
    /// </summary>
    public async Task<string> DownloadAndInstallEngineAsync(
        AppSettings settings,
        Action<string>? onProgress,
        CancellationToken cancellationToken,
        string? appDataDir = null,
        string? downloadUrlOverride = null,
        string? expectedSha256Override = null)
    {
        var en = settings.IsEnglishUi;
        var installDir = GetDefaultEngineDirectory(appDataDir);
        Directory.CreateDirectory(installDir);

        var url = string.IsNullOrWhiteSpace(downloadUrlOverride) ? DefaultDownloadUrl : downloadUrlOverride;
        var expectedSha = expectedSha256Override is null ? DefaultArchiveSha256 : expectedSha256Override;
        var archivePath = Path.Combine(installDir, $"{DefaultArchiveFileName}.{Guid.NewGuid():N}.part");
        var stagingDir = Path.Combine(installDir, $".staging-{Guid.NewGuid():N}");

        await ShutdownDaemonAsync(cancellationToken);

        try
        {
            onProgress?.Invoke(en
                ? $"Downloading RapidOCR-json ({DefaultReleaseVersion})..."
                : $"正在下载 RapidOCR-json 引擎（{DefaultReleaseVersion}）...");

            using (var client = ProxyHttpClientFactory.Create(settings))
            {
                client.Timeout = TimeSpan.FromMinutes(10);
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd(ProxyHttpClientFactory.AppUserAgent);

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new OpenAiClientException(en
                        ? $"Failed to download RapidOCR engine (HTTP {(int)resp.StatusCode}). Check your network or proxy settings."
                        : $"下载 RapidOCR 引擎失败（HTTP {(int)resp.StatusCode}），请检查网络或代理设置。");
                }

                var totalBytes = resp.Content.Headers.ContentLength;
                await using var netStream = await resp.Content.ReadAsStreamAsync(cancellationToken);
                await using var fileStream = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                var buffer = new byte[81920];
                long downloaded = 0;
                var lastReportTick = Environment.TickCount64;

                while (true)
                {
                    var read = await netStream.ReadAsync(buffer, cancellationToken);
                    if (read <= 0) break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    hasher.AppendData(buffer, 0, read);
                    downloaded += read;

                    var now = Environment.TickCount64;
                    if (now - lastReportTick >= 200 || (totalBytes.HasValue && downloaded >= totalBytes.Value))
                    {
                        lastReportTick = now;
                        if (totalBytes is > 0)
                        {
                            var pct = Math.Clamp((int)(downloaded * 100L / totalBytes.Value), 0, 100);
                            var dlMb = downloaded / (1024.0 * 1024.0);
                            var totMb = totalBytes.Value / (1024.0 * 1024.0);
                            onProgress?.Invoke(en
                                ? $"Downloading RapidOCR... {pct}% ({dlMb:F1} / {totMb:F1} MB)"
                                : $"正在下载 RapidOCR 引擎... {pct}%（{dlMb:F1} / {totMb:F1} MB）");
                        }
                        else
                        {
                            var dlMb = downloaded / (1024.0 * 1024.0);
                            onProgress?.Invoke(en
                                ? $"Downloading RapidOCR... {dlMb:F1} MB"
                                : $"正在下载 RapidOCR 引擎... {dlMb:F1} MB");
                        }
                    }
                }

                await fileStream.FlushAsync(cancellationToken);
                var actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(expectedSha) &&
                    !string.Equals(actualSha, expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new OpenAiClientException(en
                        ? $"RapidOCR archive SHA256 mismatch (expected {expectedSha}, got {actualSha})."
                        : $"RapidOCR 引擎包 SHA256 校验失败（预期 {expectedSha}，实际 {actualSha}）。");
                }
            }

            onProgress?.Invoke(en ? "Extracting RapidOCR engine..." : "正在解压 RapidOCR 引擎与模型...");
            Directory.CreateDirectory(stagingDir);

            var extracted = await TryExtractArchiveAsync(archivePath, stagingDir, cancellationToken);
            if (!extracted)
            {
                var keptArchive = Path.Combine(installDir, DefaultArchiveFileName);
                File.Move(archivePath, keptArchive, overwrite: true);
                throw new OpenAiClientException(en
                    ? $"Downloaded archive to {keptArchive}, but this Windows version could not extract .7z automatically. Please extract it into {installDir}."
                    : $"已下载压缩包到 {keptArchive}，但当前系统未内置 .7z 解压支持。请手动将其解压到 {installDir} 目录。");
            }

            var stagedExe = FindExecutableInDirectory(stagingDir);
            if (string.IsNullOrWhiteSpace(stagedExe))
            {
                throw new OpenAiClientException(en
                    ? "Extracted RapidOCR archive did not contain RapidOCR-json.exe."
                    : "解压后的 RapidOCR 压缩包中未找到 RapidOCR-json.exe。");
            }

            var stagedRoot = Path.GetDirectoryName(stagedExe)!;
            CopyDirectoryRecursive(stagedRoot, installDir);

            var installedExe = FindExecutableInDirectory(installDir);
            if (string.IsNullOrWhiteSpace(installedExe))
            {
                throw new OpenAiClientException(en
                    ? "Failed to locate RapidOCR-json.exe after installation."
                    : "安装完成后未找到 RapidOCR-json.exe。");
            }

            return installedExe;
        }
        finally
        {
            try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    private static async Task<bool> TryExtractArchiveAsync(string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        // 1. 优先使用 System32 绝对路径的 Windows 11 原生内置 tar.exe（防止便携目录二进制劫持）
        var systemTar = Path.Combine(Environment.SystemDirectory, "tar.exe");
        if (File.Exists(systemTar))
        {
            if (await RunExtractorProcessAsync(systemTar, ["-xf", archivePath, "-C", destinationDir], cancellationToken) &&
                FindExecutableInDirectory(destinationDir) is not null)
            {
                return true;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 2. 回退查找本机 7-Zip（始终使用绝对路径，不直接传入裸文件名 "7z.exe"）
        var sevenZipPath = FindSevenZipExecutable();
        if (!string.IsNullOrWhiteSpace(sevenZipPath))
        {
            // 清理上一次失败尝试可能残留的半解压内容
            RecreateCleanDirectory(destinationDir);
            if (await RunExtractorProcessAsync(sevenZipPath, ["x", archivePath, $"-o{destinationDir}", "-y"], cancellationToken) &&
                FindExecutableInDirectory(destinationDir) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindSevenZipExecutable()
    {
        var knownPaths = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe")
        };

        foreach (var path in knownPaths)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return Path.GetFullPath(path);
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = dir.Trim('"');
            if (string.IsNullOrWhiteSpace(cleaned) || cleaned == "." || cleaned == ".\\")
            {
                continue;
            }

            try
            {
                var full = Path.Combine(cleaned, "7z.exe");
                if (File.Exists(full))
                {
                    return Path.GetFullPath(full);
                }
            }
            catch
            {
                // 忽略非法 PATH 项
            }
        }

        return null;
    }

    private static void RecreateCleanDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // 尽力清理，下方 CreateDirectory 仍会确保目录可用
        }

        Directory.CreateDirectory(directory);
    }

    private static async Task<bool> RunExtractorProcessAsync(string fileName, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                proc.Dispose();
                return false;
            }

            var outTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var errTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(outTask, errTask);
            var ok = proc.ExitCode == 0;
            proc.Dispose();
            return ok;
        }
        catch (OperationCanceledException)
        {
            if (proc is not null)
            {
                TryKillAndDispose(proc);
            }

            throw;
        }
        catch
        {
            if (proc is not null)
            {
                TryKillAndDispose(proc);
            }

            return false;
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        var fullTargetRoot = Path.GetFullPath(targetDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        CopyDirectoryRecursiveCore(sourceDir, targetDir, fullTargetRoot);
    }

    private static void CopyDirectoryRecursiveCore(string sourceDir, string targetDir, string fullTargetRoot)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            var dest = Path.GetFullPath(Path.Combine(targetDir, Path.GetFileName(file)));
            if (!dest.StartsWith(fullTargetRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Copy(file, dest, overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            var destSub = Path.GetFullPath(Path.Combine(targetDir, Path.GetFileName(subDir)));
            if (!destSub.StartsWith(fullTargetRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            CopyDirectoryRecursiveCore(subDir, destSub, fullTargetRoot);
        }
    }

    public void Dispose()
    {
        lock (_timerLock)
        {
            if (_disposed) return;
            _disposed = true;
            _idleTimer?.Dispose();
            _idleTimer = null;
        }

        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        _daemonSignature = null;
        ForceKillDaemonProcess();
    }
}
