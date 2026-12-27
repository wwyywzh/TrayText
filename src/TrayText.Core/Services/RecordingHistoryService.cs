using System.Text.Encodings.Web;
using System.Text.Json;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

/// <summary>
/// 会议录音持久化历史服务：
/// - 独立于普通文字历史，不受最多 20 条上限限制；
/// - 音频文件永久保存在 ConfigDirectory\recordings\ 下，直到用户主动删除；
/// - 元数据、会议名称及转写/纪要内容使用 Windows DPAPI 加密持久化至 recordings.dat。
/// </summary>
public sealed class RecordingHistoryService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _sync = new();
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private List<RecordingEntry> _entries = [];
    private bool _pendingCorruptBackup;
    private volatile bool _disposed;

    public string ConfigDirectory { get; }
    public string RecordingsDirectory => Path.Combine(ConfigDirectory, "recordings");
    public string IndexFilePath => Path.Combine(ConfigDirectory, "recordings.dat");
    public string? LastLoadWarning { get; private set; }

    public RecordingHistoryService(string? configDirectory = null)
    {
        ConfigDirectory = string.IsNullOrWhiteSpace(configDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrayText")
            : configDirectory;
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public string ResolveAudioPath(RecordingEntry entry)
    {
        if (entry is null || !IsSafeAudioFileName(entry.AudioFileName))
        {
            return string.Empty;
        }

        return Path.Combine(RecordingsDirectory, entry.AudioFileName);
    }

    public bool AudioFileExists(RecordingEntry entry)
    {
        var path = ResolveAudioPath(entry);
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    }

    public static bool IsSafeAudioFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var trimmed = fileName.Trim();
        if (trimmed is "." or "..") return false;
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (Path.IsPathRooted(trimmed)) return false;
        return string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal);
    }

    public IReadOnlyList<RecordingEntry> Load()
    {
        if (_disposed) return [];

        _ioGate.Wait();
        try
        {
            LastLoadWarning = null;
            var loaded = LoadFromDisk(out var loadError, out var needsBackup);
            if (loadError is not null)
            {
                var backupPath = needsBackup ? TryBackupCorruptIndexFile() : null;
                _pendingCorruptBackup = needsBackup && string.IsNullOrWhiteSpace(backupPath) && File.Exists(IndexFilePath);
                LastLoadWarning = string.IsNullOrWhiteSpace(backupPath)
                    ? loadError
                    : $"{loadError} (backup: {Path.GetFileName(backupPath)})";
            }
            else
            {
                _pendingCorruptBackup = false;
            }

            lock (_sync)
            {
                _entries = loaded;
                return _entries.Select(e => e.Clone()).ToList();
            }
        }
        finally
        {
            TryReleaseIoGate();
        }
    }

    public IReadOnlyList<RecordingEntry> GetAll()
    {
        lock (_sync)
        {
            return _entries.Select(e => e.Clone()).ToList();
        }
    }

    public RecordingEntry? GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_sync)
        {
            var found = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            return found?.Clone();
        }
    }

    public IReadOnlyList<RecordingEntry> Search(string? query)
    {
        var q = (query ?? string.Empty).Trim();
        lock (_sync)
        {
            if (q.Length == 0)
            {
                return _entries.Select(e => e.Clone()).ToList();
            }

            return _entries
                .Where(e =>
                    e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.AudioFileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.TranscriptText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.SummaryText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.SummaryActionName.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Clone())
                .ToList();
        }
    }

    /// <summary>
    /// 将刚录好的临时音频文件安全移入持久化的 recordings 目录，并创建录音历史记录。
    /// 索引落盘成功后再删除源文件；若写索引失败，清理目标副本并保留源文件以供回退使用。
    /// </summary>
    public async Task<(HistoryOperationResult Result, RecordingEntry? Entry)> SaveRecordedFileAsync(
        string sourceAudioPath,
        string defaultTitle,
        TimeSpan duration,
        int channels,
        bool isDualRoleStereo)
    {
        if (_disposed)
        {
            return (new HistoryOperationResult(false, "RecordingHistoryService has been disposed."), null);
        }

        if (string.IsNullOrWhiteSpace(sourceAudioPath) || !File.Exists(sourceAudioPath))
        {
            return (new HistoryOperationResult(false, "Recorded audio file not found."), null);
        }

        var id = Guid.NewGuid().ToString("N");
        var ext = Path.GetExtension(sourceAudioPath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".m4a";
        var nowUtc = DateTimeOffset.UtcNow;
        var fileName = $"recording-{nowUtc.ToLocalTime():yyyyMMdd-HHmmss}-{id[..6]}{ext.ToLowerInvariant()}";
        var destPath = Path.Combine(RecordingsDirectory, fileName);

        long byteLength;
        try
        {
            Directory.CreateDirectory(RecordingsDirectory);
            await Task.Run(() => File.Copy(sourceAudioPath, destPath, overwrite: true)).ConfigureAwait(false);
            byteLength = new FileInfo(destPath).Length;
        }
        catch (Exception ex)
        {
            TryDeleteFile(destPath);
            return (new HistoryOperationResult(false, ex.Message), null);
        }

        var entry = new RecordingEntry
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(defaultTitle) ? fileName : defaultTitle.Trim(),
            CreatedAtUtc = nowUtc,
            AudioFileName = fileName,
            DurationSeconds = Math.Max(0, duration.TotalSeconds),
            ByteLength = byteLength,
            Channels = Math.Max(1, channels),
            IsDualRoleStereo = isDualRoleStereo && channels == 2
        };

        var addRes = await AddAsync(entry).ConfigureAwait(false);
        if (!addRes.Success)
        {
            await Task.Run(() => TryDeleteFile(destPath)).ConfigureAwait(false);
            return (addRes, null);
        }

        if (!string.Equals(Path.GetFullPath(sourceAudioPath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() => TryDeleteFile(sourceAudioPath)).ConfigureAwait(false);
        }

        return (addRes, entry.Clone());
    }

    public async Task<HistoryOperationResult> AddAsync(RecordingEntry entry)
    {
        if (entry is null || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        var clean = entry.Clone();
        if (string.IsNullOrWhiteSpace(clean.Id))
        {
            clean.Id = Guid.NewGuid().ToString("N");
        }

        if (clean.CreatedAtUtc == default)
        {
            clean.CreatedAtUtc = DateTimeOffset.UtcNow;
        }

        if (string.IsNullOrWhiteSpace(clean.Title))
        {
            clean.Title = clean.AudioFileName;
        }

        return await Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "RecordingHistoryService has been disposed.");
            }

            try
            {
                List<RecordingEntry> candidate;
                lock (_sync)
                {
                    candidate = [clean, .. _entries.Select(e => e.Clone())];
                }

                var writeRes = WriteIndexToDisk(candidate);
                if (!writeRes.Success)
                {
                    return writeRes;
                }

                lock (_sync)
                {
                    _entries = candidate;
                }

                return new HistoryOperationResult(true);
            }
            finally
            {
                TryReleaseIoGate();
            }
        }).ConfigureAwait(false);
    }

    public async Task<HistoryOperationResult> RenameAsync(string id, string newTitle)
    {
        if (string.IsNullOrWhiteSpace(id) || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        var trimmed = (newTitle ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return new HistoryOperationResult(false, "Title cannot be empty.");
        }

        return await Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "RecordingHistoryService has been disposed.");
            }

            try
            {
                List<RecordingEntry> candidate;
                lock (_sync)
                {
                    var idx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
                    if (idx < 0)
                    {
                        return new HistoryOperationResult(false, "Recording entry not found.");
                    }

                    if (string.Equals(_entries[idx].Title, trimmed, StringComparison.Ordinal))
                    {
                        return new HistoryOperationResult(true);
                    }

                    candidate = _entries.Select(e => e.Clone()).ToList();
                    candidate[idx].Title = trimmed;
                }

                var writeRes = WriteIndexToDisk(candidate);
                if (!writeRes.Success)
                {
                    return writeRes;
                }

                lock (_sync)
                {
                    _entries = candidate;
                }

                return new HistoryOperationResult(true);
            }
            finally
            {
                TryReleaseIoGate();
            }
        }).ConfigureAwait(false);
    }

    public async Task<HistoryOperationResult> UpdateContentAsync(
        string id,
        string? transcriptText = null,
        string? summaryText = null,
        string? summaryActionName = null,
        string? model = null)
    {
        if (string.IsNullOrWhiteSpace(id) || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        return await Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "RecordingHistoryService has been disposed.");
            }

            try
            {
                List<RecordingEntry> candidate;
                lock (_sync)
                {
                    var idx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
                    if (idx < 0)
                    {
                        return new HistoryOperationResult(false);
                    }

                    candidate = _entries.Select(e => e.Clone()).ToList();
                    var target = candidate[idx];
                    if (transcriptText is not null)
                    {
                        target.TranscriptText = transcriptText;
                    }

                    if (summaryText is not null)
                    {
                        target.SummaryText = summaryText;
                    }

                    if (summaryActionName is not null)
                    {
                        target.SummaryActionName = summaryActionName;
                    }

                    if (!string.IsNullOrWhiteSpace(model))
                    {
                        target.Model = model;
                    }
                }

                var writeRes = WriteIndexToDisk(candidate);
                if (!writeRes.Success)
                {
                    return writeRes;
                }

                lock (_sync)
                {
                    _entries = candidate;
                }

                return new HistoryOperationResult(true);
            }
            finally
            {
                TryReleaseIoGate();
            }
        }).ConfigureAwait(false);
    }

    public async Task<HistoryOperationResult> RemoveAsync(string id, bool deleteAudioFile = true)
    {
        if (string.IsNullOrWhiteSpace(id) || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        return await Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "RecordingHistoryService has been disposed.");
            }

            try
            {
                string? audioPathToDelete = null;
                List<RecordingEntry> candidate;
                lock (_sync)
                {
                    var idx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
                    if (idx < 0)
                    {
                        return new HistoryOperationResult(false);
                    }

                    if (deleteAudioFile)
                    {
                        audioPathToDelete = ResolveAudioPath(_entries[idx]);
                    }

                    candidate = _entries.Where((_, i) => i != idx).Select(e => e.Clone()).ToList();
                }

                var writeRes = WriteIndexToDisk(candidate);
                if (!writeRes.Success)
                {
                    return writeRes;
                }

                lock (_sync)
                {
                    _entries = candidate;
                }

                if (deleteAudioFile && !string.IsNullOrWhiteSpace(audioPathToDelete))
                {
                    TryDeleteFile(audioPathToDelete);
                }

                return new HistoryOperationResult(true);
            }
            finally
            {
                TryReleaseIoGate();
            }
        }).ConfigureAwait(false);
    }

    public async Task<HistoryOperationResult> ClearAsync(bool deleteAudioFiles = true)
    {
        if (_disposed)
        {
            return new HistoryOperationResult(false, "RecordingHistoryService has been disposed.");
        }

        return await Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "RecordingHistoryService has been disposed.");
            }

            try
            {
                List<string> pathsToDelete = [];
                lock (_sync)
                {
                    if (deleteAudioFiles)
                    {
                        foreach (var e in _entries)
                        {
                            var p = ResolveAudioPath(e);
                            if (!string.IsNullOrWhiteSpace(p)) pathsToDelete.Add(p);
                        }
                    }
                }

                var writeRes = WriteIndexToDisk([]);
                if (!writeRes.Success)
                {
                    return writeRes;
                }

                lock (_sync)
                {
                    _entries.Clear();
                }

                if (deleteAudioFiles && pathsToDelete.Count > 0)
                {
                    foreach (var p in pathsToDelete)
                    {
                        TryDeleteFile(p);
                    }
                }

                return new HistoryOperationResult(true);
            }
            finally
            {
                TryReleaseIoGate();
            }
        }).ConfigureAwait(false);
    }

    private HistoryOperationResult WriteIndexToDisk(List<RecordingEntry> snapshot)
    {
        var tempPath = IndexFilePath + ".tmp";

        if (_pendingCorruptBackup)
        {
            if (!File.Exists(IndexFilePath) || !string.IsNullOrWhiteSpace(TryBackupCorruptIndexFile()))
            {
                _pendingCorruptBackup = false;
            }
        }

        if (snapshot.Count == 0)
        {
            try
            {
                if (File.Exists(IndexFilePath))
                {
                    File.Delete(IndexFilePath);
                }

                TryDeleteFile(tempPath);
                _pendingCorruptBackup = false;
                return new HistoryOperationResult(true);
            }
            catch (Exception ex)
            {
                return new HistoryOperationResult(false, ex.Message);
            }
        }

        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            var encrypted = CredentialProtector.Protect(json);
            if (!encrypted.StartsWith("dpapi:", StringComparison.Ordinal))
            {
                return new HistoryOperationResult(false, "DPAPI protection failed for recordings index.");
            }

            File.WriteAllText(tempPath, encrypted);
            File.Move(tempPath, IndexFilePath, overwrite: true);
            _pendingCorruptBackup = false;
            return new HistoryOperationResult(true);
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPath);
            return new HistoryOperationResult(false, ex.Message);
        }
    }

    private List<RecordingEntry> LoadFromDisk(out string? errorMessage, out bool needsBackup)
    {
        errorMessage = null;
        needsBackup = false;
        try
        {
            if (!File.Exists(IndexFilePath))
            {
                return [];
            }

            var raw = ReadAllTextWithRetry(IndexFilePath).Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return [];
            }

            if (!raw.StartsWith("dpapi:", StringComparison.Ordinal))
            {
                errorMessage = "Recordings index format is invalid.";
                needsBackup = true;
                return [];
            }

            var decrypted = CredentialProtector.Unprotect(raw);
            if (string.IsNullOrWhiteSpace(decrypted))
            {
                errorMessage = "Failed to decrypt recordings index.";
                needsBackup = true;
                return [];
            }

            var list = JsonSerializer.Deserialize<List<RecordingEntry>>(decrypted, JsonOptions);
            if (list is null)
            {
                errorMessage = "Failed to parse recordings index.";
                needsBackup = true;
                return [];
            }

            return list
                .Where(e => e is not null && IsSafeAudioFileName(e.AudioFileName))
                .Select(e =>
                {
                    if (string.IsNullOrWhiteSpace(e.Id)) e.Id = Guid.NewGuid().ToString("N");
                    if (string.IsNullOrWhiteSpace(e.Title)) e.Title = e.AudioFileName;
                    return e;
                })
                .OrderByDescending(e => e.CreatedAtUtc)
                .ToList();
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            needsBackup = File.Exists(IndexFilePath);
            return [];
        }
    }

    private static string ReadAllTextWithRetry(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(60 * (attempt + 1));
            }
        }

        return File.ReadAllText(path);
    }

    private string? TryBackupCorruptIndexFile()
    {
        try
        {
            if (!File.Exists(IndexFilePath))
            {
                return null;
            }

            var info = new FileInfo(IndexFilePath);
            if (info.Length == 0)
            {
                return null;
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backupPath = Path.Combine(ConfigDirectory, $"recordings.dat.corrupt.{stamp}");
            File.Copy(IndexFilePath, backupPath, overwrite: true);
            return backupPath;
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> TryEnterIoGateAsync()
    {
        if (_disposed) return false;
        try
        {
            await _ioGate.WaitAsync().ConfigureAwait(false);
            if (_disposed)
            {
                TryReleaseIoGate();
                return false;
            }

            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void TryReleaseIoGate()
    {
        try
        {
            _ioGate.Release();
        }
        catch (ObjectDisposedException)
        {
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var entered = false;
        try
        {
            entered = _ioGate.Wait(TimeSpan.FromSeconds(2));
        }
        catch (ObjectDisposedException)
        {
        }

        if (entered)
        {
            try
            {
                _ioGate.Release();
                _ioGate.Dispose();
            }
            catch
            {
            }
        }
    }
}
