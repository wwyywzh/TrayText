using System.IO;

namespace TrayText.Core.Services;

/// <summary>
/// 解析 TrayText 的默认数据目录：
/// - 优先使用 EXE 所在目录下的 Data 子目录，便于免安装整体迁移；
/// - 若程序目录不可写（如 Program Files 等受保护目录）则回退到 %LOCALAPPDATA%\TrayText；
/// - 首次启用便携目录时，将旧版 %LOCALAPPDATA%\TrayText 数据一次性迁移到 Data，
///   迁移通过临时目录原子落位，原目录改名保留为 .migrated-backup。
/// 注意：配置与历史内容仍由 Windows DPAPI（CurrentUser）加密，跨电脑/跨 Windows 账号
/// 迁移时需重新填写 API Key，加密历史可能无法解密。
/// </summary>
public static class AppDataDirectory
{
    public const string FolderName = "Data";
    private const string LegacyFolderName = "TrayText";
    private const string UpdateStagingFolderName = ".traytext-update-staging";
    private const string MigratedBackupSuffix = ".migrated-backup";

    private static readonly Lazy<string> CachedDefault = new(ResolveDefault);

    public static string Current => CachedDefault.Value;

    public static string LegacyDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        LegacyFolderName);

    public static string ResolveForExecutable(
        string? executablePath,
        string? legacyDirectory = null,
        bool migrateLegacy = true)
    {
        var legacyDir = string.IsNullOrWhiteSpace(legacyDirectory)
            ? LegacyDirectory
            : legacyDirectory;

        var exeDir = string.IsNullOrWhiteSpace(executablePath)
            ? null
            : Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(exeDir))
        {
            return legacyDir;
        }

        var portableDir = Path.Combine(exeDir, FolderName);
        if (File.Exists(portableDir))
        {
            return legacyDir;
        }

        if (HasAnyData(portableDir))
        {
            return IsWritableDirectory(portableDir) ? portableDir : legacyDir;
        }

        if (migrateLegacy && HasLegacyData(legacyDir, portableDir))
        {
            return TryMigrateLegacyData(portableDir, legacyDir) ? portableDir : legacyDir;
        }

        return IsWritableDirectory(portableDir) ? portableDir : legacyDir;
    }

    private static string ResolveDefault()
    {
        return ResolveForExecutable(Environment.ProcessPath, LegacyDirectory, migrateLegacy: true);
    }

    private static bool IsWritableDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probePath = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllBytes(probePath, []);
            File.Delete(probePath);
            return true;
        }
        catch
        {
            try
            {
                Directory.Delete(directory, recursive: false);
            }
            catch
            {
            }

            return false;
        }
    }

    private static bool HasAnyData(string directory)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(directory).Any();
        }
        catch
        {
            return false;
        }
    }

    private static bool HasLegacyData(string legacyDir, string portableDir)
    {
        try
        {
            if (!Directory.Exists(legacyDir))
            {
                return false;
            }

            var portableFullPath = Path.GetFullPath(portableDir);
            return Directory.GetFileSystemEntries(legacyDir).Any(p =>
                !string.Equals(Path.GetFileName(p), UpdateStagingFolderName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(Path.GetFullPath(p), portableFullPath, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static bool TryMigrateLegacyData(string portableDir, string legacyDir)
    {
        if (string.IsNullOrWhiteSpace(legacyDir) ||
            !Directory.Exists(legacyDir))
        {
            return true;
        }

        var legacyFullPath = Path.GetFullPath(legacyDir);
        var portableFullPath = Path.GetFullPath(portableDir);
        if (string.Equals(portableFullPath, legacyFullPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string[] sourceEntries;
        try
        {
            sourceEntries = Directory.GetFileSystemEntries(legacyDir)
                .Where(p =>
                    !string.Equals(Path.GetFileName(p), UpdateStagingFolderName, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Path.GetFullPath(p), portableFullPath, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        catch
        {
            return false;
        }

        if (sourceEntries.Length == 0)
        {
            return true;
        }

        if (File.Exists(portableDir))
        {
            return false;
        }

        if (Directory.Exists(portableDir))
        {
            if (HasAnyData(portableDir))
            {
                return false;
            }

            try
            {
                Directory.Delete(portableDir, recursive: false);
            }
            catch
            {
                return false;
            }
        }

        var parentDir = Path.GetDirectoryName(portableDir);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            return false;
        }

        var stagingDir = Path.Combine(parentDir, $"{FolderName}.migrating-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(stagingDir);
            foreach (var source in sourceEntries)
            {
                var name = Path.GetFileName(source);
                if (string.IsNullOrWhiteSpace(name)) continue;

                var destination = Path.Combine(stagingDir, name);
                if (Directory.Exists(source))
                {
                    CopyDirectory(source, destination);
                }
                else if (File.Exists(source))
                {
                    File.Copy(source, destination, overwrite: false);
                }
            }

            Directory.Move(stagingDir, portableDir);
        }
        catch
        {
            // 迁移失败：临时目录整体清理，旧数据目录完全未受影响，继续回退到旧目录运行
            TryDeleteItem(stagingDir);
            return false;
        }

        TryBackupLegacyDirectory(legacyFullPath, portableFullPath);
        return true;
    }

    private static void TryBackupLegacyDirectory(string legacyDir, string portableDir)
    {
        // 极端情况下 EXE 位于旧数据目录内（portableDir 在其下方），不移动旧目录，避免连带移动程序/数据
        var legacyPrefix = legacyDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;
        if (portableDir.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var backupDir = legacyDir + MigratedBackupSuffix;
            if (Directory.Exists(backupDir) || File.Exists(backupDir))
            {
                backupDir = $"{legacyDir}{MigratedBackupSuffix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
            }

            Directory.Move(legacyDir, backupDir);
        }
        catch
        {
            // 无法改名时保留旧目录作为备份；下次启动因 Data 已有数据不会再重复迁移
        }
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: false);
        }

        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }
    }

    private static void TryDeleteItem(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
