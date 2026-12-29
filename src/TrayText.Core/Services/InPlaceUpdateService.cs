using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

public sealed record InPlaceUpdatePlan(
    bool Success,
    string? Message,
    string CurrentExePath,
    string? StagedExePath,
    string StagingDirectory,
    bool IsStandaloneZip,
    bool RequiresElevation = false);

/// <summary>
/// 方案 A：原地一键升级。Windows/NTFS 允许重命名正在运行中的 EXE（仅禁止覆盖写入），
/// 因此流程为：下载并校验新版 → 将当前 EXE 重命名为 .old 备份 → 新版落位原路径 →
/// 启动新版（--wait-pid）→ 旧进程退出 → 新版等待旧进程结束后清理 .old 与暂存目录。
/// 若程序位于受写保护目录（如 C:\traytext 或 Program Files），则自动暂存至用户目录并通过 UAC 提权完成原地替换。
/// </summary>
public static class InPlaceUpdateService
{
    public const string WaitPidArg = "--wait-pid";
    public const string ElevatedApplyArg = "--elevated-apply";
    public const string HandoffApplyArg = "--handoff-apply";
    public const string OldExeExtension = ".old";
    public const string MainExeFileName = "TrayText.exe";

    /// <summary>
    /// 暂存目录固定为程序所在目录下的同名子目录：与原 EXE 同卷，保证 File.Move 为瞬时原子重命名；
    /// 且新旧进程都据此推导路径，无需通过命令行传递任何目录（避免被利用来删除任意目录）。
    /// </summary>
    public const string StagingDirectoryName = ".traytext-update-staging";

    private const long MinValidExeBytes = 64 * 1024;
    private static readonly TimeSpan WaitForOldProcessTimeout = TimeSpan.FromSeconds(30);

    public static string GetStagingDirectory(string? currentExePath)
    {
        var appDir = Path.GetDirectoryName(currentExePath ?? string.Empty);
        if (string.IsNullOrWhiteSpace(appDir))
        {
            return GetUserFallbackStagingDirectory();
        }

        return Path.Combine(appDir, StagingDirectoryName);
    }

