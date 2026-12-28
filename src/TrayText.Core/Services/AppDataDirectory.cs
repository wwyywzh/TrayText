using System.IO;

namespace TrayText.Core.Services;

/// <summary>
/// 解析 TrayText 的默认数据目录：
/// - 优先使用 EXE 所在目录下的 Data 子目录，便于免安装整体迁移；
/// - 若程序目录不可写（如 Program Files 等受保护目录）则回退到 %LOCALAPPDATA%\TrayText；
/// - 首次启用便携目录时，将旧版 %LOCALAPPDATA%\TrayText 数据一次性迁移到 Data。
/// </summary>
public static class AppDataDirectory
{
    public const string FolderName = "Data";
    private const string LegacyFolderName = "TrayText";
    private const string UpdateStagingFolderName = ".traytext-update-staging";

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
        if (!IsWritableDirectory(portableDir))
        {
            return legacyDir;
        }

        if (migrateLegacy && !HasAnyData(portableDir))
        {
            if (!TryMigrateLegacyData(portableDir, legacyDir))
            {
                return legacyDir;
            }
        }

        return portableDir;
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

    private static bool TryMigrateLegacyData(string portableDir, string legacyDir)
    {
        if (string.IsNullOrWhiteSpace(legacyDir) ||
            !Directory.Exists(legacyDir) ||
            string.Equals(Path.GetFullPath(portableDir), Path.GetFullPath(legacyDir), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var portableFullPath = Path.GetFullPath(portableDir);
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

        var copiedDestinations = new List<string>();
        try
        {
            foreach (var source in sourceEntries)
            {
                var name = Path.GetFileName(source);
                if (string.IsNullOrWhiteSpace(name)) continue;

                var destination = Path.Combine(portableDir, name);
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    continue;
                }

                if (Directory.Exists(source))
                {
                    CopyDirectory(source, destination);
                }
                else if (File.Exists(source))
                {
                    File.Copy(source, destination, overwrite: false);
                }
                else
                {
                    continue;
                }

                copiedDestinations.Add(destination);
            }
        }
        catch
        {
            // 迁移中途失败：回滚已复制的新文件，保留旧目录，让程序继续在旧目录工作
            foreach (var destination in copiedDestinations)
            {
                TryDeleteItem(destination);
            }

            return false;
        }

        // 全部复制成功后再清理旧目录内容，避免失败时旧数据丢失
        foreach (var source in sourceEntries)
        {
            TryDeleteItem(source);
        }

        return true;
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