    public static string GetUserFallbackStagingDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TrayText",
            StagingDirectoryName);
    }

    /// <summary>
    /// 在调用方退出进程之前完成：重命名当前 EXE 为备份、把已校验的新版移动到原路径、启动新版接力进程。
    /// 若目录受写保护（RequiresElevation == true），则通过 UAC 启动已校验的新版 EXE 完成提权替换。
    /// </summary>
    /// <param name="startNewProcess">
    /// 启动新版接力进程的方式。默认真实启动；自动化测试注入假实现，避免真的拉起或干扰正在运行的程序。
    /// </param>
    public static (bool Success, string? Message) ApplyUpdate(
        InPlaceUpdatePlan plan,
        int currentProcessId,
        bool isEnglish,
        Func<string, bool>? startNewProcess = null)
    {
        var currentPath = plan.CurrentExePath;
        var stagedPath = plan.StagedExePath;
        if (string.IsNullOrWhiteSpace(stagedPath) || !File.Exists(stagedPath))
        {
            return (false, isEnglish ? "The staged update file is missing." : "暂存的新版本文件不存在。");
        }

        if (plan.RequiresElevation)
        {
            try
            {
                var startedElevated = startNewProcess is not null
                    ? startNewProcess($"{ElevatedApplyArg} {currentProcessId} \"{currentPath}\"")
                    : StartElevatedApplyProcess(stagedPath, currentProcessId, currentPath);

                if (!startedElevated)
                {
                    return (false, isEnglish
                        ? "Could not launch the elevated updater. The current program was not modified."
                        : "无法启动管理员提权更新进程，当前程序未受影响。");
                }

                return (true, null);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, isEnglish
                    ? "Administrator permission was cancelled. The current program was not modified."
                    : "已取消管理员授权，当前程序未受影响。");
            }
            catch (Exception ex)
            {
                return (false, isEnglish
                    ? $"Failed to request administrator permission: {ex.Message}"
                    : $"请求管理员权限失败：{ex.Message}");
            }
        }

        // 真实运行环境下优先走非提权接力模式：先启动暂存的新版 EXE 等待当前进程完全退出后再替换 TrayText.exe，
        // 避免单文件 EXE（lite）在旧进程仍运行时被改名/覆盖导致后续延迟加载 NAudio.Core 等程序集失败。
        if (startNewProcess is null)
        {
            try
            {
                if (StartHandoffApplyProcess(stagedPath, currentProcessId, currentPath))
                {
                    return (true, null);
                }
            }
            catch
            {
                // 若启动接力进程失败（如目录权限受限），回退到原有原子重命名流程或提权兜底
            }
        }

        var backupPath = currentPath + OldExeExtension;
        TryDeleteFile(backupPath);

        try
        {
            RetryFileOperation(() => File.Move(currentPath, backupPath), maxAttempts: 6, delayMs: 200);
        }
        catch (UnauthorizedAccessException) when (startNewProcess is null)
        {
            // 目录虽允许创建新文件，但无权修改/重命名现有 EXE（例如 C:\traytext 归管理员所有）：自动降级为 UAC 提权原地替换
            return TryFallbackToElevatedApply(stagedPath, currentPath, currentProcessId, isEnglish);
        }
        catch (Exception ex)
        {
            return (false, isEnglish
                ? $"The running program file cannot be renamed (the folder may be write-protected): {ex.Message}"
                : $"无法重命名当前程序文件（所在目录可能受写保护）：{ex.Message}");
        }

        try
        {
            RetryFileOperation(() => File.Move(stagedPath, currentPath), maxAttempts: 8, delayMs: 200);
        }
        catch (Exception ex)
        {
            Rollback(currentPath, backupPath);
            return (false, isEnglish
                ? $"The new version could not be moved into place (it may be temporarily locked by antivirus): {ex.Message}"
                : $"新版本文件无法移动到原路径（可能被杀毒软件短暂占用）：{ex.Message}");
        }

        var started = false;
        string? startError = null;
        try
        {
            started = startNewProcess is not null
                ? startNewProcess($"{WaitPidArg} {currentProcessId}")
                : StartNewProcess(currentPath, currentProcessId);
        }
        catch (Exception ex)
        {
            startError = ex.Message;
        }

        if (!started)
        {
            // 新版无法启动：用备份原子地覆盖已落位的新文件，保证用户程序可用
            Rollback(currentPath, backupPath);
            var reason = string.IsNullOrWhiteSpace(startError)
                ? string.Empty
                : $" ({startError})";
            return (false, isEnglish
                ? $"The new version could not be started. The previous version has been restored.{reason}"
                : $"无法启动新版本程序，已恢复到升级前的版本。{reason}");
        }

        return (true, null);
    }

    private static (bool Success, string? Message) TryFallbackToElevatedApply(
        string stagedPath,
        string currentPath,
        int currentProcessId,
        bool isEnglish)
    {
        try
        {
            var fallbackDir = GetUserFallbackStagingDirectory();
            Directory.CreateDirectory(fallbackDir);
            var elevatedStaged = IsPathWithinDirectory(stagedPath, fallbackDir)
                ? stagedPath
                : Path.Combine(fallbackDir, "elevated-" + Path.GetFileName(stagedPath));

            if (!string.Equals(Path.GetFullPath(stagedPath), Path.GetFullPath(elevatedStaged), StringComparison.OrdinalIgnoreCase))
            {
                RetryFileOperation(() => File.Copy(stagedPath, elevatedStaged, overwrite: true), maxAttempts: 5, delayMs: 200);
            }

            if (!StartElevatedApplyProcess(elevatedStaged, currentProcessId, currentPath))
            {
                return (false, isEnglish
                    ? "Could not launch the elevated updater. The current program was not modified."
                    : "无法启动管理员提权更新进程，当前程序未受影响。");
            }

            return (true, null);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, isEnglish
                ? "Administrator permission was cancelled. The current program was not modified."
                : "已取消管理员授权，当前程序未受影响。");
        }
        catch (Exception ex)
        {
            return (false, isEnglish
                ? $"Failed to request administrator permission: {ex.Message}"
                : $"请求管理员权限失败：{ex.Message}");
        }
    }

    private static string QuoteWindowsArgument(string value)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(ch);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static bool IsPathWithinDirectory(string filePath, string directoryPath)
    {
        try
        {
            var fullFile = Path.GetFullPath(filePath);
            var fullDir = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
            return fullFile.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 允许当前用户的 LocalAppData 暂存目录，同时兼容标准用户通过 UAC 切换到另一个管理员账号时
    /// 暂存文件位于本机系统盘 Users\&lt;原用户&gt;\AppData\Local\TrayText\.traytext-update-staging 目录下的情况。
    /// </summary>
    internal static bool IsValidElevatedStagingPath(string fullStagedExePath)
    {
        if (string.IsNullOrWhiteSpace(fullStagedExePath))
        {
            return false;
        }

        string resolved;
        try
        {
            resolved = Path.GetFullPath(fullStagedExePath);
        }
        catch
        {
            return false;
        }

        // 拒绝 UNC 网络共享与设备路径，且要求是 .exe 文件
        if (resolved.StartsWith(@"\\", StringComparison.Ordinal) ||
            (Uri.TryCreate(resolved, UriKind.Absolute, out var uri) && uri.IsUnc) ||
            !resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var userStagingDir = GetUserFallbackStagingDirectory();
        var resolvedDir = Path.GetDirectoryName(resolved);
        if (!string.IsNullOrWhiteSpace(resolvedDir) &&
            !string.IsNullOrWhiteSpace(userStagingDir) &&
            string.Equals(
                TrimTrailingSeparators(Path.GetFullPath(resolvedDir)),
                TrimTrailingSeparators(Path.GetFullPath(userStagingDir)),
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var dir = Path.GetDirectoryName(resolved);
            if (!FolderNameEquals(dir, StagingDirectoryName))
            {
                return false;
            }

            var trayTextDir = Path.GetDirectoryName(dir);
            if (!FolderNameEquals(trayTextDir, "TrayText"))
            {
                return false;
            }

            var localDir = Path.GetDirectoryName(trayTextDir);
            if (!FolderNameEquals(localDir, "Local"))
            {
                return false;
            }

            var appDataDir = Path.GetDirectoryName(localDir);
            if (!FolderNameEquals(appDataDir, "AppData"))
            {
                return false;
            }

            var profileDir = Path.GetDirectoryName(appDataDir);
            var profileName = GetLeafFolderName(profileDir);
            if (string.IsNullOrWhiteSpace(profileName) || profileName is "." or "..")
            {
                return false;
            }

            var usersRoot = Path.GetDirectoryName(profileDir);
            if (string.IsNullOrWhiteSpace(usersRoot))
            {
                return false;
            }

            var expectedUsersRoot = GetExpectedUsersRootDirectory();
            if (string.IsNullOrWhiteSpace(expectedUsersRoot))
            {
                return false;
            }

            return string.Equals(
                TrimTrailingSeparators(Path.GetFullPath(usersRoot)),
                TrimTrailingSeparators(Path.GetFullPath(expectedUsersRoot)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? GetExpectedUsersRootDirectory()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var parent = Path.GetDirectoryName(TrimTrailingSeparators(Path.GetFullPath(userProfile)));
            if (!string.IsNullOrWhiteSpace(parent))
            {
                return parent;
            }
        }

        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var root = !string.IsNullOrWhiteSpace(windowsDir) ? Path.GetPathRoot(windowsDir) : null;
        return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, "Users");
    }

    private static bool FolderNameEquals(string? dirPath, string expectedName)
    {
        var leaf = GetLeafFolderName(dirPath);
        return !string.IsNullOrWhiteSpace(leaf) &&
               string.Equals(leaf, expectedName, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetLeafFolderName(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
        {
            return null;
        }

        return Path.GetFileName(TrimTrailingSeparators(dirPath));
    }

    private static string TrimTrailingSeparators(string path)
        => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static void RetryFileOperation(Action operation, int maxAttempts = 5, int delayMs = 150)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                operation();
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && (ex is IOException || ex is UnauthorizedAccessException))
            {
                Thread.Sleep(delayMs * attempt);
            }
        }
    }

    private static bool StartElevatedApplyProcess(string stagedExePath, int oldProcessId, string targetExePath)
    {
        var psi = new ProcessStartInfo(stagedExePath)
        {
            WorkingDirectory = Path.GetDirectoryName(stagedExePath) ?? string.Empty,
            UseShellExecute = true,
            Verb = "runas",
            Arguments = $"{ElevatedApplyArg} {oldProcessId} {QuoteWindowsArgument(targetExePath)}"
        };

        using var proc = Process.Start(psi);
        return proc is not null;
    }

    /// <summary>
    /// 校验提权原地替换的目标路径：必须为绝对路径、位于非 Windows 系统目录下、且文件名必须以 TrayText 开头并以 .exe 结尾。
    /// </summary>
    public static bool IsAllowedTargetExecutablePath(string? targetExePath)
    {
        if (string.IsNullOrWhiteSpace(targetExePath))
        {
            return false;
        }

        var trimmed = targetExePath.Trim().Trim('"');
        if (!Path.IsPathRooted(trimmed))
        {
            return false;
        }

        string fullTarget;
        try
        {
            fullTarget = Path.GetFullPath(trimmed);
        }
        catch
        {
            return false;
        }

        var fileName = Path.GetFileName(fullTarget);
        var isTrayTextName =
            fileName.StartsWith("TrayText", StringComparison.OrdinalIgnoreCase) &&
            fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

        if (!isTrayTextName)
        {
            return false;
        }

        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windowsDir) && IsPathWithinDirectory(fullTarget, windowsDir))
        {
            return false;
        }

        return true;
    }

    private static bool StartHandoffApplyProcess(string stagedExePath, int oldProcessId, string targetExePath)
    {
        var psi = new ProcessStartInfo(stagedExePath)
        {
            WorkingDirectory = Path.GetDirectoryName(stagedExePath) ?? string.Empty,
            UseShellExecute = false,
            Arguments = $"{HandoffApplyArg} {oldProcessId} {QuoteWindowsArgument(targetExePath)}"
        };

        using var proc = Process.Start(psi);
        return proc is not null;
    }

    public static bool TryParseHandoffApplyArgs(string[]? args, out int oldProcessId, out string targetExePath)
        => TryParseApplyArgs(args, HandoffApplyArg, out oldProcessId, out targetExePath);

    public static bool TryParseElevatedApplyArgs(string[]? args, out int oldProcessId, out string targetExePath)
        => TryParseApplyArgs(args, ElevatedApplyArg, out oldProcessId, out targetExePath);

    private static bool TryParseApplyArgs(string[]? args, string expectedFlag, out int oldProcessId, out string targetExePath)
    {
        oldProcessId = 0;
        targetExePath = string.Empty;
        if (args is null)
        {
            return false;
        }

        for (var i = 0; i < args.Length - 2; i++)
        {
            if (string.Equals(args[i], expectedFlag, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out oldProcessId) &&
                oldProcessId > 0 &&
                !string.IsNullOrWhiteSpace(args[i + 2]))
            {
                var candidate = args[i + 2].Trim().Trim('"');
                if (IsAllowedTargetExecutablePath(candidate))
                {
                    targetExePath = candidate;
                    return true;
                }
            }
        }

        oldProcessId = 0;
        targetExePath = string.Empty;
        return false;
    }

    /// <summary>
    /// 提权后的新版暂存进程执行：等待旧进程退出 → 替换受保护目录中的目标 EXE → 清理备份 → 以普通用户权限重启目标 EXE。
    /// </summary>
    public static bool ExecuteElevatedApply(string stagedExePath, int oldProcessId, string targetExePath)
        => ExecuteElevatedApply(stagedExePath, oldProcessId, targetExePath, out _, enforceFallbackStagingDir: false);

    /// <summary>
    /// 提权后的新版暂存进程执行（带错误信息与暂存目录边界校验）。
    /// </summary>
    public static bool ExecuteElevatedApply(
        string stagedExePath,
        int oldProcessId,
        string targetExePath,
        out string? errorMessage,
        bool enforceFallbackStagingDir = false)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(stagedExePath) || !File.Exists(stagedExePath) ||
            string.IsNullOrWhiteSpace(targetExePath))
        {
            errorMessage = "Invalid updater or target executable path.";
            return false;
        }

        if (!IsAllowedTargetExecutablePath(targetExePath))
        {
            errorMessage = "Target path must be a rooted TrayText executable outside the Windows system directory.";
            return false;
        }

        var fullStaged = Path.GetFullPath(stagedExePath);
        var fullTarget = Path.GetFullPath(targetExePath);
        if (string.Equals(fullStaged, fullTarget, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "Updater executable path cannot match the target executable path.";
            return false;
        }

        if (enforceFallbackStagingDir && !IsValidElevatedStagingPath(fullStaged))
        {
            errorMessage = "Elevated updater must run from the TrayText staging directory.";
            return false;
        }

        WaitForProcessExit(oldProcessId);

        var backupPath = fullTarget + OldExeExtension;
        TryDeleteFile(backupPath);

        try
        {
            if (File.Exists(fullTarget))
            {
                RetryFileOperation(() => File.Move(fullTarget, backupPath), maxAttempts: 8, delayMs: 200);
            }
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed to back up existing executable: {ex.Message}";
            return false;
        }

        try
        {
            RetryFileOperation(() => File.Copy(fullStaged, fullTarget, overwrite: true), maxAttempts: 8, delayMs: 200);
        }
        catch (Exception ex)
        {
            Rollback(fullTarget, backupPath);
            errorMessage = $"Failed to copy updated executable: {ex.Message}";
            return false;
        }

        TryDeleteFile(backupPath);

        // 通过 Windows 目录下的绝对路径 explorer.exe 以普通用户权限拉起新版程序，避免重启后长期处于管理员权限
        try
        {
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var explorerPath = !string.IsNullOrWhiteSpace(windowsDir)
                ? Path.Combine(windowsDir, "explorer.exe")
                : "explorer.exe";
            var psi = new ProcessStartInfo(explorerPath, QuoteWindowsArgument(fullTarget))
            {
                UseShellExecute = false
            };
            using var _ = Process.Start(psi);
        }
        catch
        {
            try
            {
                var fallback = new ProcessStartInfo(fullTarget)
                {
                    WorkingDirectory = Path.GetDirectoryName(fullTarget) ?? string.Empty,
                    UseShellExecute = true
                };
                using var _ = Process.Start(fallback);
            }
            catch
            {
            }
        }

        return true;
    }

    private static bool StartNewProcess(string exePath, int oldProcessId)
    {
        // ArgumentList 负责正确的引号转义，避免手工拼接在特殊路径下出错
        var psi = new ProcessStartInfo(exePath)
        {
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(WaitPidArg);
        psi.ArgumentList.Add(oldProcessId.ToString(CultureInfo.InvariantCulture));

        using var proc = Process.Start(psi);
        return proc is not null;
    }

    /// <summary>
    /// 新版进程启动时调用：等待旧进程退出后清理 .old 备份与暂存目录。
    /// </summary>
    public static bool TryParseWaitPidArg(string[]? args, out int oldProcessId)
    {
        oldProcessId = 0;
        if (args is null)
        {
            return false;
        }

        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], WaitPidArg, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out oldProcessId) &&
                oldProcessId > 0)
            {
                return true;
            }
        }

        oldProcessId = 0;
        return false;
    }

    public static void WaitForProcessExit(int processId, TimeSpan? timeout = null)
    {
        var limit = timeout ?? WaitForOldProcessTimeout;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < limit)
        {
            try
            {
                using var proc = Process.GetProcessById(processId);
                if (proc.HasExited)
                {
                    return;
                }
            }
            catch
            {
                // 进程已不存在
                return;
            }

            Thread.Sleep(150);
        }
    }

    /// <summary>
    /// 删除上一次升级遗留的备份文件（带重试，旧进程可能仍在释放句柄）。
    /// </summary>
    public static void CleanupBackup(string? processPath)
    {
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return;
        }

        var backupPath = processPath + OldExeExtension;
        for (var attempt = 0; attempt < 10 && File.Exists(backupPath); attempt++)
        {
            TryDeleteFile(backupPath);
            if (File.Exists(backupPath))
            {
                Thread.Sleep(200);
            }
        }
    }

    /// <summary>
    /// 只删除约定的暂存目录；目录名不匹配时拒绝删除（纵深防御，避免误删程序所在目录或其他目录）。
    /// </summary>
    public static void CleanupStagingDirectory(string? stagingDirectory)
    {
        if (string.IsNullOrWhiteSpace(stagingDirectory) || !Directory.Exists(stagingDirectory))
        {
            return;
        }

        if (!string.Equals(Path.GetFileName(stagingDirectory.TrimEnd(Path.DirectorySeparatorChar)), StagingDirectoryName, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            Directory.Delete(stagingDirectory, recursive: true);
        }
        catch
        {
            // 暂存目录可能仍被占用，留待下次启动或升级时清理
        }
    }

    /// <summary>
    /// 下载并校验发布包，解压（ZIP）得到可直接运行的新版 EXE，并确认当前程序所在目录可写。
    /// 本方法只做暂存，不改动正在运行的程序。
    /// </summary>
    public static async Task<InPlaceUpdatePlan> StageAsync(
        AppSettings settings,
        UpdateService updateService,
        UpdateCheckResult release,
        UpdateReleaseAsset asset,
        string currentExePath,
        string stagingDirectory,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        Action<string>? onStageStatus = null)
    {
        var en = settings.IsEnglishUi;

        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
        {
            return new InPlaceUpdatePlan(false,
                en ? "Cannot locate the running program file." : "无法定位当前正在运行的程序文件。",
                currentExePath ?? string.Empty, null, stagingDirectory, false);
        }

        var isZip = asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var isExe = asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (!isZip && !isExe)
        {
            return new InPlaceUpdatePlan(false,
                en ? "The selected package is not a supported program file." : "所选安装包不是可用的程序文件。",
                currentExePath, null, stagingDirectory, false);
        }

        var requiresElevation = false;
        var effectiveStagingDir = stagingDirectory;
        if (!IsDirectoryWritable(Path.GetDirectoryName(currentExePath)!))
        {
            requiresElevation = true;
            effectiveStagingDir = GetUserFallbackStagingDirectory();
        }

        try
        {
            CleanupStagingDirectory(effectiveStagingDir);

            var download = await updateService.DownloadAndVerifyAsync(
                settings, release, asset, effectiveStagingDir, progress, cancellationToken);
            if (!download.Success || string.IsNullOrWhiteSpace(download.LocalFilePath))
            {
                return new InPlaceUpdatePlan(false, download.Message, currentExePath, null, effectiveStagingDir, isZip, requiresElevation);
            }

            if (!download.ChecksumVerified)
            {
                CleanupStagingDirectory(effectiveStagingDir);
                return new InPlaceUpdatePlan(
                    false,
                    en
                        ? "In-place update aborted: SHA256SUMS.txt verification is required before replacing the executable."
                        : "为保障安全，已中止原地升级：该版本缺少有效的 SHA256SUMS.txt 校验记录。",
                    currentExePath,
                    null,
                    effectiveStagingDir,
                    isZip,
                    requiresElevation);
            }

            cancellationToken.ThrowIfCancellationRequested();

            string stagedExe;
            if (isZip)
            {
                onStageStatus?.Invoke(en ? "Extracting update package..." : "下载完成，正在解压更新包...");
                stagedExe = Path.Combine(effectiveStagingDir, "staged-" + Guid.NewGuid().ToString("N") + ".exe");

                // 解压 60+ MB 的独立版 ZIP 属于 CPU/IO 密集操作，放到后台线程，避免更新窗口假死
                var zipPath = download.LocalFilePath;
                var destPath = stagedExe;
                var english = en;
                string? extractError;
                bool extracted;
                try
                {
                    (extracted, extractError) = await Task.Run(
                        () => (TryExtractMainExe(zipPath, destPath, english, out var err), err),
                        cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return new InPlaceUpdatePlan(false,
                        en ? "Update cancelled." : "已取消升级。", currentExePath, null, effectiveStagingDir, true, requiresElevation);
                }

                if (!extracted)
                {
                    return new InPlaceUpdatePlan(false, extractError, currentExePath, null, effectiveStagingDir, true, requiresElevation);
                }
            }
            else
            {
                stagedExe = download.LocalFilePath;
            }

            cancellationToken.ThrowIfCancellationRequested();
            onStageStatus?.Invoke(en ? "Verifying update package..." : "正在验证新版本程序...");

            if (!await Task.Run(() => LooksLikeExecutable(stagedExe), cancellationToken))
            {
                TryDeleteFile(stagedExe);
                return new InPlaceUpdatePlan(false,
                    en ? "The downloaded file is not a valid Windows program." : "下载的文件不是有效的 Windows 程序。",
                    currentExePath, null, effectiveStagingDir, isZip, requiresElevation);
            }

            return new InPlaceUpdatePlan(true, null, currentExePath, stagedExe, effectiveStagingDir, isZip, requiresElevation);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupStagingDirectory(effectiveStagingDir);
            return new InPlaceUpdatePlan(false,
                en ? "Update cancelled." : "已取消升级。", currentExePath, null, effectiveStagingDir, isZip, requiresElevation);
        }
        catch (Exception ex)
        {
            return new InPlaceUpdatePlan(false,
                en ? $"Update preparation failed: {ex.Message}" : $"准备升级失败：{ex.Message}",
                currentExePath, null, effectiveStagingDir, isZip, requiresElevation);
        }
    }

    /// <summary>
    /// 仅从 ZIP 根目录提取主程序 TrayText.exe，忽略目录穿越或其他条目。
    /// </summary>
    internal static bool TryExtractMainExe(string zipPath, string destinationExePath, bool isEnglish, out string? error)
    {
        error = null;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            ZipArchiveEntry? entry = null;
            foreach (var e in archive.Entries)
            {
                if (string.Equals(e.FullName, MainExeFileName, StringComparison.OrdinalIgnoreCase))
                {
                    entry = e;
                    break;
                }
            }

            if (entry is null)
            {
                error = isEnglish
                    ? $"The package does not contain {MainExeFileName}."
                    : $"安装包中未找到 {MainExeFileName}。";
                return false;
            }

            entry.ExtractToFile(destinationExePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = isEnglish ? $"Failed to extract the package: {ex.Message}" : $"解压安装包失败：{ex.Message}";
            return false;
        }
    }

    internal static bool LooksLikeExecutable(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MinValidExeBytes)
            {
                return false;
            }

            using var fs = File.OpenRead(path);
            return fs.ReadByte() == 0x4D && fs.ReadByte() == 0x5A; // "MZ"
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsDirectoryWritable(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return false;
        }

        var probe = Path.Combine(directory, $".traytext-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            fs.WriteByte(0);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            TryDeleteFile(probe);
        }
    }

    private static void Rollback(string currentPath, string backupPath)
    {
        if (!File.Exists(backupPath))
        {
            // 没有备份可还原（不应发生）：保持现状，避免把用户的程序目录清空
            return;
        }

        try
        {
            // overwrite: true 原子地用备份替换已落位的新文件，避免“删除成功但移动失败”导致程序目录被清空
            File.Move(backupPath, currentPath, overwrite: true);
        }
        catch
        {
            // 回滚失败时保留 .old 备份，便于手动恢复
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
